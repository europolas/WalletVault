use crate::format::*;
use crate::profile_fs as fs;
use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use std::fs::File;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use tempfile::NamedTempFile;
use uuid::Uuid;

pub const MAX_BACKUP: usize = 32 * 1024 * 1024;

pub fn bounded_read(path: &Path, max: usize) -> Result<Vec<u8>> {
    if fs::is_memory(path) {
        let bytes = fs::read(path)?;
        if bytes.len() > max {
            return Err(Error::Invalid("file exceeds size limit"));
        }
        return Ok(bytes);
    }
    let file = File::open(path)?;
    if file.metadata()?.len() > max as u64 {
        return Err(Error::Invalid("file exceeds size limit"));
    }
    let mut bytes = Vec::new();
    file.take((max + 1) as u64).read_to_end(&mut bytes)?;
    if bytes.len() > max {
        return Err(Error::Invalid("file exceeds size limit"));
    }
    Ok(bytes)
}

pub fn atomic_create(path: &Path, bytes: &[u8]) -> Result<()> {
    if fs::is_memory(path) {
        fs::create_dir_all(path.parent().ok_or(Error::Invalid("missing parent"))?)?;
        return Ok(fs::atomic_write(path, bytes, true, false)?);
    }
    let mut observed = fs::ObservedWrite::begin(path, bytes.len() as u64, false);
    let parent = path
        .parent()
        .ok_or(Error::Invalid("output needs a parent directory"))?;
    fs::create_dir_all(parent)?;
    let mut temporary = NamedTempFile::new_in(parent)?;
    temporary.write_all(bytes)?;
    temporary.as_file().sync_all()?;
    temporary
        .persist_noclobber(path)
        .map_err(|e| Error::Io(e.error))?;
    #[cfg(unix)]
    crate::profile_fs::sync_dir(parent)?;
    observed.complete();
    Ok(())
}

pub struct Store {
    root: PathBuf,
}

