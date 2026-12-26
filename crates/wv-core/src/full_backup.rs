//! Whole-profile recovery. Phrase+original app PIN recover only the phone root;
//! the archive additionally requires its PC password. Never a blockchain seed.
use crate::{
    crypto::*, format::*, manual_channel as channel, phone::PhoneStore, storage::*, Error, Result,
};
use base64::{engine::general_purpose::STANDARD, Engine};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    collections::{BTreeMap, HashSet},
    path::Path,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};
#[cfg(feature = "tpm-short")]
mod tpm;
// A 32 MiB working profile can be encoded twice (state, then archive).
// Match the SFTP archive bound without increasing ordinary document limits.
pub(crate) const MAX_FULL_ARCHIVE: usize = 64 * 1024 * 1024;
const MAX_STATE: usize = 32 * 1024 * 1024;
const MAGIC: &str = "WalletVaultFullBackup";
const RECOVERY: &str = "WalletVault/RecoverFull/1";
const N: &str = "Noise_N_25519_ChaChaPoly_SHA256";
const NP: &str = "Noise_Npsk0_25519_ChaChaPoly_SHA256";
const LEGACY_PASSWORD_CHECK: &[u8] = b"WalletVault backup v1!";
const AUTHENTICATED_PASSWORD_CHECK: &[u8] = b"WalletVault backup v2!";

fn fixed<const S: usize>(s: &str) -> Result<[u8; S]> {
    decode(s)?.try_into().map_err(|_| Error::Authentication)
}
fn archive_password_key(key: &[u8; 32]) -> Result<Zeroizing<[u8; 32]>> {
    channel::mac(
        key,
        b"WalletVault/full-backup/password-key/v1\0",
        b"archive",
    )
}
fn mask(pin: &str, public: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    if !(4..=8).contains(&pin.len()) || !pin.bytes().all(|b| b.is_ascii_digit()) {
        return Err(Error::Invalid("WalletVault PIN must contain 4 to 8 digits"));
    }
    let salt = channel::mac(public, b"WalletVault/recovery-phrase/salt/v1\0", b"PIN")?;
    crate::crypto::derive(pin.as_bytes(), &salt[..16])
}
pub fn phrase(store: &PhoneStore, pin: &str) -> Result<Zeroizing<String>> {
    crate::phone::verify_pin(store, pin)?;
    let root = unwrap_factor(
        &decode(store.manual_root.as_ref().ok_or(Error::PhoneRequired)?)?,
        pin,
    )?;
    let mask = mask(pin, &crate::offline_keys::public(&root)?)?;
    let mut entropy = Zeroizing::new([0u8; 32]);
    for i in 0..32 {
        entropy[i] = root[i] ^ mask[i];
    }
    let words =
        bip39::Mnemonic::from_entropy(entropy.as_ref()).map_err(|_| Error::Authentication)?;
    Ok(Zeroizing::new(words.to_string()))
}
const INVALID_PHRASE: Error =
    Error::Invalid("Recovery phrase must contain 24 valid English words with a valid checksum");
const RECOVERY_CREDENTIALS_MISMATCH: Error =
    Error::Invalid("The recovery phrase and original WalletVault PIN do not match this profile");

fn recovery_entropy(words: &str) -> Result<Zeroizing<Vec<u8>>> {
    if words.len() > 512 {
        return Err(INVALID_PHRASE);
    }
    let phrase = bip39::Mnemonic::parse_in_normalized(bip39::Language::English, words.trim())
        .map_err(|_| INVALID_PHRASE)?;
    let entropy = Zeroizing::new(phrase.to_entropy());
    if entropy.len() != 32 {
        return Err(INVALID_PHRASE);
    }
    Ok(entropy)
}

pub fn validate_recovery_phrase(words: &str) -> Result<()> {
    recovery_entropy(words).map(|_| ())
}

