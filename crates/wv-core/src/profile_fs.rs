//! Profile-only RAM filesystem. External explicitly selected backup paths still use the OS.
//! No temporary directory, mount driver, plaintext cache, or best-effort shutdown deletion.
use base64::Engine;
use serde::{Deserialize, Serialize};
pub use std::fs::{write, Permissions};
use std::{
    cell::RefCell,
    collections::{BTreeMap, BTreeSet},
    ffi::OsString,
    io,
    path::{Component, Path, PathBuf},
};
use zeroize::{Zeroize, Zeroizing};
const LIMIT: usize = 32 * 1024 * 1024;
#[derive(Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Snapshot {
    pub files: BTreeMap<String, String>,
}
#[derive(Clone)]
struct Ram {
    root: PathBuf,
    files: BTreeMap<PathBuf, Zeroizing<Vec<u8>>>,
    dirs: BTreeSet<PathBuf>,
}
type Checkpoint = Box<dyn FnMut(Snapshot, bool) -> io::Result<()>>;
thread_local! { static RAM: RefCell<Option<Ram>> = const { RefCell::new(None) }; static CHECKPOINT: RefCell<Option<Checkpoint>> = RefCell::new(None); }
#[cfg(feature = "tpm-short")]
pub(crate) fn ram_bytes(root: &Path) -> Option<usize> {
    RAM.with(|cell| {
        let state = cell.borrow();
        let ram = state.as_ref().filter(|ram| root.starts_with(&ram.root))?;
        Some(ram.files.values().map(|bytes| bytes.len()).sum())
    })
}

