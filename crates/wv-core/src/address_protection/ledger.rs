//! Issuance is an operation on an independent authority, never on a restored
//! profile. A local file is only a cache. No production trust anchor is implied.
use super::{Batch, Challenge, Mode, Purpose, Receipt};
use crate::{
    format::{digest, Network, MAX_KEYS},
    storage::{atomic_replace, bounded_read},
    Error, Result,
};
use ed25519_dalek::{Signature, VerifyingKey};
use serde::{Deserialize, Serialize};
use std::{collections::BTreeMap, fs::OpenOptions, path::Path};
use uuid::Uuid;

const LIMIT: usize = 2 * 1024 * 1024;
const PROFILE_LIMIT: usize = 32 * 1024 * 1024;
pub fn capacity(
    keys: usize,
    profile: usize,
    archive: usize,
    profile_cost: usize,
    archive_cost: usize,
) -> Result<usize> {
    if profile_cost == 0 || archive_cost == 0 {
        return Err(Error::Authentication);
    }
    Ok(MAX_KEYS
        .saturating_sub(keys)
        .min(PROFILE_LIMIT.saturating_sub(profile) / profile_cost)
        .min(crate::full_backup::MAX_FULL_ARCHIVE.saturating_sub(archive) / archive_cost))
}

#[derive(Clone, PartialEq, Eq)]
pub struct Head {
    pub revision: u64,
    pub digest: String,
}

