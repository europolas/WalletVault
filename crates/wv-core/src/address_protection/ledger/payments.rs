//! Exercise signing and byte verification against both a local anchor and
//! the complete serialized registry service on Unix.
//! Only the final network operation is represented by a counting callback.
use super::{
    tests::{batch, live, External, COPY},
    *,
};
use crate::{
    address_protection::{
        movement::{Quote, TronChecks},
        steps::{ApprovedPayment, Journey, JourneyJournal},
        CheckedBatch,
    },
    format::{Asset, PublicRecord, SecretRecord},
    transactions::{self, TransferPlan},
};
use ed25519_dalek::{Signer, SigningKey};
use std::cell::Cell;

fn wallet(asset: Asset) -> SecretRecord {
    let private = crate::phone::generate_private_key(&asset.network).unwrap();
    SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "QA".into(),
        address: crate::addresses::derive_address(&asset.network, &private).unwrap(),
        asset,
        private_key: private.to_string(),
    }
}
trait PaymentRegistry: AttemptRegistry {
    fn reopen(
        &self,
        live: &Live,
        batch: &Batch,
        slot: &Allocation,
        current: &Journey,
    ) -> Result<Allocation> {
        self.recover(
            live,
            batch,
            slot.assignment().request,
            &current.confirmed_prefix()?,
        )
    }
    fn outcome(
        &self,
        live: &Live,
        batch: &Batch,
        id: Uuid,
        state: State,
        tx: Option<&str>,
    ) -> Result<()>;
    fn recover(
        &self,
        live: &Live,
        batch: &Batch,
        id: Uuid,
        previous: &[String],
    ) -> Result<Allocation>;
}
impl PaymentRegistry for Authority<'_> {
    fn outcome(
        &self,
        live: &Live,
        batch: &Batch,
        id: Uuid,
        state: State,
        tx: Option<&str>,
    ) -> Result<()> {
        self.record_batch(live, Some(batch.id), id, state, tx)
    }
    fn recover(
        &self,
        live: &Live,
        batch: &Batch,
        id: Uuid,
        previous: &[String],
    ) -> Result<Allocation> {
        self.resume_move(live, batch, COPY, id, previous)
    }
}
#[cfg(all(unix, not(target_os = "android")))]
impl<F: Fn(&[u8]) -> Result<Vec<u8>>> PaymentRegistry
    for crate::address_protection::remote::RemoteAttempts<F>
{
    fn reopen(
        &self,
        live: &Live,
        batch: &Batch,
        _slot: &Allocation,
        current: &Journey,
    ) -> Result<Allocation> {
        current.resume_destination(self, live, batch)
    }
    fn outcome(
        &self,
        live: &Live,
        batch: &Batch,
        id: Uuid,
        state: State,
        tx: Option<&str>,
    ) -> Result<()> {
        self.record(live, batch, id, state, tx)
    }
    fn recover(
        &self,
        live: &Live,
        batch: &Batch,
        id: Uuid,
        previous: &[String],
    ) -> Result<Allocation> {
        self.resume_move(live, batch, id, previous)
    }
}

fn reserve(
    network: Network,
    purpose: Purpose,
    address: String,
    plan: &str,
    run: impl Fn(&dyn PaymentRegistry, &Live, &Allocation, &Batch),
) {
    let mut b = batch(1);
    b.purpose = purpose;
    b.network = network;
    b.members[0].address = address;
    b.mode = Mode::Standard;
    b.phone = None;
    let mut l = live(&b);
    l.now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_secs();
    let dir = tempfile::tempdir().unwrap();
    let verifier = SigningKey::from_bytes(&crate::crypto::random_key());
    let authority = Authority {
        directory: dir.path(),
        anchor: &External::default(),
        recovery_key: verifier.verifying_key(),
        phone_key: None,
    };
    let challenge = authority.stage(&l, b.clone(), COPY).unwrap();
    let proof = CheckedBatch::fixture(b.clone(), COPY)
        .attest(&challenge, &verifier)
        .unwrap();
    authority.certify(&l, b.id, &proof, None).unwrap();
    let id = Uuid::new_v4();
    let allocation = authority.issue(&l, &b, COPY, id, plan).unwrap();
    run(&authority, &l, &allocation, &b);
    assert!(authority.issue(&l, &b, COPY, id, plan).is_err());
    assert!(authority.issue(&l, &b, COPY, Uuid::new_v4(), plan).is_err());
    #[cfg(all(unix, not(target_os = "android")))]
    crate::address_protection::registry::with_test_registry(
        &b,
        COPY,
        &verifier,
        None,
        |_| CheckedBatch::fixture(b.clone(), COPY),
        |exchange| {
            let client = crate::address_protection::remote::RemoteAttempts {
                lease: None,
                exchange,
            };
            let first = client.issue(&l, &b, id, plan).unwrap();
            assert!(first.assignment() == allocation.assignment());
            assert_eq!(first.address(), allocation.address());
            run(&client, &l, &first, &b);
            assert!(client.issue(&l, &b, id, plan).is_err());
            assert!(client.issue(&l, &b, Uuid::new_v4(), plan).is_err());
        },
    );
}

