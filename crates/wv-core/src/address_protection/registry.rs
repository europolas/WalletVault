//! Single-writer registry on a separate Unix host. Only serve() is exposed
//! over a pinned, account-restricted SSH channel. No key or path from stdin.
//! Administrative policy changes share the writer lock with issuance.
use super::{
    ledger::{Anchor, Assignment, AttemptRegistry, Authority, Head, Live, State},
    Batch, Mode, PhoneSeal, Receipt,
};
use crate::{
    format::digest,
    storage::{atomic_create, atomic_replace, bounded_read},
    Error, Result,
};
use ed25519_dalek::{Signature, VerifyingKey};
use serde::{Deserialize, Serialize};
use std::{
    fs::{self, OpenOptions},
    os::unix::fs::PermissionsExt,
    path::Path,
    time::{SystemTime, UNIX_EPOCH},
};
use uuid::Uuid;
mod checkpoint;
use checkpoint::{Checkpoint, ProfileGuard};
const LIMIT: usize = 2 * 1024 * 1024;
#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Policy {
    pub version: u8,
    pub profile: Uuid,
    pub generation: Uuid,
    pub revision: u64,
    pub mode: Mode,
    pub phone: Option<String>,
    pub phone_key: Option<String>,
    pub recovery_key: String,
    pub expires: u64,
    pub enabled: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sftp: Option<ProfileHead>,
    // Set by the independent profile owner, never by an issuing client.
    pub batches: std::collections::BTreeMap<Uuid, Coverage>,
}
#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Coverage {
    pub commitment: String,
    pub archive: String,
}
#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct ProfileHead {
    // Configured by the operator on the registry host. Never accepted from a client.
    pub directory: std::path::PathBuf,
    pub hash: String,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Lease {
    pub head: String,
    pub owner: String,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Request {
    pub version: u8,
    pub profile: Uuid,
    pub generation: Uuid,
    pub revision: u64,
    pub batch: Uuid,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub nonce: Option<Uuid>,
    pub action: Action,
    pub lease: Option<Lease>,
}
#[derive(Serialize, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case", deny_unknown_fields)]
pub enum Action {
    Stage,
    Certify {
        receipt: Receipt,
        phone: Option<PhoneSeal>,
    },
    Issue {
        request: Uuid,
        plan: String,
    },
    Claim {
        assignment: Assignment,
        tx: String,
        nonce: Uuid,
        sequence: Option<String>,
        previous: Vec<String>,
    },
    ResumeMove {
        request: Uuid,
        previous: Vec<String>,
    },
    Record {
        request: Uuid,
        state: State,
        tx: Option<String>,
    },
    Status {
        request: Uuid,
    },
    Inventory,
}
fn check(ok: bool) -> Result<()> {
    if ok {
        Ok(())
    } else {
        Err(Error::Authentication)
    }
}
fn now() -> Result<u64> {
    Ok(SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| Error::Authentication)?
        .as_secs())
}
fn file(path: &Path, limit: usize) -> Result<Vec<u8>> {
    let meta = path.symlink_metadata()?;
    check(meta.is_file() && meta.permissions().mode() & 0o022 == 0)?;
    bounded_read(path, limit)
}
fn key(text: &str) -> Result<VerifyingKey> {
    let bytes = hex::decode(text).map_err(|_| Error::Authentication)?;
    let v = VerifyingKey::from_bytes(&bytes.try_into().map_err(|_| Error::Authentication)?)
        .map_err(|_| Error::Authentication)?;
    check(!v.is_weak() && hash(text))?;
    Ok(v)
}
fn hash(s: &str) -> bool {
    s.len() == 64
        && s.bytes()
            .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
}
fn lock(root: &Path, witness: &Path) -> Result<fs::File> {
    let a = root.canonicalize()?;
    let b = witness.canonicalize()?;
    check(!a.starts_with(&b) && !b.starts_with(&a))?;
    let m = witness.symlink_metadata()?;
    check(witness.is_absolute() && m.is_dir() && m.permissions().mode() & 0o077 == 0)?;
    let m = root.symlink_metadata()?;
    check(root.is_absolute() && m.is_dir() && m.permissions().mode() & 0o077 == 0)?;
    let lock = OpenOptions::new()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(witness.join("writer.lock"))?;
    fs2::FileExt::lock_exclusive(&lock)?;
    Ok(lock)
}
impl Policy {
    fn pins(&self) -> Result<String> {
        super::ledger::pins(
            key(&self.recovery_key)?,
            self.phone_key.as_deref().map(key).transpose()?,
        )
    }

