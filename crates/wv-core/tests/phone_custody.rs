use serde_json::{json, Value};
use uuid::Uuid;
use wv_core::{
    crypto::*,
    format::*,
    phone::{self, LocalSecrets},
    transactions::*,
};
const PIN: &str = "00123456";
const PASSWORD: &str = "Synthetic password 456!";
fn store() -> phone::PhoneStore {
    let mut s = phone::initialize(PIN).unwrap();
    s.desktops.push("paired".into());
    s
}
fn request(op: &str) -> Value {
    json!({"operation":op,"session_id":Uuid::new_v4()})
}
fn create(network: Network, private_key: String) -> (VaultFile, phone::PhoneStore) {
    let (symbol, decimals) = match network {
        Network::Monero => ("XMR", 12),
        Network::Solana => ("SOL", 9),
        _ => ("ETH", 18),
    };
    let mut req = request("create_on_phone");
    req["vault_id"] = json!(Uuid::new_v4());
    req["wallet_id"] = json!(Uuid::new_v4());
    req["record_id"] = json!(Uuid::new_v4());
    req["name"] = json!("Synthetic");
    req["label"] = json!("Phone key");
    req["asset"] = json!({"network":network,"symbol":symbol,"contract":null,"decimals":decimals});
    req["recovery_policy"] = json!("strict_pin");
    let result = phone::prepare_local(
        &req,
        PIN,
        store(),
        "paired",
        &LocalSecrets {
            new_password: String::new(),
            password: PASSWORD.into(),
            private_key,
        },
    )
    .unwrap();
    (
        serde_json::from_value(result.response["payload"].clone()).unwrap(),
        result.store,
    )
}
#[test]
fn phone_only_import_verify_backup_restore_and_export_downgrade_rejection() {
    let secret = bs58::encode([7u8; 32]).into_string();
    let (file, store) = create(Network::Solana, secret.clone());
    assert!(file.header.phone_only);
    assert!(!serde_json::to_string(&file).unwrap().contains(&secret));
    let bytes = serde_json::to_vec(&file).unwrap();
    assert!(VaultFile::parse(&bytes).unwrap().header.phone_only);
    let (backup, recovery) = phone::backup_factors(&store, PIN).unwrap();
    let mut recovered =
        phone::restore_factors(phone::initialize(PIN).unwrap(), &backup, &recovery, PIN).unwrap();
    recovered.desktops.push("paired".into());
    for op in ["export", "verify"] {
        let mut req = request(op);
        req["file"] = json!(file);
        assert!(phone::prepare(
            &req,
            PIN,
            serde_json::from_value(serde_json::to_value(&recovered).unwrap()).unwrap(),
            "paired"
        )
        .is_err());
    }
    let mut req = request("verify_on_phone");
    req["file"] = json!(file);
    let result = phone::prepare_local(
        &req,
        PIN,
        recovered,
        "paired",
        &LocalSecrets {
            new_password: String::new(),
            password: PASSWORD.into(),
            private_key: String::new(),
        },
    )
    .unwrap();
    assert_eq!(result.response["payload"]["verified"], true);
    assert!(result.response["payload"].get("inner").is_none());
    assert!(result.response["payload"].get("private_key").is_none());
    let factor = &result.store.factors[&file.header.vault_id];
    let key = unwrap_factor(&decode(&factor.wrapped).unwrap(), PIN).unwrap();
    let mut downgrade = file.clone();
    downgrade.header.phone_only = false;
    assert!(open_outer(&downgrade, &key).is_err());
    let keyless = tempfile::tempdir().unwrap();
    let storage = wv_core::storage::Store::new(keyless.path()).unwrap();
    storage.insert(&file).unwrap();
    let path = keyless.path().join("copy.wvbackup");
    storage.backup(&path, None, None).unwrap();
    let report = wv_core::storage::inspect_backup(&path).unwrap();
    assert_eq!(report["decryption_verified"], false);
    let restored = tempfile::tempdir().unwrap();
    let storage = wv_core::storage::Store::new(restored.path()).unwrap();
    assert_eq!(storage.restore(&path).unwrap(), 1);
    assert!(storage.list().unwrap()[0].header.phone_only);
}
#[test]
fn phone_signing_cannot_change_recipient_amount_network_or_signature() {
    let (file, store) = create(Network::Solana, bs58::encode([7u8; 32]).into_string());
    let record = &file.header.metadata.records[0];
    let plan = TransferPlan::Solana {
        from: record.address.clone(),
        to: bs58::encode([8u8; 32]).into_string(),
        lamports: 123,
        blockhash: bs58::encode([9u8; 32]).into_string(),
        fee_lamports: 5000,
    };
    let mut req = request("sign_transfer");
    req["file"] = json!(file);
    req["plan"] = json!(plan);
    let review = phone::review(&req).unwrap();
    assert_eq!(review["recipient"], bs58::encode([8u8; 32]).into_string());
    assert_eq!(review["amount"], "0.000000123");
    let result = phone::prepare_local(
        &req,
        PIN,
        store,
        "paired",
        &LocalSecrets {
            new_password: String::new(),
            password: PASSWORD.into(),
            private_key: String::new(),
        },
    )
    .unwrap();
    let signed: SignedTransfer =
        serde_json::from_value(result.response["payload"].clone()).unwrap();
    verify(&signed, record).unwrap();
    assert!(!serde_json::to_string(&result.response)
        .unwrap()
        .contains(&bs58::encode([7u8; 32]).into_string()));
    let mut tampered = signed.clone();
    if let TransferPlan::Solana { lamports, .. } = &mut tampered.plan {
        *lamports += 1;
    };
    assert!(verify(&tampered, record).is_err());
    let mut tampered = signed.clone();
    if let TransferPlan::Solana { to, .. } = &mut tampered.plan {
        *to = bs58::encode([10u8; 32]).into_string();
    };
    assert!(verify(&tampered, record).is_err());
    let mut tampered = signed.clone();
    tampered.raw.push('A');
    assert!(verify(&tampered, record).is_err());
    let mut wrong_network = record.clone();
    wrong_network.asset.network = Network::Ethereum;
    assert!(verify(&signed, &wrong_network).is_err());
}
#[test]
fn eip155_published_transaction_vector_and_token_encoding() {
    let secret = "46".repeat(32);
    let address = wv_core::addresses::derive_address(&Network::Ethereum, &secret).unwrap();
    let record = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "EIP155 published fixture".into(),
        private_key: secret,
        asset: Asset {
            network: Network::Ethereum,
            symbol: "ETH".into(),
            decimals: 18,
            contract: None,
        },
        address,
    };
    let plan = TransferPlan::Evm {
        network: Network::Ethereum,
        from: record.address.clone(),
        to: "0x3535353535353535353535353535353535353535".into(),
        amount: "1000000000000000000".into(),
        contract: None,
        nonce: 9,
        gas_limit: 21000,
        gas_price: "20000000000".into(),
    };
    let signed = sign(&plan, &record).unwrap();
    assert_eq!(signed.raw,"f86c098504a817c800825208943535353535353535353535353535353535353535880de0b6b3a76400008025a028ef61340bd939bc2195fe537567866003e1a15d3c71ff63e1590620aa636276a067cbe9d8997f761aecb703304b3800ccf555c9f3dc64214b297fb1966a3b6d83");
    let mut bad = signed.clone();
    if let TransferPlan::Evm { network, .. } = &mut bad.plan {
        *network = Network::Base;
    };
    assert!(verify(&bad, &PublicRecord::from(&record)).is_err());
    let mut token = record.clone();
    token.asset.symbol = "TEST".into();
    token.asset.decimals = 6;
    token.asset.contract = Some("0x1111111111111111111111111111111111111111".into());
    let mut token_plan = plan.clone();
    if let TransferPlan::Evm {
        contract, amount, ..
    } = &mut token_plan
    {
        *contract = token.asset.contract.clone();
        *amount = "123456".into();
    }
    let signed = sign(&token_plan, &token).unwrap();
    assert!(signed.raw.contains("a9059cbb"));
    verify(&signed, &PublicRecord::from(&token)).unwrap();
}
#[test]
fn amount_parser_is_exact_and_rejects_lossy_or_ambiguous_inputs() {
    assert_eq!(parse_units("0.000000001", 9).unwrap(), "1");
    assert_eq!(parse_units("1.23", 6).unwrap(), "1230000");
    for value in [
        "0",
        "-1",
        "1e3",
        "NaN",
        "1,5",
        " 1",
        "1.",
        ".1",
        "1.0000000001",
    ] {
        assert!(parse_units(value, 9).is_err(), "{value}");
    }
}
#[test]
fn monero_keys_are_private_typed_and_backed_up_with_two_factors() {
    let secret = wv_core::monero_keys::generate().unwrap();
    let (file, store) = create(Network::Monero, secret.to_string());
    assert_eq!(file.header.metadata.records[0].asset.decimals, 12);
    assert!(file.header.phone_only);
    let public = serde_json::to_string(&file.header.metadata).unwrap();
    let keys: wv_core::monero_keys::MoneroKeys = serde_json::from_str(&secret).unwrap();
    assert!(!public.contains(&keys.view));
    assert!(!public.contains(&keys.spend));
    let key = unwrap_factor(
        &decode(&store.factors[&file.header.vault_id].wrapped).unwrap(),
        PIN,
    )
    .unwrap();
    let inner = open_outer(&file, &key).unwrap();
    let records = open_inner(&file, &inner, PASSWORD).unwrap();
    assert_eq!(records[0].private_key, *secret);
    let mut corrupt = file.header.metadata.records[0].address.clone();
    corrupt.replace_range(94..95, "0");
    assert!(wv_core::monero_keys::validate_address(&corrupt).is_err());
    let bad=json!({"format":"monero-keys-v1","spend":"00".repeat(32),"view":keys.view,"restore_height":0}).to_string();
    assert!(wv_core::monero_keys::derive_address(&bad).is_err());
    let address="4ADT1BtbxqEWeMKp9GgPr2NeyJXXtNxvoDawpyA4WpzFcGcoHUvXeijE66DNfohE9r1bQYaBiQjEtKE7CtkTdLwiDznFzra";
    wv_core::monero_keys::validate_address(address).unwrap();
}

