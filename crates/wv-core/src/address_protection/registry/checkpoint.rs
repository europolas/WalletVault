//! Operator provisioned storage. Keep on a separate, durable volume with
//! append-only retention. A client cannot supply or reset a checkpoint.
use super::{check, digest, file, hash, lock, Lease, Policy, ProfileHead, LIMIT};
use crate::{storage::atomic_create, Error, Result};
use serde::{Deserialize, Serialize};
use std::{fs, path::Path};

#[derive(Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub(super) struct Epoch {
    pub(super) serial: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    previous: Option<String>,
    state: String,
    verifier: String,
    phone: Option<String>,
    generation: uuid::Uuid,
}

pub(super) struct Checkpoint<'a> {
    path: &'a Path,
    root: &'a Path,
    witness: &'a Path,
    _writer: fs::File,
}
impl<'a> Checkpoint<'a> {
    pub fn open(path: &'a Path, root: &'a Path, witness: &'a Path) -> Result<Self> {
        let w = witness.canonicalize()?;
        let p = path.canonicalize()?;
        check(!p.starts_with(&w) && !w.starts_with(&p))?;
        let writer = lock(root, path)?;
        Ok(Self {
            path,
            root,
            witness,
            _writer: writer,
        })
    }
    fn count(&self) -> Result<u64> {
        let mut count = 0;
        let mut highest = 0;
        for entry in fs::read_dir(self.path)? {
            let entry = entry?;
            let name = entry.file_name();
            if name == "writer.lock" {
                continue;
            }
            let serial = name
                .to_str()
                .and_then(|n| n.parse::<u64>().ok())
                .ok_or(Error::Authentication)?;
            check(
                serial > 0
                    && name == std::ffi::OsStr::new(&serial.to_string())
                    && entry.file_type()?.is_file(),
            )?;
            count += 1;
            highest = highest.max(serial);
        }
        check(highest == count)?;
        Ok(count)
    }
    pub fn require_empty(&self) -> Result<()> {
        check(self.count()? == 0)
    }
    fn snapshot(&self, policy: &Policy, serial: u64) -> Result<Epoch> {
        let tip = serde_json::from_slice::<u64>(&file(&self.witness.join("tip"), 24)?)?;
        let book = self.root.join(policy.profile.to_string());
        let current = if tip > 0 {
            let h = digest(&file(&book, LIMIT)?);
            check(file(&self.witness.join("history").join(tip.to_string()), 64)? == h.as_bytes())?;
            Some(h)
        } else {
            check(!book.try_exists()?)?;
            None
        };
        let state = digest(&serde_json::to_vec(&(
            "WalletVault/Checkpoint/1",
            policy,
            tip,
            current,
        ))?);
        Ok(Epoch {
            serial,
            previous: None,
            state,
            verifier: policy.recovery_key.clone(),
            phone: policy.phone_key.clone(),
            generation: policy.generation,
        })
    }
    fn read(&self, n: u64) -> Result<Epoch> {
        let e: Epoch = serde_json::from_slice(&file(&self.path.join(n.to_string()), 1024)?)?;
        check(e.serial == n && hash(&e.state))?;
        Ok(e)
    }
    pub fn verify(&self, policy: &Policy) -> Result<Epoch> {
        let n = self.count()?;
        check(n > 0)?;
        let mut current = self.read(n)?;
        let mut expected = self.snapshot(policy, n)?;
        expected.previous.clone_from(&current.previous);
        check(current == expected)?;
        // A legacy prefix has no links. The first new publication commits to
        // the complete prefix. Once linked, a missing link is never accepted.
        let mut previous = digest(b"WalletVault/CheckpointHistory/1");
        let mut linked = false;
        for i in 1..=n {
            let item = self.read(i)?;
            if let Some(link) = &item.previous {
                check(link == &previous)?;
                linked = true;
            } else {
                check(!linked)?;
            }
            previous = Self::extend(&previous, &item)?;
            if i == n {
                check(item == current)?;
            }
        }
        // The digest is transient until the next publication.
        current.previous = Some(previous);
        Ok(current)
    }
    fn extend(previous: &str, item: &Epoch) -> Result<String> {
        Ok(digest(&serde_json::to_vec(&(previous, item))?))
    }
    pub fn check_rotation(&self, old: &Policy, new: &Policy) -> Result<()> {
        if new.generation == old.generation {
            return Ok(());
        }
        for n in 1..=self.count()? {
            let past = self.read(n)?;
            check(past.generation != new.generation)?;
            for k in std::iter::once(&new.recovery_key).chain(new.phone_key.iter()) {
                let retained = (k == &old.recovery_key && k == &new.recovery_key)
                    || (Some(k) == old.phone_key.as_ref() && Some(k) == new.phone_key.as_ref());
                check(retained || (k != &past.verifier && Some(k) != past.phone.as_ref()))?;
            }
        }
        Ok(())
    }
    pub fn publish(&self, policy: &Policy, prior: Option<Epoch>) -> Result<()> {
        let n = prior.as_ref().map_or(0, |p| p.serial);
        check(n == self.count()?)?;
        let mut next = self.snapshot(policy, n)?;
        next.previous = prior.as_ref().and_then(|e| e.previous.clone());
        if Some(&next) == prior.as_ref() {
            return Ok(());
        }
        if n == 0 {
            next.previous = Some(digest(b"WalletVault/CheckpointHistory/1"));
        }
        next.serial = n.checked_add(1).ok_or(Error::Authentication)?;
        atomic_create(
            &self.path.join(next.serial.to_string()),
            &serde_json::to_vec(&next)?,
        )?;
        fs::File::open(self.path)?.sync_all()?;
        let published = self.verify(policy)?;
        check(published.serial == next.serial && published.state == next.state)
    }
}

// One exclusive mkdir shared with SFTP profile publication, deletion and
// lease recovery. A process crash leaves a busy marker. Never steal one.
pub(super) struct ProfileGuard<'a> {
    head: &'a ProfileHead,
    lease: &'a Lease,
}
impl<'a> ProfileGuard<'a> {
    pub fn acquire(
        p: &'a Policy,
        lease: Option<&'a Lease>,
        anchor: &Checkpoint<'_>,
    ) -> Result<Option<Self>> {
        let (head, lease) = match (&p.sftp, lease) {
            (None, None) => return Ok(None),
            (Some(h), Some(l)) => (h, l),
            _ => return Err(Error::Authentication),
        };
        let dir = &head.directory;
        check(
            head.hash == lease.head
                && hash(&lease.owner)
                && dir.canonicalize()? == *dir
                && dir.is_dir(),
        )?;
        for other in [anchor.path, anchor.root, anchor.witness] {
            let path = other.canonicalize()?;
            check(!path.starts_with(dir) && !dir.starts_with(path))?;
        }
        fs::create_dir(dir.join(".walletvault-head.lock"))?;
        let guard = Self { head, lease };
        guard.verify()?;
        Ok(Some(guard))
    }
    pub fn verify(&self) -> Result<()> {
        let read = |name: &str, limit| {
            let path = self.head.directory.join(name);
            check(path.symlink_metadata()?.is_file())?;
            crate::storage::bounded_read(&path, limit)
        };
        let lease = read("session.lock", 32)?;
        check(lease.len() == 32 && digest(&lease) == self.lease.owner)?;
        let current = read("current.wvs", 64 * 1024 * 1024)?;
        check(!current.is_empty() && digest(&current) == self.head.hash)
    }
}
impl Drop for ProfileGuard<'_> {
    fn drop(&mut self) {
        let _ = fs::remove_dir(self.head.directory.join(".walletvault-head.lock"));
    }
}