    fn validate(&self) -> Result<()> {
        check(
            self.version == 2
                && !self.profile.is_nil()
                && !self.generation.is_nil()
                && self.revision > 0
                && self.batches.len() <= crate::format::MAX_KEYS,
        )?;
        if let Some(head) = &self.sftp {
            check(head.directory.is_absolute() && hash(&head.hash))?;
        }
        let verifier = key(&self.recovery_key)?;
        match (&self.mode, &self.phone, &self.phone_key) {
            (Mode::Standard, None, None) => (),
            (Mode::Maximum, Some(id), Some(s)) if hash(id) && key(s)? != verifier => (),
            _ => return Err(Error::Authentication),
        }
        for (id, c) in &self.batches {
            check(!id.is_nil() && hash(&c.commitment) && hash(&c.archive))?;
        }
        Ok(())
    }
    fn read(root: &Path, witness: &Path) -> Result<Self> {
        let p: Self = serde_json::from_slice(&file(&root.join("policy"), LIMIT)?)?;
        p.validate()?;
        // Never re-enable an old policy after interrupted admin publication.
        check(
            file(&witness.join("policy.rev"), 128)? == digest(&serde_json::to_vec(&p)?).as_bytes(),
        )?;
        Ok(p)
    }
}
/// Operator-only provisioning. Never expose this path to a profile client.
pub fn provision(root: &Path, witness: &Path, checkpoint: &Path, policy: &Policy) -> Result<()> {
    let _guard = lock(root, witness)?;
    policy.validate()?;
    let anchor = Checkpoint::open(checkpoint, root, witness)?;
    anchor.require_empty()?;
    check(!witness.join("policy.rev").try_exists()? && !root.join("policy").try_exists()?)?;
    fs::create_dir(witness.join("history"))?;
    fs::create_dir(witness.join("generations"))?;
    atomic_create(
        &witness
            .join("generations")
            .join(policy.generation.to_string()),
        b"1",
    )?;
    let data = serde_json::to_vec(policy)?;
    atomic_create(&root.join("policy"), &data)?;
    atomic_create(&witness.join("policy.rev"), digest(&data).as_bytes())?;
    atomic_create(&witness.join("tip"), b"0")?;
    anchor.publish(policy, None)
}
/// A protection epoch or pin change requires an explicit freeze. The old
/// history stays present so no prior member can accidentally re-enter service.
pub fn update(root: &Path, witness: &Path, checkpoint: &Path, policy: &Policy) -> Result<()> {
    let _guard = lock(root, witness)?;
    let old = Policy::read(root, witness)?;
    let anchor = Checkpoint::open(checkpoint, root, witness)?;
    let epoch = anchor.verify(&old)?;
    anchor.check_rotation(&old, policy)?;
    policy.validate()?;
    check(old.profile == policy.profile && policy.revision > old.revision)?;
    let changed = old.generation != policy.generation
        || old.phone_key != policy.phone_key
        || old.phone != policy.phone
        || old.recovery_key != policy.recovery_key
        || old.mode != policy.mode
        || old.sftp.as_ref().map(|s| &s.directory) != policy.sftp.as_ref().map(|s| &s.directory);
    check(
        !changed
            || (!policy.enabled
                && policy.generation != old.generation
                && policy.batches.is_empty()),
    )?;
    if changed {
        // Preserve every used member across a phone or recovery-verifier replacement.
        // Changes are published while holding the same external lock as issue().
        // Any partial update leaves the head inconsistent or the policy disabled.
        let empty = Coverage {
            commitment: String::new(),
            archive: String::new(),
        };
        let temp = tempfile::tempdir_in(root)?;
        let journal = Journal {
            root,
            witness,
            cache: temp.path(),
            policy: &old,
            coverage: &empty,
        };
        journal.restore()?;
        let head = journal.head(old.profile)?;
        let next = if let Some(h) = head {
            let bytes = file(&temp.path().join(old.profile.to_string()), LIMIT)?;
            let updated =
                super::ledger::rebind_pins(&bytes, &h, old.profile, &old.pins()?, policy.pins()?)?;
            Some((
                h.revision.checked_add(1).ok_or(Error::Authentication)?,
                updated,
            ))
        } else {
            None
        };
        // A retired epoch must never be selectable again, even after a freeze.
        atomic_create(
            &witness
                .join("generations")
                .join(policy.generation.to_string()),
            b"1",
        )?;
        if let Some((revision, updated)) = next {
            atomic_create(
                &witness.join("history").join(revision.to_string()),
                digest(&updated).as_bytes(),
            )?;
            atomic_replace(&root.join(policy.profile.to_string()), &updated)?;
            atomic_replace(&witness.join("tip"), revision.to_string().as_bytes())?;
        }
    } else {
        // Replacing a proof requires a new batch, not a new archive hash under an old id.
        check(
            old.batches
                .iter()
                .all(|(id, c)| policy.batches.get(id) == Some(c)),
        )?;
    }
    let data = serde_json::to_vec(policy)?;
    atomic_replace(&witness.join("policy.rev"), digest(&data).as_bytes())?;
    atomic_replace(&root.join("policy"), &data)?;
    anchor.publish(policy, Some(epoch))
}
struct Journal<'a> {
    root: &'a Path,
    witness: &'a Path,
    cache: &'a Path,
    policy: &'a Policy,
    coverage: &'a Coverage,
}
impl Journal<'_> {
    fn archive(&self) -> Result<Vec<u8>> {
        let bytes = file(
            &self
                .root
                .join(format!("{}.wvbackup", self.coverage.archive)),
            crate::full_backup::MAX_FULL_ARCHIVE,
        )?;
        check(!bytes.is_empty() && digest(&bytes) == self.coverage.archive)?;
        Ok(bytes)
    }
    fn tip(&self) -> Result<u64> {
        let counter = serde_json::from_slice::<u64>(&file(&self.witness.join("tip"), 24)?)?;
        // A missing last entry, interrupted commit or a rollback must not
        // re-enable the previous allocation. Never infer an empty ledger.
        let mut count = 0u64;
        for entry in fs::read_dir(self.witness.join("history"))? {
            let entry = entry?;
            let n = entry
                .file_name()
                .to_str()
                .and_then(|s| s.parse::<u64>().ok())
                .ok_or(Error::Authentication)?;
            check(
                n != 0 && n <= counter && entry.file_name() == std::ffi::OsStr::new(&n.to_string()),
            )?;
            count += 1;
        }
        check(count == counter)?;
        Ok(counter)
    }
    fn restore(&self) -> Result<()> {
        let n = self.tip()?;
        let path = self.root.join(self.policy.profile.to_string());
        if n > 0 {
            let bytes = file(&path, LIMIT)?;
            check(
                file(&self.witness.join("history").join(n.to_string()), 64)?
                    == digest(&bytes).as_bytes(),
            )?;
            atomic_create(&self.cache.join(self.policy.profile.to_string()), &bytes)?;
        } else {
            check(!path.try_exists()?)?;
        }
        Ok(())
    }
}
impl Anchor for Journal<'_> {
    fn head(&self, profile: Uuid) -> Result<Option<Head>> {
        check(profile == self.policy.profile)?;
        let revision = self.tip()?;
        if revision == 0 {
            return Ok(None);
        }
        let bytes = file(&self.witness.join("history").join(revision.to_string()), 64)?;
        Ok(Some(Head {
            revision,
            digest: String::from_utf8(bytes).map_err(|_| Error::Authentication)?,
        }))
    }
    fn validate_read(&self, live: &Live, expected: &Head) -> Result<()> {
        self.archive()?;
        check(
            self.head(live.profile)?.as_ref() == Some(expected)
                && Policy::read(self.root, self.witness)? == *self.policy
                && now()? < self.policy.expires,
        )
    }
    fn commit(
        &self,
        profile: Uuid,
        expected: Option<&Head>,
        next: &Head,
        live: &Live,
    ) -> Result<()> {
        let p = Policy::read(self.root, self.witness)?;
        check(
            self.head(profile)?.as_ref() == expected
                && expected.map_or(0, |h| h.revision).checked_add(1) == Some(next.revision)
                && p == *self.policy
                && p.revision == live.revision
                && p.generation == live.generation
                && p.enabled,
        )?;
        self.archive()?;
        let bytes = file(&self.cache.join(profile.to_string()), LIMIT)?;
        check(digest(&bytes) == next.digest && now()? < p.expires)?;
        // Persist immutable witness before replacing the snapshot. No client
        // learns the result until the directory and tip have been synced.
        atomic_create(
            &self.witness.join("history").join(next.revision.to_string()),
            next.digest.as_bytes(),
        )?;
        atomic_replace(&self.root.join(profile.to_string()), &bytes)?;
        atomic_replace(
            &self.witness.join("tip"),
            next.revision.to_string().as_bytes(),
        )
    }
}
/// Operator-only consistency check. No challenge, issue, receipt or lease
/// transition is made. The output cannot be used as an allocation proof.
pub fn inspect(root: &Path, witness: &Path, checkpoint: &Path) -> Result<Vec<u8>> {
    let _guard = lock(root, witness)?;
    let p = Policy::read(root, witness)?;
    let anchor = Checkpoint::open(checkpoint, root, witness)?;
    let epoch = anchor.verify(&p)?;
    let temp = tempfile::tempdir_in(root)?;
    let empty = Coverage {
        commitment: String::new(),
        archive: String::new(),
    };
    let mut journal = Journal {
        root,
        witness,
        cache: temp.path(),
        policy: &p,
        coverage: &empty,
    };
    journal.restore()?;
    let tip = journal.tip()?;
    let mut archives = std::collections::BTreeSet::new();
    for (id, coverage) in &p.batches {
        read_batch(root, &p, *id, coverage)?;
        if archives.insert(&coverage.archive) {
            journal.coverage = coverage;
            journal.archive()?;
        }
    }
    Ok(serde_json::to_vec(&serde_json::json!({
        "version":p.version,"revision":p.revision,"checkpoint":epoch.serial,
        "journal":tip,"enabled":p.enabled,"expired":now()?>=p.expires,
        "batches":p.batches.len(),"archives":archives.len()
    }))?)
}
fn read_batch(root: &Path, p: &Policy, id: Uuid, coverage: &Coverage) -> Result<Batch> {
    let batch: Batch = serde_json::from_slice(&file(&root.join(format!("{id}.json")), LIMIT)?)?;
    check(
        batch.id == id
            && batch.commitment()? == coverage.commitment
            && batch.profile == p.profile
            && batch.generation == p.generation
            && batch.mode == p.mode
            && batch.phone == p.phone,
    )?;
    Ok(batch)
}
pub fn serve(root: &Path, witness: &Path, checkpoint: &Path, input: &[u8]) -> Result<Vec<u8>> {
    check(input.len() <= LIMIT)?;
    let req: Request = serde_json::from_slice(input)?;
    let _guard = lock(root, witness)?;
    let p = Policy::read(root, witness)?;
    let anchor = Checkpoint::open(checkpoint, root, witness)?;
    let epoch = anchor.verify(&p)?;
    let _profile = ProfileGuard::acquire(&p, req.lease.as_ref(), &anchor)?;
    let time = now()?;
    check(
        req.version == 2
            && req.nonce.is_none_or(|id| !id.is_nil())
            && req.profile == p.profile
            && req.revision == p.revision
            && req.generation == p.generation
            && p.enabled
            && time < p.expires,
    )?;
    let coverage = p.batches.get(&req.batch).ok_or(Error::Authentication)?;
    let batch = read_batch(root, &p, req.batch, coverage)?;
    let live = Live {
        profile: p.profile,
        generation: p.generation,
        revision: p.revision,
        mode: p.mode,
        phone: p.phone.clone(),
        now: time,
    };
    let temp = tempfile::tempdir_in(root)?;
    let journal = Journal {
        root,
        witness,
        cache: temp.path(),
        policy: &p,
        coverage,
    };
    journal.restore()?;
    let auth = Authority {
        directory: temp.path(),
        anchor: &journal,
        recovery_key: key(&p.recovery_key)?,
        phone_key: p.phone_key.as_deref().map(key).transpose()?,
    };
    use serde_json::json;
    let reply = match req.action {
        Action::Stage => json!(auth.stage(&live, batch, &journal.archive()?)?),
        Action::Certify { receipt, phone } => {
            let signature = phone
                .map(|s| {
                    check(Some(&s.key) == p.phone_key.as_ref())?;
                    Signature::from_slice(
                        &hex::decode(s.signature).map_err(|_| Error::Authentication)?,
                    )
                    .map_err(|_| Error::Authentication)
                })
                .transpose()?;
            check(receipt.challenge.archive == coverage.archive)?;
            auth.certify(&live, batch.id, &receipt, signature.as_ref())?;
            json!({"certified":true})
        }
        Action::Issue { request, plan } => {
            let issued = auth.issue(&live, &batch, &journal.archive()?, request, &plan)?;
            let m = batch
                .members
                .iter()
                .find(|m| m.address == issued.address())
                .ok_or(Error::Authentication)?;
            json!({"vault":m.vault,"key_revision":m.revision,"epoch":m.epoch,"wallet":batch.wallet,"mode":batch.mode,"address":issued.address(),"state":issued.state(),"request":request,"plan":plan,"purpose":batch.purpose,"network":batch.network})
        }
        Action::Claim {
            assignment,
            tx,
            nonce,
            sequence,
            previous,
        } => {
            check(
                !nonce.is_nil()
                    && assignment.batch == batch.id
                    && assignment.commitment == coverage.commitment,
            )?;
            match &sequence {
                None => {
                    check(previous.is_empty())?;
                    auth.claim(&live, &assignment, &tx)?;
                }
                Some(id) => auth.claim_step(&live, &assignment, id, &previous, &tx)?,
            }
            json!({"nonce":nonce,"assignment":assignment,"tx":tx,"sequence":sequence,"previous":previous,"state":State::Attempted})
        }
        Action::ResumeMove { request, previous } => {
            let item = auth.resume_move(&live, &batch, &journal.archive()?, request, &previous)?;
            let mut answer = json!({"assignment":item.assignment(),"previous":previous,"address":item.address(),"state":item.state()});
            if req.nonce.is_some() {
                answer["plan"] = json!(item.plan());
            }
            answer
        }
        Action::Record { request, state, tx } => {
            auth.record_batch(&live, Some(batch.id), request, state, tx.as_deref())?;
            if req.nonce.is_some() {
                json!({"recorded":true,"request":request,"state":state,"tx":tx})
            } else {
                json!({"recorded":true})
            }
        }
        Action::Status { request } => auth.inspect(&live, &batch, Some(request))?,
        Action::Inventory => auth.inspect(&live, &batch, None)?,
    };
    anchor.publish(&p, Some(epoch))?;
    if let Some(guard) = &_profile {
        guard.verify()?;
    }
    let mut envelope = json!({"version":2,"profile":p.profile,"generation":p.generation,
        "revision":p.revision,"batch":req.batch,"commitment":coverage.commitment,"result":reply});
    if let Some(nonce) = req.nonce {
        envelope["nonce"] = json!(nonce);
    }
    Ok(serde_json::to_vec(&envelope)?)
}