#[test]
fn receive_allocations_cannot_be_used_as_spend_permits() {
    let key = wallet(Asset {
        network: Network::Bitcoin,
        symbol: "BTC".into(),
        decimals: 8,
        contract: None,
    });
    reserve(
        Network::Bitcoin,
        Purpose::Receive,
        key.address.clone(),
        &digest(b"invoice"),
        |a, l, slot, batch| {
            assert!(a.claim(l, slot.assignment(), &digest(b"tx")).is_err());
            a.outcome(l, batch, slot.assignment().request, State::Retired, None)
                .unwrap();
        },
    );
}

#[test]
fn btc_lost_response_and_restart_cannot_send_twice() {
    use crate::bitcoin_transfer::{ChangeReview, Input, Plan};
    use bitcoin::{absolute, consensus::serialize, Address, Amount, Transaction, TxIn, TxOut};
    use std::str::FromStr;
    let asset = Asset {
        network: Network::Bitcoin,
        symbol: "BTC".into(),
        decimals: 8,
        contract: None,
    };
    let sender = wallet(asset.clone());
    let source = PublicRecord::from(&sender);
    let change = wallet(asset.clone());
    let prev = Transaction {
        version: bitcoin::transaction::Version::TWO,
        lock_time: absolute::LockTime::ZERO,
        input: vec![TxIn::default()],
        output: vec![TxOut {
            value: Amount::from_sat(100_000),
            script_pubkey: Address::from_str(&sender.address)
                .unwrap()
                .require_network(bitcoin::Network::Bitcoin)
                .unwrap()
                .script_pubkey(),
        }],
    };
    let plan = Plan {
        from: sender.address.clone(),
        to: wallet(asset).address.clone(),
        satoshis: 80_000,
        registered_change: None,
        change_satoshis: 19_000,
        fee_satoshis: 1_000,
        inputs: vec![Input {
            txid: prev.compute_txid().to_string(),
            previous_transaction: hex::encode(serialize(&prev)),
            vout: 0,
        }],
    };
    let key = SigningKey::from_bytes(&crate::crypto::random_key());
    reserve(
        Network::Bitcoin,
        Purpose::Change,
        change.address.clone(),
        &ChangeReview::intent(&plan, &source).unwrap(),
        |a, l, slot, batch| {
            let id = Uuid::new_v4();
            let review =
                || ChangeReview::new(&plan, &source, Some(slot), id, l.now, l.now + 300).unwrap();
            let approval = key.sign(&review().commitment(&source).unwrap());
            let signed = review()
                .sign_approved(&sender, &key.verifying_key(), &approval, l.now)
                .unwrap();
            let called = Cell::new(0);
            for _ in 0..2 {
                let result: Result<()> = review().submit_once(
                    &source,
                    &signed,
                    (&key.verifying_key(), &approval),
                    a,
                    l,
                    |_| {
                        called.set(called.get() + 1);
                        Err(Error::Authentication)
                    },
                );
                assert!(result.is_err());
            }
            assert_eq!(called.get(), 1);
            for state in [
                State::NeedsReview,
                State::Confirmed,
                State::NeedsReview,
                State::Confirmed,
            ] {
                a.outcome(
                    l,
                    batch,
                    slot.assignment().request,
                    state,
                    Some(&signed.txid),
                )
                .unwrap();
            }
        },
    );
}