#[test]
fn rotation_preserves_old_recovery_path_and_authenticates_new_password_and_factor() {
    let (old, store) = create(Network::Solana, bs58::encode([7u8; 32]).into_string());
    let old_factor = store.factors[&old.header.vault_id].wrapped.clone();
    let mut req = request("rotate_on_phone");
    req["file"] = json!(old);
    req["new_vault_id"] = json!(Uuid::new_v4());
    req["new_record_id"] = json!(Uuid::new_v4());
    let prepared = phone::prepare_local(
        &req,
        PIN,
        store,
        "paired",
        &LocalSecrets {
            password: PASSWORD.into(),
            new_password: "New synthetic password 789!".into(),
            private_key: String::new(),
        },
    )
    .unwrap();
    let file: VaultFile = serde_json::from_value(prepared.response["payload"].clone()).unwrap();
    assert_ne!(file.header.vault_id, old.header.vault_id);
    assert_eq!(file.header.wallet_id, old.header.wallet_id);
    assert!(file.header.phone_only);
    assert_eq!(prepared.store.factors.len(), 2);
    assert_eq!(
        prepared.store.factors[&old.header.vault_id].wrapped,
        old_factor
    );
    let new_factor = &prepared.store.factors[&file.header.vault_id];
    let key = unwrap_factor(&decode(&new_factor.wrapped).unwrap(), PIN).unwrap();
    let inner = open_outer(&file, &key).unwrap();
    assert!(open_inner(&file, &inner, PASSWORD).is_err());
    let records = open_inner(&file, &inner, "New synthetic password 789!").unwrap();
    assert_eq!(
        records[0].private_key,
        bs58::encode([7u8; 32]).into_string()
    );
    let old_key = unwrap_factor(&decode(&old_factor).unwrap(), PIN).unwrap();
    assert!(open_outer(&file, &old_key).is_err());
    assert!(open_inner(&old, &open_outer(&old, &old_key).unwrap(), PASSWORD).is_ok());
}

