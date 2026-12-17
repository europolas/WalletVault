use uuid::Uuid;
use wv_core::{
    addresses::derive_address,
    balances::{format_units, hex_to_decimal},
    crypto::*,
    format::*,
    storage::Store,
};

fn sample(network: Network) -> SecretRecord {
    let private_key = format!("{:064x}", 1);
    SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "synthetic key one".into(),
        address: derive_address(&network, &private_key).unwrap(),
        private_key,
        asset: Asset {
            network,
            symbol: "ETH".into(),
            contract: None,
            decimals: 18,
        },
    }
}
fn file(wallet: Uuid, name: &str, record: SecretRecord) -> VaultFile {
    let id = Uuid::new_v4();
    let metadata = Metadata {
        name: name.into(),
        records: vec![PublicRecord::from(&record)],
    };
    let inner = make_inner(
        id,
        1,
        &metadata,
        &[record],
        "Synthetic password 123!",
        wallet,
        "strict_pin",
    )
    .unwrap();
    seal_outer(
        OuterHeader {
            credential_id: None,
            phone_only: false,
            magic: "WalletVault".into(),
            version: 1,
            vault_id: id,
            wallet_id: wallet,
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: String::new(),
            metadata,
        },
        &inner,
        &[7; 32],
    )
    .unwrap()
}

#[test]
fn known_ethereum_key_and_tron_roundtrip() {
    let key = format!("{:064x}", 1);
    assert_eq!(
        derive_address(&Network::Ethereum, &key).unwrap(),
        "0x7e5f4552091a69125d5dfcb7b8c2659029395bdf"
    );
    let tron = derive_address(&Network::Tron, &key).unwrap();
    assert_eq!(
        wv_core::addresses::tron_hex(&tron).unwrap(),
        "417e5f4552091a69125d5dfcb7b8c2659029395bdf"
    );
    assert!(derive_address(&Network::Ethereum, &"0".repeat(64)).is_err());
    assert!(wv_core::addresses::validate_address(&Network::Tron, "Tbad").is_err());
}

#[test]
fn solana_rejects_mismatched_public_half() {
    let bad = bs58::encode([1_u8; 64]).into_string();
    assert!(derive_address(&Network::Solana, &bad).is_err());
    let seed = bs58::encode([1_u8; 32]).into_string();
    let address = derive_address(&Network::Solana, &seed).unwrap();
    assert_eq!(bs58::decode(address).into_vec().unwrap().len(), 32);
}

#[test]
fn both_factors_and_header_integrity_are_required() {
    let original = file(Uuid::new_v4(), "Test wallet", sample(Network::Ethereum));
    assert!(open_outer(&original, &[8; 32]).is_err());
    let inner = open_outer(&original, &[7; 32]).unwrap();
    assert!(open_inner(&original, &inner, "Wrong password 123").is_err());
    let records = open_inner(&original, &inner, "Synthetic password 123!").unwrap();
    assert_eq!(records.len(), 1);
    let mut changed = original.clone();
    changed.header.metadata.name = "Tampered".into();
    assert!(open_outer(&changed, &[7; 32]).is_err());
    let mut changed = original.clone();
    changed.header.wallet_id = Uuid::new_v4();
    assert!(open_outer(&changed, &[7; 32]).is_err());
    let mut changed = original.clone();
    changed.header.revision += 1;
    assert!(open_outer(&changed, &[7; 32]).is_err());
    let mut changed = original.clone();
    changed.ciphertext.replace_range(3..4, "!");
    assert!(open_outer(&changed, &[7; 32]).is_err());
    let bytes = decode(&original.ciphertext).unwrap();
    for offset in [0, bytes.len() - 1] {
        let mut corrupted = bytes.clone();
        corrupted[offset] ^= 1;
        let mut changed = original.clone();
        changed.ciphertext = encode(&corrupted);
        assert!(open_outer(&changed, &[7; 32]).is_err());
    }
    let mut changed = original.clone();
    changed.header.nonce = encode(&[0_u8; 24]);
    assert!(open_outer(&changed, &[7; 32]).is_err());
}

#[test]
fn inner_profile_is_allowlisted_and_untrusted_parameters_are_not_executed() {
    let original = file(Uuid::new_v4(), "KDF test", sample(Network::Ethereum));
    let inner = open_outer(&original, &[7; 32]).unwrap();
    let mut value: serde_json::Value = serde_json::from_slice(&inner).unwrap();
    value["header"]["kdf_profile"] = "argon2id-m999999999999".into();
    assert!(open_inner(
        &original,
        &serde_json::to_vec(&value).unwrap(),
        "Synthetic password 123!"
    )
    .is_err());
    assert!(VaultFile::parse(b"{\"header\":{},\"header\":{}}").is_err());
    assert!(VaultFile::parse(&vec![b' '; MAX_DOCUMENT + 1]).is_err());
    let mut encoded = serde_json::to_vec(&original).unwrap();
    encoded.push(b'x');
    assert!(VaultFile::parse(&encoded).is_err());
}

