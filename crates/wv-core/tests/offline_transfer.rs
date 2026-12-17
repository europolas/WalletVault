use serde_json::json;
use wv_core::{
    format::*,
    offline_transfer::{Package, Payment},
    transactions::{sign, TransferPlan},
};
fn fixture() -> (SecretRecord, TransferPlan) {
    let key = "2".repeat(64);
    let address = wv_core::addresses::derive_address(&Network::Ethereum, &key).unwrap();
    let record = SecretRecord {
        id: uuid::Uuid::new_v4().to_string(),
        label: "synthetic offline test".into(),
        private_key: key,
        asset: Asset {
            network: Network::Ethereum,
            symbol: "ETH".into(),
            contract: None,
            decimals: 18,
        },
        address: address.clone(),
    };
    let plan = TransferPlan::Evm {
        network: Network::Ethereum,
        from: address,
        to: "0x0000000000000000000000000000000000000001".into(),
        amount: "10000000000000000".into(),
        contract: None,
        nonce: 7,
        gas_limit: 21000,
        gas_price: "1000000000".into(),
    };
    (record, plan)
}
#[test]
fn portable_plan_uses_signer_record_and_recomputes_summary_without_network() {
    let (secret, plan) = fixture();
    let record = PublicRecord::from(&secret);
    let packet = Package::unsigned(plan.clone());
    let bytes = serde_json::to_vec(&packet).unwrap();
    let parsed: Package = serde_json::from_slice(&bytes).unwrap();
    let details = parsed.inspect(&record).unwrap();
    assert_eq!(details["summary"]["amount"], "0.01");
    assert_eq!(details["state"], "unsigned");
    let signed = sign(&plan, &secret).unwrap();
    let packet = Package {
        format: packet.format,
        version: 1,
        payment: Payment::Signed {
            signed: signed.clone(),
        },
    };
    assert_eq!(packet.inspect(&record).unwrap()["state"], "signed");
    let mut foreign = record.clone();
    foreign.address = "0x0000000000000000000000000000000000000002".into();
    assert!(packet.inspect(&foreign).is_err());
    let mut bad = signed;
    bad.raw.push('0');
    let bad = Package {
        payment: Payment::Signed { signed: bad },
        ..packet
    };
    assert!(bad.inspect(&record).is_err());
}
#[test]
fn packages_reject_display_spoofing_paths_keys_unknown_versions_and_networks() {
    let (secret, plan) = fixture();
    let record = PublicRecord::from(&secret);
    let packet = Package::unsigned(plan);
    for key in ["summary", "endpoint", "private_key", "path"] {
        let mut value = serde_json::to_value(&packet).unwrap();
        value[key] = json!("untrusted");
        assert!(serde_json::from_value::<Package>(value).is_err());
    }
    let mut wrong = packet.clone();
    wrong.version = 2;
    assert!(wrong.inspect(&record).is_err());
    let mut wrong = packet.clone();
    wrong.format = "another format".into();
    assert!(wrong.inspect(&record).is_err());
    let mut value = serde_json::to_value(&packet).unwrap();
    value["payment"]["plan"]["nonce"] = json!(-1);
    assert!(serde_json::from_value::<Package>(value).is_err());
    let mut value = serde_json::to_value(&packet).unwrap();
    value["payment"]["summary"] = json!({"amount":"0"});
    assert!(serde_json::from_value::<Package>(value).is_err());
    let mut foreign = record;
    foreign.asset.network = Network::Base;
    assert!(packet.inspect(&foreign).is_err());
}
#[test]
fn malleated_high_s_evm_payment_is_not_reported_as_verified() {
    use bitcoin::secp256k1::{
        ecdsa::{RecoverableSignature, RecoveryId},
        Message, Secp256k1,
    };
    use sha3::{Digest, Keccak256};
    let (secret, plan) = fixture();
    let record = PublicRecord::from(&secret);
    let mut signed = sign(&plan, &secret).unwrap();
    let mut signature = hex::decode(&signed.signature).unwrap();
    let order = bitcoin::secp256k1::constants::CURVE_ORDER;
    let mut high = [0u8; 32];
    let mut borrow = 0u16;
    for i in (0..32).rev() {
        let rhs = signature[32 + i] as u16 + borrow;
        let lhs = order[i] as u16;
        if lhs >= rhs {
            high[i] = (lhs - rhs) as u8;
            borrow = 0;
        } else {
            high[i] = (lhs + 256 - rhs) as u8;
            borrow = 1;
        }
    }
    assert_eq!(borrow, 0);
    signature[32..64].copy_from_slice(&high);
    let recovery = signature[64];
    signature[64] ^= 1;
    let old_raw = hex::decode(&signed.raw).unwrap();
    let old = rlp::Rlp::new(&old_raw);
    let v = old.val_at::<u64>(6).unwrap();
    let chain = (v - 35 - recovery as u64) / 2;
    let mut unsigned = rlp::RlpStream::new_list(9);
    for i in 0..6 {
        unsigned.append_raw(old.at(i).unwrap().as_raw(), 1);
    }
    unsigned.append(&chain);
    unsigned.append_empty_data();
    unsigned.append_empty_data();
    let proof = RecoverableSignature::from_compact(
        &signature[..64],
        RecoveryId::from_i32(signature[64] as i32).unwrap(),
    )
    .unwrap();
    let recovered = Secp256k1::new()
        .recover_ecdsa(
            &Message::from_digest(Keccak256::digest(unsigned.out()).into()),
            &proof,
        )
        .unwrap();
    assert_eq!(
        hex::encode(recovered.serialize_uncompressed()),
        signed.public_key,
        "malleated signature still recovers the original signer"
    );
    fn trim(bytes: &[u8]) -> &[u8] {
        &bytes[bytes.iter().position(|b| *b != 0).unwrap_or(bytes.len())..]
    }
    let mut raw = rlp::RlpStream::new_list(9);
    for i in 0..6 {
        raw.append_raw(old.at(i).unwrap().as_raw(), 1);
    }
    raw.append(&(v - recovery as u64 + signature[64] as u64));
    raw.append(&trim(&signature[..32]));
    raw.append(&trim(&signature[32..64]));
    let raw = raw.out();
    signed.signature = hex::encode(signature);
    signed.raw = hex::encode(&raw);
    signed.txid = format!("0x{}", hex::encode(Keccak256::digest(raw)));
    assert!(wv_core::transactions::verify(&signed, &record).is_err());
    assert!(Package {
        format: "WalletVault payment".into(),
        version: 1,
        payment: Payment::Signed { signed }
    }
    .inspect(&record)
    .is_err());
}