#[cfg(test)]
pub(super) fn with_test_registry(
    batch: &Batch,
    archive: &[u8],
    verifier: &ed25519_dalek::SigningKey,
    phone: Option<String>,
    audit: impl FnOnce(&super::Challenge) -> super::CheckedBatch,
    verify: impl FnOnce(&dyn Fn(&[u8]) -> Result<Vec<u8>>),
) {
    use serde_json::Value;
    let host = tempfile::tempdir().unwrap();
    let root = host.path();
    fs::set_permissions(root, fs::Permissions::from_mode(0o700)).unwrap();
    let coverage = Coverage {
        commitment: batch.commitment().unwrap(),
        archive: digest(archive),
    };
    atomic_create(
        &root.join(format!("{}.json", batch.id)),
        &serde_json::to_vec(batch).unwrap(),
    )
    .unwrap();
    atomic_create(
        &root.join(format!("{}.wvbackup", coverage.archive)),
        archive,
    )
    .unwrap();
    let p = Policy {
        version: 2,
        profile: batch.profile,
        generation: batch.generation,
        revision: 1,
        mode: batch.mode,
        phone: batch.phone.clone(),
        phone_key: phone,
        recovery_key: hex::encode(verifier.verifying_key().to_bytes()),
        expires: now().unwrap() + 600,
        enabled: true,
        sftp: None,
        batches: [(batch.id, coverage)].into_iter().collect(),
    };
    let external = tempfile::tempdir().unwrap();
    let witness = external.path();
    fs::set_permissions(witness, fs::Permissions::from_mode(0o700)).unwrap();
    let independent = tempfile::tempdir().unwrap();
    let checkpoint = independent.path();
    fs::set_permissions(checkpoint, fs::Permissions::from_mode(0o700)).unwrap();
    provision(root, witness, checkpoint, &p).unwrap();
    let run = |action| -> Result<Value> {
        let req = Request {
            version: 2,
            profile: p.profile,
            generation: p.generation,
            revision: p.revision,
            batch: batch.id,
            nonce: None,
            action,
            lease: None,
        };
        let reply: Value = serde_json::from_slice(&serve(
            root,
            witness,
            checkpoint,
            &serde_json::to_vec(&req)?,
        )?)?;
        Ok(reply["result"].clone())
    };
    let challenge = run(Action::Stage).unwrap();
    assert_eq!(run(Action::Stage).unwrap(), challenge);
    let q = serde_json::from_value(challenge).unwrap();
    assert!(run(Action::Issue {
        request: Uuid::new_v4(),
        plan: digest(b"exact request")
    })
    .is_err());
    let proof = audit(&q);
    let certify = || Action::Certify {
        receipt: proof.attest(&q, verifier).unwrap(),
        phone: proof.phone_seal().cloned(),
    };
    run(certify()).unwrap();
    assert!(run(certify()).is_err());
    verify(&|input| serve(root, witness, checkpoint, input));
}