pub(crate) fn recover_root(words: &str, pin: &str, public: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    let entropy = recovery_entropy(words)?;
    let mask = mask(pin, public)?;
    let mut root = Zeroizing::new([0u8; 32]);
    for i in 0..32 {
        root[i] = entropy[i] ^ mask[i];
    }
    if !bool::from(crate::offline_keys::public(&root)?.ct_eq(public)) {
        return Err(RECOVERY_CREDENTIALS_MISMATCH);
    }
    Ok(root)
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Header {
    magic: String,
    version: u32,
    id: Uuid,
    kdf: String,
    pub(crate) issuer: String,
    strict_public: String,
    salt: String,
    inner_nonce: String,
    outer_nonce: String,
    check_nonce: String,
    password_check: String,
    key_capsule: String,
}
impl Header {
    fn context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            MAGIC,
            self.version,
            self.id,
            &self.kdf,
            &self.issuer,
            &self.strict_public,
            &self.salt,
            &self.inner_nonce,
            &self.outer_nonce,
            &self.check_nonce,
        ))?)
    }
    fn validate(&self) -> Result<()> {
        if self.magic != MAGIC
            || (self.version != 1 && !(cfg!(feature = "tpm-short") && self.version == 2))
            || self.kdf != KDF_PROFILE
            || hex::decode(&self.issuer).map_or(true, |b| b.len() != 32)
            || hex::decode(&self.strict_public).map_or(true, |b| b.len() != 32)
            || (self.version == 1 && decode(&self.key_capsule)?.len() != 80)
            || decode(&self.password_check)?.len() != LEGACY_PASSWORD_CHECK.len() + 16
        {
            return Err(Error::Invalid("Unsupported full WalletVault backup"));
        }
        #[cfg(feature = "tpm-short")]
        if self.version == 2 {
            let recipient = crate::tpm_short::validate_archive_capsule(&self.key_capsule)?;
            if recipient.identity_public != self.strict_public {
                return Err(Error::Authentication);
            }
        }
        fixed::<16>(&self.salt)?;
        fixed::<24>(&self.inner_nonce)?;
        fixed::<24>(&self.outer_nonce)?;
        fixed::<24>(&self.check_nonce)?;
        Ok(())
    }
    fn password_key(&self, password: &str) -> Result<(Zeroizing<[u8; 32]>, bool)> {
        self.validate()?;
        if password.len() > 1024 {
            return Err(Error::Authentication);
        }
        let key = crate::crypto::derive(password.as_bytes(), &fixed::<16>(&self.salt)?)?;
        let archive_key = archive_password_key(&key)?;
        let check = decrypt(
            &archive_key,
            &fixed::<24>(&self.check_nonce)?,
            &decode(&self.password_check)?,
            &self.context()?,
        )
        .map_err(|_| {
            Error::Invalid("The WalletVault PC password was not accepted for this backup")
        })?;
        let authenticated = match check.as_slice() {
            AUTHENTICATED_PASSWORD_CHECK => true,
            LEGACY_PASSWORD_CHECK => false,
            _ => return Err(Error::Authentication),
        };
        Ok((key, authenticated))
    }
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Archive {
    pub header: Header,
    ciphertext: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    content_tag: Option<String>,
}
impl Archive {
    fn content_tag(&self, key: &[u8; 32]) -> Result<Zeroizing<[u8; 32]>> {
        use sha2::{Digest, Sha256};
        let mut content = Sha256::new();
        content.update(self.header.id.as_bytes());
        content.update(self.ciphertext.as_bytes());
        channel::mac(
            key,
            b"WalletVault/full-backup/content-tag/v1\0",
            &content.finalize(),
        )
    }
    fn checked_password(&self, password: &str) -> Result<Zeroizing<[u8; 32]>> {
        let (key, authenticated) = self.header.password_key(password)?;
        if authenticated || self.content_tag.is_some() {
            let recorded = self
                .content_tag
                .as_deref()
                .and_then(|tag| fixed::<32>(tag).ok());
            let tag_key = archive_password_key(&key)?;
            let expected = self.content_tag(&tag_key)?;
            if !authenticated || !recorded.is_some_and(|tag| bool::from(tag.ct_eq(&*expected))) {
                return Err(Error::Invalid("Backup file is damaged"));
            }
        }
        Ok(key)
    }
    fn encrypted(&self) -> Result<Vec<u8>> {
        // Full archives have their own 64 MiB bound. The ordinary encoded-field
        // decoder is limited to 2 MiB and must not reject valid large backups.
        if self.ciphertext.len() > MAX_FULL_ARCHIVE {
            return Err(Error::Invalid("Full backup size limit exceeded"));
        }
        let bytes = STANDARD
            .decode(&self.ciphertext)
            .map_err(|_| Error::Invalid("Invalid full backup ciphertext"))?;
        if bytes.len() < 32 {
            return Err(Error::Invalid("Full backup ciphertext is truncated"));
        }
        Ok(bytes)
    }
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Snapshot {
    pub(super) credential: crate::master::Credential,
    pub(super) files: Vec<VaultFile>,
    history: Vec<crate::transfer_journal::Entry>,
    /// Allowlisted paths only. DPAPI is removed/re-applied inside this Rust process.
    protected_state: BTreeMap<String, String>,
}
impl Drop for Snapshot {
    fn drop(&mut self) {
        for value in self.protected_state.values_mut() {
            value.zeroize();
        }
    }
}
pub(super) fn snapshot(root: &Path, public: &str) -> Result<(Snapshot, Option<usize>)> {
    let files = Store::new(root)?.list()?;
    if files.iter().any(|f| !recoverable(f, public)) {
        return Err(Error::Invalid(
            "This fresh-start version accepts only current common-credential WalletVault records",
        ));
    }
    if !crate::manual_service::pending(root)?.is_empty() {
        return Err(Error::Invalid("Complete pending creations before backup"));
    }
    let mut state = BTreeMap::new();
    let mut skipped_audit_line = None;
    #[cfg(feature = "monero-pc")]
    for f in &files {
        let path = format!("monero/watch/{}.dpapi", f.header.vault_id);
        if crate::profile_fs::exists(root.join(&path)) {
            let plain = wv_platform::unprotect_local(&bounded_read(
                &root.join(&path),
                crate::monero_pc::MAX_WATCH,
            )?)?;
            state.insert(path, encode(&plain));
        }
    }
    if crate::profile_fs::exists(root.join(crate::address_book::FILE)) {
        let book = crate::address_book::load(root)?;
        state.insert(
            crate::address_book::FILE.into(),
            encode(&serde_json::to_vec(&book)?),
        );
    }
    if crate::profile_fs::exists(root.join(crate::organization::FILE)) {
        let mut org = crate::organization::load(root)?;
        org.entries
            .retain(|id, _| files.iter().any(|f| f.header.vault_id == *id));
        state.insert(
            crate::organization::FILE.into(),
            encode(&serde_json::to_vec(&org)?),
        );
    }
    for setting in ["maximum-delay.dpapi", "maximum-delay-change.dpapi"] {
        let path = root.join(setting);
        if crate::profile_fs::exists(&path) {
            let plain = wv_platform::unprotect_local(&bounded_read(&path, 8192)?)?;
            validate_state(setting, &plain)?;
            state.insert(setting.into(), encode(&plain));
        }
    }
    // Current local/removable and SFTP profiles keep settings inside desktop/.
    // Retain legacy parent lookup only for pre-location default profiles.
    {
        let parent = if crate::profile_fs::exists(root.join("desktop"))
            || crate::profile_fs::is_memory(root)
        {
            Some(root.join("desktop"))
        } else if root.file_name().is_some_and(|n| n == "data") {
            root.parent().map(Path::to_owned)
        } else {
            None
        };
        if let Some(parent) = parent {
            for (name, relative) in [
                ("providers.dpapi", "providers.dpapi"),
                ("address-protection.dpapi", "address-protection.dpapi"),
                ("appearance.json", "appearance.json"),
                ("operations.jsonl", "logs/operations.jsonl"),
            ] {
                let path = parent.join(relative);
                if crate::profile_fs::exists(&path) {
                    if name == "operations.jsonl" {
                        match bounded_read(&path, MAX_DOCUMENT / 2) {
                            Ok(bytes) => {
                                let bytes = Zeroizing::new(bytes);
                                let (clean, first_skipped) = normalize_audit_log(&bytes);
                                skipped_audit_line = first_skipped;
                                state.insert(format!("ui/{name}"), encode(&clean));
                            }
                            Err(_) => skipped_audit_line = Some(0),
                        }
                        continue;
                    }
                    // Include protection overhead for the desktop's 1 MiB preferences.
                    let limit = if name.ends_with(".dpapi") {
                        1024 * 1024 + 4096
                    } else {
                        64 * 1024
                    };
                    let bytes = Zeroizing::new(bounded_read(&path, limit)?);
                    let plain = if name.ends_with(".dpapi") {
                        wv_platform::unprotect_local(&bytes)?
                    } else {
                        bytes
                    };
                    validate_state(name, &plain)?;
                    state.insert(format!("ui/{name}"), encode(&plain));
                }
            }
        }
    }
    let (lock_path, protected) = if crate::profile_fs::is_memory(root) {
        (root.join("desktop/app-lock.json"), false)
    } else {
        (root.join("app-lock.dpapi"), true)
    };
    if crate::profile_fs::exists(&lock_path) {
        let plain = Zeroizing::new(bounded_read(&lock_path, 64 * 1024)?);
        let plain = if protected {
            wv_platform::unprotect_local(&plain)?
        } else {
            plain
        };
        let settings: Value = serde_json::from_slice(&plain)?;
        let credential = crate::master::Credential::read(root)?;
        if !protected
            || settings["credential"]
                .as_str()
                .and_then(|id| Uuid::parse_str(id).ok())
                == Some(credential.id)
        {
            let policy = json!({"enabled": settings["enabled"], "minutes": settings["minutes"].as_u64().unwrap_or(3)});
            let plain = serde_json::to_vec(&policy)?;
            validate_state("ui/app-lock.json", &plain)?;
            state.insert("ui/app-lock.json".into(), encode(&plain));
        }
    }
    Ok((
        Snapshot {
            credential: crate::master::Credential::read(root)?,
            files,
            history: crate::transfer_journal::list(root)?,
            protected_state: state,
        },
        skipped_audit_line,
    ))
}
fn normalize_audit_log(bytes: &[u8]) -> (Zeroizing<Vec<u8>>, Option<usize>) {
    let mut clean = Zeroizing::new(Vec::new());
    let mut skipped = None;
    for (index, line) in bytes
        .strip_prefix(b"\xef\xbb\xbf")
        .unwrap_or(bytes)
        .split(|&b| b == b'\n')
        .enumerate()
    {
        if line.iter().all(u8::is_ascii_whitespace) {
            continue;
        }
        if serde_json::from_slice::<Value>(line).is_ok_and(|value| value.is_object()) {
            clean.extend_from_slice(line.strip_suffix(b"\r").unwrap_or(line));
            clean.push(b'\n');
        } else {
            skipped.get_or_insert(index + 1);
        }
    }
    (clean, skipped)
}
#[test]
fn audit_log_bom_crlf_and_truncated_tail_preserve_the_valid_lines() {
    let (clean, first_skipped) = normalize_audit_log(
        b"\xef\xbb\xbf{\"success\":true}\r\n\r\n{\"truncated\":\n{\"success\":false}",
    );
    assert_eq!(first_skipped, Some(3));
    assert_eq!(
        clean.as_slice(),
        b"{\"success\":true}\n{\"success\":false}\n"
    );
}
fn validate_state(path: &str, plain: &[u8]) -> Result<()> {
    if path == crate::organization::FILE {
        crate::organization::decode(plain)?;
    } else if path == crate::address_book::FILE {
        crate::address_book::decode(plain)?;
    } else if path.ends_with("address-protection.dpapi") {
        crate::address_protection::validate_monitor(plain)?;
    } else if path.ends_with("operations.jsonl") {
        let text = std::str::from_utf8(plain).map_err(|_| Error::Authentication)?;
        for line in text.lines().filter(|s| !s.trim().is_empty()) {
            let _: Value = serde_json::from_str(line)?;
        }
    } else if path == "ui/app-lock.json" {
        let policy: Value = serde_json::from_slice(plain)?;
        if policy["enabled"].as_bool().is_none()
            || !policy["minutes"]
                .as_u64()
                .is_some_and(|minutes| (1..=60).contains(&minutes))
        {
            return Err(Error::Invalid("Invalid archived application lock policy"));
        }
    } else {
        let _: Value = serde_json::from_slice(plain)?;
    }
    Ok(())
}
fn recoverable(file: &VaultFile, public: &str) -> bool {
    #[cfg(feature = "tpm-short")]
    if public == "standard" {
        return file.header.version == crate::pc_only::FILE_VERSION;
    }
    crate::offline_keys::recoverable(file, public)
}
impl Snapshot {
    pub(super) fn validate(&self, public: &str) -> Result<()> {
        self.credential.validate()?;
        if self.files.len() > MAX_KEYS
            || self.history.len() > 1000
            || self.protected_state.len() > MAX_KEYS + 8
        {
            return Err(Error::Authentication);
        }
        let mut ids = HashSet::new();
        for file in &self.files {
            VaultFile::parse(&serde_json::to_vec(file)?)?;
            if file.header.credential_id != Some(self.credential.id)
                || !ids.insert(file.header.vault_id)
                || !recoverable(file, public)
            {
                return Err(Error::Authentication);
            }
        }
        let mut history = HashSet::new();
        for entry in &self.history {
            if !history.insert(entry.id)
                || entry.txid.len() > 512
                || entry.state.len() > 64
                || !entry.valid_solana_receipt()
            {
                return Err(Error::Authentication);
            }
        }
        for (path, bytes) in &self.protected_state {
            let valid = path == crate::organization::FILE
                || path == crate::address_book::FILE
                || path == "ui/providers.dpapi"
                || path == "ui/address-protection.dpapi"
                || path == "ui/appearance.json"
                || path == "ui/operations.jsonl"
                || path == "ui/app-lock.json"
                || matches!(
                    path.as_str(),
                    "maximum-delay.dpapi" | "maximum-delay-change.dpapi"
                )
                || self
                    .files
                    .iter()
                    .any(|f| path == &format!("monero/watch/{}.dpapi", f.header.vault_id));
            if !valid {
                return Err(Error::Authentication);
            }
            let plain = Zeroizing::new(STANDARD.decode(bytes).map_err(|_| Error::Authentication)?);
            if plain.len() > MAX_STATE {
                return Err(Error::Authentication);
            }
            validate_state(path, &plain)?;
        }
        Ok(())
    }
}
pub fn readiness(root: &Path) -> Result<Value> {
    #[cfg(feature = "tpm-short")]
    if crate::pc_only::enabled(root) {
        return Ok(
            json!({"records":Store::new(root)?.list()?.len(),"full_backup_ready":true,"standard":true}),
        );
    }
    let (pair, _) = channel::pairing_data(root, false)?;
    let public = pair["offline_strict_public"]
        .as_str()
        .ok_or(Error::PhoneRequired)?;
    let files = Store::new(root)?.list()?;
    if !files.is_empty() {
        let credential = crate::master::Credential::read(root)?;
        if files.iter().any(|f| {
            f.header.credential_id != Some(credential.id)
                || !crate::offline_keys::recoverable(f, public)
        }) {
            return Err(Error::Invalid(
                "This fresh-start version accepts only common-credential WalletVault records",
            ));
        }
    }
    Ok(json!({"records":files.len(),"full_backup_ready":true}))
}
pub fn create(root: &Path, output: &Path, password: &str) -> Result<Value> {
    let (archive, records, skipped_audit_line) = build_archive(root, password)?;
    let bytes = serde_json::to_vec(&archive)?;
    if bytes.len() > MAX_FULL_ARCHIVE {
        return Err(Error::Invalid("Full backup size limit exceeded"));
    }
    atomic_create(output, &bytes)?;
    if bounded_read(output, MAX_FULL_ARCHIVE)? != bytes {
        return Err(Error::Authentication);
    }
    Ok(
        json!({"backed_up":records,"full_walletvault":true,"double_encrypted":true,"skipped_audit_line":skipped_audit_line,"requires":"WalletVault PC password + recovery phrase + original WalletVault PIN + phone response"}),
    )
}

fn build_archive(root: &Path, password: &str) -> Result<(Archive, usize, Option<usize>)> {
    if !(12..=1024).contains(&password.len()) {
        return Err(Error::Invalid(
            "Backup password must contain 12 to 1024 UTF-8 bytes",
        ));
    }
    drop(crate::master::Master::load(root, password)?);
    let (pair, psk) = channel::pairing_data(root, false)?;
    let public = pair["offline_strict_public"]
        .as_str()
        .ok_or(Error::PhoneRequired)?;
    let (snapshot, skipped_audit_line) = snapshot(root, public)?;
    snapshot.validate(public)?;
    #[cfg(feature = "tpm-short")]
    let archive_version = if crate::tpm_profile::enabled(root) {
        2
    } else {
        1
    };
    #[cfg(not(feature = "tpm-short"))]
    let archive_version = 1;
    let mut header = Header {
        magic: MAGIC.into(),
        version: archive_version,
        id: Uuid::new_v4(),
        kdf: KDF_PROFILE.into(),
        issuer: pair["desktop_public"]
            .as_str()
            .ok_or(Error::Authentication)?
            .into(),
        strict_public: public.into(),
        salt: snapshot.credential.encoded_salt().to_owned(),
        inner_nonce: encode(&random_key()[..24]),
        outer_nonce: encode(&random_key()[..24]),
        check_nonce: encode(&random_key()[..24]),
        password_check: String::new(),
        key_capsule: String::new(),
    };
    let key = crate::crypto::derive(password.as_bytes(), &fixed::<16>(&header.salt)?)?;
    let key = archive_password_key(&key)?;
    header.password_check = encode(&encrypt(
        &key,
        &fixed::<24>(&header.check_nonce)?,
        AUTHENTICATED_PASSWORD_CHECK,
        &header.context()?,
    )?);
    let archive_key = random_key();
    let remote = hex::decode(public).map_err(|_| Error::Authentication)?;
    let mut noise = snow::Builder::new(NP.parse().map_err(|_| Error::Authentication)?)
        .remote_public_key(&remote)
        .psk(0, &psk)
        .prologue(&header.context()?)
        .build_initiator()
        .map_err(|_| Error::Authentication)?;
    let mut out = [0u8; 128];
    let n = noise
        .write_message(archive_key.as_ref(), &mut out)
        .map_err(|_| Error::Authentication)?;
    header.key_capsule = encode(&out[..n]);
    #[cfg(feature = "tpm-short")]
    if header.version == 2 {
        header.key_capsule =
            tpm::create_capsule(root, &snapshot, &archive_key, &psk, &header.context()?)?;
    }

    header.validate()?;
    let aad = serde_json::to_vec(&header)?;
    let plain = Zeroizing::new(serde_json::to_vec(&snapshot)?);
    if plain.len() > MAX_FULL_ARCHIVE * 3 / 4 {
        return Err(Error::Invalid("Full backup size limit exceeded"));
    }
    let inner = Zeroizing::new(encrypt(
        &key,
        &fixed::<24>(&header.inner_nonce)?,
        &plain,
        &aad,
    )?);
    let mut archive = Archive {
        ciphertext: encode(&encrypt(
            &archive_key,
            &fixed::<24>(&header.outer_nonce)?,
            &inner,
            &aad,
        )?),
        header,
        content_tag: None,
    };
    archive.content_tag = Some(encode(archive.content_tag(&key)?.as_ref()));
    Ok((archive, snapshot.files.len(), skipped_audit_line))
}
pub fn inspect(input: &Path) -> Result<Value> {
    #[cfg(feature = "tpm-short")]
    if crate::pc_only::is_backup(input)? {
        return crate::pc_only::check_backup(input);
    }
    let archive = read(input)?;
    Ok(
        json!({"structurally_valid":true,"full_walletvault":true,"decryption_verified":false,"backup_id":archive.header.id,"tpm_required":archive.header.version==2,"usb_restore_required":archive.header.version==2}),
    )
}
fn read(path: &Path) -> Result<Archive> {
    let bytes = bounded_read(path, MAX_FULL_ARCHIVE)?;
    parse_archive(&bytes)
}
fn parse_archive(bytes: &[u8]) -> Result<Archive> {
    let document: Value = serde_json::from_slice(bytes).map_err(|error| {
        Error::Invalid(if error.is_eof() {
            "Full backup JSON document is incomplete"
        } else {
            "Full backup JSON document is invalid"
        })
    })?;
    if !document.is_object() || !document["header"].is_object() {
        return Err(Error::Invalid("Document is not a full WalletVault backup"));
    }
    if document["header"]["magic"].as_str() != Some(MAGIC) {
        return Err(Error::Invalid("Full backup magic does not match"));
    }
    if let Some(version) = document["header"]["version"].as_u64() {
        if version != 1 && !(cfg!(feature = "tpm-short") && version == 2) {
            return Err(Error::Invalid("Full backup format version is unsupported"));
        }
    }
    // Deserialize the original bytes, preserving duplicate-field rejection.
    // No declared archive byte length exists in this JSON format; an EOF is
    // an incomplete JSON document, not proof of a claimed expected byte count.
    drop(document);
    let archive: Archive = serde_json::from_slice(bytes)
        .map_err(|_| Error::Invalid("Full backup structure is invalid"))?;
    archive
        .header
        .validate()
        .map_err(|_| Error::Invalid("Full backup structure is invalid"))?;
    archive
        .encrypted()
        .map_err(|_| Error::Invalid("Full backup content encoding is invalid"))?;
    Ok(archive)
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RecoveryPacket {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub header: Header,
    pub challenge: String,
    #[serde(default, skip_serializing_if = "crate::format::is_false")]
    pub rebind_records: bool,
    #[serde(default, skip_serializing_if = "crate::format::is_false")]
    pub switch_to_standard: bool,
    #[serde(default, skip_serializing_if = "crate::format::is_false")]
    pub maximum_delay: bool,
    #[cfg(feature = "tpm-short")]
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reserve_audit: Option<crate::address_protection::Batch>,
    #[cfg(feature = "tpm-short")]
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub registry_challenge: Option<crate::address_protection::Challenge>,
}
impl RecoveryPacket {
    fn context(&self) -> Result<Vec<u8>> {
        #[cfg(feature = "tpm-short")]
        if let Some(batch) = &self.reserve_audit {
            if self.rebind_records
                || self.maximum_delay
                || self.switch_to_standard
                || self.header.version != 2
                || batch.mode != crate::address_protection::Mode::Maximum
                || batch.phone.as_ref() != Some(&self.header.strict_public)
            {
                return Err(Error::Authentication);
            }
            if let Some(q) = &self.registry_challenge {
                q.bytes()?;
                if q.batch != batch.commitment()?
                    || batch.purpose == crate::address_protection::Purpose::Audit
                    || !(q.issued..q.issued.saturating_add(600)).contains(&(self.issued_ms / 1000))
                {
                    return Err(Error::Authentication);
                }
                return Ok(serde_json::to_vec(&(
                    "WalletVault/RegistryAudit/1",
                    self.session_id,
                    &self.desktop_public,
                    self.issued_ms,
                    self.expires_ms,
                    &self.header,
                    q,
                ))?);
            }
            return Ok(serde_json::to_vec(&(
                "WalletVault/ReserveAudit/1",
                self.session_id,
                &self.desktop_public,
                self.issued_ms,
                self.expires_ms,
                &self.header,
                batch.commitment()?,
            ))?);
        }
        let purpose = if self.maximum_delay {
            "WalletVault/MaximumDelay/1"
        } else if self.switch_to_standard {
            "WalletVault/SwitchToStandard/1"
        } else if self.rebind_records {
            "WalletVault/RebindRecords/1"
        } else {
            RECOVERY
        };
        Ok(serde_json::to_vec(&(
            purpose,
            self.session_id,
            &self.desktop_public,
            self.issued_ms,
            self.expires_ms,
            &self.header,
        ))?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > MAX_DOCUMENT {
            return Err(Error::Invalid("Recovery request too large"));
        }
        let p: Self = serde_json::from_str(text)?;
        p.header.validate()?;
        #[cfg(feature = "tpm-short")]
        if p.reserve_audit.is_some() {
            p.context()?;
        } else if p.registry_challenge.is_some() {
            return Err(Error::Authentication);
        }
        if (p.switch_to_standard || p.maximum_delay) && !p.rebind_records
            || p.switch_to_standard && p.maximum_delay
            || p.protocol != RECOVERY
            || p.expires_ms.checked_sub(p.issued_ms) != Some(600_000)
            || hex::decode(&p.desktop_public).map_or(true, |b| b.len() != 32)
            || decode(&p.challenge)?.len() != 80
        {
            return Err(Error::Authentication);
        }
        Ok(p)
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        crate::airgap::frame(&serde_json::to_string(self)?)
    }
}
pub struct RecoverySession {
    pub packet: RecoveryPacket,
    archive: Archive,
    key: Zeroizing<[u8; 32]>,
    nonce: Zeroizing<[u8; 32]>,
    started: Instant,
}
impl RecoverySession {
    pub fn start(root: &Path, input: &Path, password: &str) -> Result<Self> {
        if !Store::new(root)?.list()?.is_empty()
            || crate::profile_fs::exists(root.join("phone.pairing"))
            || crate::profile_fs::exists(root.join("vault.credential"))
            || !crate::manual_service::pending(root)?.is_empty()
        {
            return Err(Error::Invalid(
                "Restore requires an empty, unpaired WalletVault profile. Existing wallet data will not be overwritten.",
            ));
        }
        Self::start_archive(
            root,
            read(input)?,
            password,
            false,
            "",
            #[cfg(feature = "tpm-short")]
            None,
        )
    }
    #[cfg(feature = "tpm-short")]
    pub(crate) fn validate_pc_mode(&self, root: &Path, text: &str) -> Result<Option<u64>> {
        tpm::validate_for_pc_mode(self, root, text)
    }
    #[cfg(feature = "tpm-short")]
    pub(crate) fn map_pc_mode<T>(
        self,
        root: &Path,
        text: &str,
        map: impl FnMut(&VaultFile, &[u8]) -> Result<T>,
    ) -> Result<Vec<T>> {
        tpm::map_for_pc_mode(self, root, text, map)
    }
    #[cfg(feature = "tpm-short")]
    pub(crate) fn start_rebind(root: &Path, password: &str) -> Result<Self> {
        Self::start_rebind_for(root, password, "")
    }
    #[cfg(feature = "tpm-short")]
    pub(crate) fn start_rebind_for(root: &Path, password: &str, purpose: &str) -> Result<Self> {
        drop(crate::master::Master::load(root, password)?);
        if purpose.is_empty()
            && !Store::new(root)?
                .list()?
                .iter()
                .any(|file| file.header.version == crate::tpm_short::FILE_VERSION)
        {
            return Err(Error::Invalid(
                "This profile has no native TPM records to re-bind",
            ));
        }
        let (archive, _, _) = build_archive(root, password)?;
        if archive.header.version != 2 {
            return Err(Error::Authentication);
        }
        Self::start_archive(root, archive, password, true, purpose, None)
    }
    fn start_archive(
        root: &Path,
        archive: Archive,
        password: &str,
        rebind_records: bool,
        purpose: &str,
        #[cfg(feature = "tpm-short")] reserve_audit: Option<(
            crate::address_protection::Batch,
            Option<crate::address_protection::Challenge>,
        )>,
    ) -> Result<Self> {
        let key = archive.checked_password(password)?;
        let private = channel::identity(root)?;
        let issued = channel::now_ms()?;
        let mut packet = RecoveryPacket {
            protocol: RECOVERY.into(),
            session_id: Uuid::new_v4(),
            desktop_public: channel::public(&private)?,
            issued_ms: issued,
            expires_ms: issued + 600_000,
            header: archive.header.clone(),
            challenge: String::new(),
            rebind_records,
            switch_to_standard: purpose == "switch_to_standard",
            maximum_delay: purpose == "maximum_delay",
            #[cfg(feature = "tpm-short")]
            registry_challenge: reserve_audit.as_ref().and_then(|(_, q)| q.clone()),
            #[cfg(feature = "tpm-short")]
            reserve_audit: reserve_audit.map(|(b, _)| b),
        };
        let nonce = random_key();
        let remote =
            hex::decode(&packet.header.strict_public).map_err(|_| Error::Authentication)?;
        let mut noise = snow::Builder::new(N.parse().map_err(|_| Error::Authentication)?)
            .remote_public_key(&remote)
            .prologue(&packet.context()?)
            .build_initiator()
            .map_err(|_| Error::Authentication)?;
        let mut out = [0u8; 128];
        let n = noise
            .write_message(nonce.as_ref(), &mut out)
            .map_err(|_| Error::Authentication)?;
        packet.challenge = encode(&out[..n]);
        Ok(Self {
            packet,
            archive,
            key,
            nonce,
            started: Instant::now(),
        })
    }
    /// Read once. The bytes hashed for the attestation are exactly the bytes opened.
    /// An ephemeral verifier identity is kept separate from the active profile.
    #[cfg(feature = "tpm-short")]
    pub fn start_audit(
        input: &Path,
        password: &str,
        batch: crate::address_protection::Batch,
    ) -> Result<crate::address_protection::MaximumAudit> {
        Self::start_registry_audit(input, password, batch, None)
    }
    #[cfg(feature = "tpm-short")]
    pub fn start_registry_audit(
        input: &Path,
        password: &str,
        batch: crate::address_protection::Batch,
        q: Option<crate::address_protection::Challenge>,
    ) -> Result<crate::address_protection::MaximumAudit> {
        let bytes = bounded_read(input, MAX_FULL_ARCHIVE)?;
        let archive = parse_archive(&bytes)?;
        if archive.header.version != 2 || q.as_ref().is_some_and(|c| c.archive != digest(&bytes)) {
            return Err(Error::Authentication);
        }
        let isolated = tempfile::tempdir()?;
        let session = Self::start_archive(
            isolated.path(),
            archive,
            password,
            false,
            "",
            Some((batch.clone(), q)),
        )?;
        Ok(crate::address_protection::MaximumAudit::new(
            session,
            isolated,
            digest(&bytes),
            batch,
        ))
    }

    #[cfg(feature = "tpm-short")]
    pub(crate) fn audit_members(
        self,
        root: &Path,
        reply: &str,
        batch: &crate::address_protection::Batch,
    ) -> Result<Option<crate::address_protection::PhoneSeal>> {
        tpm::audit_members(self, root, reply, batch)
    }
    pub fn requires_usb(&self) -> bool {
        self.archive.header.version == 2
    }
    pub fn remaining(&self) -> Result<Duration> {
        channel::TTL
            .checked_sub(self.started.elapsed())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("Recovery session expired"))
    }
    pub fn finish(self, root: &Path, response: &str) -> Result<Value> {
        if self.packet.switch_to_standard || self.packet.maximum_delay {
            return Err(Error::Authentication);
        }
        #[cfg(feature = "tpm-short")]
        if self.archive.header.version == 2 {
            return tpm::finish(self, root, response, |master| {
                crate::tpm_native::NativeGate::bundled(master.id)?.with_master(master)
            });
        }
        self.remaining()?;
        let bytes = crate::manual_words::decode(response)?;
        if bytes.len() != 145
            || bytes[0] != 1
            || hex::encode(&bytes[33..65]) != self.packet.header.strict_public
        {
            return Err(Error::Authentication);
        }
        let mut context = self.packet.context()?;
        context.extend_from_slice(&bytes[..129]);
        let tag = channel::mac(
            self.nonce.as_ref(),
            b"WalletVault/recovery/proof/v1\0",
            &context,
        )?;
        if !bool::from(bytes[129..].ct_eq(&tag[..16])) {
            return Err(Error::Authentication);
        }
        let psk = unmask(&self.nonce, b"channel", &bytes[1..33])?;
        let bk = unmask(&self.nonce, b"archive", &bytes[97..129])?;
        let aad = serde_json::to_vec(&self.archive.header)?;
        let encrypted = self.archive.encrypted()?;
        let inner = decrypt(
            &bk,
            &fixed::<24>(&self.archive.header.outer_nonce)?,
            &encrypted,
            &aad,
        )?;
        let archive_password = archive_password_key(&self.key)?;
        let plain = decrypt(
            &archive_password,
            &fixed::<24>(&self.archive.header.inner_nonce)?,
            &inner,
            &aad,
        )?;
        let snapshot: Snapshot = serde_json::from_slice(&plain)?;
        snapshot.validate(&self.packet.header.strict_public)?;
        if snapshot.credential.encoded_salt() != self.archive.header.salt {
            return Err(Error::Authentication);
        }
        drop(snapshot.credential.unlock_derived(&self.key)?);
        self.remaining()?;
        if !Store::new(root)?.list()?.is_empty()
            || crate::profile_fs::exists(root.join("phone.pairing"))
            || crate::profile_fs::exists(root.join("vault.credential"))
        {
            return Err(Error::Invalid("Destination changed during restore"));
        }
        let pair = json!({"protocol":channel::PROTOCOL,"transport":"manual_noise_kn_psk0","desktop_public":self.packet.desktop_public,"phone_public":digest(psk.as_ref()),"protected_key":encode(&wv_platform::protect_local(psk.as_ref())?),"protection":wv_platform::protection_name(),"code":digest(&tag[..])[..20],"offline_strict_public":hex::encode(&bytes[33..65]),"offline_no_backup_public":hex::encode(&bytes[65..97])});
        commit(root, &snapshot, &pair)?;
        Ok(
            json!({"restored":snapshot.files.len(),"full_walletvault":true,"paired":true,"ui_state_restored":!snapshot.protected_state.is_empty()}),
        )
    }
}
fn unmask(nonce: &[u8; 32], label: &[u8], bytes: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    if bytes.len() != 32 {
        return Err(Error::Authentication);
    }
    let mask = channel::mac(nonce, b"WalletVault/recovery/response-mask/v1\0", label)?;
    let mut out = Zeroizing::new([0u8; 32]);
    for i in 0..32 {
        out[i] = bytes[i] ^ mask[i];
    }
    Ok(out)
}
/// Returns phone state only after the phrase, original PIN, key capsule and fresh challenge agree.
pub fn phone_recover(
    text: &str,
    words: &str,
    pin: &str,
    existing: Option<PhoneStore>,
) -> Result<(PhoneStore, String, String)> {
    let packet = RecoveryPacket::parse(text)?;
    if packet.header.version == 2 {
        return Err(Error::Invalid(
            "TPM WalletVault recovery requires the encrypted USB response flow",
        ));
    }

    let public = hex::decode(&packet.header.strict_public).map_err(|_| Error::Authentication)?;
    let root = recover_root(words, pin, &public)?;
    let mut store = match existing {
        Some(store) => {
            crate::phone::verify_pin(&store, pin)?;
            if let Some(wrapped) = &store.manual_root {
                let old = unwrap_factor(&decode(wrapped)?, pin)?;
                if !bool::from(old.ct_eq(root.as_ref())) {
                    return Err(Error::Invalid("This phone belongs to a different recovery phrase; existing data was retained"));
                }
            }
            store
        }
        None => crate::phone::initialize(pin)?,
    };
    let private = crate::offline_keys::private(&root)?;
    let mut challenge = snow::Builder::new(N.parse().map_err(|_| Error::Authentication)?)
        .local_private_key(private.as_ref())
        .prologue(&packet.context()?)
        .build_responder()
        .map_err(|_| Error::Authentication)?;
    let mut nonce = Zeroizing::new([0u8; 128]);
    let n = challenge
        .read_message(&decode(&packet.challenge)?, nonce.as_mut())
        .map_err(|_| Error::Authentication)?;
    if n != 32 {
        return Err(Error::Authentication);
    }
    let nonce: &[u8; 32] = nonce[..32].try_into().map_err(|_| Error::Authentication)?;
    let old_psk = channel::mac(
        root.as_ref(),
        b"WalletVault/manual-channel/v3\0",
        packet.header.issuer.as_bytes(),
    )?;
    let mut capsule = snow::Builder::new(NP.parse().map_err(|_| Error::Authentication)?)
        .local_private_key(private.as_ref())
        .psk(0, old_psk.as_ref())
        .prologue(&packet.header.context()?)
        .build_responder()
        .map_err(|_| Error::Authentication)?;
    let mut bk = Zeroizing::new([0u8; 128]);
    let n = capsule
        .read_message(&decode(&packet.header.key_capsule)?, bk.as_mut())
        .map_err(|_| Error::Authentication)?;
    if n != 32 {
        return Err(Error::Authentication);
    }
    store.manual_root = Some(encode(&wrap_factor(&root, pin)?));
    store.recovery_phrase_shown = true;
    let (strict, device) = crate::offline_keys::ensure_roots(&mut store, pin)?;
    let new_psk = channel::mac(
        root.as_ref(),
        b"WalletVault/manual-channel/v3\0",
        packet.desktop_public.as_bytes(),
    )?;
    if !store.manual_desktops.contains_key(&packet.desktop_public)
        && store.manual_desktops.len() >= 16
    {
        return Err(Error::Invalid("Paired desktop limit reached"));
    }
    store
        .manual_desktops
        .insert(packet.desktop_public.clone(), true);
    store.manual_channels.insert(
        packet.desktop_public.clone(),
        crate::phone::ChannelSecret(encode(new_psk.as_ref())),
    );
    let mut reply = Zeroizing::new(vec![1]);
    reply.extend_from_slice(unmask(nonce, b"channel", new_psk.as_ref())?.as_ref());
    reply.extend_from_slice(&strict);
    reply.extend_from_slice(&device);
    reply.extend_from_slice(unmask(nonce, b"archive", &bk[..32])?.as_ref());
    let mut context = packet.context()?;
    context.extend_from_slice(&reply);
    let tag = channel::mac(nonce, b"WalletVault/recovery/proof/v1\0", &context)?;
    reply.extend_from_slice(&tag[..16]);
    Ok((
        store,
        crate::manual_words::words(&reply)?,
        crate::manual_words::code(&reply)?,
    ))
}
#[cfg(feature = "tpm-short")]
pub fn phone_recover_tpm(
    text: &str,
    words: &str,
    pin: &str,
    existing: Option<PhoneStore>,
) -> Result<(PhoneStore, String)> {
    tpm::phone_recover(text, words, pin, existing)
}
#[cfg(feature = "tpm-short")]
pub(crate) fn validate_tpm_reply(text: &str) -> Result<()> {
    let _ = tpm::Reply::parse(text)?;
    Ok(())
}
/// Stage everything encrypted for this OS user, then commit via a durable journal.
pub(super) fn commit(root: &Path, snapshot: &Snapshot, pair: &Value) -> Result<()> {
    if crate::profile_fs::is_memory(root) {
        return crate::profile_fs::restore_transaction(|| apply_snapshot(root, snapshot, pair));
    }
    let payload = Zeroizing::new(serde_json::to_vec(&(snapshot, pair))?);
    atomic_create(
        &root.join("full-restore.pending"),
        &wv_platform::protect_restore_journal(&payload)?,
    )?;
    reconcile(root)
}
pub fn reconcile(root: &Path) -> Result<()> {
    #[cfg(feature = "tpm-short")]
    tpm::reconcile_rebind(root)?;
    let journal = root.join("full-restore.pending");
    if !crate::profile_fs::exists(&journal) {
        return Ok(());
    }
    let payload =
        wv_platform::unprotect_restore_journal(&bounded_read(&journal, MAX_FULL_ARCHIVE)?)?;
    let (snapshot, pair): (Snapshot, Value) = serde_json::from_slice(&payload)?;
    let public = if pair["protection_mode"] == "standard" && cfg!(feature = "tpm-short") {
        "standard"
    } else {
        pair["offline_strict_public"]
            .as_str()
            .ok_or(Error::Authentication)?
    };
    snapshot.validate(public)?;
    let apply = || {
        apply_snapshot(root, &snapshot, &pair)?;
        crate::profile_fs::remove_file(&journal)?;
        Ok(())
    };
    if crate::profile_fs::is_memory(root) {
        crate::profile_fs::restore_transaction(apply)
    } else {
        apply()
    }
}
fn apply_snapshot(root: &Path, snapshot: &Snapshot, pair: &Value) -> Result<()> {
    same_or_create(
        &root.join("vault.credential"),
        &serde_json::to_vec(&snapshot.credential)?,
    )?;
    // The authenticated journal may be replayed only idempotently; unrelated files abort.
    crate::profile_fs::create_dir_all(root.join("vaults"))?;
    for entry in crate::profile_fs::read_dir(root.join("vaults"))? {
        let path = entry?.path();
        if !snapshot.files.iter().any(|f| {
            path.file_name()
                .is_some_and(|n| n == format!("{}.wvlt", f.header.vault_id).as_str())
        }) {
            return Err(Error::Authentication);
        }
    }
    for file in &snapshot.files {
        same_or_create(
            &root
                .join("vaults")
                .join(format!("{}.wvlt", file.header.vault_id)),
            &serde_json::to_vec(file)?,
        )?;
    }
    for item in &snapshot.history {
        same_or_create(
            &root.join("transactions").join(format!("{}.json", item.id)),
            &serde_json::to_vec(item)?,
        )?;
    }
    for (path, text) in &snapshot.protected_state {
        let mut plain = Zeroizing::new(STANDARD.decode(text).map_err(|_| Error::Authentication)?);
        let path = match path.as_str() {
            "ui/operations.jsonl" => root.join("desktop/logs/operations.jsonl"),
            "ui/providers.dpapi" => root.join("desktop/providers.dpapi"),
            "ui/address-protection.dpapi" => {
                // A restored copy cannot speak for the period since the archive.
                plain = Zeroizing::new(crate::address_protection::restored_monitor(&plain)?);
                root.join("desktop/address-protection.dpapi")
            }
            "ui/appearance.json" => root.join("desktop/appearance.json"),
            "ui/app-lock.json" if crate::profile_fs::is_memory(root) => {
                root.join("desktop/app-lock.json")
            }
            "ui/app-lock.json" => {
                let mut policy: Value = serde_json::from_slice(&plain)?;
                policy["credential"] = json!(snapshot.credential.id);
                plain = Zeroizing::new(serde_json::to_vec(&policy)?);
                root.join("app-lock.dpapi")
            }
            _ => root.join(path),
        };
        let bytes = if path.extension().is_some_and(|x| x == "dpapi") {
            wv_platform::protect_local(&plain)?
        } else {
            plain.to_vec()
        };
        atomic_replace(&path, &bytes)?;
    }
    #[cfg(feature = "tpm-short")]
    if pair["protection_mode"] == "standard" {
        let protected = pair["state"].as_str().ok_or(Error::Authentication)?;
        same_or_create(&root.join(crate::pc_only::FILE), &decode(protected)?)?;
        return Ok(());
    }
    same_or_create(&root.join("phone.pairing"), &serde_json::to_vec(pair)?)?;
    Ok(())
}
fn same_or_create(path: &Path, bytes: &[u8]) -> Result<()> {
    if crate::profile_fs::exists(path) {
        if bounded_read(path, MAX_DOCUMENT)? != bytes {
            return Err(Error::Authentication);
        }
        Ok(())
    } else {
        atomic_create(path, bytes)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn archive_rejects_wrong_password_and_detects_damaged_content_separately() {
        let password = "Synthetic backup password for validation";
        let salt = [3; 16];
        let check_nonce = [6; 24];
        let mut header = Header {
            magic: MAGIC.into(),
            version: 1,
            id: Uuid::new_v4(),
            kdf: KDF_PROFILE.into(),
            issuer: hex::encode([1; 32]),
            strict_public: hex::encode([2; 32]),
            salt: encode(&salt),
            inner_nonce: encode(&[4; 24]),
            outer_nonce: encode(&[5; 24]),
            check_nonce: encode(&check_nonce),
            password_check: String::new(),
            key_capsule: encode(&[0; 80]),
        };
        let key = crate::crypto::derive(password.as_bytes(), &salt).unwrap();
        let archive_key = archive_password_key(&key).unwrap();
        header.password_check = encode(
            &encrypt(
                &archive_key,
                &check_nonce,
                AUTHENTICATED_PASSWORD_CHECK,
                &header.context().unwrap(),
            )
            .unwrap(),
        );
        let mut archive = Archive {
            header,
            ciphertext: encode(&[0; 32]),
            content_tag: None,
        };
        archive.content_tag = Some(encode(&*archive.content_tag(&archive_key).unwrap()));
        assert_eq!(
            archive
                .checked_password("wrong password")
                .unwrap_err()
                .code(),
            "BACKUP_PASSWORD_NOT_ACCEPTED"
        );
        assert!(archive.checked_password(password).is_ok());
        archive.ciphertext = encode(&[1; 32]);
        assert_eq!(
            archive.checked_password(password).unwrap_err().code(),
            "BACKUP_CONTENT_DAMAGED"
        );
    }

    #[test]
    fn archive_ciphertext_uses_archive_bound_and_rejects_bad_structure() {
        let header = Header {
            magic: MAGIC.into(),
            version: 1,
            id: Uuid::new_v4(),
            kdf: KDF_PROFILE.into(),
            issuer: hex::encode([1; 32]),
            strict_public: hex::encode([2; 32]),
            salt: encode(&[3; 16]),
            inner_nonce: encode(&[4; 24]),
            outer_nonce: encode(&[5; 24]),
            check_nonce: encode(&[6; 24]),
            password_check: encode(&[0; 36]),
            key_capsule: encode(&[0; 80]),
        };
        let bytes = vec![7u8; MAX_DOCUMENT];
        let mut archive = Archive {
            header,
            ciphertext: STANDARD.encode(&bytes),
            content_tag: None,
        };
        assert!(archive.ciphertext.len() > MAX_DOCUMENT);
        assert!(decode(&archive.ciphertext).is_err());
        assert_eq!(archive.encrypted().unwrap(), bytes);
        archive.ciphertext = "not base64!".into();
        assert!(archive.encrypted().is_err());
        archive.ciphertext = encode(&[0; 31]);
        assert!(archive.encrypted().is_err());
    }
    #[test]
    fn expired_recovery_cannot_write_even_with_a_well_formed_response() {
        let dir = tempfile::TempDir::new().unwrap();
        let header = Header {
            magic: MAGIC.into(),
            version: 1,
            id: Uuid::new_v4(),
            kdf: KDF_PROFILE.into(),
            issuer: String::new(),
            strict_public: String::new(),
            salt: String::new(),
            inner_nonce: String::new(),
            outer_nonce: String::new(),
            check_nonce: String::new(),
            password_check: String::new(),
            key_capsule: String::new(),
        };
        let packet = RecoveryPacket {
            protocol: RECOVERY.into(),
            session_id: Uuid::new_v4(),
            desktop_public: String::new(),
            issued_ms: 0,
            expires_ms: 600_000,
            header: header.clone(),
            challenge: String::new(),
            rebind_records: false,
            switch_to_standard: false,
            maximum_delay: false,
            #[cfg(feature = "tpm-short")]
            reserve_audit: None,
            #[cfg(feature = "tpm-short")]
            registry_challenge: None,
        };
        let session = RecoverySession {
            packet,
            archive: Archive {
                header,
                ciphertext: String::new(),
                content_tag: None,
            },
            key: random_key(),
            nonce: random_key(),
            started: Instant::now() - channel::TTL,
        };
        let error = session
            .finish(dir.path(), &crate::manual_words::code(&[1; 145]).unwrap())
            .unwrap_err();
        assert!(matches!(error, Error::Invalid("Recovery session expired")));
        assert_eq!(crate::profile_fs::read_dir(dir.path()).unwrap().count(), 0);
    }
    #[test]
    fn authenticated_restore_journal_retains_conflicts_and_resumes_idempotently() {
        let dir = tempfile::TempDir::new().unwrap();
        let entry = crate::transfer_journal::Entry {
            id: Uuid::new_v4(),
            vault_id: Uuid::new_v4(),
            network: Network::Solana,
            txid: "synthetic-public-transaction".into(),
            state: "finalized".into(),
            created_unix: 0,
            solana_receipt: Some(crate::transfer_journal::SolanaReceipt {
                recipient: bs58::encode([2u8; 32]).into_string(),
                lamports: 10_000_000,
                block_time: 1,
            }),
            amount: "0.01".into(),
            symbol: "SOL".into(),
            fiat: Some(crate::transfer_journal::FiatSnapshot {
                values: [("USD".into(), "123".into())].into(),
                quoted_unix: 1,
                source: "Synthetic test".into(),
            }),
        };
        let path = dir
            .path()
            .join("transactions")
            .join(format!("{}.json", entry.id));
        atomic_create(&path, b"existing conflicting data").unwrap();
        let _master =
            crate::master::Master::create_or_load(dir.path(), "Synthetic journal master password")
                .unwrap();
        let key = "a".repeat(64);
        let observations = json!({
            "Version": 1, "AllowChecks": true,
            "Keys": {&key: {"Signed": true, "Checks": {"bitcoin": {"Complete": true}}}}
        });
        let monitor_path = dir.path().join("desktop/address-protection.dpapi");
        let snapshot = Snapshot {
            credential: crate::master::Credential::read(dir.path()).unwrap(),
            files: vec![],
            history: vec![entry],
            protected_state: BTreeMap::from([(
                "ui/address-protection.dpapi".into(),
                encode(&serde_json::to_vec(&observations).unwrap()),
            )]),
        };
        let pair = json!({"offline_strict_public":hex::encode([7;32]),"synthetic":true});
        assert!(commit(dir.path(), &snapshot, &pair).is_err());
        assert_eq!(
            bounded_read(&path, 100).unwrap(),
            b"existing conflicting data"
        );
        assert!(!crate::profile_fs::exists(dir.path().join("phone.pairing")));
        assert!(crate::profile_fs::exists(
            dir.path().join("full-restore.pending")
        ));
        assert!(!monitor_path.exists());
        crate::profile_fs::remove_file(&path).unwrap();
        reconcile(dir.path()).unwrap();
        assert!(crate::profile_fs::exists(dir.path().join("phone.pairing")));
        assert!(!crate::profile_fs::exists(
            dir.path().join("full-restore.pending")
        ));
        let saved = bounded_read(&monitor_path, 8192).unwrap();
        let recovered = crate::address_protection::validate_monitor(
            &wv_platform::unprotect_local(&saved).unwrap(),
        )
        .unwrap();
        assert_eq!(recovered["Keys"][&key]["Signed"], true);
        assert_eq!(
            recovered["Keys"][&key]["Checks"]["bitcoin"]["Complete"],
            false
        );
        assert_eq!(recovered["AllowChecks"], false);
        let expected = bounded_read(&path, 1024).unwrap();
        let restored = crate::transfer_journal::list(dir.path()).unwrap();
        assert_eq!(restored[0].state, "finalized");
        assert_eq!(
            restored[0].solana_receipt.as_ref().unwrap().lamports,
            10_000_000
        );
        reconcile(dir.path()).unwrap();
        assert_eq!(expected, bounded_read(&path, 1024).unwrap());
        assert_eq!(saved, bounded_read(&monitor_path, 8192).unwrap());
    }
    #[test]
    fn profile_lock_excludes_a_second_writer_until_owner_drops() {
        let dir = tempfile::TempDir::new().unwrap();
        let first = profile_lock(dir.path()).unwrap();
        assert!(profile_lock(dir.path()).is_err());
        drop(first);
        assert!(profile_lock(dir.path()).is_ok());
    }
}
