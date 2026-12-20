use super::*;
use crate::{
    format::digest,
    full_backup::{self, MAX_FULL_ARCHIVE},
};

const MAGIC: &str = "WalletVaultStandardBackup";
const RECOVERY_DOMAIN: &[u8] = b"WalletVault/PC/portable-recovery/v1\0";

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub(super) struct RecoveryKey {
    id: String,
    salt: String,
    nonce: String,
    wrapped: String,
}
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Archive {
    magic: String,
    version: u8,
    id: Uuid,
    credential: crate::master::Credential,
    recovery: Vec<RecoveryKey>,
    nonce: String,
    ciphertext: String,
    integrity: String,
}
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Payload {
    snapshot: full_backup::Snapshot,
    policy: PaymentPolicy,
}

fn recovery_material(master: &Master, code: &str, salt: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    let value = domain(master, RECOVERY_DOMAIN, code.as_bytes())?;
    crate::crypto::derive(&value[..], salt)
}
pub(super) fn wrap_recovery(
    master: &Master,
    code: &str,
    record_key: &[u8; 32],
) -> Result<RecoveryKey> {
    let salt = random_key();
    let nonce = random_key();
    let nonce: [u8; 24] = nonce[..24].try_into().map_err(|_| Error::Authentication)?;
    let key = recovery_material(master, code, &salt[..16])?;
    let id = recovery_digest(master, code)?;
    let aad = serde_json::to_vec(&(MAGIC, master.id, &id))?;
    Ok(RecoveryKey {
        id,
        salt: encode(&salt[..16]),
        nonce: encode(&nonce),
        wrapped: encode(&encrypt(&key, &nonce, record_key, &aad)?),
    })
}
impl RecoveryKey {
    pub(super) fn open(&self, master: &Master, code: &str) -> Result<Zeroizing<[u8; 32]>> {
        let nonce = decode(&self.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let key = recovery_material(master, code, &decode(&self.salt)?)?;
        let aad = serde_json::to_vec(&(MAGIC, master.id, &self.id))?;
        let secret = decrypt(&key, &nonce, &decode(&self.wrapped)?, &aad)?;
        Ok(Zeroizing::new(
            secret
                .as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
}
impl Archive {
    fn aad(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            &self.magic,
            self.version,
            self.id,
            &self.credential,
            &self.recovery,
            &self.nonce,
        ))?)
    }
    fn integrity(&self, master: &Master) -> Result<String> {
        let proof = serde_json::to_vec(&(self.aad()?, digest(self.ciphertext.as_bytes())))?;
        Ok(hex::encode(
            &domain(master, b"WalletVault/PC/archive-integrity/v1\0", &proof)?[..],
        ))
    }
    fn validate(&self) -> Result<()> {
        self.credential.validate()?;
        if self.magic != MAGIC
            || self.version != 1
            || self.recovery.is_empty()
            || self.recovery.len() > RECOVERY_COUNT
            || self.recovery.iter().any(|entry| {
                entry.id.len() != 64
                    || decode(&entry.salt).map_or(true, |v| v.len() != 16)
                    || decode(&entry.nonce).map_or(true, |v| v.len() != 24)
                    || decode(&entry.wrapped).map_or(true, |v| v.len() != 48)
            })
            || decode(&self.nonce)?.len() != 24
            || self.ciphertext.len() > MAX_FULL_ARCHIVE
            || self.integrity.len() != 64
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}
fn read_archive(input: &Path) -> Result<Archive> {
    let bytes = bounded_read(input, MAX_FULL_ARCHIVE)?;
    let archive: Archive = serde_json::from_slice(&bytes)?;
    archive.validate()?;
    Ok(archive)
}
pub(crate) fn is_backup(input: &Path) -> Result<bool> {
    let bytes = bounded_read(input, MAX_FULL_ARCHIVE)?;
    const PREFIX: &[u8] = b"{\"magic\":\"WalletVaultStandardBackup\",";
    Ok(bytes.starts_with(PREFIX))
}
pub(crate) fn check_backup(input: &Path) -> Result<Value> {
    let archive = read_archive(input)?;
    Ok(
        json!({"structurally_valid":true,"full_walletvault":true,"decryption_verified":false,
        "backup_id":archive.id,"tpm_required":true,"usb_restore_required":false,"standard":true}),
    )
}

pub(crate) fn create_backup(
    root: &Path,
    output: &Path,
    password: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let master = Master::load(root, password)?;
    let deadline = Instant::now() + Duration::from_secs(600);
    let factor = authorize(
        root,
        master,
        ApprovalRequest {
            operation: "backup",
            summary: json!({}),
            bound: &[],
        },
        event,
        read,
        deadline,
    )?;
    let state = State::load(root, &factor.master)?;
    let recovery: Vec<RecoveryKey> = serde_json::from_str(
        state
            .recovery_wrap
            .as_deref()
            .ok_or(Error::Authentication)?,
    )?;
    if recovery.is_empty() {
        return Err(Error::Invalid(
            "Generate new recovery codes before creating a portable Standard backup",
        ));
    }
    let (snapshot, skipped) = full_backup::snapshot(root, "standard")?;
    snapshot.validate("standard")?;
    let count = snapshot.files.len();
    let mut archive = Archive {
        magic: MAGIC.into(),
        version: 1,
        id: Uuid::new_v4(),
        credential: snapshot.credential.clone(),
        recovery,
        nonce: encode(&random_key()[..24]),
        ciphertext: String::new(),
        integrity: String::new(),
    };
    let payload = Payload {
        snapshot,
        policy: state.payments.policy().clone(),
    };
    let plain = Zeroizing::new(serde_json::to_vec(&payload)?);
    let nonce = decode(&archive.nonce)?
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let key = archive_key(&factor.master, &factor.key, archive.id)?;
    archive.ciphertext = encode(&encrypt(&key, &nonce, &plain, &archive.aad()?)?);
    archive.integrity = archive.integrity(&factor.master)?;
    archive.validate()?;
    let bytes = serde_json::to_vec(&archive)?;
    if bytes.len() > MAX_FULL_ARCHIVE {
        return Err(Error::Invalid("Full backup size limit exceeded"));
    }
    limit(deadline)?;
    atomic_create(output, &bytes)?;
    if bounded_read(output, MAX_FULL_ARCHIVE)? != bytes {
        return Err(Error::Authentication);
    }
    Ok(
        json!({"backed_up":count,"full_walletvault":true,"double_encrypted":true,
        "standard":true,"skipped_audit_line":skipped}),
    )
}
fn archive_key(master: &Master, record_key: &[u8; 32], id: Uuid) -> Result<Zeroizing<[u8; 32]>> {
    crate::manual_channel::mac(
        record_key,
        b"WalletVault/PC/archive-key/v1\0",
        &domain(master, b"WalletVault/PC/archive-secret/v1\0", id.as_bytes())?[..],
    )
}
pub(crate) fn restore_backup(
    root: &Path,
    input: &Path,
    password: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    if enabled(root)
        || crate::profile_fs::exists(root.join("vault.credential"))
        || crate::manual_channel::is_paired(root)
        || !Store::new(root)?.list()?.is_empty()
    {
        return Err(Error::Invalid("Restore requires an empty, unpaired WalletVault profile. Existing wallet data will not be overwritten."));
    }
    let archive = read_archive(input)?;
    let master = archive.credential.unlock(password)?;
    if !bool::from(
        archive
            .integrity(&master)?
            .as_bytes()
            .ct_eq(archive.integrity.as_bytes()),
    ) {
        return Err(Error::Invalid("Backup file is damaged"));
    }
    NativeGate::preflight()?;
    let deadline = Instant::now() + Duration::from_secs(600);
    event(
        json!({"event":"secret_required","field":"pc_backup_recovery","remaining_ms":limit(deadline)?.as_millis()}),
    );
    let reply: OtpReply = serde_json::from_str(&read(limit(deadline)?)?)?;
    let code = Zeroizing::new(
        reply
            .code
            .chars()
            .filter(|c| *c != '-' && *c != ' ')
            .collect::<String>()
            .to_ascii_uppercase(),
    );
    let verifier = recovery_digest(&master, &code)?;
    let recovery = archive
        .recovery
        .iter()
        .find(|value| bool::from(value.id.as_bytes().ct_eq(verifier.as_bytes())))
        .ok_or_else(|| {
            error(
                "PC_FACTOR_REJECTED",
                "That recovery code does not match this backup",
            )
        })?;
    let old_key = recovery.open(&master, &code)?;
    let key = archive_key(&master, &old_key, archive.id)?;
    let nonce = decode(&archive.nonce)?
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let ciphertext = base64::engine::general_purpose::STANDARD
        .decode(&archive.ciphertext)
        .map_err(|_| Error::Authentication)?;
    let plain = decrypt(&key, &nonce, &ciphertext, &archive.aad()?)?;
    let mut payload: Payload = serde_json::from_slice(&plain)?;
    payload.snapshot.validate("standard")?;
    if serde_json::to_vec(&payload.snapshot.credential)? != serde_json::to_vec(&archive.credential)?
    {
        return Err(Error::Authentication);
    }
    let record_key = random_key();
    let blob = NativeGate::bundled(master.id)?
        .with_master(&master)?
        .seal(&record_key, &gate_auth(&master)?)?;
    let mut state = State {
        version: 1,
        gate: encode(&blob),
        recovery_wrap: None,
        failures: 0,
        next_attempt: 0,
        disable_at: None,
        clock: Some(clock::Clock::start()?),
        factors: Factors::default(),
        payments: payment::Rules::new(payload.policy)?,
    };
    // Setup uses the same event forms as a fresh Standard profile.
    event(
        json!({"event":"secret_required","field":"pc_restore_method","remaining_ms":limit(deadline)?.as_millis()}),
    );
    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Method {
        method: String,
    }
    let selected: Method = serde_json::from_str(&read(limit(deadline)?)?)?;
    add_factor(&mut state, &master, &selected.method, event, read, deadline)?;
    issue_recovery_codes(&mut state, &master, &record_key, event, read, deadline)?;
    for file in &mut payload.snapshot.files {
        limit(deadline)?;
        let inner = open_record(file, &old_key)?;
        crate::crypto::with_inner_records_until(
            file,
            &inner,
            master.token(),
            Some(deadline),
            |_| Ok(()),
        )?;
        *file = seal_record(file.header.clone(), &inner, &record_key)?;
    }
    limit(deadline)?;
    let count = payload.snapshot.files.len();
    full_backup::commit(
        root,
        &payload.snapshot,
        &json!({"protection_mode":"standard","state":encode(&state.protected_bytes(&master)?)}),
    )?;
    Ok(json!({"restored":count,"full_walletvault":true,"standard":true,"paired":false}))
}
