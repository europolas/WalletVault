//! Persistent movement review, bound to the exact chain, amount, fee budget
//! and source. Quotes cannot authorize a signature or a network submission.
use super::movement::{Quote, Review, Role};
use crate::{
    format::{digest, Asset, Network, PublicRecord},
    transactions::{SignedTransfer, TransferPlan},
    Error, Result,
};
use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;
fn require(ok: bool) -> Result<()> {
    if ok {
        Ok(())
    } else {
        Err(Error::Authentication)
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Budget {
    pub currency: String,
    pub max_basis_points: u16,
    pub max_minor: u64,
}
impl Budget {
    /// Conservative integer prices in minor units. Caller rounds costs up
    /// and proceeds down before applying the same-currency cap.
    pub fn allows(&self, currency: &str, proceeds: u64, fee: u64, rate_at: u64, now: u64) -> bool {
        self.currency.len() == 3
            && self.currency.bytes().all(|c| c.is_ascii_uppercase())
            && currency == self.currency
            && proceeds != 0
            && fee != 0
            && self.max_basis_points <= 10000
            && rate_at > 0
            && now.checked_sub(rate_at).is_some_and(|age| age < 300)
            && fee <= self.max_minor
            && u128::from(fee) * 10000 <= u128::from(proceeds) * u128::from(self.max_basis_points)
    }
}
pub fn spending_shortfall(role: Role, balance: u128, amount: u128, fee: u128) -> Result<u128> {
    require(role == Role::Spending && amount > 0)?;
    Ok(amount
        .checked_add(fee)
        .ok_or(Error::Authentication)?
        .saturating_sub(balance))
}

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq, Debug)]
#[serde(deny_unknown_fields)]
pub enum Progress {
    Ready,
    Submitted,
    Confirmed,
    NeedsReview,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Step {
    asset: Asset,
    state: Progress,
    tx: Option<String>,
    approval: Option<String>,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Journey {
    version: u8,
    source: String,
    network: Network,
    origin: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    activation: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    destination: Option<Destination>,
    steps: Vec<Step>,
}
#[derive(Serialize, Deserialize, Clone, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
struct Destination {
    address: String,
    first: String,
    assignment: String,
    // Legacy journals retain their exact encoding and cannot select a new
    // destination just because the original request is missing.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    request: Option<uuid::Uuid>,
}

fn hex_id(id: &str) -> bool {
    id.len() == 64
        && id
            .bytes()
            .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
}
impl Journey {
    pub fn new(source: String, origin: String, assets: Vec<Asset>) -> Result<Self> {
        let network = assets.first().ok_or(Error::Authentication)?.network.clone();
        let data = Self {
            version: 1,
            source,
            network,
            origin,
            activation: None,
            destination: None,
            steps: assets
                .into_iter()
                .map(|asset| Step {
                    asset,
                    state: Progress::Ready,
                    tx: None,
                    approval: None,
                })
                .collect(),
        };
        data.validate()?;
        Ok(data)
    }
    /// Only add this step after checking that the destination is inactive.
    /// The caller must obtain an independent fresh quote after activation.
    pub fn with_activation(mut self, sun: u64) -> Result<Self> {
        require(
            self.network == Network::Tron
                && self.activation.is_none()
                && self.destination.is_none()
                && self.steps.iter().all(|s| s.state == Progress::Ready),
        )?;
        self.activation = Some(sun);
        self.steps.insert(
            0,
            Step {
                asset: Asset {
                    network: Network::Tron,
                    symbol: "TRX".into(),
                    decimals: 6,
                    contract: None,
                },
                state: Progress::Ready,
                tx: None,
                approval: None,
            },
        );
        self.validate()?;
        Ok(self)
    }
    /// Reopen only the assignment pinned in the encrypted journal. An older
    /// journal without a request ID still allows reconciliation, never reissue.
    pub fn resume_destination<F: Fn(&[u8]) -> Result<Vec<u8>>>(
        &self,
        client: &super::remote::RemoteAttempts<F>,
        live: &super::ledger::Live,
        batch: &super::Batch,
    ) -> Result<super::ledger::Allocation> {
        require(self.next()?.is_some() && self.network == batch.network)?;
        let d = self.destination.as_ref().ok_or(Error::Authentication)?;
        let request = d.request.ok_or(Error::Authentication)?;
        let current = client.resume_move(live, batch, request, &self.confirmed_prefix()?)?;
        require(
            current.address() == d.address
                && current.continued(&self.network, &d.first)
                && digest(&serde_json::to_vec(current.assignment())?) == d.assignment,
        )?;
        Ok(current)
    }

    pub fn confirmed_prefix(&self) -> Result<Vec<String>> {
        self.next()?;
        Ok(self.steps.iter().filter_map(|s| s.tx.clone()).collect())
    }
    fn validate(&self) -> Result<()> {
        crate::addresses::validate_address(&self.network, &self.source)?;
        require(
            self.version == 1
                && hex_id(&self.origin)
                && !self.steps.is_empty()
                && self.steps.len() <= 3,
        )?;
        require(self.destination.is_some() == self.steps[0].tx.is_some())?;
        if let Some(d) = &self.destination {
            crate::addresses::validate_address(&self.network, &d.address)?;
            require(
                hex_id(&d.first)
                    && d.request.is_none_or(|id| !id.is_nil())
                    && hex_id(&d.assignment)
                    && !d.address.eq_ignore_ascii_case(&self.source),
            )?;
        }
        if let Some(sun) = self.activation {
            require(
                self.network == Network::Tron
                    && sun > 0
                    && sun <= i64::MAX as u64
                    && self.steps.len() > 1
                    && self.steps[0].asset.contract.is_none()
                    && self.steps[1].asset.contract.is_some(),
            )?;
        }
        let native = match self.network {
            Network::Ethereum | Network::Base | Network::Arbitrum => ("ETH", 18),
            Network::Tron => ("TRX", 6),
            _ => return Err(Error::Authentication),
        };
        let allowed: Vec<Asset> =
            serde_json::from_str(include_str!("../../../../apps/windows/TokenAssets.json"))?;
        let mut tokens = BTreeSet::new();
        let mut ids = BTreeSet::from([self.origin.as_str()]);
        let mut approvals = BTreeSet::new();
        let mut submitted = false;
        let mut ready = false;
        for (i, s) in self.steps.iter().enumerate() {
            let activation = i == 0 && self.activation.is_some();
            require(
                s.asset.network == self.network
                    && (activation || tokens.insert(s.asset.contract.as_deref())),
            )?;
            if s.asset.contract.is_none() {
                require(
                    (activation || i + 1 == self.steps.len())
                        && (s.asset.symbol.as_str(), s.asset.decimals) == native,
                )?;
            } else {
                require(allowed.contains(&s.asset))?;
            }
            if s.state == Progress::Ready {
                require(s.approval.is_none() && s.tx.is_none())?;
                ready = true;
            } else {
                require(
                    !ready
                        && !submitted
                        && s.approval
                            .as_deref()
                            .is_some_and(|id| hex_id(id) && approvals.insert(id))
                        && s.tx.as_deref().is_some_and(|v| hex_id(v) && ids.insert(v)),
                )?;
                submitted = s.state == Progress::Submitted;
            }
        }
        Ok(())
    }
    pub fn resume(bytes: &[u8]) -> Result<Self> {
        require(bytes.len() <= 8192)?;
        let v: Self = serde_json::from_slice(bytes)?;
        v.validate()?;
        Ok(v)
    }
    pub fn snapshot(&self) -> Result<Vec<u8>> {
        self.validate()?;
        Ok(serde_json::to_vec(self)?)
    }
    pub fn next(&self) -> Result<Option<&Asset>> {
        self.validate()?;
        require(
            self.steps
                .iter()
                .all(|s| matches!(s.state, Progress::Ready | Progress::Confirmed)),
        )?;
        Ok(self
            .steps
            .iter()
            .find(|s| s.state == Progress::Ready)
            .map(|s| &s.asset))
    }
    fn context(&self) -> Result<String> {
        Ok(digest(&serde_json::to_vec(&(
            "WalletVault/MoveJourney/1",
            self,
        ))?))
    }
    pub fn pending(&self) -> impl Iterator<Item = &str> {
        self.steps
            .iter()
            .filter(|s| matches!(s.state, Progress::Submitted | Progress::NeedsReview))
            .filter_map(|s| s.tx.as_deref())
    }
    /// Must be committed by the owner before passing the bytes to a broadcaster.
    pub fn submit_approved(
        &mut self,
        review: &ValidatedMove,
        signed: &SignedTransfer,
        source: &PublicRecord,
        pinned: &ed25519_dalek::VerifyingKey,
        approval: &ed25519_dalek::Signature,
        now: u64,
    ) -> Result<()> {
        require(!pinned.is_weak())?;
        pinned
            .verify_strict(review.commitment.as_bytes(), approval)
            .map_err(|_| Error::Authentication)?;
        review.verify(signed, source, now)?;
        let tx = signed.txid.strip_prefix("0x").unwrap_or(&signed.txid);
        self.submitted(review, tx, now)
    }
    fn submitted(&mut self, review: &ValidatedMove, tx: &str, now: u64) -> Result<()> {
        require(
            now >= review.issued
                && now < review.expires
                && review.context == self.context()?
                && review.source == self.source
                && self.next()? == Some(&review.asset)
                && hex_id(tx)
                && tx != self.origin
                && self.steps.iter().all(|s| s.tx.as_deref() != Some(tx)),
        )?;
        let s = self
            .steps
            .iter_mut()
            .find(|s| s.state == Progress::Ready)
            .ok_or(Error::Authentication)?;
        self.destination = Some(review.destination.clone());
        s.tx = Some(tx.to_owned());
        s.approval = Some(review.commitment.clone());
        s.state = Progress::Submitted;
        Ok(())
    }
    pub fn reconcile(&mut self, tx: &str, confirmed: bool) -> Result<()> {
        self.validate()?;
        let s = self
            .steps
            .iter_mut()
            .find(|s| s.tx.as_deref() == Some(tx))
            .ok_or(Error::Authentication)?;
        s.state = if confirmed {
            Progress::Confirmed
        } else {
            Progress::NeedsReview
        };
        Ok(())
    }
}

/// Encrypted local restart data. The owner keeps the returned digest outside
/// the backup and checks registry status before continuing. This journal alone
/// cannot authorize broadcasting, retry a submission or prove finality.
pub struct JourneyJournal<'a> {
    pub directory: &'a std::path::Path,
    pub profile: uuid::Uuid,
    pub generation: uuid::Uuid,
    pub key: &'a [u8; 32],
}

impl JourneyJournal<'_> {
    fn path(&self, origin: &str) -> Result<std::path::PathBuf> {
        require(
            hex_id(origin)
                && !self.profile.is_nil()
                && !self.generation.is_nil()
                && self.directory.symlink_metadata()?.is_dir(),
        )?;
        Ok(self
            .directory
            .join(format!("{}-{origin}.move", self.profile)))
    }
    fn aad(&self, origin: &str) -> Vec<u8> {
        format!(
            "WalletVault/MoveJournal/1|{}|{}|{origin}",
            self.profile, self.generation
        )
        .into_bytes()
    }
    pub fn load(&self, origin: &str, head: &str) -> Result<Journey> {
        let path = self.path(origin)?;
        require(path.symlink_metadata()?.is_file())?;
        let bytes = crate::storage::bounded_read(&path, 8192 + 40)?;
        require(bytes.len() >= 40 && digest(&bytes) == head)?;
        let (nonce, body) = bytes.split_at(24);
        let plain = crate::crypto::decrypt(
            self.key,
            nonce.try_into().map_err(|_| Error::Authentication)?,
            body,
            &self.aad(origin),
        )?;
        let journey = Journey::resume(&plain)?;
        require(journey.origin == origin)?;
        Ok(journey)
    }
    /// Persist the signed transaction ID and reserve its attempt before
    /// handing bytes to the caller. Never retry a failed or uncertain send.
    /// The caller records the new head in its independent store before send.
    pub fn submit_once<T>(
        &self,
        snapshot: (&str, &str),
        payment: ApprovedPayment<'_>,
        authority: &dyn super::ledger::AttemptRegistry,
        live: &super::ledger::Live,
        publish_head: impl FnOnce(&str, &str) -> Result<()>,
        send: impl FnOnce(&SignedTransfer) -> Result<T>,
    ) -> Result<T> {
        let (origin, head) = snapshot;
        let mut journey = self.load(origin, head)?;
        let ApprovedPayment {
            review,
            signed,
            source,
            pinned,
            approval,
        } = payment;
        let a = &review.assignment;
        require(
            self.profile == live.profile
                && self.generation == live.generation
                && self.profile == a.profile
                && self.generation == a.generation,
        )?;
        journey.submit_approved(review, signed, source, pinned, approval, live.now)?;
        let next = self.commit(&journey, Some(head))?;
        publish_head(head, &next)?;
        authority.claim_step(
            live,
            a,
            &review.sequence,
            &review.previous,
            signed.txid.strip_prefix("0x").unwrap_or(&signed.txid),
        )?;
        send(signed)
    }

