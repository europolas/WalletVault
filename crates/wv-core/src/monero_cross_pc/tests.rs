use super::*;
use monero_wallet::{
    block::BlockHeader,
    transaction::{Output, TransactionPrefix},
};
const EXCHANGE: &str = "disposable-cross-pc-separate-phrase-2026";
fn secret() -> SecretRecord {
    let private_key = crate::monero_keys::generate().unwrap().to_string();
    let address = crate::monero_keys::derive_address(&private_key).unwrap();
    SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Synthetic only".into(),
        private_key,
        asset: Asset {
            network: Network::Monero,
            symbol: "XMR".into(),
            contract: None,
            decimals: 12,
        },
        address,
    }
}
fn synthetic_batch(root: &Path, id: Uuid, s: &SecretRecord) -> (OutputBatch, WalletOutput) {
    initialize(root, id, s, false).unwrap();
    let r = PublicRecord::from(s);
    let watch = read_watch(root, id, &r).unwrap();
    let pair = pair(&watch).unwrap();
    let a = address(&s.address).unwrap();
    let tx_secret = curve25519_dalek::Scalar::random(&mut OsRng);
    let tx_public = Point::from(&tx_secret * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE);
    let view: curve25519_dalek::Scalar = (*scalar(&watch.view).unwrap()).into();
    let tx_point: curve25519_dalek::EdwardsPoint = tx_public.into();
    let derivation = Point::from((view * tx_point).mul_by_cofactor());
    let mut transcript = derivation.compress().to_bytes().to_vec();
    transcript.push(0);
    let offset = Scalar::hash(&transcript);
    let d: curve25519_dalek::Scalar = offset.into();
    let spend: curve25519_dalek::EdwardsPoint = a.spend().into();
    let key = Point::from(spend + &d * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE);
    let mut extra = vec![1];
    extra.extend(tx_public.compress().to_bytes());
    let tx = Transaction::V2 {
        prefix: TransactionPrefix {
            additional_timelock: Timelock::Block(160),
            inputs: vec![Input::Gen(100)],
            outputs: vec![Output {
                amount: Some(80_000_000_000),
                key: key.compress(),
                view_tag: None,
            }],
            extra,
        },
        proofs: None,
    };
    let block = Block::new(
        BlockHeader {
            hardfork_version: 16,
            hardfork_signal: 16,
            timestamp: 1_000_000,
            previous: [7; 32],
            nonce: 1,
        },
        tx,
        vec![],
    )
    .unwrap();
    let actual = Scanner::new(pair)
        .scan(ScannableBlock {
            block: block.clone(),
            transactions: vec![],
            output_index_for_first_ringct_output: Some(1000),
        })
        .unwrap()
        .ignore_additional_timelock()
        .remove(0);
    let batch:OutputBatch=serde_json::from_value(json!({"claims":[{"id":output_id(&actual),"serialized":encode(&actual.serialize()),"height":100,"coinbase":true,"block_hash":hex::encode(block.hash())}],"blocks":[{"block":encode(&block.serialize()),"transactions":[],"first_ringct_index":1000}]})).unwrap();
    (batch, actual)
}
fn changed(batch: &OutputBatch, edit: impl FnOnce(&mut Value)) -> OutputBatch {
    let mut value = serde_json::to_value(batch).unwrap();
    edit(&mut value);
    serde_json::from_value(value).unwrap()
}
#[test]
fn independently_rescanned_output_rejects_forged_amount_mask_offset_index_and_block_metadata() {
    let area = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let (batch, _) = synthetic_batch(area.path(), id, &s);
    let watch = read_watch(area.path(), id, &PublicRecord::from(&s)).unwrap();
    assert_eq!(batch.verify(&watch).unwrap().len(), 1);
    for byte in [0, 32, 40, 48, 80, 112, 144] {
        let spoof = changed(&batch, |v| {
            let mut b = decode(v["claims"][0]["serialized"].as_str().unwrap()).unwrap();
            b[byte] ^= 1;
            v["claims"][0]["serialized"] = json!(encode(&b));
        });
        assert!(
            spoof.verify(&watch).is_err(),
            "forged output byte {byte} accepted"
        );
    }
    for field in ["height", "coinbase", "id", "block_hash"] {
        let spoof = changed(&batch, |v| {
            v["claims"][0][field] = match field {
                "height" => json!(101),
                "coinbase" => json!(false),
                "id" => json!("00:1"),
                _ => json!(hex::encode([0; 32])),
            }
        });
        assert!(spoof.verify(&watch).is_err());
    }
    let spoof = changed(&batch, |v| {
        v["blocks"][0]["first_ringct_index"] = json!(1001)
    });
    assert!(spoof.verify(&watch).is_err());
    let spoof = changed(&batch, |v| {
        let duplicate = v["claims"][0].clone();
        v["claims"].as_array_mut().unwrap().push(duplicate)
    });
    assert!(spoof.verify(&watch).is_err());
    let spoof = changed(&batch, |v| {
        let duplicate = v["blocks"][0].clone();
        v["blocks"].as_array_mut().unwrap().push(duplicate)
    });
    assert!(spoof.verify(&watch).is_err());
    let spoof = changed(&batch, |v| {
        v["blocks"][0]["transactions"] = json!([{"pruned":"","prunable_hash":hex::encode([0;32])}])
    });
    assert!(spoof.verify(&watch).is_err());
    let mut duplicate = read_watch(area.path(), id, &PublicRecord::from(&s)).unwrap();
    duplicate.outputs.insert(
        "different-transaction".into(),
        batch.claims[0].watched().unwrap(),
    );
    assert!(batch.verify(&duplicate).is_err());
}
#[test]
fn key_image_proof_binds_one_time_output_and_rejects_malleated_scalars_points_and_identifiers() {
    let area = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let (_, owned) = synthetic_batch(area.path(), id, &s);
    let keys: crate::monero_keys::MoneroKeys = serde_json::from_str(&s.private_key).unwrap();
    let spend = scalar(&keys.spend).unwrap();
    let proof = image_proof(&owned, &spend).unwrap();
    proof.verify(&owned).unwrap();
    for byte in [0, 31, 32, 63] {
        let mut changed = proof.clone();
        let mut sig = hex::decode(&changed.signature).unwrap();
        sig[byte] ^= 1;
        changed.signature = hex::encode(sig);
        assert!(changed.verify(&owned).is_err());
    }
    let mut changed = proof.clone();
    changed.signature = "ff".repeat(64);
    assert!(changed.verify(&owned).is_err());
    for image in [
        hex::encode([0; 32]),
        hex::encode(
            curve25519_dalek::constants::ED25519_BASEPOINT_POINT
                .compress()
                .to_bytes(),
        ),
        hex::encode(
            curve25519_dalek::constants::EIGHT_TORSION[1]
                .compress()
                .to_bytes(),
        ),
    ] {
        let mut changed = proof.clone();
        changed.key_image = image;
        assert!(changed.verify(&owned).is_err());
    }
    let mut changed = proof.clone();
    changed.output_id.push('1');
    assert!(changed.verify(&owned).is_err());
    let other = scalar(
        &serde_json::from_str::<crate::monero_keys::MoneroKeys>(&secret().private_key)
            .unwrap()
            .spend,
    )
    .unwrap();
    assert!(image_proof(&owned, &other).is_err());
}
#[test]
fn envelopes_are_bound_encrypted_and_replay_guarded_with_atomic_exact_reply_recovery() {
    let online = tempfile::TempDir::new().unwrap();
    let offline = tempfile::TempDir::new().unwrap();
    let other = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let offline_id = Uuid::new_v4();
    let s = secret();
    let r = PublicRecord::from(&s);
    let (batch, _) = synthetic_batch(offline.path(), offline_id, &s);
    let descriptor = begin(online.path(), id, &r, EXCHANGE).unwrap();
    assert!(join(
        other.path(),
        offline_id,
        &r,
        &descriptor,
        "wrong-disposable-exchange-password"
    )
    .is_err());
    join(offline.path(), offline_id, &r, &descriptor, EXCHANGE).unwrap();
    assert!(join(offline.path(), offline_id, &r, &descriptor, EXCHANGE).is_err());
    let online_session = Session::load(online.path(), id, &r, descriptor.session_id).unwrap();
    let packet = online_session.seal(Kind::Outputs, 0, &batch).unwrap();
    let serialized = serde_json::to_string(&packet).unwrap();
    assert!(!serialized.contains(&s.private_key));
    assert!(!serialized.contains(&batch.claims[0].serialized));
    for field in [
        "format",
        "version",
        "session_id",
        "descriptor_hash",
        "kind",
        "sequence",
        "nonce",
        "ciphertext",
    ] {
        let mut v = serde_json::to_value(&packet).unwrap();
        v[field] = match field {
            "version" => json!(2),
            "sequence" => json!(1),
            "session_id" => json!(Uuid::new_v4()),
            "kind" => json!("payment"),
            "nonce" => json!(hex::encode([0; 24])),
            "descriptor_hash" => json!(hex::encode([1; 32])),
            _ => json!("tampered"),
        };
        let tampered: Envelope = serde_json::from_value(v).unwrap();
        assert!(
            ImagesWork::load(offline.path(), offline_id, &r, &tampered).is_err(),
            "accepted {field}"
        );
    }
    let mut work = ImagesWork::load(offline.path(), offline_id, &r, &packet).unwrap();
    assert_eq!(work.approval().request_hash, packet.hash().unwrap());
    let stale = ImagesWork::load(offline.path(), offline_id, &r, &packet).unwrap();
    assert!(stale.finish(offline.path()).is_err());
    work.compute(&s).unwrap();
    assert!(work.compute(&s).is_err());
    let reply = work.finish(offline.path()).unwrap();
    assert!(ImagesWork::load(offline.path(), offline_id, &r, &packet).is_err());
    assert_eq!(
        serde_json::to_value(
            last_packet(offline.path(), offline_id, &r, descriptor.session_id).unwrap()
        )
        .unwrap(),
        serde_json::to_value(&reply).unwrap()
    );
    // A second already-loaded work item can neither roll state back nor emit a
    // different ciphertext after the first operation was durably committed.
    let mut a = Session::load(online.path(), id, &r, descriptor.session_id).unwrap();
    let mut b = Session::load(online.path(), id, &r, descriptor.session_id).unwrap();
    a.stage = 1;
    a.finish(online.path(), &packet).unwrap();
    b.stage = 2;
    assert!(b.finish(online.path(), &reply).is_err());
    let wrong_record = PublicRecord::from(&secret());
    assert!(Session::load(online.path(), id, &wrong_record, descriptor.session_id).is_err());
    assert!(Session::load(online.path(), Uuid::new_v4(), &r, descriptor.session_id).is_err());
    let mut invalid = descriptor.clone();
    invalid.expires_unix = now().unwrap() - 1;
    assert!(join(other.path(), id, &r, &invalid, EXCHANGE).is_err());
    let mut invalid = descriptor.clone();
    invalid.chain = "testnet".into();
    assert!(join(other.path(), id, &r, &invalid, EXCHANGE).is_err());
    let oversized = vec![b' '; MAX_PACKET + 1];
    assert!(Envelope::parse(&oversized).is_err());
}
fn prepared(root: &Path, id: Uuid, s: &SecretRecord) -> Prepared {
    prepared_with_batch(root, id, s).0
}
fn prepared_with_batch(root: &Path, id: Uuid, s: &SecretRecord) -> (Prepared, OutputBatch) {
    let (batch, owned) = synthetic_batch(root, id, s);
    let mut watch = read_watch(root, id, &PublicRecord::from(s)).unwrap();
    let keys: crate::monero_keys::MoneroKeys = serde_json::from_str(&s.private_key).unwrap();
    let proof = image_proof(&owned, &scalar(&keys.spend).unwrap()).unwrap();
    watch.outputs.insert(
        batch.claims[0].id.clone(),
        batch.claims[0].watched().unwrap(),
    );
    watch
        .images
        .insert(proof.output_id.clone(), proof.key_image.clone());
    write_protected(&watch_path(root, id), &watch).unwrap();
    let mut ring = (0..16)
        .map(|_| {
            [
                Point::from(
                    &curve25519_dalek::Scalar::random(&mut OsRng)
                        * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE,
                ),
                Point::from(
                    &curve25519_dalek::Scalar::random(&mut OsRng)
                        * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE,
                ),
            ]
        })
        .collect::<Vec<_>>();
    ring[5] = [owned.key(), owned.commitment().commit()];
    let mut offsets = vec![1; 16];
    offsets[0] = 995;
    let decoys = monero_wallet::ringct::clsag::Decoys::new(offsets, 5, ring).unwrap();
    let mut input = owned.serialize()[48..152].to_vec();
    input.extend(decoys.serialize());
    let input = OutputWithDecoys::read(&mut input.as_slice()).unwrap();
    let recipient = secret().address.clone();
    let outgoing = random_key();
    let fee_rate = FeeRate::new(1000, 10_000).unwrap();
    let tx = SignableTransaction::new(
        RctType::ClsagBulletproofPlus,
        outgoing.clone(),
        vec![input.clone()],
        vec![(address(&recipient).unwrap(), 20_000_000_000)],
        Change::new(pair(&watch).unwrap(), None),
        vec![],
        fee_rate,
    )
    .unwrap();
    (
        Prepared {
            plan: Plan {
                id: Uuid::new_v4(),
                from: s.address.clone(),
                to: recipient,
                atomic: 20_000_000_000,
                fee_atomic: tx.necessary_fee(),
                expires_unix: now().unwrap() + 600,
                inputs_hash: digest(&tx.serialize()),
            },
            vault_id: id.to_string(),
            inputs: vec![encode(&input.serialize())],
            input_ids: vec![output_id(&owned)],
            outgoing: encode(outgoing.as_ref()),
            fee_rate: encode(&fee_rate.serialize()),
        },
        batch,
    )
}
#[test]
fn imported_payment_reconstructs_ownership_change_ring_fee_and_expiry_before_real_signing() {
    let area = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let r = PublicRecord::from(&s);
    let p = prepared(area.path(), id, &s);
    let watch = read_watch(area.path(), id, &r).unwrap();
    let mut signing = Signing::from_prepared(id, &r, &p.plan, &p, &watch).unwrap();
    let signed = signing.sign(&s).unwrap();
    let tx = signing.verify(&signed).unwrap();
    require_fee_quote(
        FeeRate::new(1000, 10_000).unwrap(),
        tx.weight(),
        p.plan.fee_atomic,
    )
    .unwrap();
    assert!(require_fee_quote(
        FeeRate::new(1_000_000, 10_000).unwrap(),
        tx.weight(),
        p.plan.fee_atomic
    )
    .is_err());
    assert!(require_fee_quote(
        FeeRate::new(u64::MAX, u64::MAX).unwrap(),
        tx.weight(),
        p.plan.fee_atomic
    )
    .is_err());
    let base = serde_json::to_value(&p).unwrap();
    for field in [
        "from",
        "to",
        "atomic",
        "fee_atomic",
        "expires_unix",
        "inputs_hash",
    ] {
        let mut value = base.clone();
        value["plan"][field] = match field {
            "from" | "to" => json!(secret().address),
            "atomic" => json!(p.plan.atomic + 1),
            "fee_atomic" => json!(p.plan.fee_atomic + 1),
            "expires_unix" => json!(now().unwrap() - 1),
            _ => json!(hex::encode([0; 32])),
        };
        let changed: Prepared = serde_json::from_value(value).unwrap();
        assert!(
            Signing::from_prepared(id, &r, &changed.plan, &changed, &watch).is_err(),
            "accepted altered {field}"
        );
    }
    let mut value = base.clone();
    value["plan"]["expires_unix"] = json!(now().unwrap() + 901);
    let changed: Prepared = serde_json::from_value(value).unwrap();
    assert!(Signing::from_prepared(id, &r, &changed.plan, &changed, &watch).is_err());
    for field in ["vault_id", "outgoing", "fee_rate", "input_ids"] {
        let mut value = base.clone();
        value[field] = match field {
            "vault_id" => json!(Uuid::new_v4()),
            "outgoing" => json!(encode(&[1; 32])),
            "fee_rate" => json!(encode(&FeeRate::new(2000, 10_000).unwrap().serialize())),
            _ => json!(["unverified-output"]),
        };
        let changed: Prepared = serde_json::from_value(value).unwrap();
        assert!(Signing::from_prepared(id, &r, &changed.plan, &changed, &watch).is_err());
    }
    let mut value = base.clone();
    value["inputs"] = json!([p.inputs[0], p.inputs[0]]);
    value["input_ids"] = json!([p.input_ids[0], p.input_ids[0]]);
    let duplicate: Prepared = serde_json::from_value(value).unwrap();
    assert!(Signing::from_prepared(id, &r, &duplicate.plan, &duplicate, &watch).is_err());
    // A well-encoded but wrong real ring key/commitment/index is rejected, not
    // accepted merely because an online peer encrypted it with the session key.
    let bytes = decode(&p.inputs[0]).unwrap();
    let input = OutputWithDecoys::read(&mut bytes.as_slice()).unwrap();
    for part in 0..3 {
        let mut ring = input.decoys().ring().to_vec();
        let mut offsets = input.decoys().offsets().to_vec();
        if part < 2 {
            ring[5][part] = Point::from(
                &curve25519_dalek::Scalar::random(&mut OsRng)
                    * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE,
            );
        } else {
            offsets[0] += 1;
        }
        let decoys = monero_wallet::ringct::clsag::Decoys::new(offsets, 5, ring).unwrap();
        let mut bad = bytes[..104].to_vec();
        bad.extend(decoys.serialize());
        let mut value = base.clone();
        value["inputs"] = json!([encode(&bad)]);
        let changed: Prepared = serde_json::from_value(value).unwrap();
        assert!(Signing::from_prepared(id, &r, &changed.plan, &changed, &watch).is_err());
    }
    let mut alias = signed.clone();
    alias.raw = format!("8200{}", &alias.raw[2..]);
    assert!(
        signing.verify(&alias).is_err(),
        "noncanonical wire alias must not be silently reserialized for publication"
    );
    let mut changed_signed = signed;
    changed_signed.raw.replace_range(0..2, "ff");
    assert!(signing.verify(&changed_signed).is_err());
}
#[test]
fn sessions_list_and_abort_clear_private_context_without_reenabling_old_descriptors() {
    let online = tempfile::TempDir::new().unwrap();
    let offline = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let r = PublicRecord::from(&s);
    let descriptor = begin(online.path(), id, &r, EXCHANGE).unwrap();
    join(offline.path(), id, &r, &descriptor, EXCHANGE).unwrap();
    let listed = list(offline.path(), id, &r).unwrap();
    assert_eq!(listed["sessions"][0]["state"], "offline_import_outputs");
    let mut stale = Session::load(offline.path(), id, &r, descriptor.session_id).unwrap();
    abort(offline.path(), id, &r, descriptor.session_id).unwrap();
    stale.stage = 1;
    assert!(stale.save(offline.path()).is_err());
    assert!(Session::load(offline.path(), id, &r, descriptor.session_id).is_err());
    assert!(last_packet(offline.path(), id, &r, descriptor.session_id).is_err());
    assert!(join(offline.path(), id, &r, &descriptor, EXCHANGE).is_err());
    let listed = list(offline.path(), id, &r).unwrap();
    assert_eq!(listed["sessions"][0]["aborted"], true);
    assert_eq!(listed["view_state"], "not_initialized");
    atomic_create(&watch_path(offline.path(), id), b"damaged-test-view").unwrap();
    let damaged = list(offline.path(), id, &r).unwrap();
    assert_eq!(damaged["view_initialized"], false);
    assert_eq!(damaged["view_state"], "repair_required");
}
#[test]
fn ringct_transaction_witness_hash_and_encrypted_amount_commitment_are_independently_rescanned() {
    let area = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let r = PublicRecord::from(&s);
    let p = prepared(area.path(), id, &s);
    let watch = read_watch(area.path(), id, &r).unwrap();
    let mut signing = Signing::from_prepared(id, &r, &p.plan, &p, &watch).unwrap();
    let signed = signing.sign(&s).unwrap();
    let tx = Transaction::read(&mut hex::decode(&signed.raw).unwrap().as_slice()).unwrap();
    let miner = Transaction::V2 {
        prefix: TransactionPrefix {
            additional_timelock: Timelock::None,
            inputs: vec![Input::Gen(1000)],
            outputs: vec![],
            extra: vec![],
        },
        proofs: None,
    };
    // This is an intentionally valueless scanner fixture, not a valid PoW block.
    let block = Block::new(
        BlockHeader {
            hardfork_version: 16,
            hardfork_signal: 16,
            timestamp: 1_000_000,
            previous: [9; 32],
            nonce: 0,
        },
        miner,
        vec![tx.hash()],
    )
    .unwrap();
    let pruned = Transaction::<Pruned>::from(tx.clone());
    let scanned = Scanner::new(pair(&watch).unwrap())
        .scan(ScannableBlock {
            block: block.clone(),
            transactions: vec![pruned.clone()],
            output_index_for_first_ringct_output: Some(2000),
        })
        .unwrap()
        .ignore_additional_timelock();
    assert_eq!(
        scanned.len(),
        1,
        "SDK-generated change must be independently discoverable"
    );
    let own = &scanned[0];
    assert_eq!(
        own.commitment().amount,
        80_000_000_000 - p.plan.atomic - p.plan.fee_atomic
    );
    let batch:OutputBatch=serde_json::from_value(json!({"claims":[{"id":output_id(own),"serialized":encode(&own.serialize()),"height":1000,"coinbase":false,"block_hash":hex::encode(block.hash())}],"blocks":[{"block":encode(&block.serialize()),"transactions":[{"pruned":encode(&pruned.serialize()),"prunable_hash":hex::encode(tx.prunable_hash().unwrap())}],"first_ringct_index":2000}]})).unwrap();
    assert_eq!(batch.verify(&watch).unwrap().len(), 1);
    let modified = changed(&batch, |v| {
        v["blocks"][0]["transactions"][0]["prunable_hash"] = json!(hex::encode([0; 32]))
    });
    assert!(modified.verify(&watch).is_err());
    let modified = changed(&batch, |v| {
        let mut raw = decode(
            v["blocks"][0]["transactions"][0]["pruned"]
                .as_str()
                .unwrap(),
        )
        .unwrap();
        let last = raw.len() - 1;
        raw[last] ^= 1;
        v["blocks"][0]["transactions"][0]["pruned"] = json!(encode(&raw));
    });
    assert!(modified.verify(&watch).is_err());
    for byte in [112, 144] {
        let modified = changed(&batch, |v| {
            let mut raw = decode(v["claims"][0]["serialized"].as_str().unwrap()).unwrap();
            raw[byte] ^= 1;
            v["claims"][0]["serialized"] = json!(encode(&raw));
        });
        assert!(modified.verify(&watch).is_err());
    }
}

