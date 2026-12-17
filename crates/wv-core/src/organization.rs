//! Password-authorized display organization. Never rewrite financial ciphertext/AAD.
use crate::{format::*, master::Master, storage::*, Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{collections::BTreeMap, path::Path};
use uuid::Uuid;
pub const FILE: &str = "organization.dpapi";
#[derive(Default, Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Organization {
    pub revision: u64,
    pub entries: BTreeMap<Uuid, Entry>,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Entry {
    pub wallet_id: Uuid,
    pub wallet_name: String,
    pub label: String,
}
fn name(s: &str) -> bool {
    !s.is_empty()
        && s.trim() == s
        && s.len() <= 128
        && !s
            .chars()
            .any(|c| c.is_control() || matches!(c,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'))
}
pub fn decode(bytes: &[u8]) -> Result<Organization> {
    let value: Organization = serde_json::from_slice(bytes)?;
    if bytes.len() > 128 * 1024
        || value.entries.len() > MAX_KEYS
        || value.entries.iter().any(|(id, e)| {
            id.is_nil() || e.wallet_id.is_nil() || !name(&e.wallet_name) || !name(&e.label)
        })
    {
        return Err(Error::Invalid("Invalid record organization"));
    }
    Ok(value)
}
pub fn load(root: &Path) -> Result<Organization> {
    let p = root.join(FILE);
    if !crate::profile_fs::exists(&p) {
        return Ok(Organization::default());
    }
    decode(&wv_platform::unprotect_local(&bounded_read(
        &p,
        256 * 1024,
    )?)?)
}
pub(crate) fn effective(file: &VaultFile, org: &Organization) -> Entry {
    org.entries
        .get(&file.header.vault_id)
        .cloned()
        .unwrap_or_else(|| Entry {
            wallet_id: file.header.wallet_id,
            wallet_name: file.header.metadata.name.clone(),
            label: file.header.metadata.records[0].label.clone(),
        })
}
pub fn update(
    root: &Path,
    id: Uuid,
    revision: u64,
    expected: u64,
    password: &str,
    label: String,
    target: Uuid,
) -> Result<Value> {
    let store = Store::new(root)?;
    let file = store.get(id)?;
    Master::for_file(root, password, &file)?;
    let mut org = load(root)?;
    if org.revision != expected || file.header.revision != revision {
        return Err(Error::Invalid("Record changed; refresh and try again"));
    }
    if !name(&label) {
        return Err(Error::Invalid(
            "Record name must contain 1 to 128 UTF-8 bytes without control characters",
        ));
    }
    let files = store.list()?;
    let destination = files
        .iter()
        .map(|f| effective(f, &org))
        .find(|e| e.wallet_id == target)
        .ok_or(Error::Invalid("Destination wallet no longer exists"))?;
    let current = effective(&file, &org);
    if current.wallet_id == target && current.label == label {
        return Ok(json!({"updated":false,"financial_ciphertext_changed":false}));
    }
    org.entries
        .retain(|id, _| files.iter().any(|f| f.header.vault_id == *id));
    org.entries.insert(
        id,
        Entry {
            wallet_id: target,
            wallet_name: destination.wallet_name,
            label,
        },
    );
    org.revision = org.revision.checked_add(1).ok_or(Error::Authentication)?;
    let bytes=serde_json::to_vec(&org)?;
    decode(&bytes)?;
    atomic_replace(
        &root.join(FILE),
        &wv_platform::protect_local(&bytes)?,
    )?;
    Ok(json!({"updated":true,"financial_ciphertext_changed":false}))
}
pub fn delete(root: &Path, id: Uuid, revision: u64, password: &str) -> Result<Value> {
    let store = Store::new(root)?;
    let file = store.get(id)?;
    Master::for_file(root, password, &file)?;
    if file.header.revision != revision {
        return Err(Error::Invalid("Record changed; refresh and try again"));
    }
    // One authoritative deletion. Inert watch/organization entries contain no spend key
    // and cannot resurrect a deleted record; exclude them from subsequent backups.
    crate::profile_fs::remove_file(root.join("vaults").join(format!("{id}.wvlt")))?;
    #[cfg(unix)]
    if !crate::profile_fs::is_memory(root) {
        crate::profile_fs::sync_dir(root.join("vaults"))?;
    }
    Ok(json!({"deleted":true,"independent_backups_unchanged":true}))
}