#[test]
fn bitcoin_signer_checks_previous_transactions_change_and_every_output() {
    use bitcoin::{absolute, consensus::serialize, Address, Amount, ScriptBuf, Transaction, TxOut};
    use std::str::FromStr;
    use wv_core::bitcoin_transfer::{Input, Plan};
    let private = format!("{:064x}", 1);
    let address = wv_core::addresses::derive_address(&Network::Bitcoin, &private).unwrap();
    let to = wv_core::addresses::derive_address(&Network::Bitcoin, &format!("{:064x}", 2)).unwrap();
    let record = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Synthetic BTC".into(),
        private_key: private,
        asset: Asset {
            network: Network::Bitcoin,
            symbol: "BTC".into(),
            contract: None,
            decimals: 8,
        },
        address: address.clone(),
    };
    let previous = Transaction {
        version: bitcoin::transaction::Version::TWO,
        lock_time: absolute::LockTime::ZERO,
        input: vec![bitcoin::TxIn::default()],
        output: vec![TxOut {
            value: Amount::from_sat(100_000),
            script_pubkey: Address::from_str(&address)
                .unwrap()
                .assume_checked()
                .script_pubkey(),
        }],
    };
    let plan = Plan {
        from: address,
        to,
        satoshis: 40_000,
        fee_satoshis: 1000,
        registered_change: None,
        change_satoshis: 59_000,
        inputs: vec![Input {
            txid: previous.compute_txid().to_string(),
            vout: 0,
            previous_transaction: hex::encode(serialize(&previous)),
        }],
    };
    let transfer = TransferPlan::Bitcoin {
        transfer: plan.clone(),
    };
    let signed = sign(&transfer, &record).unwrap();
    verify(&signed, &PublicRecord::from(&record)).unwrap();
    let mut bad = plan.clone();
    bad.fee_satoshis += 1;
    assert!(bad.validate(&PublicRecord::from(&record)).is_err());
    let mut bad = plan.clone();
    bad.inputs.push(bad.inputs[0].clone());
    assert!(bad.validate(&PublicRecord::from(&record)).is_err());
    let mut bad = plan.clone();
    let mut changed = previous.clone();
    changed.output[0].value = Amount::from_sat(200_000);
    bad.inputs[0].previous_transaction = hex::encode(serialize(&changed));
    assert!(bad.validate(&PublicRecord::from(&record)).is_err());
    let mut bad = signed.clone();
    let mut tx: Transaction =
        bitcoin::consensus::deserialize(&hex::decode(&bad.raw).unwrap()).unwrap();
    tx.output.push(TxOut {
        value: Amount::from_sat(1),
        script_pubkey: ScriptBuf::new(),
    });
    bad.raw = hex::encode(serialize(&tx));
    bad.txid = tx.compute_txid().to_string();
    assert!(verify(&bad, &PublicRecord::from(&record)).is_err());
}

