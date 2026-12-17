//! Process boundary for the bundled native Windows sealed-data helper.
//! No shell, secret arguments, temporary secret files, PATH lookup or software
//! fallback. Financial private keys never cross this boundary; only the hardware seal secret and its authorization.
use crate::{crypto::*, tpm_short::SealedKeyGate, Error, Result};
use serde::{Deserialize, Serialize};
use std::{
    io::{Read, Write},
    path::PathBuf,
    process::{Child, Command, Stdio},
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};
use uuid::Uuid;
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

const MAX_PACKET: usize = 24_000;
const ENVELOPE: &str = "WalletVault/TPMEnvelope/1";
const ECC_SEAL: &str = "WalletVault/TPMSealed/3";

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Envelope {
    protocol: String,
    namespace: Uuid,
    seal: String,
    seed_hash: String,
    salt: String,
    nonce: String,
    ciphertext: String,
}

fn blob_protocol(blob: &[u8]) -> Option<String> {
    #[derive(Deserialize)]
    struct Version {
        protocol: String,
    }
    serde_json::from_slice::<Version>(blob)
        .ok()
        .map(|value| value.protocol)
}

impl Envelope {
    fn parse(blob: &[u8]) -> Result<Option<Self>> {
        if blob_protocol(blob).as_deref() != Some(ENVELOPE) {
            return Ok(None);
        }
        let value: Self = serde_json::from_slice(blob)?;
        if value.seal()?.len() > 4096
            || decode(&value.salt)?.len() != 16
            || hex::decode(&value.seed_hash).map_or(true, |v| v.len() != 32)
            || decode(&value.nonce)?.len() != 24
            || decode(&value.ciphertext)?.len() != 48
        {
            return Err(Error::Authentication);
        }
        Ok(Some(value))
    }
    fn seal(&self) -> Result<Vec<u8>> {
        let seal = decode(&self.seal)?;
        if blob_protocol(&seal).as_deref() != Some(ECC_SEAL) {
            return Err(Error::Authentication);
        }
        Ok(seal)
    }
    fn aad(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            &self.protocol,
            self.namespace,
            &self.seal,
            &self.seed_hash,
            &self.salt,
            &self.nonce,
        ))?)
    }
    fn wrapping_key(&self, seed: &[u8; 32], master: &str) -> Result<Zeroizing<[u8; 32]>> {
        let secret = Zeroizing::new(decode(master)?);
        if secret.len() != 32 {
            return Err(Error::Authentication);
        }
        let combined =
            crate::manual_channel::mac(&secret, b"WalletVault/TPMEnvelope/master/v1\0", seed)?;
        derive(combined.as_ref(), &decode(&self.salt)?)
    }
    fn wrap(
        namespace: Uuid,
        native: &[u8],
        seed: &[u8; 32],
        master: &str,
        key: &[u8; 32],
    ) -> Result<Vec<u8>> {
        let nonce: [u8; 24] = random_key()[..24].try_into().unwrap();
        let mut value = Self {
            protocol: ENVELOPE.into(),
            namespace,
            seal: encode(native),
            seed_hash: crate::format::digest(seed),
            salt: encode(&random_key()[..16]),
            nonce: encode(&nonce),
            ciphertext: String::new(),
        };
        let wrapping = value.wrapping_key(seed, master)?;
        value.ciphertext = encode(&encrypt(&wrapping, &nonce, key, &value.aad()?)?);
        Ok(serde_json::to_vec(&value)?)
    }
    fn open(&self, seed: &[u8; 32], master: &str) -> Result<Zeroizing<[u8; 32]>> {
        let wrapping = self.wrapping_key(seed, master)?;
        let nonce = decode(&self.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let key = decrypt(&wrapping, &nonce, &decode(&self.ciphertext)?, &self.aad()?)?;
        Ok(Zeroizing::new(
            key.as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
}

pub(crate) fn is_wrapped(blob: &[u8]) -> bool {
    matches!(Envelope::parse(blob), Ok(Some(_)))
}

pub(crate) fn is_legacy(blob: &[u8]) -> bool {
    matches!(
        blob_protocol(blob).as_deref(),
        Some("WalletVault/TPMSealed/1" | "WalletVault/TPMSealed/2")
    )
}

pub(crate) fn open_record_key(
    blob: &[u8],
    seed: &[u8; 32],
    master: &crate::master::Master,
) -> Result<Zeroizing<[u8; 32]>> {
    match Envelope::parse(blob)? {
        Some(envelope) if envelope.namespace == master.id => envelope.open(seed, master.token()),
        Some(_) => Err(Error::Authentication),
        None => Ok(Zeroizing::new(*seed)),
    }
}

pub struct NativeGate {
    executable: PathBuf,
    namespace: Uuid,
    timeout: Duration,
    master: Option<Zeroizing<String>>,
}
#[derive(Serialize)]
struct Packet<'a> {
    operation: &'a str,
    namespace: Uuid,
    #[serde(skip_serializing_if = "Option::is_none")]
    key: Option<&'a str>,
    authorization: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    blob: Option<&'a str>,
}
#[derive(Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Reply {
    ok: bool,
    #[serde(default)]
    error: String,
    #[serde(default)]
    key: String,
    #[serde(default)]
    blob: String,
}
struct OwnedChild(Child);
impl Drop for OwnedChild {
    fn drop(&mut self) {
        if !matches!(self.0.try_wait(), Ok(Some(_))) {
            let _ = self.0.kill();
            let _ = self.0.wait();
        }
    }
}
impl NativeGate {
    pub fn preflight() -> Result<()> {
        let mut gate = Self::bundled(Uuid::new_v4())?;
        let reply = gate.call("preflight", None, &[0; 8], None)?;
        if !reply.key.is_empty() || !reply.blob.is_empty() {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    pub fn bundled(namespace: Uuid) -> Result<Self> {
        if !cfg!(windows) {
            return Err(Error::Invalid("Native TPM mode requires Windows"));
        }
        let executable = std::env::current_exe()?
            .parent()
            .ok_or(Error::Invalid("Application directory is unavailable"))?
            .join("WalletVault-TpmHelper.exe");
        if !executable.is_file() {
            return Err(Error::Invalid("Bundled native TPM helper is missing"));
        }
        Ok(Self {
            executable,
            namespace,
            timeout: Duration::from_secs(90),
            master: None,
        })
    }
    pub(crate) fn with_master(mut self, master: &crate::master::Master) -> Result<Self> {
        if self.namespace != master.id {
            return Err(Error::Authentication);
        }
        self.master = Some(Zeroizing::new(master.token().into()));
        Ok(self)
    }
    fn native_blob(&self, blob: &[u8]) -> Result<String> {
        if blob.is_empty() || blob.len() > 8192 {
            return Err(Error::Authentication);
        }
        match Envelope::parse(blob)? {
            Some(envelope) if envelope.namespace == self.namespace => Ok(envelope.seal),
            Some(_) => Err(Error::Authentication),
            None => Ok(encode(blob)),
        }
    }
    pub fn check_binding(&mut self, blob: &[u8]) -> Result<()> {
        let blob = self.native_blob(blob)?;
        let reply = self.call("check_binding", None, &[0; 8], Some(&blob))?;
        if !reply.key.is_empty() || !reply.blob.is_empty() {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    fn call(
        &mut self,
        operation: &str,
        key: Option<&str>,
        auth: &[u8; 8],
        blob: Option<&str>,
    ) -> Result<Reply> {
        let auth = Zeroizing::new(encode(auth));
        let packet = Zeroizing::new(serde_json::to_vec(&Packet {
            operation,
            namespace: self.namespace,
            key,
            authorization: &auth,
            blob,
        })?);
        if packet.len() > MAX_PACKET {
            return Err(Error::Invalid("Native TPM request exceeds limit"));
        }
        let mut command = Command::new(&self.executable);
        command
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .env_remove("GODEBUG")
            .env("GOTRACEBACK", "none");
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x08000000); // CREATE_NO_WINDOW
        }
        let mut child = OwnedChild(command.spawn()?);
        let mut stdin = child
            .0
            .stdin
            .take()
            .ok_or(Error::Invalid("Native TPM pipe unavailable"))?;
        let stdout = child
            .0
            .stdout
            .take()
            .ok_or(Error::Invalid("Native TPM pipe unavailable"))?;
        // Separate bounded readers/writers avoid deadlocking if a failed helper
        // exits before reading, or a corrupt helper fills its output pipe.
        let (write_tx, write_rx) = mpsc::channel();
        thread::spawn(move || {
            let _ = write_tx.send(stdin.write_all(&packet));
        });
        let (read_tx, read_rx) = mpsc::channel();
        thread::spawn(move || {
            let result = (|| -> std::io::Result<Zeroizing<Vec<u8>>> {
                let mut result = Zeroizing::new(Vec::new());
                stdout
                    .take((MAX_PACKET + 1) as u64)
                    .read_to_end(&mut result)?;
                Ok(result)
            })();
            let _ = read_tx.send(result);
        });
        let deadline = Instant::now() + self.timeout;
        loop {
            if child.0.try_wait()?.is_some() {
                break;
            }
            if Instant::now() >= deadline {
                // Drop kills/reaps only this invocation. Do not join potentially
                // corrupt descendant-held pipes on the timeout path.
                return Err(Error::Invalid(
                    "Native TPM operation timed out; it was not retried",
                ));
            }
            thread::sleep(Duration::from_millis(10));
        }
        write_rx
            .recv_timeout(deadline.saturating_duration_since(Instant::now()))
            .map_err(|_| Error::Invalid("Native TPM input pipe failed or timed out"))??;
        let result = read_rx
            .recv_timeout(deadline.saturating_duration_since(Instant::now()))
            .map_err(|_| Error::Invalid("Native TPM output pipe failed or timed out"))??;
        if result.len() > MAX_PACKET {
            return Err(Error::Invalid("Native TPM response exceeds limit"));
        }
        let reply: Reply = serde_json::from_slice(&result)?;
        if !reply.ok {
            let (code, message) = match reply.error.as_str() {
                "TPM_AUTH_REJECTED" => ("TPM_AUTH_REJECTED", "The TPM rejected this approval. This session ended. Review TPM status before making another attempt."),
                "TPM_DA_BUDGET_UNAVAILABLE" => ("TPM_DA_BUDGET_UNAVAILABLE", "The TPM has too few attempts available. Wait for recovery. No code attempt was made."),
                "TPM_LOCKED_OUT" => ("TPM_LOCKED_OUT", "The TPM is locked out. Wait for Windows recovery before starting another operation."),
                "TPM_NATIVE_NOT_AVAILABLE" => ("TPM_UNAVAILABLE", "Windows could not open native TPM storage for this operation."),
                "TPM_RECORD_BINDING_MISMATCH" => ("TPM_RECORD_BINDING_MISMATCH", "This record does not match an available TPM storage key. Preserve the existing profile and its full recovery archive."),
                "TPM_FORMAT_REJECTED" | "TPM_INVALID_REQUEST" => ("TPM_RECORD_INVALID", "The TPM record or request failed validation. No approval was granted."),
                _ => ("TPM_OPERATION_FAILED", "The native TPM operation did not complete."),
            };
            return Err(Error::Tpm { code, message });
        }
        if !child.0.wait()?.success() || !reply.error.is_empty() {
            return Err(Error::Authentication);
        }
        Ok(reply)
    }
}
impl SealedKeyGate for NativeGate {
    fn seal(&mut self, key: &[u8; 32], auth: &[u8; 8]) -> Result<Vec<u8>> {
        if self.master.is_none() {
            return Err(Error::Authentication);
        }
        let seed = random_key();
        let encoded = Zeroizing::new(encode(seed.as_ref()));
        let reply = self.call("seal_verified", Some(&encoded), auth, None)?;
        if !reply.key.is_empty() {
            return Err(Error::Authentication);
        }
        let native = decode(&reply.blob)?;
        if native.len() > 4096 || blob_protocol(&native).as_deref() != Some(ECC_SEAL) {
            return Err(Error::Authentication);
        }
        let master = self.master.as_ref().ok_or(Error::Authentication)?;
        let blob = Envelope::wrap(self.namespace, &native, &seed, master, key)?;
        let envelope = Envelope::parse(&blob)?.ok_or(Error::Authentication)?;
        if !bool::from(subtle::ConstantTimeEq::ct_eq(
            envelope.open(&seed, master)?.as_ref(),
            key.as_slice(),
        )) {
            return Err(Error::Authentication);
        }
        Ok(blob)
    }
    fn unseal(&mut self, blob_data: &[u8], auth: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
        let blob = self.native_blob(blob_data)?;
        let reply = self.call("unseal", None, auth, Some(&blob))?;
        if !reply.blob.is_empty() {
            return Err(Error::Authentication);
        }
        let key = Zeroizing::new(decode(&reply.key)?);
        if let Some(envelope) = Envelope::parse(blob_data)? {
            if envelope.seed_hash != crate::format::digest(&key) {
                return Err(Error::Authentication);
            }
        }
        Ok(Zeroizing::new(
            key.as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
}

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use std::{fs, os::unix::fs::PermissionsExt};
    fn fixture(body: &str) -> (tempfile::TempDir, NativeGate) {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("helper");
        fs::write(&path, format!("#!/usr/bin/python3\n{body}\n")).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(0o700)).unwrap();
        let gate = NativeGate {
            executable: path,
            namespace: Uuid::new_v4(),
            timeout: Duration::from_secs(2),
            master: None,
        };
        (dir, gate)
    }
    #[test]
    fn ecc_envelope_authenticates_the_hardware_seed_pc_credential_and_binding() {
        let namespace = Uuid::new_v4();
        let seal = br#"{"protocol":"WalletVault/TPMSealed/3","synthetic":true}"#;
        let seed = [7; 32];
        let key = [8; 32];
        let master = encode(&[9; 32]);
        let blob = Envelope::wrap(namespace, seal, &seed, &master, &key).unwrap();
        let mut envelope = Envelope::parse(&blob).unwrap().unwrap();
        assert_eq!(*envelope.open(&seed, &master).unwrap(), key);
        assert!(envelope.open(&[6; 32], &master).is_err());
        assert!(envelope.open(&seed, &encode(&[10; 32])).is_err());
        envelope.namespace = Uuid::new_v4();
        assert!(envelope.open(&seed, &master).is_err());
        envelope.namespace = namespace;
        let mut ciphertext = decode(&envelope.ciphertext).unwrap();
        ciphertext[0] ^= 1;
        envelope.ciphertext = encode(&ciphertext);
        assert!(envelope.open(&seed, &master).is_err());
    }

    #[test]
    fn private_pipes_have_no_secret_arguments_and_require_exact_key_length() {
        let (_dir,mut gate)=fixture("import sys,json,base64\np=json.load(sys.stdin)\nassert len(sys.argv)==1\nassert p['operation']=='unseal' and len(base64.b64decode(p['authorization']))==8\nprint(json.dumps({'ok':True,'key':base64.b64encode(bytes([7])*32).decode()}))");
        assert_eq!(*gate.unseal(&[1], &[0; 8]).unwrap(), [7; 32]);
        let (_dir, mut gate) = fixture("import json\nprint(json.dumps({'ok':True,'key':'AQ=='}))");
        assert!(gate.unseal(&[1], &[0; 8]).is_err());
    }
    #[test]
    fn hardware_denial_is_preserved_and_unknown_output_never_opens_key() {
        let (_dir, mut gate) = fixture("print('{\"ok\":false,\"error\":\"TPM_AUTH_REJECTED\"}')");
        assert_eq!(
            gate.unseal(&[1], &[0; 8]).unwrap_err().code(),
            "TPM_AUTH_REJECTED"
        );
        let (_dir, mut gate) = fixture("print('{\"ok\":true,\"key\":\"AQ==\",\"ignored\":true}')");
        assert!(gate.unseal(&[1], &[0; 8]).is_err());
        let (_dir, mut gate) = fixture("print('x'*26000)");
        assert!(gate.unseal(&[1], &[0; 8]).is_err());
    }
    #[test]
    fn binding_check_does_not_send_an_approval() {
        let (_dir, mut gate) = fixture("import sys,json,base64\np=json.load(sys.stdin)\nassert p['operation']=='check_binding' and 'key' not in p and base64.b64decode(p['authorization'])==bytes(8)\nprint('{\"ok\":false,\"error\":\"TPM_RECORD_BINDING_MISMATCH\"}')");
        assert_eq!(
            gate.check_binding(&[1]).unwrap_err().code(),
            "TPM_RECORD_BINDING_MISMATCH"
        );
    }
    #[test]
    fn hung_helper_is_killed_without_automatic_retry() {
        let (_dir, mut gate) = fixture("import time\ntime.sleep(10)");
        gate.timeout = Duration::from_millis(100);
        let start = Instant::now();
        assert!(gate.unseal(&[1], &[0; 8]).is_err());
        assert!(start.elapsed() < Duration::from_secs(2));
    }
}