#[cfg(test)]
pub(crate) fn exercise(
    batch: &Batch,
    archive: &[u8],
    verifier: &ed25519_dalek::SigningKey,
    phone: Option<String>,
    audit: impl FnOnce(&super::Challenge) -> super::CheckedBatch,
) {
    with_test_registry(batch, archive, verifier, phone, audit, |exchange| {
        let run = |action| -> Result<serde_json::Value> {
            let req = Request {
                version: 2,
                profile: batch.profile,
                generation: batch.generation,
                revision: 1,
                batch: batch.id,
                nonce: None,
                action,
                lease: None,
            };
            let reply: serde_json::Value =
                serde_json::from_slice(&exchange(&serde_json::to_vec(&req)?)?)?;
            Ok(reply["result"].clone())
        };
        let request = Uuid::new_v4();
        let issue = || Action::Issue {
            request,
            plan: digest(b"exact request"),
        };
        let result = run(issue()).unwrap();
        assert_eq!(result["address"], batch.members[0].address);
        assert_eq!(result, run(issue()).unwrap());
        assert_eq!(run(Action::Inventory).unwrap()["used"], 1);
        let live = Live {
            profile: batch.profile,
            generation: batch.generation,
            revision: 1,
            mode: batch.mode,
            phone: batch.phone.clone(),
            now: now().unwrap(),
        };
        let assigned = Assignment {
            profile: live.profile,
            generation: live.generation,
            batch: batch.id,
            request,
            member: batch.members[0].vault,
            commitment: batch.commitment().unwrap(),
        };
        let tx = digest(b"unique tx");
        let sequence = digest(b"sequence");
        let delivery = std::cell::RefCell::new(Vec::new());
        let remote = super::remote::RemoteAttempts {
            lease: None,
            exchange: |input: &[u8]| {
                let response = exchange(input)?;
                delivery.replace(response.clone());
                Ok(response)
            },
        };
        let issued = remote
            .issue(&live, batch, request, &digest(b"exact request"))
            .unwrap();
        assert!(issued.assignment() == &assigned);
        let replay = super::remote::RemoteAttempts {
            lease: None,
            exchange: |_: &[u8]| Ok(delivery.borrow().clone()),
        };
        assert!(replay
            .issue(&live, batch, request, &digest(b"exact request"))
            .is_err());
        let substitutions = super::remote::RemoteAttempts {
            lease: None,
            exchange: |input: &[u8]| {
                let mut reply: serde_json::Value = serde_json::from_slice(&exchange(input)?)?;
                reply["result"]["address"] = serde_json::json!("different address");
                Ok(serde_json::to_vec(&reply)?)
            },
        };
        assert!(substitutions
            .issue(&live, batch, request, &digest(b"exact request"))
            .is_err());
        let attempt = |client: &dyn AttemptRegistry| match batch.network {
            crate::format::Network::Bitcoin => client.claim(&live, &assigned, &tx),
            _ => client.claim_step(&live, &assigned, &sequence, &[], &tx),
        };
        if batch.purpose == super::Purpose::Receive {
            assert!(attempt(&remote).is_err());
        } else {
            attempt(&remote).unwrap();
            assert!(attempt(&remote).is_err());
            let stale = super::remote::RemoteAttempts {
                lease: None,
                exchange: |_: &[u8]| Ok(delivery.borrow().clone()),
            };
            assert!(attempt(&stale).is_err());
            assert_eq!(run(Action::Status { request }).unwrap()["tx"], tx);
        }
    });
}