    pub fn commit(&self, journey: &Journey, expected: Option<&str>) -> Result<String> {
        let path = self.path(&journey.origin)?;
        let lock = crate::profile_fs::open_lock(path.with_extension("lock"))?;
        lock.try_lock_exclusive()?;
        let plain = zeroize::Zeroizing::new(journey.snapshot()?);
        require(plain.len() <= 8192)?;
        if let Some(head) = expected {
            let previous = self.load(&journey.origin, head)?;
            require(
                previous.source == journey.source
                    && previous.network == journey.network
                    && previous.steps.len() == journey.steps.len()
                    && previous.activation == journey.activation
                    && (previous.destination.is_none()
                        || previous.destination == journey.destination),
            )?;
            let mut changes = 0;
            for (a, b) in previous.steps.iter().zip(&journey.steps) {
                require(a.asset == b.asset)?;
                if a.state == Progress::Ready {
                    if b.state != Progress::Ready {
                        require(
                            b.state == Progress::Submitted
                                && previous
                                    .steps
                                    .iter()
                                    .find(|s| s.state == Progress::Ready)
                                    .is_some_and(|s| std::ptr::eq(a, s))
                                && previous.next()? == Some(&b.asset),
                        )?;
                    }
                } else {
                    require(
                        a.tx == b.tx
                            && a.approval == b.approval
                            && (a.state == b.state
                                || matches!(b.state, Progress::Confirmed | Progress::NeedsReview)),
                    )?;
                }
                changes += usize::from(a.state != b.state);
            }
            require(changes <= 1)?;
            if changes == 0 {
                return Ok(head.to_owned());
            }
        } else {
            require(journey.steps.iter().all(|s| s.state == Progress::Ready))?;
        }
        let nonce: [u8; 24] = rand::random();
        let mut bytes = nonce.to_vec();
        bytes.extend(crate::crypto::encrypt(
            self.key,
            &nonce,
            &plain,
            &self.aad(&journey.origin),
        )?);
        if expected.is_some() {
            crate::storage::atomic_replace(&path, &bytes)?
        } else {
            crate::storage::atomic_create(&path, &bytes)?
        }
        Ok(digest(&bytes))
    }
}