// Public lifecycle only: paths, wallet identifiers and content are never emitted.
type WriteObserver = Box<dyn FnMut(&'static str, u64, bool)>;
thread_local! { static WRITE_OBSERVER: RefCell<Option<(PathBuf,WriteObserver)>> = const { RefCell::new(None) }; }
pub fn observe_writes(root: &Path, observer: impl FnMut(&'static str, u64, bool) + 'static) {
    WRITE_OBSERVER.with(|c| *c.borrow_mut() = Some((root.to_owned(), Box::new(observer))));
}
fn write_event(path: &Path, event: &'static str, bytes: u64, runtime: bool) {
    WRITE_OBSERVER.with(|c| {
        if let Some((root, observer)) = c.borrow_mut().as_mut() {
            if let Ok(relative) = path.strip_prefix(root) {
                let name = relative.to_string_lossy().replace('\\', "/");
                let operational = runtime
                    || matches!(
                        name.as_str(),
                        "manual.identity" | "pair.pending" | "manual.counter" | "manual.sequence"
                    )
                    || [
                        "manual/",
                        "airgap/",
                        "transactions/",
                        "monero/watch/",
                        "monero/prepared/",
                        "desktop/logs/",
                    ]
                    .iter()
                    .any(|prefix| name.starts_with(prefix));
                observer(event, bytes, operational);
            }
        }
    });
}
pub(crate) struct ObservedWrite<'a> {
    path: &'a Path,
    bytes: u64,
    runtime: bool,
    complete: bool,
}
impl<'a> ObservedWrite<'a> {
    pub(crate) fn begin(path: &'a Path, bytes: u64, runtime: bool) -> Self {
        write_event(path, "saving", bytes, runtime);
        Self {
            path,
            bytes,
            runtime,
            complete: false,
        }
    }
    pub(crate) fn complete(&mut self) {
        self.complete = true;
    }
}
impl Drop for ObservedWrite<'_> {
    fn drop(&mut self) {
        write_event(
            self.path,
            if self.complete { "saved" } else { "error" },
            self.bytes,
            self.runtime,
        );
    }
}
fn error(kind: io::ErrorKind) -> io::Error {
    io::Error::new(kind, "Profile storage operation failed")
}
pub fn activate(root: &Path, snapshot: Snapshot) -> io::Result<()> {
    if !root.is_absolute() || root.components().any(|c| matches!(c, Component::ParentDir)) {
        return Err(error(io::ErrorKind::InvalidInput));
    }
    if std::fs::exists(root)? {
        return Err(error(io::ErrorKind::AlreadyExists));
    }
    let mut ram = Ram {
        root: root.to_owned(),
        files: BTreeMap::new(),
        dirs: BTreeSet::from([root.to_owned()]),
    };
    let mut total = 0;
    for (name, mut text) in snapshot.files {
        let relative = Path::new(&name);
        if name.len() > 1024
            || name
                .split('/')
                .any(|part| part.is_empty() || part == "." || part == "..")
            || name.contains('\\')
            || name.contains(':')
            || relative
                .components()
                .any(|c| !matches!(c, Component::Normal(_)))
            || name.is_empty()
        {
            return Err(error(io::ErrorKind::InvalidInput));
        }
        if text.len() > (LIMIT - total) * 4 / 3 + 8 {
            return Err(error(io::ErrorKind::InvalidData));
        }
        let bytes = Zeroizing::new(
            base64::engine::general_purpose::STANDARD
                .decode(&text)
                .map_err(|_| error(io::ErrorKind::InvalidData))?,
        );
        text.zeroize();
        total += bytes.len();
        if total > LIMIT || ram.files.len() >= 8192 {
            return Err(error(io::ErrorKind::InvalidData));
        }
        let path = root.join(relative);
        let mut parent = path.parent();
        while let Some(p) = parent {
            if !p.starts_with(root) {
                break;
            }
            ram.dirs.insert(p.to_owned());
            parent = p.parent();
        }
        ram.files.insert(path, bytes);
    }
    RAM.with(|r| *r.borrow_mut() = Some(ram));
    Ok(())
}
pub fn set_checkpoint(mut callback: impl FnMut(Snapshot) -> io::Result<()> + 'static) {
    set_typed_checkpoint(move |snapshot, _| callback(snapshot));
}
pub fn set_typed_checkpoint(callback: impl FnMut(Snapshot, bool) -> io::Result<()> + 'static) {
    CHECKPOINT.with(|c| *c.borrow_mut() = Some(Box::new(callback)));
}
pub fn clear() {
    WRITE_OBSERVER.with(|c| *c.borrow_mut() = None);
    CHECKPOINT.with(|c| *c.borrow_mut() = None);
    RAM.with(|r| *r.borrow_mut() = None);
}
pub fn snapshot() -> Snapshot {
    RAM.with(|r| {
        let r = r.borrow();
        let ram = r.as_ref().expect("RAM profile initialized");
        Snapshot {
            files: ram
                .files
                .iter()
                .map(|(p, b)| {
                    (
                        p.strip_prefix(&ram.root)
                            .unwrap()
                            .to_string_lossy()
                            .replace('\\', "/"),
                        crate::crypto::encode(b),
                    )
                })
                .collect(),
        }
    })
}
pub fn is_memory(path: impl AsRef<Path>) -> bool {
    RAM.with(|r| {
        r.borrow()
            .as_ref()
            .is_some_and(|r| path.as_ref().starts_with(&r.root))
    })
}
fn valid(path: &Path) -> io::Result<()> {
    if path.components().any(|c| matches!(c, Component::ParentDir)) {
        Err(error(io::ErrorKind::PermissionDenied))
    } else {
        Ok(())
    }
}
fn checkpoint() -> io::Result<()> {
    checkpoint_with_kind(false)
}
fn checkpoint_with_kind(runtime: bool) -> io::Result<()> {
    CHECKPOINT.with(|c| {
        if let Some(f) = c.borrow_mut().as_mut() {
            f(snapshot(), runtime)?;
        }
        Ok(())
    })
}
/// Publish a complete RAM restore as one checkpoint. A partially applied
/// restore must never become the next SFTP revision.
pub(crate) fn restore_transaction<T>(apply: impl FnOnce() -> crate::Result<T>) -> crate::Result<T> {
    let before = RAM.with(|ram| ram.borrow().clone());
    let callback = CHECKPOINT.with(|slot| slot.borrow_mut().take());
    let result = apply();
    CHECKPOINT.with(|slot| *slot.borrow_mut() = callback);
    let result = result.and_then(|value| {
        checkpoint()?;
        Ok(value)
    });
    if result.is_err() {
        RAM.with(|ram| *ram.borrow_mut() = before);
    }
    result
}
#[test]
fn restore_transaction_publishes_only_one_checkpoint_and_rolls_back_on_rejection() {
    use std::{cell::Cell, rc::Rc};
    let directory = tempfile::tempdir().unwrap();
    let root = directory.path().join("virtual");
    activate(&root, Snapshot::default()).unwrap();
    let calls = Rc::new(Cell::new(0));
    let seen = calls.clone();
    set_checkpoint(move |state| {
        seen.set(seen.get() + 1);
        assert_eq!(state.files.len(), 2);
        Err(io::Error::other("server rejected checkpoint"))
    });
    let result = restore_transaction(|| {
        crate::storage::atomic_create(&root.join("a"), b"a")?;
        crate::storage::atomic_create(&root.join("b"), b"b")?;
        Ok(())
    });
    assert!(result.is_err());
    assert_eq!(calls.get(), 1);
    assert!(snapshot().files.is_empty());
    clear();
}
pub fn exists(path: impl AsRef<Path>) -> bool {
    let p = path.as_ref();
    if !is_memory(p) {
        return p.exists();
    }
    if valid(p).is_err() {
        return false;
    }
    RAM.with(|r| {
        let r = r.borrow();
        let r = r.as_ref().unwrap();
        r.files.contains_key(p) || r.dirs.contains(p)
    })
}
pub fn is_file(path: impl AsRef<Path>) -> bool {
    let p = path.as_ref();
    if !is_memory(p) {
        return p.is_file();
    }
    RAM.with(|r| r.borrow().as_ref().unwrap().files.contains_key(p))
}
pub fn read(path: impl AsRef<Path>) -> io::Result<Vec<u8>> {
    let p = path.as_ref();
    if !is_memory(p) {
        return std::fs::read(p);
    }
    valid(p)?;
    RAM.with(|r| {
        r.borrow()
            .as_ref()
            .unwrap()
            .files
            .get(p)
            .map(|v| v.to_vec())
            .ok_or(error(io::ErrorKind::NotFound))
    })
}
pub fn atomic_write(path: &Path, bytes: &[u8], create: bool, runtime: bool) -> io::Result<()> {
    valid(path)?;
    RAM.with(|r| {
        let mut r = r.borrow_mut();
        let r = r.as_mut().unwrap();
        if create && r.files.contains_key(path) {
            return Err(error(io::ErrorKind::AlreadyExists));
        }
        let total: usize = r
            .files
            .iter()
            .filter(|(p, _)| p.as_path() != path)
            .map(|(_, b)| b.len())
            .sum();
        if bytes.len() > LIMIT.saturating_sub(total)
            || (r.files.len() >= 8192 && !r.files.contains_key(path))
        {
            return Err(error(io::ErrorKind::QuotaExceeded));
        }
        let parent = path.parent().ok_or(error(io::ErrorKind::InvalidInput))?;
        if !r.dirs.contains(parent) {
            return Err(error(io::ErrorKind::NotFound));
        }
        r.files
            .insert(path.to_owned(), Zeroizing::new(bytes.to_vec()));
        Ok(())
    })?;
    checkpoint_with_kind(runtime)
}
pub fn create_dir_all(path: impl AsRef<Path>) -> io::Result<()> {
    let p = path.as_ref();
    if !is_memory(p) {
        return std::fs::create_dir_all(p);
    }
    valid(p)?;
    RAM.with(|r| {
        let mut r = r.borrow_mut();
        let r = r.as_mut().unwrap();
        let mut parent = Some(p);
        while let Some(p) = parent {
            if !p.starts_with(&r.root) {
                break;
            }
            r.dirs.insert(p.to_owned());
            parent = p.parent();
        }
    });
    Ok(())
}
pub fn create_dir(path: impl AsRef<Path>) -> io::Result<()> {
    let p = path.as_ref();
    if exists(p) {
        return Err(error(io::ErrorKind::AlreadyExists));
    }
    create_dir_all(p)
}
pub fn set_permissions(path: impl AsRef<Path>, permissions: Permissions) -> io::Result<()> {
    if is_memory(&path) {
        Ok(())
    } else {
        std::fs::set_permissions(path, permissions)
    }
}
pub fn remove_file(path: impl AsRef<Path>) -> io::Result<()> {
    let p = path.as_ref();
    if !is_memory(p) {
        let mut write = ObservedWrite::begin(p, 0, false);
        std::fs::remove_file(p)?;
        write.complete();
        return Ok(());
    }
    valid(p)?;
    RAM.with(|r| {
        r.borrow_mut()
            .as_mut()
            .unwrap()
            .files
            .remove(p)
            .map(|_| ())
            .ok_or(error(io::ErrorKind::NotFound))
    })?;
    checkpoint()
}
/// Reset a RAM profile in one verified checkpoint, retaining disk ordering for
/// resumable physical deletion. Only validated caller-owned paths are accepted.
pub(crate) fn remove_files(paths: &[PathBuf]) -> io::Result<()> {
    if paths.is_empty() {
        return Ok(());
    }
    if !is_memory(&paths[0]) {
        for p in paths {
            remove_file(p)?;
        }
        return Ok(());
    }
    for p in paths {
        valid(p)?;
        if !is_memory(p) || !is_file(p) {
            return Err(error(io::ErrorKind::NotFound));
        }
    }
    RAM.with(|r| {
        let mut r = r.borrow_mut();
        let ram = r.as_mut().unwrap();
        for p in paths {
            ram.files.remove(p);
        }
    });
    checkpoint()
}
pub fn rename(from: impl AsRef<Path>, to: impl AsRef<Path>) -> io::Result<()> {
    let a = from.as_ref();
    let b = to.as_ref();
    if !is_memory(a) && !is_memory(b) {
        let mut write =
            ObservedWrite::begin(b, std::fs::metadata(a).map_or(0, |info| info.len()), false);
        std::fs::rename(a, b)?;
        write.complete();
        return Ok(());
    }
    if !is_memory(a) || !is_memory(b) {
        return Err(error(io::ErrorKind::PermissionDenied));
    }
    valid(a)?;
    valid(b)?;
    RAM.with(|r| {
        let mut r = r.borrow_mut();
        let r = r.as_mut().unwrap();
        let v = r.files.remove(a).ok_or(error(io::ErrorKind::NotFound))?;
        r.files.insert(b.to_owned(), v);
        Ok::<(), io::Error>(())
    })?;
    checkpoint()
}
pub struct Entry {
    path: PathBuf,
    disk: Option<std::fs::DirEntry>,
    file: bool,
}
pub struct FileType {
    file: bool,
}
impl FileType {
    pub fn is_file(&self) -> bool {
        self.file
    }
}
impl Entry {
    pub fn path(&self) -> PathBuf {
        self.path.clone()
    }
    pub fn file_name(&self) -> OsString {
        self.path.file_name().unwrap().to_owned()
    }
    pub fn file_type(&self) -> io::Result<FileType> {
        Ok(FileType {
            file: if let Some(d) = &self.disk {
                d.file_type()?.is_file()
            } else {
                self.file
            },
        })
    }
}
pub fn read_dir(path: impl AsRef<Path>) -> io::Result<std::vec::IntoIter<io::Result<Entry>>> {
    let p = path.as_ref();
    if !is_memory(p) {
        return Ok(std::fs::read_dir(p)?
            .map(|v| {
                v.map(|d| Entry {
                    path: d.path(),
                    disk: Some(d),
                    file: false,
                })
            })
            .collect::<Vec<_>>()
            .into_iter());
    }
    valid(p)?;
    RAM.with(|r| {
        let r = r.borrow();
        let r = r.as_ref().unwrap();
        if !r.dirs.contains(p) {
            return Err(error(io::ErrorKind::NotFound));
        }
        let mut entries = BTreeMap::new();
        for f in r.files.keys() {
            if f.parent() == Some(p) {
                entries.insert(f.clone(), true);
            }
        }
        for d in &r.dirs {
            if d.parent() == Some(p) {
                entries.insert(d.clone(), false);
            }
        }
        Ok(entries
            .into_iter()
            .map(|(path, file)| {
                Ok(Entry {
                    path,
                    file,
                    disk: None,
                })
            })
            .collect::<Vec<_>>()
            .into_iter())
    })
}
/// Process requests are serialized, and the SFTP session owns a remote exclusive lease.
/// Disk mode retains the original cross-process OS locks.
pub struct ProfileLock(Option<std::fs::File>);
impl ProfileLock {
    pub fn try_lock_exclusive(&self) -> io::Result<()> {
        if let Some(f) = &self.0 {
            fs2::FileExt::try_lock_exclusive(f)
        } else {
            Ok(())
        }
    }
}
pub fn open_lock(path: impl AsRef<Path>) -> io::Result<ProfileLock> {
    let p = path.as_ref();
    if is_memory(p) {
        valid(p)?;
        Ok(ProfileLock(None))
    } else {
        Ok(ProfileLock(Some(
            std::fs::OpenOptions::new()
                .create(true)
                .truncate(false)
                .read(true)
                .write(true)
                .open(p)?,
        )))
    }
}
pub fn sync_dir(path: impl AsRef<Path>) -> io::Result<()> {
    if is_memory(&path) {
        Ok(())
    } else {
        #[cfg(unix)]
        {
            std::fs::File::open(path)?.sync_all()?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn lifecycle_reports_real_profile_writes_and_excludes_exports() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path().join("profile");
        std::fs::create_dir_all(&root).unwrap();
        let events = std::rc::Rc::new(RefCell::new(Vec::new()));
        let copy = events.clone();
        observe_writes(&root, move |state, bytes, runtime| {
            copy.borrow_mut().push((state, bytes, runtime))
        });
        crate::storage::atomic_create(&root.join("state"), b"public fixture").unwrap();
        assert_eq!(
            *events.borrow(),
            vec![("saving", 14, false), ("saved", 14, false)]
        );
        events.borrow_mut().clear();
        crate::storage::atomic_create(&dir.path().join("export"), b"public fixture").unwrap();
        assert!(events.borrow().is_empty());
        // A real failure under the profile is red; a subsequent application
        // validation failure emits no write lifecycle at all.
        assert!(crate::storage::atomic_replace(&root.join("state/blocked"), b"fixture").is_err());
        assert_eq!(
            *events.borrow(),
            vec![("saving", 7, false), ("error", 7, false)]
        );
        events.borrow_mut().clear();
        let _ = crate::format::validate_asset(&crate::format::Asset {
            network: crate::format::Network::Solana,
            symbol: "invalid".into(),
            decimals: 9,
            contract: None,
        });
        assert!(events.borrow().is_empty());
        clear();
    }
    #[test]
    fn profile_and_channel_state_roundtrip_without_a_disk_directory() {
        let root = std::env::temp_dir().join(format!("wv-ram-test-{}", uuid::Uuid::new_v4()));
        activate(&root, Snapshot::default()).unwrap();
        let saved = std::rc::Rc::new(RefCell::new(0));
        let counter = saved.clone();
        set_checkpoint(move |_| {
            *counter.borrow_mut() += 1;
            Ok(())
        });
        let _lock = crate::storage::profile_lock(&root).unwrap();
        let master =
            crate::master::Master::create_or_load(&root, "Synthetic profile password 2026!")
                .unwrap();
        assert!(crate::master::Master::load(&root, "incorrect").is_err());
        assert_eq!(
            master.id,
            crate::master::Master::load(&root, "Synthetic profile password 2026!")
                .unwrap()
                .id
        );
        crate::manual_channel::identity(&root).unwrap();
        assert_eq!(crate::manual_channel::next_counter(&root).unwrap(), 1);
        assert_eq!(crate::manual_channel::next_counter(&root).unwrap(), 2);
        let snapshot = snapshot();
        assert!(snapshot.files.contains_key("vault.credential"));
        assert!(!snapshot.files.keys().any(|p| p.ends_with(".lock")));
        assert!(*saved.borrow() >= 4);
        clear();
        assert!(!std::fs::exists(&root).unwrap());
        activate(&root, snapshot).unwrap();
        assert_eq!(crate::manual_channel::next_counter(&root).unwrap(), 3);
        assert_eq!(
            master.id,
            crate::master::Master::load(&root, "Synthetic profile password 2026!")
                .unwrap()
                .id
        );
        clear();
        assert!(!std::fs::exists(root).unwrap());
    }
    #[test]
    fn bounded_large_view_state_reopens_above_the_crypto_field_limit() {
        let root = std::env::temp_dir().join(format!("wv-ram-test-{}", uuid::Uuid::new_v4()));
        activate(&root, Snapshot::default()).unwrap();
        let bytes = vec![42; crate::format::MAX_DOCUMENT + 64];
        crate::storage::atomic_create(&root.join("large-view-state"), &bytes).unwrap();
        let saved = snapshot();
        clear();
        activate(&root, saved).unwrap();
        assert_eq!(read(root.join("large-view-state")).unwrap(), bytes);
        clear();
        assert!(!std::fs::exists(root).unwrap());
    }
    #[test]
    fn untrusted_profile_paths_and_unacknowledged_writes_are_rejected() {
        let root = std::env::temp_dir().join(format!("wv-ram-test-{}", uuid::Uuid::new_v4()));
        for path in [
            "../escape",
            "/absolute",
            "C:/drive",
            "folder/../escape",
            "folder\\escape",
        ] {
            let mut snapshot = Snapshot::default();
            snapshot
                .files
                .insert(path.into(), crate::crypto::encode(b"synthetic"));
            assert!(activate(&root, snapshot).is_err());
        }
        activate(&root, Snapshot::default()).unwrap();
        assert!(crate::storage::atomic_replace(&root.join("../escape"), b"synthetic").is_err());
        set_checkpoint(|_| Err(io::Error::other("remote unavailable")));
        assert!(crate::storage::atomic_create(&root.join("state.json"), b"synthetic").is_err());
        clear();
        assert!(!std::fs::exists(root).unwrap());
    }
}