#[test]
fn nine_catalogue_and_native_moves_commit_before_handoff() {
    let mut assets: Vec<Asset> = serde_json::from_str::<Vec<Asset>>(include_str!(
        "../../../../../apps/windows/TokenAssets.json"
    ))
    .unwrap()
    .into_iter()
    .filter(|a| a.network != Network::Solana)
    .collect();
    for network in [
        Network::Ethereum,
        Network::Base,
        Network::Arbitrum,
        Network::Tron,
    ] {
        let trx = network == Network::Tron;
        assets.push(Asset {
            network,
            symbol: if trx { "TRX" } else { "ETH" }.into(),
            decimals: if trx { 6 } else { 18 },
            contract: None,
        });
    }
    assert_eq!(assets.len(), 9);
    for asset in assets {
        let n = asset.network.clone();
        let sender = wallet(asset.clone());
        let dest = wallet(asset.clone()).address.clone();
        let source = PublicRecord::from(&sender);
        let token = asset.contract.is_some();
        let trx = n == Network::Tron;
        let issued = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        let q = Quote {
            asset: asset.clone(),
            sender: source.address.clone(),
            chain_id: n.chain_id(),
            nonce: if trx { issued } else { 7 },
            token_balance: if token { 2_000_000 } else { 0 },
            native_balance: if trx {
                100_000_000
            } else {
                1_000_000_000_000_000_000
            },
            fee_limit: if trx { 0 } else { 800_000_000_000_000 },
            rollup_overhead: matches!(n, Network::Base | Network::Arbitrum).then_some(2500),
            confirmed: true,
            pending: false,
            issued,
            valid_until: issued + 180,
            tron: trx.then_some(TronChecks {
                mainnet: true,
                active: true,
                owner_only: true,
                resources_checked: true,
                activation_cost: 0,
                bandwidth_cost: 100_000,
                energy_cost: if token { 10_000_000 } else { 0 },
            }),
        };
        reserve(
            n.clone(),
            Purpose::Transfer,
            dest.clone(),
            &q.intent(issued).unwrap(),
            |a, l, slot, batch| {
                let review = q.review(slot, l.now).unwrap();
                let amount = review.amount.to_string();
                let plan = if trx {
                    TransferPlan::Tron {
                        transfer: crate::tron_transfer::Plan {
                            from: sender.address.clone(),
                            to: dest.clone(),
                            amount,
                            contract: asset.contract.clone(),
                            reference_height: "4321".into(),
                            reference_hash: "0123456789abcdef".into(),
                            timestamp: issued as i64 * 1000,
                            expiration: (issued as i64 + 240) * 1000,
                            fee_limit_sun: if token { 10_000_000 } else { 0 },
                            bandwidth_fee_sun: 100_000,
                            activation_fee_sun: 0,
                        },
                    }
                } else {
                    TransferPlan::Evm {
                        network: n.clone(),
                        from: sender.address.clone(),
                        to: dest.clone(),
                        amount,
                        contract: asset.contract.clone(),
                        nonce: 7,
                        gas_limit: 80000,
                        gas_price: "10000000000".into(),
                    }
                };
                let origin = digest(b"original");
                let journey =
                    Journey::new(source.address.clone(), origin.clone(), vec![asset.clone()])
                        .unwrap();
                let dir = tempfile::tempdir().unwrap();
                let journal = JourneyJournal {
                    directory: dir.path(),
                    profile: l.profile,
                    generation: l.generation,
                    key: &crate::crypto::random_key(),
                };
                let head = journal.commit(&journey, None).unwrap();
                let valid = q.bind(&journey, slot, &source, &plan, l.now).unwrap();
                let signed = transactions::sign(&plan, &sender).unwrap();
                let phone = SigningKey::from_bytes(&crate::crypto::random_key());
                let pin = phone.verifying_key();
                let approval = phone.sign(valid.commitment().as_bytes());
                let mut committed = String::new();
                let tx = signed.txid.trim_start_matches("0x");
                let payment = || ApprovedPayment {
                    review: &valid,
                    signed: &signed,
                    source: &source,
                    pinned: &pin,
                    approval: &approval,
                };
                journal
                    .submit_once(
                        (&origin, &head),
                        payment(),
                        a,
                        l,
                        |old, next| {
                            assert_eq!(old, head);
                            assert_eq!(journal.load(&origin, next)?.pending().next(), Some(tx));
                            committed = next.into();
                            Ok(())
                        },
                        |out| {
                            assert_eq!(out.txid, signed.txid);
                            Ok(())
                        },
                    )
                    .unwrap();
                for revision in [&head, &committed] {
                    assert!(journal
                        .submit_once(
                            (&origin, revision),
                            payment(),
                            a,
                            l,
                            |_, _| panic!(),
                            |_| -> Result<()> { panic!() }
                        )
                        .is_err());
                }
                let mut after = journal.load(&origin, &committed).unwrap();
                assert!(after.next().is_err());
                a.outcome(
                    l,
                    batch,
                    slot.assignment().request,
                    State::Confirmed,
                    Some(tx),
                )
                .unwrap();
                after.reconcile(tx, true).unwrap();
                let done = journal.commit(&after, Some(&committed)).unwrap();
                assert!(journal
                    .load(&origin, &done)
                    .unwrap()
                    .next()
                    .unwrap()
                    .is_none());
            },
        );
    }
}