pub struct ApprovedPayment<'a> {
    pub review: &'a ValidatedMove,
    pub signed: &'a SignedTransfer,
    pub source: &'a PublicRecord,
    pub pinned: &'a ed25519_dalek::VerifyingKey,
    pub approval: &'a ed25519_dalek::Signature,
}

pub struct ValidatedMove {
    assignment: super::ledger::Assignment,
    destination: Destination,
    previous: Vec<String>,
    sequence: String,
    context: String,
    review: Review,
    commitment: String,
    source: String,
    asset: Asset,
    plan: TransferPlan,
    issued: u64,
    expires: u64,
}
impl ValidatedMove {
    pub fn review(&self) -> &Review {
        &self.review
    }
    pub fn commitment(&self) -> &str {
        &self.commitment
    }
    pub fn verify(&self, signed: &SignedTransfer, source: &PublicRecord, now: u64) -> Result<()> {
        require(
            source.address == self.source
                && source.asset == self.asset
                && signed.plan == self.plan
                && (self.issued..self.expires).contains(&now),
        )?;
        crate::transactions::verify(signed, source)
    }
}
impl Quote {
    pub fn bind(
        &self,
        journey: &Journey,
        allocation: &super::ledger::Allocation,
        source: &PublicRecord,
        plan: &TransferPlan,
        now: u64,
    ) -> Result<ValidatedMove> {
        require(journey.source == self.sender && journey.next()? == Some(&self.asset))?;
        let context = journey.context()?;
        let previous = journey.confirmed_prefix()?;
        let activation = journey.activation.filter(|_| previous.is_empty());
        let assignment = digest(&serde_json::to_vec(allocation.assignment())?);
        let destination = if let Some(d) = &journey.destination {
            require(
                d.assignment == assignment
                    && d.address == allocation.address()
                    && d.request
                        .is_none_or(|request| request == allocation.assignment().request),
            )?;
            d.clone()
        } else {
            let first = match activation {
                Some(sun) => self.activation_intent(now, sun)?,
                None => self.intent(now)?,
            };
            Destination {
                address: allocation.address().to_owned(),
                first,
                request: Some(allocation.assignment().request),
                assignment,
            }
        };
        let sequence = digest(&serde_json::to_vec(&(
            "WalletVault/MoveSequence/1",
            &journey.origin,
            &journey.source,
            &destination,
            journey.activation,
            journey.steps.iter().map(|s| &s.asset).collect::<Vec<_>>(),
        ))?);
        let review = self.step_review(
            allocation,
            now,
            activation,
            journey.destination.as_ref().map(|d| d.first.as_str()),
        )?;
        plan.validate(source)?;
        require(source.address == self.sender && source.asset == self.asset)?;
        let (to, amount) = match plan {
            TransferPlan::Evm {
                network,
                from,
                to,
                amount,
                nonce,
                gas_limit,
                gas_price,
                ..
            } => {
                let price = gas_price
                    .parse::<u128>()
                    .map_err(|_| Error::Authentication)?;
                require(
                    network == &self.asset.network
                        && *from == self.sender
                        && *nonce == self.nonce
                        && price.checked_mul(u128::from(*gas_limit)) == Some(self.fee_limit),
                )?;
                (to, amount)
            }
            TransferPlan::Tron { transfer: t } => {
                let costs = self.tron.as_ref().ok_or(Error::Authentication)?;
                require(
                    t.from == self.sender
                        && u128::from(t.activation_fee_sun) == costs.activation_cost
                        && (t.activation_fee_sun > 0) == activation.is_some()
                        && u128::from(t.bandwidth_fee_sun) == costs.bandwidth_cost
                        && u128::from(t.fee_limit_sun) == costs.energy_cost
                        && self.fee_limit == 0
                        && (t.expiration as u64) / 1000 >= self.valid_until
                        && t.timestamp as u64 / 1000 == self.nonce,
                )?;
                (&t.to, &t.amount)
            }
            _ => return Err(Error::Authentication),
        };
        require(*to == review.destination && *amount == review.amount.to_string())?;
        let commitment = digest(&serde_json::to_vec(&(
            "WalletVault/MoveApproval/2",
            &context,
            allocation.assignment(),
            &review.commitment,
            source,
            plan,
        ))?);
        Ok(ValidatedMove {
            destination,
            previous,
            sequence,
            assignment: allocation.assignment().clone(),
            context,
            review,
            commitment,
            source: self.sender.clone(),
            asset: self.asset.clone(),
            plan: plan.clone(),
            issued: self.issued,
            expires: self.valid_until,
        })
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_fiat_caps_no_missing_or_stale_rate_and_no_vault_fallback() {
        let budget = Budget {
            currency: "USD".into(),
            max_basis_points: 50,
            max_minor: 300,
        };
        assert!(budget.allows("USD", 50000, 250, 10, 12));
        assert!(!budget.allows("USD", 50000, 251, 10, 12));
        assert!(!budget.allows("USD", 50000, 300, 10, 12));
        assert!(!budget.allows("EUR", 50000, 250, 10, 12));
        assert!(!budget.allows("USD", 50000, 250, 0, 12));
        assert!(!budget.allows("USD", 50000, 250, 10, 310));
        assert!(budget.allows("USD", u64::MAX, 300, 10, 12));
        assert_eq!(
            spending_shortfall(Role::Spending, 500, 700, 2).unwrap(),
            202
        );
        assert!(spending_shortfall(Role::Vault, 9500, 700, 2).is_err());
    }
    #[test]
    fn token_first_restart_reorg_and_actual_remaining_native() {
        let asset: Asset = serde_json::from_str::<Vec<Asset>>(include_str!(
            "../../../../apps/windows/TokenAssets.json"
        ))
        .unwrap()
        .remove(0);
        let native = Asset {
            network: Network::Ethereum,
            symbol: "ETH".into(),
            decimals: 18,
            contract: None,
        };
        let secret = hex::encode(crate::crypto::random_key().as_slice());
        let src = crate::addresses::derive_address(&Network::Ethereum, &secret).unwrap();
        let dst = "0x2222222222222222222222222222222222222222".to_string();
        let origin = digest(b"original");
        let make = |items| Journey::new(src.clone(), origin.clone(), items);
        assert!(make(vec![native.clone(), asset.clone()]).is_err());
        assert!(make(vec![asset.clone(), asset.clone()]).is_err());
        let mut journey = make(vec![asset.clone(), native.clone()]).unwrap();
        let dir = tempfile::tempdir().unwrap();
        let journal = JourneyJournal {
            directory: dir.path(),
            profile: uuid::Uuid::new_v4(),
            generation: uuid::Uuid::new_v4(),
            key: &crate::crypto::random_key(),
        };
        let head = journal.commit(&journey, None).unwrap();
        assert!(journal.commit(&journey, None).is_err());
        let initial = journal.load(&origin, &head).unwrap();
        let mut q = Quote {
            asset: asset.clone(),
            sender: src.clone(),
            chain_id: Some(1),
            nonce: 7,
            token_balance: 840_000_000,
            native_balance: 3_998_000_000_000_000_000,
            fee_limit: 400_000_000_000_000,
            rollup_overhead: None,
            confirmed: true,
            pending: false,
            issued: 1,
            valid_until: 101,
            tron: None,
        };
        let allocation = super::super::ledger::Allocation::transfer_fixture(
            dst.clone(),
            Network::Ethereum,
            q.intent(2).unwrap(),
        );
        let bind = |journey: &Journey, q: &Quote, amt: u128| {
            let record = PublicRecord {
                id: "1".into(),
                label: "QA".into(),
                asset: q.asset.clone(),
                address: src.clone(),
            };
            let plan = TransferPlan::Evm {
                network: Network::Ethereum,
                from: src.clone(),
                to: dst.clone(),
                amount: amt.to_string(),
                contract: q.asset.contract.clone(),
                nonce: q.nonce,
                gas_limit: 40000,
                gas_price: "10000000000".into(),
            };
            q.bind(journey, &allocation, &record, &plan, 2)
        };
        let token = bind(&journey, &q, q.token_balance).unwrap();
        assert!(bind(&journey, &q, q.token_balance - 1).is_err());
        use ed25519_dalek::Signer;
        let signer = ed25519_dalek::SigningKey::from_bytes(&crate::crypto::random_key());
        let pinned = signer.verifying_key();
        let key = crate::format::SecretRecord {
            id: "1".into(),
            label: "QA".into(),
            asset: asset.clone(),
            address: src.clone(),
            private_key: secret,
        };
        let public = PublicRecord::from(&key);
        let mut signed = crate::transactions::sign(&token.plan, &key).unwrap();
        let tx = signed.txid.trim_start_matches("0x").to_string();
        let approval = signer.sign(token.commitment().as_bytes());
        let mut unrelated = Journey::new(
            src.clone(),
            digest(b"other payment"),
            vec![asset.clone(), native.clone()],
        )
        .unwrap();
        assert!(unrelated
            .submit_approved(&token, &signed, &public, &pinned, &approval, 4)
            .is_err());
        assert!(journey
            .submit_approved(&token, &signed, &public, &pinned, &signer.sign(b"other"), 4)
            .is_err());
        signed.raw.push_str("00");
        assert!(journey
            .submit_approved(&token, &signed, &public, &pinned, &approval, 4)
            .is_err());
        signed.raw.truncate(signed.raw.len() - 2);
        assert!(journey.submitted(&token, &tx, 101).is_err());
        journey
            .submit_approved(&token, &signed, &public, &pinned, &approval, 4)
            .unwrap();
        let next = journal.commit(&journey, Some(&head)).unwrap();
        assert!(journal.commit(&journey, Some(&head)).is_err());
        assert!(journal.commit(&initial, Some(&next)).is_err());
        let mut journey = journal.load(&origin, &next).unwrap();
        let another = JourneyJournal {
            generation: uuid::Uuid::new_v4(),
            ..journal
        };
        assert!(another.load(&origin, &next).is_err());
        assert!(journey.next().is_err());
        assert_eq!(journey.pending().next(), Some(tx.as_str()));
        assert!(journey.submitted(&token, &tx, 4).is_err());
        journey.reconcile(&tx, true).unwrap();
        journey.reconcile(&tx, true).unwrap();
        let confirmed = journal.commit(&journey, Some(&next)).unwrap();
        assert_eq!(
            journal.commit(&journey, Some(&confirmed)).unwrap(),
            confirmed
        );
        assert_eq!(journey.next().unwrap(), Some(&native));
        q.asset = native;
        q.nonce += 1;
        q.token_balance = 0;
        assert!(bind(&journey, &q, 3_997_600_000_000_000_000).is_ok());
        q.native_balance -= 200_000_000_000_000;
        assert!(bind(&journey, &q, 3_997_600_000_000_000_000).is_err());
        let rest = bind(&journey, &q, 3_997_400_000_000_000_000).unwrap();
        journey.reconcile(&tx, false).unwrap();
        let review = journal.commit(&journey, Some(&confirmed)).unwrap();
        assert!(journal.load(&origin, &review).unwrap().next().is_err());
        assert!(journey.submitted(&rest, &digest(b"native"), 5).is_err());
        journey.reconcile(&tx, true).unwrap();
        let renewed = journal.commit(&journey, Some(&review)).unwrap();
        journey.submitted(&rest, &digest(b"native"), 6).unwrap();
        let last = journal.commit(&journey, Some(&renewed)).unwrap();
        journey.reconcile(&digest(b"native"), true).unwrap();
        let done = journal.commit(&journey, Some(&last)).unwrap();
        assert!(journal
            .load(&origin, &done)
            .unwrap()
            .next()
            .unwrap()
            .is_none());
        let path = journal.path(&origin).unwrap();
        let mut corrupt = std::fs::read(&path).unwrap();
        corrupt[30] ^= 1;
        std::fs::write(path, &corrupt).unwrap();
        assert!(journal.load(&origin, &digest(&corrupt)).is_err());
        assert!(journey.next().unwrap().is_none());
        let mut wrong: serde_json::Value =
            serde_json::from_slice(&journey.snapshot().unwrap()).unwrap();
        wrong["steps"][0]["state"] = serde_json::json!("Submitted");
        assert!(Journey::resume(&serde_json::to_vec(&wrong).unwrap()).is_err());
        wrong["steps"][0]["state"] = serde_json::json!("Confirmed");
        wrong["steps"][0]["approval"] = wrong["steps"][1]["approval"].clone();
        assert!(Journey::resume(&serde_json::to_vec(&wrong).unwrap()).is_err());
    }
}
