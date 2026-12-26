//! Explicit app maintenance; never opens a financial key. Pairing-channel consent
//! is separate from signing/export intents. Lost-phone phrase verification must
//! have been enrolled by the paired phone; BIP39 syntax alone is not evidence.
use crate::format::digest;
use crate::{
    crypto::*,
    manual_channel as channel,
    phone::PhoneStore,
    storage::{atomic_replace, bounded_read},
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::Zeroizing;
pub const PROTOCOL: &str = "WalletVault/AppReset/1";
const RECOVERY: &str = "desktop/reset-recovery.json";
const GRANT: &str = "reset.authorized";
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Packet {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub credential_id: Uuid,
    pub counter: u64,
    pub mode: String,
    pub delete_monero: bool,
    #[serde(default, skip_serializing_if = "crate::format::is_false")]
    pub server_only: bool,
    pub salt: String,
    pub challenge: String,
    pub commit_token: String,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub authentication: String,
}
impl Packet {
    fn unsigned(&self) -> Result<Vec<u8>> {
        let mut p = self.clone();
        p.authentication.clear();
        Ok(serde_json::to_vec(&p)?)
    }
    fn mac(&self, key: &[u8], domain: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
        channel::mac(key, domain, &self.unsigned()?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > 8192 {
            return Err(Error::Authentication);
        }
        let p: Self = serde_json::from_str(text)?;
        if p.protocol != PROTOCOL
            || !matches!(p.mode.as_str(), "enroll" | "prepare" | "commit")
            || p.expires_ms.checked_sub(p.issued_ms) != Some(600_000)
            || decode(&p.salt)?.len() != 32
            || decode(&p.challenge)?.len() != 32
            || decode(&p.authentication)?.len() != 32
            || hex::decode(&p.desktop_public)
                .map_err(|_| Error::Authentication)?
                .len()
                != 32
        {
            return Err(Error::Authentication);
        }
        Ok(p)
    }
    fn authenticate(&mut self, key: &[u8]) -> Result<()> {
        self.authentication = encode(
            self.mac(key, b"WalletVault/app-reset/request/v1\0")?
                .as_ref(),
        );
        Ok(())
    }
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Recovery {
    version: u8,
    credential_id: Uuid,
    salt: String,
    verifier: String,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Grant {
    version: u8,
    credential_id: Uuid,
    delete_monero: bool,
    phone_confirmed: bool,
    authorized_at: u64,
}
fn credential(root: &Path, password: &str) -> Result<Uuid> {
    let master = crate::master::Master::load(root, password)?;
    Ok(master.id)
}
fn phrase_hash(words: &str, salt: &str, id: Uuid) -> Result<Zeroizing<[u8; 32]>> {
    let normalized = Zeroizing::new(
        words
            .split_whitespace()
            .map(str::to_ascii_lowercase)
            .collect::<Vec<_>>()
            .join(" "),
    );
    let phrase = bip39::Mnemonic::parse_in_normalized(bip39::Language::English, &normalized)
        .map_err(|_| {
            Error::Invalid(
                "Recovery phrase must contain 24 valid English words with a valid checksum",
            )
        })?;
    if phrase.word_count() != 24 {
        return Err(Error::Invalid(
            "Recovery phrase must contain 24 valid English words with a valid checksum",
        ));
    }
    let entropy = Zeroizing::new(phrase.to_entropy());
    let mut context = id.as_bytes().to_vec();
    context.extend(decode(salt)?);
    channel::mac(
        &entropy,
        b"WalletVault/reset-phrase-verifier/v1\0",
        &context,
    )
}
pub struct Session {
    pub packet: Packet,
    key: Zeroizing<Vec<u8>>,
    started: Instant,
}
impl Session {
    pub fn start(root: &Path, password: &str, enroll: bool, delete_monero: bool) -> Result<Self> {
        Self::start_scoped(root, password, enroll, delete_monero, false)
    }
    pub(crate) fn start_scoped(
        root: &Path,
        password: &str,
        enroll: bool,
        delete_monero: bool,
        server_only: bool,
    ) -> Result<Self> {
        let id = credential(root, password)?;
        let (data, key) = channel::pairing_data(root, false)?;
        let now = channel::now_ms()?;
        let mut packet = Packet {
            protocol: PROTOCOL.into(),
            session_id: Uuid::new_v4(),
            desktop_public: data["desktop_public"]
                .as_str()
                .ok_or(Error::Authentication)?
                .into(),
            credential_id: id,
            counter: channel::next_counter(root)?,
            mode: if enroll { "enroll" } else { "prepare" }.into(),
            delete_monero,
            server_only,
            salt: encode(random_key().as_ref()),
            challenge: encode(random_key().as_ref()),
            commit_token: String::new(),
            issued_ms: now,
            expires_ms: now + 600_000,
            authentication: String::new(),
        };
        packet.authenticate(&key)?;
        Ok(Self {
            packet,
            key,
            started: Instant::now(),
        })
    }
    pub fn remaining(&self) -> Result<Duration> {
        channel::TTL
            .checked_sub(self.started.elapsed())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("Reset approval expired"))
    }
    fn validate_prepare(&self, response: &str) -> Result<Zeroizing<Vec<u8>>> {
        self.remaining()?;
        let bytes = crate::manual_words::decode(response)?;
        if bytes.len() != 96 {
            return Err(Error::Authentication);
        }
        let mut proof = self.packet.unsigned()?;
        proof.extend_from_slice(&bytes[32..]);
        let expected = channel::mac(&self.key, b"WalletVault/app-reset/consent/v1\0", &proof)?;
        if !bool::from(expected[..].ct_eq(&bytes[..32])) {
            return Err(Error::Authentication);
        }
        Ok(bytes)
    }
    pub(crate) fn authorize_server(&self, response: &str) -> Result<Value> {
        if !self.packet.server_only || self.packet.mode != "prepare" {
            return Err(Error::Authentication);
        }
        self.validate_prepare(response)?;
        Ok(server_reset_authorized(self.packet.delete_monero))
    }
    pub fn accept_prepare(&mut self, root: &Path, response: &str) -> Result<bool> {
        if self.packet.server_only {
            return Err(Error::Authentication);
        }
        let bytes = self.validate_prepare(response)?;
        if self.packet.mode == "enroll" {
            let recovery = Recovery {
                version: 1,
                credential_id: self.packet.credential_id,
                salt: self.packet.salt.clone(),
                verifier: encode(&bytes[32..64]),
            };
            atomic_replace(
                &root.join(RECOVERY),
                &wv_platform::protect_local(&serde_json::to_vec(&recovery)?)?,
            )?;
            return Ok(true);
        }
        let grant = Grant {
            version: 1,
            credential_id: self.packet.credential_id,
            delete_monero: self.packet.delete_monero,
            phone_confirmed: false,
            authorized_at: channel::now_ms()?,
        };
        atomic_replace(
            &root.join(GRANT),
            &wv_platform::protect_local(&serde_json::to_vec(&grant)?)?,
        )?;
        self.packet.mode = "commit".into();
        self.packet.commit_token = encode(&bytes[64..]);
        self.packet.authenticate(&self.key)?;
        Ok(false)
    }
    pub fn accept_commit(self, root: &Path, response: &str) -> Result<Value> {
        self.remaining()?;
        let proof = crate::manual_words::decode(response)?;
        let expected = self
            .packet
            .mac(&self.key, b"WalletVault/app-reset/complete/v1\0")?;
        if !bool::from(proof.ct_eq(expected.as_ref())) {
            return Err(Error::Authentication);
        }
        let grant = Grant {
            version: 1,
            credential_id: self.packet.credential_id,
            delete_monero: self.packet.delete_monero,
            phone_confirmed: true,
            authorized_at: channel::now_ms()?,
        };
        atomic_replace(
            &root.join(GRANT),
            &wv_platform::protect_local(&serde_json::to_vec(&grant)?)?,
        )?;
        erase(root, self.packet.delete_monero, true)
    }
}
/// The caller must obtain Android secure authentication before calling this, and
/// persist the returned store before making prepare consent available to the PC.
pub fn phone(text: &str, mut store: PhoneStore, pin: &str) -> Result<(PhoneStore, String, bool)> {
    let p = Packet::parse(text)?;
    let now = channel::now_ms()?;
    if now < p.issued_ms.saturating_sub(60_000) || now > p.expires_ms {
        return Err(Error::Invalid(
            "Reset request expired or clock is incorrect",
        ));
    }
    crate::phone::verify_pin(&store, pin)?;
    if store.manual_desktops.get(&p.desktop_public) != Some(&true) {
        return Err(Error::Authentication);
    }
    let key = Zeroizing::new(decode(
        &store
            .manual_channels
            .get(&p.desktop_public)
            .ok_or(Error::Authentication)?
            .0,
    )?);
    if !bool::from(
        decode(&p.authentication)?
            .ct_eq(p.mac(&key, b"WalletVault/app-reset/request/v1\0")?.as_ref()),
    ) {
        return Err(Error::Authentication);
    }
    if p.mode == "commit" {
        let pending = store
            .reset_pending
            .as_ref()
            .ok_or(Error::Invalid("No matching reset was approved"))?;
        if pending["session_id"] != p.session_id.to_string()
            || pending["desktop_public"] != p.desktop_public
            || pending["delete_monero"] != p.delete_monero
            || pending["credential_id"] != p.credential_id.to_string()
            || pending["token_hash"] != digest(&decode(&p.commit_token)?)
            || pending["expires_ms"] != p.expires_ms
        {
            return Err(Error::Authentication);
        }
        let proof = p.mac(&key, b"WalletVault/app-reset/complete/v1\0")?;
        store.reset_pending = None;
        return Ok((store, crate::manual_words::words(proof.as_ref())?, true));
    }
    if p.counter
        <= store
            .manual_counters
            .get(&p.desktop_public)
            .copied()
            .unwrap_or(0)
    {
        return Err(Error::Invalid("Replayed reset request"));
    }
    let words = crate::full_backup::phrase(&store, pin)?;
    let verifier = phrase_hash(&words, &p.salt, p.credential_id)?;
    let token = random_key();
    let mut tail = Zeroizing::new(verifier[..].to_vec());
    tail.extend_from_slice(token.as_ref());
    let mut proof = p.unsigned()?;
    proof.extend_from_slice(&tail);
    let mac = channel::mac(&key, b"WalletVault/app-reset/consent/v1\0", &proof)?;
    let mut response = Zeroizing::new(mac[..].to_vec());
    response.extend_from_slice(&tail);
    store
        .manual_counters
        .insert(p.desktop_public.clone(), p.counter);
    if p.mode == "prepare" && !p.server_only {
        store.reset_pending = Some(
            json!({"session_id":p.session_id,"credential_id":p.credential_id,"desktop_public":p.desktop_public,"delete_monero":p.delete_monero,"token_hash":digest(token.as_ref()),"expires_ms":p.expires_ms}),
        );
    }
    Ok((store, crate::manual_words::words(&response)?, false))
}
fn validate_lost_phone(root: &Path, password: &str, words: &str) -> Result<Uuid> {
    let id = credential(root, password)?;
    let raw = Zeroizing::new(wv_platform::unprotect_local(&bounded_read(
        &root.join(RECOVERY),
        65536,
    )?)?);
    let enrolled: Recovery = serde_json::from_slice(&raw)?;
    if enrolled.version != 1 || enrolled.credential_id != id {
        return Err(Error::Authentication);
    }
    if !bool::from(
        decode(&enrolled.verifier)?.ct_eq(phrase_hash(words, &enrolled.salt, id)?.as_ref()),
    ) {
        return Err(Error::Invalid(
            "Recovery phrase does not match the enrolled phrase for this profile",
        ));
    }
    Ok(id)
}
pub fn lost_phone(root: &Path, password: &str, words: &str, delete_monero: bool) -> Result<Value> {
    let id = validate_lost_phone(root, password, words)?;
    save_grant(root, id, delete_monero, false)?;
    erase(root, delete_monero, false)
}
pub(crate) fn authorize_server_with_phrase(
    root: &Path,
    password: &str,
    words: &str,
    delete_monero: bool,
) -> Result<Value> {
    validate_lost_phone(root, password, words)?;
    Ok(server_reset_authorized(delete_monero))
}
pub fn resume(root: &Path, password: &str) -> Result<Value> {
    let id = credential(root, password)?;
    let raw = Zeroizing::new(wv_platform::unprotect_local(&bounded_read(
        &root.join(GRANT),
        65536,
    )?)?);
    let grant: Grant = serde_json::from_slice(&raw)?;
    if grant.version != 1 || grant.credential_id != id {
        return Err(Error::Authentication);
    }
    erase(root, grant.delete_monero, grant.phone_confirmed)
}
fn validate_unpaired(root: &Path) -> Result<()> {
    #[cfg(feature = "tpm-short")]
    if crate::pc_only::enabled(root) {
        return Err(Error::Invalid(
            "Standard reset requires the current second factor",
        ));
    }
    if crate::profile_fs::exists(root.join("phone.pairing"))
        || !crate::storage::Store::read_only(root).list()?.is_empty()
    {
        return Err(Error::PhoneRequired);
    }
    Ok(())
}
pub fn unpaired(root: &Path, password: &str, delete_monero: bool) -> Result<Value> {
    validate_unpaired(root)?;
    if crate::profile_fs::exists(root.join("vault.credential")) {
        let id = credential(root, password)?;
        save_grant(root, id, delete_monero, false)?;
    }
    erase(root, delete_monero, false)
}
pub(crate) fn authorize_server_unpaired(
    root: &Path,
    password: &str,
    delete_monero: bool,
) -> Result<Value> {
    validate_unpaired(root)?;
    credential(root, password)?;
    Ok(server_reset_authorized(delete_monero))
}
pub(crate) fn server_reset_authorized(delete_monero: bool) -> Value {
    json!({"reset_complete":true,"phone_reset":false,"monero_blocks_deleted":delete_monero,"remote_deletion_required":true})
}
#[cfg(feature = "tpm-short")]
pub(crate) fn reset_standard(root: &Path, id: Uuid, delete_monero: bool) -> Result<Value> {
    save_grant(root, id, delete_monero, false)?;
    erase(root, delete_monero, false)
}
fn save_grant(root: &Path, id: Uuid, delete_monero: bool, phone_confirmed: bool) -> Result<()> {
    let grant = Grant {
        version: 1,
        credential_id: id,
        delete_monero,
        phone_confirmed,
        authorized_at: channel::now_ms()?,
    };
    atomic_replace(
        &root.join(GRANT),
        &wv_platform::protect_local(&serde_json::to_vec(&grant)?)?,
    )?;
    Ok(())
}
fn managed(name: &str) -> bool {
    if name.to_ascii_lowercase().ends_with(".wvbackup")
        || name.to_ascii_lowercase().ends_with(".wvsbackup")
    {
        return false;
    }
    matches!(
        name,
        "manual.identity"
            | "desktop.identity"
            | "full-restore.pending"
            | "tpm-rebind.pending"
            | "pc-protection.json"
            | "pc-migration.pending"
            | "pc-mode-switch.json"
            | "maximum-delay.dpapi"
            | "maximum-delay-change.dpapi"
            | "phone.pairing"
            | "pair.pending"
            | "vault.credential"
            | "organization.dpapi"
            | "address-book.dpapi"
            | "app-lock.dpapi"
            | GRANT
            | "desktop/appearance.json"
            | "desktop/providers.dpapi"
            | "desktop/address-protection.dpapi"
            | "desktop/app-lock.json"
            | "desktop/starter-guide.json"
            | "desktop/transaction-notifications.json"
            | "desktop/logs/operations.jsonl"
            | "desktop/local-profile-id.json"
            | RECOVERY
    ) || [
        "rotations/",
        "airgap/",
        "pending-delivery/",
        "vaults/",
        "manual/",
        "pending/",
        "pairing-history/",
        "transactions/",
        "tpm/",
        "monero/",
    ]
    .iter()
    .any(|prefix| name.starts_with(prefix))
}
fn owned_files(root: &Path) -> Result<Vec<PathBuf>> {
    if !crate::profile_fs::is_memory(root)
        && std::fs::symlink_metadata(root).is_ok_and(|m| m.file_type().is_symlink())
    {
        return Err(Error::Invalid("Linked profile folders cannot be reset"));
    }
    let mut todo = vec![root.to_owned()];
    let mut out = vec![];
    if !crate::profile_fs::exists(root) {
        return Ok(out);
    }
    while let Some(dir) = todo.pop() {
        for entry in crate::profile_fs::read_dir(&dir)? {
            let path = entry?.path();
            if !crate::profile_fs::is_memory(root)
                && std::fs::symlink_metadata(&path)?.file_type().is_symlink()
            {
                return Err(Error::Invalid("Linked profile files cannot be reset"));
            }
            let relative = path
                .strip_prefix(root)
                .map_err(|_| Error::Authentication)?
                .to_string_lossy()
                .replace('\\', "/");
            if crate::profile_fs::is_file(&path) {
                if managed(&relative) && !relative.ends_with(".lock") {
                    out.push(path);
                }
            } else if relative == "desktop"
                || relative == "desktop/logs"
                || managed(&(relative + "/"))
            {
                todo.push(path);
            }
            if out.len() + todo.len() > 8192 {
                return Err(Error::Invalid("Profile reset exceeds safe file limit"));
            }
        }
    }
    Ok(out)
}
fn erase(root: &Path, delete_monero: bool, phone_reset: bool) -> Result<Value> {
    let mut files = owned_files(root)?;
    files.retain(|p| {
        delete_monero
            || !p
                .strip_prefix(root)
                .unwrap()
                .to_string_lossy()
                .replace('\\', "/")
                .starts_with("monero/blocks/")
    });
    files.sort_by_key(|p| {
        if p.file_name().is_some_and(|n| n == "vault.credential") {
            2
        } else if p.file_name().is_some_and(|n| n == GRANT) {
            1
        } else {
            0
        }
    });
    let count = files.len();
    let grant = root.join(GRANT);
    let remote = crate::profile_fs::is_memory(root);
    files.retain(|p| p != &grant && (!remote || p != &root.join("vault.credential")));
    crate::profile_fs::remove_files(&files)?;
    if !remote && crate::profile_fs::exists(&grant) {
        let _ = crate::profile_fs::remove_file(&grant);
    }
    Ok(
        json!({"reset_complete":true,"phone_reset":phone_reset,"deleted_files":count,"monero_blocks_deleted":delete_monero,"independent_backups_unchanged":true,"remote_deletion_required":remote}),
    )
}