#[test]
fn loaded_signing_rechecks_expiry_before_spend_access_and_verification() {
    let area = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let r = PublicRecord::from(&s);
    let p = prepared(area.path(), id, &s);
    let watch = read_watch(area.path(), id, &r).unwrap();
    let mut signing = Signing::from_prepared(id, &r, &p.plan, &p, &watch).unwrap();
    let original_expiry = signing.plan.expires_unix;
    signing.plan.expires_unix = now().unwrap() - 1;
    assert!(matches!(
        signing.sign(&s),
        Err(Error::Invalid("Monero payment plan expired; prepare again"))
    ));
    assert!(
        signing.tx.is_some(),
        "an expired approval must not consume the prepared transaction"
    );
    signing.plan.expires_unix = original_expiry;
    let signed = signing.sign(&s).unwrap();
    signing.verify(&signed).unwrap();
    signing.plan.expires_unix = now().unwrap() - 1;
    assert!(matches!(
        signing.verify(&signed),
        Err(Error::Invalid("Monero payment plan expired; prepare again"))
    ));
}
#[test]
fn loaded_exchange_rechecks_expiry_before_proof_signing_and_new_packet_emission() {
    let online = tempfile::TempDir::new().unwrap();
    let offline = tempfile::TempDir::new().unwrap();
    let id = Uuid::new_v4();
    let s = secret();
    let r = PublicRecord::from(&s);
    let (prepared, batch) = prepared_with_batch(offline.path(), id, &s);
    let descriptor = begin(online.path(), id, &r, EXCHANGE).unwrap();
    join(offline.path(), id, &r, &descriptor, EXCHANGE).unwrap();
    let online_session = Session::load(online.path(), id, &r, descriptor.session_id).unwrap();
    let outputs = online_session.seal(Kind::Outputs, 0, &batch).unwrap();
    let mut work = ImagesWork::load(offline.path(), id, &r, &outputs).unwrap();
    work.session.descriptor.expires_unix = now().unwrap() - 1;
    assert!(matches!(
        work.compute(&s),
        Err(Error::Invalid(
            "Monero exchange session expired; start a new session"
        ))
    ));
    assert!(work.reply.is_none());
    assert!(work.session.seal(Kind::Images, 0, &json!({})).is_err());
    assert!(work.session.finish(offline.path(), &outputs).is_err());
    let mut work = ImagesWork::load(offline.path(), id, &r, &outputs).unwrap();
    work.compute(&s).unwrap();
    work.session.descriptor.expires_unix = now().unwrap() - 1;
    assert!(work.finish(offline.path()).is_err());
    let mut work = ImagesWork::load(offline.path(), id, &r, &outputs).unwrap();
    work.compute(&s).unwrap();
    work.finish(offline.path()).unwrap();
    let offline_session = Session::load(offline.path(), id, &r, descriptor.session_id).unwrap();
    let payment = online_session
        .seal(
            Kind::Payment,
            1,
            &PaymentRequest {
                images_hash: offline_session.images_hash.clone(),
                prepared,
            },
        )
        .unwrap();
    let mut work = PaymentWork::load(offline.path(), id, &r, &payment).unwrap();
    work.session.descriptor.expires_unix = now().unwrap() - 1;
    assert!(matches!(
        work.sign(&s),
        Err(Error::Invalid(
            "Monero exchange session expired; start a new session"
        ))
    ));
    assert!(work.signing.tx.is_some());
    assert!(work.signed.is_none());
    for expire_payment in [false, true] {
        let mut work = PaymentWork::load(offline.path(), id, &r, &payment).unwrap();
        work.sign(&s).unwrap();
        if expire_payment {
            work.signing.plan.expires_unix = now().unwrap() - 1;
        } else {
            work.session.descriptor.expires_unix = now().unwrap() - 1;
        }
        assert!(work.finish(offline.path()).is_err());
        assert_eq!(
            Session::load(offline.path(), id, &r, descriptor.session_id)
                .unwrap()
                .stage,
            1
        );
    }
    let mut work = PaymentWork::load(offline.path(), id, &r, &payment).unwrap();
    work.sign(&s).unwrap();
    let packet = work.finish(offline.path()).unwrap();
    assert_eq!(serde_json::to_value(packet).unwrap()["kind"], "signed");
    assert_eq!(
        Session::load(offline.path(), id, &r, descriptor.session_id)
            .unwrap()
            .stage,
        2
    );
}