#[test]
fn same_destination_per_sequence_and_independent_activation() {
    let catalogue: Vec<Asset> =
        serde_json::from_str(include_str!("../../../../../apps/windows/TokenAssets.json")).unwrap();
    for network in [
        Network::Ethereum,
        Network::Base,
        Network::Arbitrum,
        Network::Tron,
    ] {
        let tron = network == Network::Tron;
        let native = Asset {
            network: network.clone(),
            symbol: if tron { "TRX" } else { "ETH" }.into(),
            decimals: if tron { 6 } else { 18 },
            contract: None,
        };
        let from = wallet(native.clone());
        let target = wallet(native.clone()).address.clone();
        let mut assets: Vec<_> = catalogue
            .iter()
            .filter(|a| a.network == network)
            .cloned()
            .collect();
        assert!(!assets.is_empty());
        assets.push(native.clone());
        let origin = digest(b"single confirmed merchant transaction");
        let mut journey =
            Journey::new(from.address.clone(), origin.clone(), assets.clone()).unwrap();
        if tron {
            journey = journey.with_activation(1).unwrap();
            assets.insert(0, native.clone());
        }
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        let quote = |i: usize| {
            let asset = assets[i].clone();
            let token = asset.contract.is_some();
            Quote {
                asset,
                sender: from.address.clone(),
                chain_id: network.chain_id(),
                nonce: if tron { now } else { i as u64 + 1 },
                token_balance: if token { 2_000_000 } else { 0 },
                native_balance: if tron {
                    100_000_000 - 20_000_000 * i as u128
                } else {
                    10u128.pow(18) - 10u128.pow(16) * i as u128
                },
                fee_limit: if tron { 0 } else { 800_000_000_000_000 },
                rollup_overhead: matches!(network, Network::Base | Network::Arbitrum)
                    .then_some(2500),
                confirmed: true,
                pending: false,
                issued: now,
                valid_until: now + 180,
                tron: tron.then_some(TronChecks {
                    mainnet: true,
                    active: i != 0,
                    owner_only: true,
                    resources_checked: true,
                    activation_cost: if i == 0 { 1_000_000 } else { 0 },
                    bandwidth_cost: 100_000,
                    energy_cost: if token { 10_000_000 } else { 0 },
                }),
            }
        };
        let first = if tron {
            assert!(quote(0).intent(now).is_err());
            assert!(quote(0).activation_intent(now, 0).is_err());
            assert!(quote(1).activation_intent(now, 1).is_err());
            quote(0).activation_intent(now, 1).unwrap()
        } else {
            quote(0).intent(now).unwrap()
        };
        reserve(
            network.clone(),
            Purpose::Transfer,
            target.clone(),
            &first,
            |authority, live, slot, batch| {
                let dir = tempfile::tempdir().unwrap();
                let key = crate::crypto::random_key();
                let journal = JourneyJournal {
                    directory: dir.path(),
                    profile: live.profile,
                    generation: live.generation,
                    key: &key,
                };
                let mut head = journal.commit(&journey, None).unwrap();
                let phone = SigningKey::from_bytes(&crate::crypto::random_key());
                let pin = phone.verifying_key();
                let mut sent = 0;
                let request = slot.assignment().request;
                for (i, asset) in assets.iter().enumerate() {
                    let current = journal.load(&origin, &head).unwrap();
                    assert_eq!(current.next().unwrap(), Some(asset));
                    let prior = current.confirmed_prefix().unwrap();
                    assert_eq!(prior.len(), i);
                    let resumed;
                    let allocation = if i == 0 {
                        slot
                    } else {
                        assert!(authority
                            .recover(live, batch, request, &[digest(b"wrong")])
                            .is_err());
                        resumed = authority.reopen(live, batch, slot, &current).unwrap();
                        assert_eq!(resumed.address(), target);
                        &resumed
                    };
                    let q = quote(i);
                    let mut record = from.clone();
                    record.asset = asset.clone();
                    let source = PublicRecord::from(&record);
                    let token = asset.contract.is_some();
                    let amount = if token {
                        q.token_balance
                    } else if tron && i == 0 {
                        1
                    } else if tron {
                        q.native_balance - 100_000
                    } else {
                        q.native_balance - q.fee_limit - q.rollup_overhead.unwrap_or(0)
                    }
                    .to_string();
                    let plan = if tron {
                        TransferPlan::Tron {
                            transfer: crate::tron_transfer::Plan {
                                from: q.sender.clone(),
                                to: target.clone(),
                                amount,
                                contract: asset.contract.clone(),
                                reference_height: "4321".into(),
                                reference_hash: "0123456789abcdef".into(),
                                timestamp: now as i64 * 1000,
                                expiration: (now as i64 + 260) * 1000,
                                fee_limit_sun: if token { 10_000_000 } else { 0 },
                                bandwidth_fee_sun: 100_000,
                                activation_fee_sun: if i == 0 { 1_000_000 } else { 0 },
                            },
                        }
                    } else {
                        TransferPlan::Evm {
                            network: network.clone(),
                            from: q.sender.clone(),
                            to: target.clone(),
                            amount,
                            contract: asset.contract.clone(),
                            nonce: q.nonce,
                            gas_limit: 80000,
                            gas_price: "10000000000".into(),
                        }
                    };
                    if tron {
                        let mut wrong = q.clone();
                        wrong.tron.as_mut().unwrap().active = i == 0;
                        assert!(wrong
                            .bind(&current, allocation, &source, &plan, live.now)
                            .is_err());
                    }
                    let valid = q
                        .bind(&current, allocation, &source, &plan, live.now)
                        .unwrap();
                    let signed = transactions::sign(&plan, &record).unwrap();
                    let tx = signed.txid.trim_start_matches("0x");
                    let signature = phone.sign(valid.commitment().as_bytes());
                    let mut next = String::new();
                    journal
                        .submit_once(
                            (&origin, &head),
                            ApprovedPayment {
                                review: &valid,
                                signed: &signed,
                                source: &source,
                                pinned: &pin,
                                approval: &signature,
                            },
                            authority,
                            live,
                            |_, new| {
                                next = new.into();
                                Ok(())
                            },
                            |_| {
                                sent += 1;
                                Ok(())
                            },
                        )
                        .unwrap();
                    let mut pending = journal.load(&origin, &next).unwrap();
                    assert!(pending.next().is_err());
                    assert!(authority.recover(live, batch, request, &prior).is_err());
                    authority
                        .outcome(live, batch, request, State::Confirmed, Some(tx))
                        .unwrap();
                    pending.reconcile(tx, true).unwrap();
                    if i == 1 && assets.len() == 3 {
                        let mut prefix = prior.clone();
                        prefix.push(tx.into());
                        authority
                            .outcome(live, batch, request, State::NeedsReview, Some(&prior[0]))
                            .unwrap();
                        assert!(authority.recover(live, batch, request, &prefix).is_err());
                        authority
                            .outcome(live, batch, request, State::Confirmed, Some(tx))
                            .unwrap();
                        assert!(authority.recover(live, batch, request, &prefix).is_err());
                        authority
                            .outcome(live, batch, request, State::Confirmed, Some(&prior[0]))
                            .unwrap();
                        assert!(authority.recover(live, batch, request, &prefix).is_ok());
                    }
                    head = journal.commit(&pending, Some(&next)).unwrap();
                    assert!(authority
                        .claim_step(
                            live,
                            slot.assignment(),
                            &digest(b"other"),
                            &[tx.into()],
                            &digest(b"extra")
                        )
                        .is_err());
                }
                assert_eq!(sent, assets.len());
                assert!(journal
                    .load(&origin, &head)
                    .unwrap()
                    .next()
                    .unwrap()
                    .is_none());
            },
        );
    }
}