/// Both methods must be linearizable, authenticated and outside any backup.
/// A successful CAS must include the working profile revision check (including
/// SFTP), generation, and availability of the independently stored archive.
/// None is valid only on initial provisioning. Never reset on error or restore.
pub trait Anchor: Sync {
    fn head(&self, profile: Uuid) -> Result<Option<Head>>;
    fn validate_read(&self, live: &Live, expected: &Head) -> Result<()> {
        require(self.head(live.profile)?.as_ref() == Some(expected))
    }
    fn commit(
        &self,
        profile: Uuid,
        expected: Option<&Head>,
        next: &Head,
        live: &Live,
    ) -> Result<()>;
}
pub struct Live {
    pub profile: Uuid,
    pub generation: Uuid,
    pub revision: u64,
    pub mode: Mode,
    pub phone: Option<String>,
    pub now: u64,
}
pub struct Authority<'a> {
    pub directory: &'a Path,
    pub anchor: &'a dyn Anchor,
    pub recovery_key: VerifyingKey,
    pub phone_key: Option<VerifyingKey>,
}
#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub enum State {
    Issued,
    Attempted,
    Confirmed,
    NeedsReview,
    Retired,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Use {
    batch: Uuid,
    index: usize,
    plan: String,
    state: State,
    tx: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    journey: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    earlier: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    disputed: Vec<String>,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Pool {
    batch: Batch,
    challenge: Challenge,
    ready: bool,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Book {
    version: u8,
    profile: Uuid,
    serial: u64,
    clock: u64,
    pins: String,
    batches: BTreeMap<Uuid, Pool>,
    requests: BTreeMap<Uuid, Use>,
}
#[derive(Serialize, Deserialize, Clone, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Assignment {
    pub profile: Uuid,
    pub generation: Uuid,
    pub batch: Uuid,
    pub request: Uuid,
    pub member: Uuid,
    pub commitment: String,
}
/// Only an authenticated, independent registry can commit an attempt.
/// Implementations must serialize against issuance and fail on repeat calls.
pub trait AttemptRegistry {
    fn claim(&self, live: &Live, assignment: &Assignment, tx: &str) -> Result<()>;
    fn claim_step(
        &self,
        live: &Live,
        assignment: &Assignment,
        sequence: &str,
        previous: &[String],
        tx: &str,
    ) -> Result<()>;
}

pub struct Allocation {
    assignment: Assignment,
    address: String,
    purpose: Purpose,
    network: Network,
    plan: String,
    state: State,
}
impl Allocation {
    #[cfg(all(unix, not(target_os = "android")))]
    pub(super) fn plan(&self) -> &str {
        &self.plan
    }
    pub(super) fn from_registry(
        batch: &Batch,
        request: Uuid,
        member: Uuid,
        plan: &str,
        state: State,
    ) -> Result<Self> {
        require(
            !request.is_nil() && hex_id(plan) && matches!(state, State::Issued | State::Confirmed),
        )?;
        let m = batch
            .members
            .iter()
            .find(|m| m.vault == member)
            .ok_or(Error::Authentication)?;
        Ok(Self {
            assignment: Assignment {
                profile: batch.profile,
                generation: batch.generation,
                batch: batch.id,
                request,
                member,
                commitment: batch.commitment()?,
            },
            address: m.address.clone(),
            purpose: batch.purpose,
            network: batch.network.clone(),
            plan: plan.to_owned(),
            state,
        })
    }
    pub fn assignment(&self) -> &Assignment {
        &self.assignment
    }
    pub fn address(&self) -> &str {
        &self.address
    }
    pub fn state(&self) -> State {
        self.state
    }
    pub(super) fn continued(&self, n: &Network, root: &str) -> bool {
        matches!(self.state, State::Confirmed | State::Issued)
            && self.network == *n
            && self.purpose == Purpose::Transfer
            && self.plan == root
    }
    pub fn matches(&self, n: &Network, p: Purpose, plan: &str) -> bool {
        self.state == State::Issued && &self.network == n && self.purpose == p && self.plan == plan
    }
}
fn require(ok: bool) -> Result<()> {
    if ok {
        Ok(())
    } else {
        Err(Error::Authentication)
    }
}
pub(super) fn check_batch(b: &Batch, live: &Live) -> Result<()> {
    b.validate()?;
    require(
        b.profile == live.profile
            && b.generation == live.generation
            && b.mode == live.mode
            && b.phone == live.phone
            && b.purpose != Purpose::Audit,
    )
}
pub(super) fn hex_id(id: &str) -> bool {
    id.len() == 64
        && id
            .bytes()
            .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
}
pub fn phone_confirmation(challenge: &Challenge) -> Result<Vec<u8>> {
    Ok(serde_json::to_vec(&(
        "WalletVault/ReservePhone/1",
        challenge,
    ))?)
}
#[cfg(all(unix, not(target_os = "android")))]
pub(super) fn rebind_pins(
    bytes: &[u8],
    head: &Head,
    profile: Uuid,
    old: &str,
    new: String,
) -> Result<Vec<u8>> {
    let mut book: Book = serde_json::from_slice(bytes)?;
    require(
        book.version == 1
            && book.profile == profile
            && book.serial == head.revision
            && book.pins == old
            && digest(bytes) == head.digest,
    )?;
    book.pins = new;
    book.serial = book.serial.checked_add(1).ok_or(Error::Authentication)?;
    serde_json::to_vec(&book).map_err(Into::into)
}
pub(super) fn pins(recovery: VerifyingKey, phone: Option<VerifyingKey>) -> Result<String> {
    Ok(digest(&serde_json::to_vec(&(
        recovery.to_bytes(),
        phone.map(|k| k.to_bytes()),
    ))?))
}
impl Authority<'_> {
    fn transact<T>(&self, live: &Live, op: impl FnOnce(&mut Book) -> Result<T>) -> Result<T> {
        require(
            !live.profile.is_nil()
                && !live.generation.is_nil()
                && live.revision > 0
                && live.now > 0,
        )?;
        let pins = pins(self.recovery_key, self.phone_key)?;
        let lock = OpenOptions::new()
            .create(true)
            .truncate(false)
            .read(true)
            .write(true)
            .open(self.directory.join("authority.lock"))?;
        fs2::FileExt::lock_exclusive(&lock)?;
        let name = self.directory.join(live.profile.to_string());
        let head = self.anchor.head(live.profile)?;
        let mut book = if let Some(h) = &head {
            let bytes = bounded_read(&name, LIMIT)?;
            require(digest(&bytes) == h.digest)?;
            let book: Book = serde_json::from_slice(&bytes)?;
            require(
                book.version == 1
                    && book.profile == live.profile
                    && book.serial == h.revision
                    && book.pins == pins
                    && live.now >= book.clock,
            )?;
            book
        } else {
            require(!name.try_exists()?)?;
            Book {
                version: 1,
                profile: live.profile,
                serial: 0,
                clock: 0,
                pins,
                batches: BTreeMap::new(),
                requests: BTreeMap::new(),
            }
        };
        let previous = serde_json::to_vec(&book)?;
        let result = op(&mut book)?;
        // Read-only inventory and retries must also check live state, but
        // should not consume a new revision or grow the journal.
        if head.is_some() && previous == serde_json::to_vec(&book)? {
            self.anchor
                .validate_read(live, head.as_ref().ok_or(Error::Authentication)?)?;
            return Ok(result);
        }
        book.serial = book.serial.checked_add(1).ok_or(Error::Authentication)?;
        book.clock = live.now;
        let bytes = serde_json::to_vec(&book)?;
        require(bytes.len() <= LIMIT)?;
        let next = Head {
            revision: book.serial,
            digest: digest(&bytes),
        };
        // A crash between writes or a conflicting CAS strands this copy.
        // Never expose the address, restore the old file or retry a spend here.
        atomic_replace(&name, &bytes)?;
        self.anchor
            .commit(live.profile, head.as_ref(), &next, live)?;
        Ok(result)
    }
    pub fn stage(&self, live: &Live, batch: Batch, archive: &[u8]) -> Result<Challenge> {
        check_batch(&batch, live)?;
        self.transact(live, |book| {
            if let Some(old) = book.batches.get_mut(&batch.id) {
                require(
                    !old.ready && old.batch == batch && old.challenge.archive == digest(archive),
                )?;
                if live.now.saturating_sub(old.challenge.issued) >= 600 {
                    old.challenge = Challenge::new(&batch, archive, live.now)?;
                }
                return Ok(old.challenge.clone());
            }
            let mut size = batch.members.len();
            for pool in book.batches.values() {
                size += pool.batch.members.len();
                for m in &pool.batch.members {
                    require(!batch.members.iter().any(|n| {
                        n.vault == m.vault || n.address.eq_ignore_ascii_case(&m.address)
                    }))?;
                }
            }
            require(size <= MAX_KEYS)?;
            let challenge = Challenge::new(&batch, archive, live.now)?;
            book.batches.insert(
                batch.id,
                Pool {
                    batch,
                    challenge: challenge.clone(),
                    ready: false,
                },
            );
            Ok(challenge)
        })
    }
    pub fn certify(
        &self,
        live: &Live,
        id: Uuid,
        receipt: &Receipt,
        phone: Option<&Signature>,
    ) -> Result<()> {
        self.transact(live, |book| {
            let pool = book.batches.get_mut(&id).ok_or(Error::Authentication)?;
            check_batch(&pool.batch, live)?;
            require(!pool.ready && pool.challenge.batch == pool.batch.commitment()?)?;
            receipt.verify(&self.recovery_key, &pool.challenge, live.now)?;
            if pool.batch.mode == Mode::Maximum {
                let key = self.phone_key.ok_or(Error::Authentication)?;
                require(key != self.recovery_key)?;
                key.verify_strict(
                    &phone_confirmation(&pool.challenge)?,
                    phone.ok_or(Error::Authentication)?,
                )
                .map_err(|_| Error::Authentication)?;
            } else {
                require(phone.is_none())?;
            }
            pool.ready = true;
            Ok(())
        })
    }
    pub fn issue(
        &self,
        live: &Live,
        batch: &Batch,
        archive: &[u8],
        request: Uuid,
        plan: &str,
    ) -> Result<Allocation> {
        check_batch(batch, live)?;
        require(
            !request.is_nil()
                && hex_id(plan)
                && archive.len() <= crate::full_backup::MAX_FULL_ARCHIVE,
        )?;
        self.transact(live, |book| {
            let pool = book.batches.get(&batch.id).ok_or(Error::Authentication)?;
            require(
                pool.ready && pool.batch == *batch && pool.challenge.archive == digest(archive),
            )?;
            if !book.requests.contains_key(&request) {
                let index = (0..batch.members.len())
                    .find(|i| {
                        !book
                            .requests
                            .values()
                            .any(|v| v.batch == batch.id && v.index == *i)
                    })
                    .ok_or(Error::Invalid("No verified addresses available"))?;
                book.requests.insert(
                    request,
                    Use {
                        batch: batch.id,
                        index,
                        plan: plan.into(),
                        state: State::Issued,
                        tx: None,
                        journey: None,
                        earlier: Vec::new(),
                        disputed: Vec::new(),
                    },
                );
            }
            let entry = book.requests.get(&request).ok_or(Error::Authentication)?;
            require(entry.batch == batch.id && entry.plan == plan && entry.state == State::Issued)?;
            let m = batch
                .members
                .get(entry.index)
                .ok_or(Error::Authentication)?;
            Allocation::from_registry(batch, request, m.vault, &entry.plan, entry.state)
        })
    }
    #[cfg(all(unix, not(target_os = "android")))]
    pub(super) fn inspect(
        &self,
        live: &Live,
        batch: &Batch,
        request: Option<Uuid>,
    ) -> Result<serde_json::Value> {
        check_batch(batch, live)?;
        self.transact(live,|book|{
            let pool=book.batches.get(&batch.id).ok_or(Error::Authentication)?;
            require(pool.batch==*batch)?;
            if let Some(id)=request{
                let item=book.requests.get(&id).ok_or(Error::Authentication)?;
                require(item.batch==batch.id)?;
                let state=if item.disputed.is_empty(){item.state}else{State::NeedsReview};
                let member=batch.members.get(item.index).ok_or(Error::Authentication)?;
                return Ok(serde_json::json!({"vault":member.vault,"key_revision":member.revision,"epoch":member.epoch,"address":member.address,"request":id,"state":state,"plan":item.plan,"tx":item.tx,"earlier":item.earlier,"disputed":item.disputed,"sequence":item.journey}));
            }
            let used=book.requests.values().filter(|v|v.batch==batch.id).count();
            let requests:Vec<_>=book.requests.iter().filter(|(_,r)|r.batch==batch.id && r.state==State::Issued)
                .map(|(id,r)|(*id,r.index)).collect();
            let available=batch.members.len().checked_sub(used).ok_or(Error::Authentication)?;
            Ok(serde_json::json!({"requests":requests,"wallet":batch.wallet,"mode":batch.mode,"certified":pool.ready,"used":used,"ready":if pool.ready{available}else{0},"count":batch.members.len(),"purpose":batch.purpose,"network":batch.network}))
        })
    }
}
impl AttemptRegistry for Authority<'_> {
    /// Bind an attempted spend to the exact approved member before returning
    /// control to a sender. A lost acknowledgement must be reconciled via
    /// status, never by granting the same attempt twice.
    fn claim(&self, live: &Live, assignment: &Assignment, tx: &str) -> Result<()> {
        require(live.profile == assignment.profile && live.generation == assignment.generation)?;
        self.transition(
            live,
            Some(assignment.batch),
            assignment.request,
            State::Attempted,
            Some(tx),
            Some(assignment),
        )
    }
    /// One certified destination can serve several assets *only* within the
    /// same approved sequence. Never issue it again. Each prior transfer has
    /// to be confirmed and the entire ordered prefix must match on restart.
    fn claim_step(
        &self,
        live: &Live,
        a: &Assignment,
        sequence: &str,
        previous: &[String],
        tx: &str,
    ) -> Result<()> {
        require(
            live.profile == a.profile
                && live.generation == a.generation
                && hex_id(sequence)
                && hex_id(tx)
                && previous.len() < 3,
        )?;
        self.transact(live, |book| {
            require(
                !book
                    .requests
                    .values()
                    .any(|r| r.tx.as_deref() == Some(tx) || r.earlier.iter().any(|p| p == tx)),
            )?;
            let entry = book
                .requests
                .get_mut(&a.request)
                .ok_or(Error::Authentication)?;
            let pool = book.batches.get(&a.batch).ok_or(Error::Authentication)?;
            check_batch(&pool.batch, live)?;
            require(
                entry.batch == a.batch
                    && pool.ready
                    && pool.batch.purpose == Purpose::Transfer
                    && matches!(
                        pool.batch.network,
                        Network::Ethereum | Network::Base | Network::Arbitrum | Network::Tron
                    )
                    && (previous.len() < 2
                        || matches!(pool.batch.network, Network::Ethereum | Network::Tron))
                    && pool.batch.commitment()? == a.commitment
                    && pool
                        .batch
                        .members
                        .get(entry.index)
                        .is_some_and(|m| m.vault == a.member),
            )?;
            if let Some((last, prior)) = previous.split_last() {
                require(
                    entry.state == State::Confirmed
                        && entry.disputed.is_empty()
                        && entry.journey.as_deref() == Some(sequence)
                        && entry.earlier == prior
                        && entry.tx.as_ref() == Some(last),
                )?;
                entry.earlier.push(last.clone());
            } else {
                require(
                    entry.state == State::Issued
                        && entry.journey.is_none()
                        && entry.tx.is_none()
                        && entry.earlier.is_empty(),
                )?;
                entry.journey = Some(sequence.to_owned());
            }
            entry.tx = Some(tx.to_owned());
            entry.state = State::Attempted;
            Ok(())
        })
    }
}
impl Authority<'_> {
    /// Reconstruct the original allocation without returning the member to
    /// the free pool. claim_step rechecks this state under an exclusive lock.
    pub fn resume_move(
        &self,
        live: &Live,
        batch: &Batch,
        archive: &[u8],
        request: Uuid,
        previous: &[String],
    ) -> Result<Allocation> {
        check_batch(batch, live)?;
        let (last, prior) = previous.split_last().ok_or(Error::Authentication)?;
        require(
            batch.purpose == Purpose::Transfer
                && previous.len() < 3
                && archive.len() <= crate::full_backup::MAX_FULL_ARCHIVE,
        )?;
        self.transact(live, |book| {
            let pool = book.batches.get(&batch.id).ok_or(Error::Authentication)?;
            let entry = book.requests.get(&request).ok_or(Error::Authentication)?;
            require(
                pool.ready
                    && pool.batch == *batch
                    && pool.challenge.archive == digest(archive)
                    && entry.batch == batch.id
                    && entry.state == State::Confirmed
                    && entry.disputed.is_empty()
                    && entry.journey.is_some()
                    && entry.tx.as_ref() == Some(last)
                    && entry.earlier == prior,
            )?;
            let member = batch
                .members
                .get(entry.index)
                .ok_or(Error::Authentication)?;
            Allocation::from_registry(batch, request, member.vault, &entry.plan, entry.state)
        })
    }

    pub fn record(&self, live: &Live, request: Uuid, state: State, tx: Option<&str>) -> Result<()> {
        self.record_batch(live, None, request, state, tx)
    }
    pub(super) fn record_batch(
        &self,
        live: &Live,
        batch: Option<Uuid>,
        request: Uuid,
        state: State,
        tx: Option<&str>,
    ) -> Result<()> {
        self.transition(live, batch, request, state, tx, None)
    }
    fn transition(
        &self,
        live: &Live,
        batch: Option<Uuid>,
        request: Uuid,
        state: State,
        tx: Option<&str>,
        claim: Option<&Assignment>,
    ) -> Result<()> {
        self.transact(live, |book| {
            if let Some(id) = tx {
                require(!book.requests.iter().any(|(k, r)| {
                    *k != request
                        && (r.tx.as_deref() == Some(id) || r.earlier.iter().any(|t| t == id))
                }))?;
            }
            let entry = book
                .requests
                .get_mut(&request)
                .ok_or(Error::Authentication)?;
            require(batch.is_none_or(|b| b == entry.batch))?;
            let pool = book
                .batches
                .get(&entry.batch)
                .ok_or(Error::Authentication)?;
            check_batch(&pool.batch, live)?;
            if let Some(expected) = claim {
                require(
                    pool.batch.network == Network::Bitcoin
                        && pool.batch.commitment()? == expected.commitment
                        && pool
                            .batch
                            .members
                            .get(entry.index)
                            .is_some_and(|m| m.vault == expected.member),
                )?;
            }
            require(
                pool.ready
                    && state != State::Issued
                    && (state != State::Attempted || claim.is_some())
                    && (pool.batch.purpose != Purpose::Receive || state == State::Retired),
            )?;
            // A reorg can affect the activation or a token after the next
            // attempt has already started. Do not lose that attempt or
            // accept a confirmation of the wrong transaction as resolution.
            if let Some(id) = tx.filter(|id| entry.earlier.iter().any(|prior| prior == id)) {
                require(entry.journey.is_some())?;
                match state {
                    State::NeedsReview => {
                        if !entry.disputed.iter().any(|p| p == id) {
                            entry.disputed.push(id.to_owned())
                        }
                    }
                    State::Confirmed => entry.disputed.retain(|p| p != id),
                    _ => return Err(Error::Authentication),
                }
                return Ok(());
            }
            if entry.state == state && entry.tx.as_deref() == tx && state != State::Attempted {
                return Ok(());
            }
            match (entry.state, state) {
                (State::Issued, State::Attempted) if tx.is_some_and(hex_id) => {
                    entry.tx = tx.map(str::to_owned)
                }
                (State::Attempted | State::NeedsReview, State::Confirmed)
                | (State::Confirmed | State::Attempted, State::NeedsReview)
                    if entry.tx.as_deref() == tx && tx.is_some() => {}
                (State::Issued, State::Retired) if tx.is_none() => (),
                _ => return Err(Error::Authentication),
            }
            entry.state = state;
            Ok(())
        })
    }
}