#[test]
fn pin_leading_zero_is_not_normalized() {
    let wrapped = wrap_factor(&[9; 32], "001234").unwrap();
    assert_eq!(&*unwrap_factor(&wrapped, "001234").unwrap(), &[9; 32]);
    assert!(unwrap_factor(&wrapped, "1234").is_err());
    assert!(wrap_factor(&[9; 32], "123").is_err());
}

#[test]
fn backup_scopes_and_conflicts_preserve_other_currencies() {
    let dir = tempfile::tempdir().unwrap();
    let store = Store::new(&dir.path().join("source")).unwrap();
    let wallet = Uuid::new_v4();
    let eth = file(wallet, "Group", sample(Network::Ethereum));
    let base = file(wallet, "Group", sample(Network::Base));
    let unrelated = file(Uuid::new_v4(), "Other", sample(Network::Ethereum));
    store.insert(&eth).unwrap();
    store.insert(&base).unwrap();
    store.insert(&unrelated).unwrap();
    let asset = eth.header.metadata.records[0].asset.clone();
    let path = dir.path().join("one.wvbackup");
    assert_eq!(store.backup(&path, Some(wallet), Some(&asset)).unwrap(), 1);
    let restored = Store::new(&dir.path().join("restored")).unwrap();
    assert_eq!(restored.restore(&path).unwrap(), 1);
    assert_eq!(restored.restore(&path).unwrap(), 0);
    assert_eq!(
        restored.list().unwrap()[0].header.vault_id,
        eth.header.vault_id
    );
    let all = dir.path().join("group.wvbackup");
    assert_eq!(store.backup(&all, Some(wallet), None).unwrap(), 2);
    assert_eq!(restored.restore(&all).unwrap(), 1);
    let mut conflict = eth.clone();
    conflict.header.revision += 1;
    let other = Store::new(&dir.path().join("conflict")).unwrap();
    other.insert(&conflict).unwrap();
    assert!(other.restore(&all).is_err());
    assert_eq!(other.list().unwrap().len(), 1);
    assert!(store.backup(&path, None, None).is_err()); // Never silently overwrite backup.
}

#[test]
fn exact_balance_math_supports_full_uint256_without_float_rounding() {
    assert_eq!(
        hex_to_decimal(&"f".repeat(64)).unwrap(),
        "115792089237316195423570985008687907853269984665640564039457584007913129639935"
    );
    assert_eq!(
        format_units("1000000000000000001", 18).unwrap(),
        "1.000000000000000001"
    );
    assert_eq!(format_units("000001", 6).unwrap(), "0.000001");
    assert_eq!(format_units("0", 18).unwrap(), "0");
    assert!(format_units("NaN", 18).is_err());
    assert!(hex_to_decimal("0xnope").is_err());
}

#[test]
fn no_factor_backup_policy_and_wrong_pin_are_enforced() {
    let pin = "00123456";
    let mut phone = wv_core::phone::initialize(pin).unwrap();
    phone.desktops.push("paired-desktop".into());
    let record = sample(Network::Ethereum);
    let id = Uuid::new_v4();
    let wallet = Uuid::new_v4();
    let metadata = Metadata {
        name: "No recovery".into(),
        records: vec![PublicRecord::from(&record)],
    };
    let inner = make_inner(
        id,
        1,
        &metadata,
        &[record],
        "Synthetic password 123!",
        wallet,
        "no_factor_backup",
    )
    .unwrap();
    let header = OuterHeader {
        credential_id: None,
        phone_only: false,
        magic: "WalletVault".into(),
        version: 1,
        vault_id: id,
        wallet_id: wallet,
        recovery_policy: "no_factor_backup".into(),
        revision: 1,
        factor_epoch: 1,
        nonce: String::new(),
        metadata,
    };
    let request = serde_json::json!({"operation":"seal","session_id":Uuid::new_v4().to_string(),"header":header,"inner":encode(&inner)});
    let copy = serde_json::from_value(serde_json::to_value(&phone).unwrap()).unwrap();
    assert!(wv_core::phone::prepare(&request, "99123456", copy, "paired-desktop").is_err());
    let prepared = wv_core::phone::prepare(&request, pin, phone, "paired-desktop").unwrap();
    assert_eq!(prepared.store.factors.len(), 1);
    assert!(wv_core::phone::backup_factors(&prepared.store, pin).is_err());
}