#[test]
fn classic_spl_checked_transfer_binds_mint_owner_amount_and_account_creation() {
    let private = bs58::encode([7u8; 32]).into_string();
    let from = wv_core::addresses::derive_address(&Network::Solana, &private).unwrap();
    let to = bs58::encode([8u8; 32]).into_string();
    let mint = bs58::encode([9u8; 32]).into_string();
    let record = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Synthetic SPL".into(),
        private_key: private,
        asset: Asset {
            network: Network::Solana,
            symbol: "TEST".into(),
            decimals: 6,
            contract: Some(mint.clone()),
        },
        address: from.clone(),
    };
    for create in [false, true] {
        let plan = wv_core::solana_token::Plan {
            source_ata: wv_core::solana_token::associated(&from, &mint).unwrap(),
            destination_ata: wv_core::solana_token::associated(&to, &mint).unwrap(),
            from: from.clone(),
            to: to.clone(),
            mint: mint.clone(),
            amount: 123456,
            decimals: 6,
            create_destination: create,
            blockhash: bs58::encode([10u8; 32]).into_string(),
            fee_lamports: 5000,
            rent_lamports: if create { 2039280 } else { 0 },
        };
        let transfer = TransferPlan::SolanaToken {
            transfer: plan.clone(),
        };
        let signed = sign(&transfer, &record).unwrap();
        verify(&signed, &PublicRecord::from(&record)).unwrap();
        let mut bad = plan.clone();
        bad.destination_ata = from.clone();
        assert!(bad.validate(&PublicRecord::from(&record)).is_err());
        let mut bad = signed.clone();
        if let TransferPlan::SolanaToken { transfer } = &mut bad.plan {
            transfer.amount += 1;
        }
        assert!(verify(&bad, &PublicRecord::from(&record)).is_err());
        let summary = plan.summary(&PublicRecord::from(&record)).unwrap();
        assert_eq!(summary["contract"], mint);
        assert_eq!(summary["amount"], "0.123456");
        // Exact compiled TransferChecked instruction, 12 + u64 amount + decimals; no approve.
        let raw = wv_core::crypto::decode(&signed.raw).unwrap();
        let expected = [12, 64, 226, 1, 0, 0, 0, 0, 0, 6];
        assert_eq!(&raw[raw.len() - 10..], &expected);
    }
}

#[test]
fn prechange_v1_golden_file_still_opens_without_aad_migration() {
    let file = VaultFile::parse(include_bytes!("vectors/legacy-v1-synthetic.json")).unwrap();
    assert!(!file.header.phone_only);
    let inner = open_outer(&file, &[17u8; 32]).unwrap();
    let records = open_inner(&file, &inner, "Public synthetic password!").unwrap();
    assert_eq!(records.len(), 1);
    assert_eq!(records[0].private_key, format!("{:064x}", 1));
}