#[cfg(test)]
impl Allocation {
    pub(crate) fn fixture(address: String, plan: String) -> Self {
        Self {
            assignment: Assignment {
                profile: Uuid::new_v4(),
                generation: Uuid::new_v4(),
                batch: Uuid::new_v4(),
                request: Uuid::new_v4(),
                member: Uuid::new_v4(),
                commitment: digest(b"test"),
            },
            address,
            plan,
            state: State::Issued,
            purpose: Purpose::Change,
            network: Network::Bitcoin,
        }
    }
}

#[cfg(test)]
impl Allocation {
    pub(crate) fn transfer_fixture(address: String, network: Network, plan: String) -> Self {
        Self {
            assignment: Assignment {
                profile: Uuid::new_v4(),
                generation: Uuid::new_v4(),
                batch: Uuid::new_v4(),
                request: Uuid::new_v4(),
                member: Uuid::new_v4(),
                commitment: digest(b"test"),
            },
            address,
            plan,
            state: State::Issued,
            purpose: Purpose::Transfer,
            network,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::address_protection::{CheckedBatch, Member};
    use ed25519_dalek::{Signer, SigningKey};
    use std::sync::Mutex;
    #[derive(Default)]
    pub(super) struct External(Mutex<Option<Head>>);
    impl Anchor for External {
        fn head(&self, _: Uuid) -> Result<Option<Head>> {
            Ok(self.0.lock().unwrap().clone())
        }
        fn commit(&self, _: Uuid, expected: Option<&Head>, next: &Head, live: &Live) -> Result<()> {
            let mut h = self.0.lock().unwrap();
            require(live.revision == 1 && h.as_ref() == expected)?;
            *h = Some(next.clone());
            Ok(())
        }
    }
    pub(super) fn batch(n: usize) -> Batch {
        let members = (0..n)
            .map(|_| {
                let private = crate::phone::generate_private_key(&Network::Bitcoin).unwrap();
                Member {
                    vault: Uuid::new_v4(),
                    revision: 1,
                    epoch: 1,
                    address: crate::addresses::derive_address(&Network::Bitcoin, &private).unwrap(),
                }
            })
            .collect();
        Batch {
            version: 1,
            id: Uuid::new_v4(),
            profile: Uuid::new_v4(),
            wallet: Uuid::new_v4(),
            mode: Mode::Maximum,
            phone: Some("1".repeat(64)),
            generation: Uuid::new_v4(),
            network: Network::Bitcoin,
            purpose: Purpose::Receive,
            members,
        }
    }
    pub(super) fn live(b: &Batch) -> Live {
        Live {
            profile: b.profile,
            generation: b.generation,
            revision: 1,
            mode: b.mode,
            phone: b.phone.clone(),
            now: 1,
        }
    }
    pub(super) const COPY: &[u8] = b"checked synthetic file";
    #[test]
    fn preflight_never_rounds_up_or_erases_existing_keys() {
        assert_eq!(capacity(500, 0, 0, 1, 1).unwrap(), 12);
        assert_eq!(capacity(0, PROFILE_LIMIT - 7, 1, 4, 1).unwrap(), 1);
        assert_eq!(
            capacity(0, 1, crate::full_backup::MAX_FULL_ARCHIVE - 5, 1, 3).unwrap(),
            1
        );
        assert_eq!(capacity(600, 0, 0, 1, 1).unwrap(), 0);
        assert!(capacity(500, 0, 0, 0, 1).is_err());
    }
    #[test]
    fn independent_approval_parallel_issue_restart_rollback_and_reorg() {
        let dir = tempfile::tempdir().unwrap();
        let db = External::default();
        let mut b = batch(4);
        b.purpose = Purpose::Change;
        let mut l = live(&b);
        let vk = SigningKey::from_bytes(&[1; 32]);
        let pk = SigningKey::from_bytes(&[2; 32]);
        let open = || Authority {
            directory: dir.path(),
            anchor: &db,
            recovery_key: vk.verifying_key(),
            phone_key: Some(pk.verifying_key()),
        };
        let authority = open();
        let plan = digest(b"invoice");
        let req = Uuid::new_v4();
        let challenge = authority.stage(&l, b.clone(), COPY).unwrap();
        assert!(authority.issue(&l, &b, COPY, req, &plan).is_err());
        let signed = CheckedBatch::fixture(b.clone(), COPY)
            .attest(&challenge, &vk)
            .unwrap();
        assert!(authority.certify(&l, b.id, &signed, None).is_err());
        let msg = phone_confirmation(&challenge).unwrap();
        assert!(authority
            .certify(&l, b.id, &signed, Some(&vk.sign(&msg)))
            .is_err());
        authority
            .certify(&l, b.id, &signed, Some(&pk.sign(&msg)))
            .unwrap();
        assert!(authority
            .certify(&l, b.id, &signed, Some(&pk.sign(&msg)))
            .is_err());
        let path = dir.path().join(b.profile.to_string());
        let old = std::fs::read(&path).unwrap();
        assert!(authority
            .issue(&l, &b, b"different file", req, &plan)
            .is_err());
        let address = authority.issue(&l, &b, COPY, req, &plan).unwrap();
        let reopened = open();
        assert_eq!(
            address.address(),
            reopened.issue(&l, &b, COPY, req, &plan).unwrap().address()
        );
        assert!(authority
            .issue(&l, &b, COPY, req, &digest(b"wrong"))
            .is_err());
        l.generation = Uuid::new_v4();
        assert!(authority.issue(&l, &b, COPY, req, &plan).is_err());
        l.generation = b.generation;
        let tx = digest(b"transaction");
        let mut wrong = address.assignment().clone();
        wrong.member = Uuid::new_v4();
        assert!(authority.claim(&l, &wrong, &tx).is_err());
        assert!(authority.record(&l, req, State::Issued, None).is_err());
        assert!(authority
            .record(&l, req, State::Attempted, Some(&tx))
            .is_err());
        authority.claim(&l, address.assignment(), &tx).unwrap();
        assert!(reopened.claim(&l, address.assignment(), &tx).is_err());
        assert!(authority
            .record(&l, req, State::Attempted, Some(&tx))
            .is_err());
        assert!(authority.issue(&l, &b, COPY, req, &plan).is_err());
        authority
            .record(&l, req, State::Confirmed, Some(&tx))
            .unwrap();
        authority
            .record(&l, req, State::Confirmed, Some(&tx))
            .unwrap();
        authority
            .record(&l, req, State::NeedsReview, Some(&tx))
            .unwrap();
        assert!(authority
            .record(&l, req, State::Confirmed, Some(&plan))
            .is_err());
        let worker = || {
            open()
                .issue(&l, &b, COPY, Uuid::new_v4(), &plan)
                .ok()
                .map(|a| a.address)
        };
        let mut issued = std::thread::scope(|s| {
            let workers: Vec<_> = (0..12).map(|_| s.spawn(worker)).collect();
            workers
                .into_iter()
                .filter_map(|t| t.join().unwrap())
                .collect::<Vec<_>>()
        });
        assert_eq!(issued.len(), 3);
        issued.push(address.address);
        issued.sort();
        issued.dedup();
        assert_eq!(issued.len(), 4);
        atomic_replace(&path, &old).unwrap();
        assert!(worker().is_none());
        std::fs::remove_file(path).unwrap();
        assert!(authority.stage(&l, b, COPY).is_err());
    }
    #[test]
    fn revision_conflict_fails_closed_even_after_restart() {
        let dir = tempfile::tempdir().unwrap();
        let db = External::default();
        let mut b = batch(1);
        b.mode = Mode::Standard;
        b.phone = None;
        let mut l = live(&b);
        let key = SigningKey::from_bytes(&[3; 32]);
        let a = Authority {
            directory: dir.path(),
            anchor: &db,
            recovery_key: key.verifying_key(),
            phone_key: None,
        };
        b.purpose = Purpose::Audit;
        assert!(a.stage(&l, b.clone(), COPY).is_err());
        b.purpose = Purpose::Change;
        let q = a.stage(&l, b.clone(), COPY).unwrap();
        let receipt = CheckedBatch::fixture(b.clone(), COPY)
            .attest(&q, &key)
            .unwrap();
        a.certify(&l, b.id, &receipt, None).unwrap();
        let req = Uuid::new_v4();
        l.revision = 2;
        assert!(a.issue(&l, &b, COPY, req, &digest(COPY)).is_err());
        l.revision = 1;
        assert!(a.issue(&l, &b, COPY, req, &digest(COPY)).is_err());
    }
}

#[cfg(test)]
mod payments;