impl Store {
    pub fn new(root: &Path) -> Result<Self> {
        fs::create_dir_all(root.join("vaults"))?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(root, fs::Permissions::from_mode(0o700))?;
            fs::set_permissions(root.join("vaults"), fs::Permissions::from_mode(0o700))?;
        }
        let store = Self {
            root: root.to_path_buf(),
        };
        crate::full_backup::reconcile(root)?;
        #[cfg(feature = "tpm-short")]
        crate::pc_only::reconcile(root)?;
        store.reconcile_rotations()?;
        Ok(store)
    }
    /// Immutable public-record snapshot; never repairs or writes a profile.
    pub fn read_only(root: &Path) -> Self {
        Self {
            root: root.to_path_buf(),
        }
    }
    pub fn root(&self) -> &Path {
        &self.root
    }
    pub fn list(&self) -> Result<Vec<VaultFile>> {
        let mut files = Vec::new();
        for entry in fs::read_dir(self.root.join("vaults"))? {
            let entry = entry?;
            if entry.path().extension().is_some_and(|e| e == "wvlt") {
                if !entry.file_type()?.is_file() {
                    return Err(Error::Invalid("vault entry is not a regular file"));
                }
                let file = VaultFile::parse(&bounded_read(&entry.path(), MAX_DOCUMENT)?)?;
                if entry.file_name().to_string_lossy() != format!("{}.wvlt", file.header.vault_id) {
                    return Err(Error::Invalid("vault filename and id mismatch"));
                }
                files.push(file);
                if files.len() > MAX_KEYS {
                    return Err(Error::Invalid("store contains too many vaults"));
                }
            }
        }
        files.sort_by_key(|f| f.header.vault_id);
        Ok(files)
    }
    pub fn get(&self, id: Uuid) -> Result<VaultFile> {
        VaultFile::parse(&bounded_read(&self.path(id), MAX_DOCUMENT)?)
    }
    fn path(&self, id: Uuid) -> PathBuf {
        self.root.join("vaults").join(format!("{id}.wvlt"))
    }
    pub fn insert(&self, file: &VaultFile) -> Result<()> {
        file.header.validate()?;
        let bytes = serde_json::to_vec(file)?;
        VaultFile::parse(&bytes)?;
        atomic_create(&self.path(file.header.vault_id), &bytes)
    }
    /// Called only under the profile operation lock after both layers have
    /// authenticated. Compare the source before replacing its authenticated bytes.
    #[cfg(feature = "tpm-short")]
    pub(crate) fn replace_tpm_seal(
        &self,
        old: &VaultFile,
        replacement: &VaultFile,
        verify: impl FnOnce(&VaultFile) -> Result<()>,
    ) -> Result<()> {
        let id = old.header.vault_id;
        let mut expected = old.header.clone();
        expected.nonce = replacement.header.nonce.clone();
        if serde_json::to_vec(&expected)? != serde_json::to_vec(&replacement.header)?
            || serde_json::to_vec(&self.get(id)?)? != serde_json::to_vec(old)?
        {
            return Err(Error::Authentication);
        }
        crate::tpm_short::LabRecord::from_vault(replacement)?;
        let bytes = serde_json::to_vec(replacement)?;
        VaultFile::parse(&bytes)?;
        let target = self.path(id);
        let stage = target.with_extension(format!("ecc-{}.stage", Uuid::new_v4()));
        crate::profile_fs::restore_transaction(|| {
            atomic_create(&stage, &bytes)?;
            let validation = (|| {
                let staged = bounded_read(&stage, bytes.len())?;
                if staged != bytes {
                    return Err(Error::Authentication);
                }
                verify(&VaultFile::parse(&staged)?)
            })();
            crate::profile_fs::remove_file(&stage)?;
            validation?;
            atomic_replace(&target, &bytes)?;
            if !matches!(bounded_read(&target, bytes.len()), Ok(stored) if stored == bytes) {
                atomic_replace(&target, &serde_json::to_vec(old)?)?;
                return Err(Error::Authentication);
            }
            Ok(())
        })
    }
    pub fn backup(
        &self,
        output: &Path,
        wallet: Option<Uuid>,
        asset: Option<&Asset>,
    ) -> Result<usize> {
        let files: Vec<_> = self
            .list()?
            .into_iter()
            .filter(|f| wallet.is_none_or(|w| f.header.wallet_id == w))
            .filter(|f| {
                asset.is_none_or(|a| f.header.metadata.records.iter().all(|r| &r.asset == a))
            })
            .collect();
        if files.is_empty() {
            return Err(Error::Invalid("no matching encrypted records"));
        }
        let items = files
            .into_iter()
            .map(|file| {
                Ok(BackupItem {
                    sha256: digest(&serde_json::to_vec(&file)?),
                    file,
                })
            })
            .collect::<Result<Vec<_>>>()?;
        let count = items.len();
        let backup = Backup {
            magic: "WalletVaultBackup".into(),
            version: VERSION,
            items,
        };
        let bytes = serde_json::to_vec_pretty(&backup)?;
        if bytes.len() > MAX_BACKUP {
            return Err(Error::Invalid("backup too large"));
        }
        atomic_create(output, &bytes)?;
        // Read back bytes: file durability and future cryptographic restoration are separate checks.
        if bounded_read(output, MAX_BACKUP)? != bytes {
            return Err(Error::Invalid("backup readback mismatch"));
        }
        Ok(count)
    }
    pub fn restore(&self, input: &Path) -> Result<usize> {
        let backup: Backup = serde_json::from_slice(&bounded_read(input, MAX_BACKUP)?)?;
        if backup.magic != "WalletVaultBackup"
            || backup.version != VERSION
            || backup.items.is_empty()
            || backup.items.len() > MAX_KEYS
        {
            return Err(Error::Invalid("unsupported backup"));
        }
        let lock = crate::profile_fs::open_lock(self.root.join("restore.lock"))?;
        lock.try_lock_exclusive()?;
        let existing = self.list()?;
        let mut ids = std::collections::HashSet::new();
        // Validate the whole import before writing anything. Never overwrite an existing id.
        for item in &backup.items {
            item.file.header.validate()?;
            let bytes = serde_json::to_vec(&item.file)?;
            VaultFile::parse(&bytes)?;
            if item.sha256 != digest(&bytes) || !ids.insert(item.file.header.vault_id) {
                return Err(Error::Invalid("backup hash mismatch or duplicate id"));
            }
            if let Some(old) = existing
                .iter()
                .find(|f| f.header.vault_id == item.file.header.vault_id)
            {
                if serde_json::to_vec(old)? != bytes {
                    return Err(Error::Invalid("conflicting vault id: nothing overwritten"));
                }
            }
        }
        if existing.len()
            + backup
                .items
                .iter()
                .filter(|i| {
                    !existing
                        .iter()
                        .any(|e| e.header.vault_id == i.file.header.vault_id)
                })
                .count()
            > MAX_KEYS
        {
            return Err(Error::Invalid("import exceeds vault limit"));
        }
        let mut inserted = 0;
        for item in backup.items {
            if !crate::profile_fs::exists(self.path(item.file.header.vault_id)) {
                self.insert(&item.file)?;
                inserted += 1;
            }
        }
        Ok(inserted)
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct BackupItem {
    sha256: String,
    file: VaultFile,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Backup {
    magic: String,
    version: u32,
    items: Vec<BackupItem>,
}

/// Structural/readback check only: no password, phone factor or secret is opened.
pub fn inspect_backup(input: &Path) -> Result<serde_json::Value> {
    let backup: Backup = serde_json::from_slice(&bounded_read(input, MAX_BACKUP)?)?;
    if backup.magic != "WalletVaultBackup"
        || backup.version != VERSION
        || backup.items.is_empty()
        || backup.items.len() > MAX_KEYS
    {
        return Err(Error::Invalid("unsupported backup"));
    }
    let mut ids = std::collections::HashSet::new();
    let mut networks = std::collections::BTreeSet::new();
    for item in &backup.items {
        let bytes = serde_json::to_vec(&item.file)?;
        VaultFile::parse(&bytes)?;
        if item.sha256 != digest(&bytes) || !ids.insert(item.file.header.vault_id) {
            return Err(Error::Invalid("backup hash mismatch or duplicate id"));
        }
        networks.insert(serde_json::to_string(
            &item.file.header.metadata.records[0].asset.network,
        )?);
    }
    Ok(
        serde_json::json!({"structurally_valid":true,"records":backup.items.len(),"networks":networks,"decryption_verified":false,"requires_phone_and_password":true}),
    )
}

/// Atomic replacement for non-secret operational state. Vaults still use create-only writes.
pub fn atomic_replace(path: &Path, bytes: &[u8]) -> Result<()> {
    replace(path, bytes, false)
}

#[cfg(feature = "tpm-short")]
pub(crate) fn replace_runtime(path: &Path, bytes: &[u8]) -> Result<()> {
    replace(path, bytes, true)
}

fn replace(path: &Path, bytes: &[u8], runtime: bool) -> Result<()> {
    if fs::is_memory(path) {
        fs::create_dir_all(path.parent().ok_or(Error::Invalid("missing parent"))?)?;
        return Ok(fs::atomic_write(path, bytes, false, runtime)?);
    }
    let mut observed = fs::ObservedWrite::begin(path, bytes.len() as u64, runtime);
    let parent = path
        .parent()
        .ok_or(Error::Invalid("output needs parent directory"))?;
    fs::create_dir_all(parent)?;
    let mut temporary = NamedTempFile::new_in(parent)?;
    temporary.write_all(bytes)?;
    temporary.as_file().sync_all()?;
    temporary.persist(path).map_err(|e| Error::Io(e.error))?;
    #[cfg(unix)]
    crate::profile_fs::sync_dir(parent)?;
    observed.complete();
    Ok(())
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Rotation {
    old_id: Uuid,
    new_id: Uuid,
    old_hash: String,
    new_hash: String,
}
fn identical_or_create(path: &Path, bytes: &[u8]) -> Result<()> {
    if crate::profile_fs::exists(path) {
        if bounded_read(path, MAX_DOCUMENT)? != bytes {
            return Err(Error::Invalid("rotation conflicts with existing file"));
        }
        Ok(())
    } else {
        atomic_create(path, bytes)
    }
}
impl Store {
    /// Retain encrypted old and staged new files, journal before retiring anything.
    pub fn commit_rotation(&self, old_id: Uuid, new: &VaultFile) -> Result<()> {
        self.commit_rotation_steps(old_id, new, &mut |_| Ok(()))
    }
    fn commit_rotation_steps(
        &self,
        old_id: Uuid,
        new: &VaultFile,
        hook: &mut impl FnMut(u8) -> Result<()>,
    ) -> Result<()> {
        self.commit_rotation_policy(old_id, new, false, hook)
    }
    fn commit_rotation_policy(
        &self,
        old_id: Uuid,
        new: &VaultFile,
        allow_recovery: bool,
        hook: &mut impl FnMut(u8) -> Result<()>,
    ) -> Result<()> {
        let lock = crate::profile_fs::open_lock(self.root.join("rotation.lock"))?;
        lock.try_lock_exclusive()?;
        let old = self.get(old_id)?;
        let new_bytes = serde_json::to_vec(new)?;
        VaultFile::parse(&new_bytes)?;
        if old_id == new.header.vault_id
            || old.header.wallet_id != new.header.wallet_id
            || old.header.metadata.name != new.header.metadata.name
            || (!allow_recovery && old.header.recovery_policy != new.header.recovery_policy)
        {
            return Err(Error::Invalid("invalid rotation context"));
        }
        let pending = self.root.join("rotations");
        let staged = pending.join(format!("{}.staged", new.header.vault_id));
        identical_or_create(&staged, &new_bytes)?;
        hook(0)?;
        let entry = Rotation {
            old_id,
            new_id: new.header.vault_id,
            old_hash: digest(&serde_json::to_vec(&old)?),
            new_hash: digest(&new_bytes),
        };
        let journal = pending.join(format!("{}.json", new.header.vault_id));
        identical_or_create(&journal, &serde_json::to_vec(&entry)?)?;
        hook(1)?;
        self.finish_rotation(&entry, &journal, hook)
    }
    fn finish_rotation(
        &self,
        entry: &Rotation,
        journal: &Path,
        hook: &mut impl FnMut(u8) -> Result<()>,
    ) -> Result<()> {
        let staged = self
            .root
            .join("rotations")
            .join(format!("{}.staged", entry.new_id));
        let new = if crate::profile_fs::exists(&staged) {
            bounded_read(&staged, MAX_DOCUMENT)?
        } else {
            bounded_read(&self.path(entry.new_id), MAX_DOCUMENT)?
        };
        let file = VaultFile::parse(&new)?;
        if file.header.vault_id != entry.new_id || digest(&new) != entry.new_hash {
            return Err(Error::Invalid("staged rotation hash mismatch"));
        }
        let oldpath = self.path(entry.old_id);
        let archive = self
            .root
            .join("retired")
            .join(format!("{}.wvlt", entry.old_id));
        if crate::profile_fs::exists(&oldpath) {
            let old_bytes = bounded_read(&oldpath, MAX_DOCUMENT)?;
            if digest(&old_bytes) != entry.old_hash {
                return Err(Error::Invalid("old rotation hash mismatch"));
            }
            identical_or_create(&archive, &old_bytes)?;
        }
        if digest(&bounded_read(&archive, MAX_DOCUMENT)?) != entry.old_hash {
            return Err(Error::Invalid("archived rotation hash mismatch"));
        }
        #[cfg(unix)]
        crate::profile_fs::sync_dir(&self.root)?;
        hook(2)?;
        if crate::profile_fs::exists(&oldpath) {
            fs::remove_file(&oldpath)?;
        }
        hook(3)?;
        identical_or_create(&self.path(entry.new_id), &new)?;
        hook(4)?;
        if bounded_read(&self.path(entry.new_id), MAX_DOCUMENT)? != new {
            return Err(Error::Invalid("new rotation readback mismatch"));
        }
        hook(5)?;
        // Remove the journal first; a leftover staged encrypted duplicate is harmless.
        fs::remove_file(journal)?;
        if crate::profile_fs::exists(&staged) {
            fs::remove_file(staged)?;
        }
        #[cfg(unix)]
        crate::profile_fs::sync_dir(self.root.join("rotations"))?;
        hook(6)?;
        Ok(())
    }
    fn reconcile_rotations(&self) -> Result<()> {
        let lock = crate::profile_fs::open_lock(self.root.join("rotation.lock"))?;
        lock.try_lock_exclusive()?;
        let dir = self.root.join("rotations");
        if !crate::profile_fs::exists(&dir) {
            return Ok(());
        }
        let mut count = 0;
        for file in fs::read_dir(&dir)? {
            let file = file?;
            if file.path().extension().is_some_and(|s| s == "json") {
                if !file.file_type()?.is_file() {
                    return Err(Error::Invalid("invalid rotation journal type"));
                }
                let entry: Rotation = serde_json::from_slice(&bounded_read(&file.path(), 4096)?)?;
                if file.file_name().to_string_lossy() != format!("{}.json", entry.new_id) {
                    return Err(Error::Invalid("rotation filename mismatch"));
                }
                self.finish_rotation(&entry, &file.path(), &mut |_| Ok(()))?;
                count += 1;
                if count > MAX_KEYS {
                    return Err(Error::Invalid("too many rotations"));
                }
            }
        }
        Ok(())
    }
}
/// One desktop operation owns a profile through all QR waits and commits.
pub fn profile_lock(root: &Path) -> Result<crate::profile_fs::ProfileLock> {
    fs::create_dir_all(root)?;
    let lock = crate::profile_fs::open_lock(root.join("profile.lock"))?;
    lock.try_lock_exclusive()
        .map_err(|_| Error::Invalid("Another WalletVault operation is using this profile"))?;
    Ok(lock)
}

#[cfg(test)]
mod rotation_tests {
    use super::*;
    fn file(id: Uuid, wallet: Uuid) -> VaultFile {
        let private = format!("{:064x}", 1);
        let record = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "Synthetic".into(),
            address: crate::addresses::derive_address(&Network::Ethereum, &private).unwrap(),
            private_key: private,
            asset: Asset {
                network: Network::Ethereum,
                symbol: "ETH".into(),
                contract: None,
                decimals: 18,
            },
        };
        let metadata = Metadata {
            name: "Synthetic".into(),
            records: vec![PublicRecord::from(&record)],
        };
        let header = OuterHeader {
            credential_id: None,
            magic: "WalletVault".into(),
            version: 1,
            vault_id: id,
            wallet_id: wallet,
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: String::new(),
            metadata,
            phone_only: true,
        };
        let inner =
            crate::crypto::make_inner_for_header(&header, &[record], "Synthetic password 123!")
                .unwrap();
        crate::crypto::seal_outer(header, &inner, &[17u8; 32]).unwrap()
    }
    #[test]
    fn every_rotation_commit_boundary_keeps_a_recoverable_copy() {
        let wallet = Uuid::new_v4();
        let old = file(Uuid::new_v4(), wallet);
        let new = file(Uuid::new_v4(), wallet);
        for stop in 0..=6 {
            let temp = tempfile::tempdir().unwrap();
            let store = Store::new(temp.path()).unwrap();
            store.insert(&old).unwrap();
            assert!(store
                .commit_rotation_steps(old.header.vault_id, &new, &mut |step| if step == stop {
                    Err(Error::Invalid("injected interrupted write"))
                } else {
                    Ok(())
                })
                .is_err());
            drop(store);
            let store = Store::new(temp.path()).unwrap();
            if stop == 0 {
                assert!(store.get(old.header.vault_id).is_ok());
            } else {
                assert_eq!(
                    serde_json::to_vec(&store.get(new.header.vault_id).unwrap()).unwrap(),
                    serde_json::to_vec(&new).unwrap()
                );
                assert!(temp
                    .path()
                    .join("retired")
                    .join(format!("{}.wvlt", old.header.vault_id))
                    .exists());
            }
        }
    }
}
