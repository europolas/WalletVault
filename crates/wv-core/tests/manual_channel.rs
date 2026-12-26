use serde_json::{json, Value};
use tempfile::TempDir;
use uuid::Uuid;
use wv_core::{
    crypto::*,
    format::*,
    manual_channel::*,
    phone::{self, PhoneStore},
    storage::{atomic_create, bounded_read},
    transactions,
};
use zeroize::Zeroizing;
const PIN: &str = "72645183";
const PASSWORD: &str = "synthetic-long-pc-password-2026";

fn copy_phone(store: &PhoneStore) -> PhoneStore {
    serde_json::from_slice(&Zeroizing::new(serde_json::to_vec(store).unwrap())).unwrap()
}
fn enrolled() -> (TempDir, PhoneStore) {
    let dir = TempDir::new().unwrap();
    let pair = PairSession::start(dir.path()).unwrap();
    let qr = serde_json::to_string(&pair.challenge).unwrap();
    let (store, reply) = phone_pair(&qr, PIN, phone::initialize(PIN).unwrap()).unwrap();
    assert_eq!(reply.split_whitespace().count() - 1, 88);
    let decoded = wv_core::manual_words::decode(&reply).unwrap();
    let root = unwrap_factor(&decode(store.manual_root.as_ref().unwrap()).unwrap(), PIN).unwrap();
    assert_ne!(&decoded[..32], &root[..]);
    let pending = pair.finish(dir.path(), &reply).unwrap();
    let confirm = DesktopSession::start(
        dir.path(),
        &Approval::ConfirmPair {
            comparison_code: pending["comparison_code"].as_str().unwrap().into(),
        },
    )
    .unwrap();
    let phone =
        PhoneSession::open(&serde_json::to_string(&confirm.packet).unwrap(), store).unwrap();
    let (store, comparison, empty) = phone.prepare(PIN).unwrap();
    assert!(empty.is_empty());
    assert_eq!(comparison, pending["comparison_code"]);
    let bytes = bounded_read(&dir.path().join("pair.pending"), 4096).unwrap();
    atomic_create(&dir.path().join("phone.pairing"), &bytes).unwrap();
    std::fs::remove_file(dir.path().join("pair.pending")).unwrap();
    (dir, store)
}
fn pending() -> (OuterHeader, Zeroizing<Vec<u8>>, String) {
    let private = bs58::encode([7u8; 32]).into_string();
    let record = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "synthetic SOL".into(),
        address: wv_core::addresses::derive_address(&Network::Solana, &private).unwrap(),
        private_key: private.clone(),
        asset: Asset {
            network: Network::Solana,
            symbol: "SOL".into(),
            contract: None,
            decimals: 9,
        },
    };
    let header = OuterHeader {
        credential_id: None,
        magic: "WalletVault".into(),
        version: VERSION,
        vault_id: Uuid::new_v4(),
        wallet_id: Uuid::new_v4(),
        recovery_policy: "strict_pin".into(),
        revision: 1,
        factor_epoch: 1,
        nonce: encode(&[31u8; 24]),
        metadata: Metadata {
            name: "Synthetic wallet".into(),
            records: vec![PublicRecord::from(&record)],
        },
        phone_only: false,
    };
    let inner = make_inner_for_header(&header, &[record], PASSWORD).unwrap();
    (header, inner, private)
}
fn seal(
    dir: &TempDir,
    store: PhoneStore,
    header: OuterHeader,
    inner: &[u8],
) -> (PhoneStore, VaultFile) {
    let session = DesktopSession::start(
        dir.path(),
        &Approval::Seal {
            header: header.clone(),
            inner: encode(inner),
        },
    )
    .unwrap();
    let qr = serde_json::to_string(&session.packet).unwrap();
    assert!(!qr.contains(PASSWORD));
    let p = PhoneSession::open(&qr, store).unwrap();
    assert_eq!(p.describe().unwrap()["financial_key_on_phone"], false);
    let (store, words, code) = p.prepare(PIN).unwrap();
    assert_eq!(words.split_whitespace().count() - 1, 64);
    assert_eq!(
        *wv_core::manual_words::decode(&words).unwrap(),
        *wv_core::manual_words::decode(&code).unwrap()
    );
    let key = session.finish(&words).unwrap();
    let file = seal_outer_with_nonce(header, inner, &key).unwrap();
    assert_eq!(
        store.factors[&file.header.vault_id].file_hash,
        digest(&serde_json::to_vec(&file).unwrap())
    );
    (store, file)
}
#[test]
fn full_double_encryption_approval_sign_cleanup_and_factor_recovery() {
    let (dir, store) = enrolled();
    let (header, inner, private) = pending();
    let (store, file) = seal(&dir, store, header, &inner);
    let record = &file.header.metadata.records[0];
    let plan = transactions::TransferPlan::Solana {
        from: record.address.clone(),
        to: wv_core::addresses::derive_address(
            &Network::Solana,
            &bs58::encode([9u8; 32]).into_string(),
        )
        .unwrap(),
        lamports: 1_000_000,
        blockhash: bs58::encode([4u8; 32]).into_string(),
        fee_lamports: 5000,
    };
    let s = DesktopSession::start(
        dir.path(),
        &Approval::Unlock {
            file: file.clone(),
            approval: Intent::Sign { plan: plan.clone() },
        },
    )
    .unwrap();
    let qr = serde_json::to_string(&s.packet).unwrap();
    assert!(!qr.contains(&private));
    let p = PhoneSession::open(&qr, store).unwrap();
    assert_eq!(p.describe().unwrap()["transfer"]["amount"], "0.001");
    let (store, words, _) = p.prepare(PIN).unwrap();
    let key = s.finish(&words).unwrap();
    let encrypted_inner = open_outer(&file, &key).unwrap();
    assert!(with_inner_records(&file, &encrypted_inner, "incorrect password", |_| Ok(())).is_err());
    let (signed, micros) = with_inner_records(&file, &encrypted_inner, PASSWORD, |records| {
        transactions::sign(&plan, &records[0])
    })
    .unwrap();
    transactions::verify(&signed, record).unwrap();
    assert!(micros > 0);
    assert!(!serde_json::to_string(&signed).unwrap().contains(&private));
    assert!(!serde_json::to_string(&store).unwrap().contains(&private));
    assert!(PhoneSession::open(&qr, copy_phone(&store)).is_err());
    let (backup, recovery) = phone::backup_factors(&store, PIN).unwrap();
    let restored =
        phone::restore_factors(phone::initialize(PIN).unwrap(), &backup, &recovery, PIN).unwrap();
    assert!(restored.manual_channels.is_empty());
    assert_eq!(
        restored.factors[&file.header.vault_id].file_hash,
        store.factors[&file.header.vault_id].file_hash
    );
    assert!(phone::restore_factors(
        phone::initialize(PIN).unwrap(),
        &backup,
        &recovery,
        "00000000"
    )
    .is_err());
}

#[test]
fn explicit_private_key_export_requires_phone_and_late_common_password() {
    use std::cell::RefCell;
    use wv_core::{manual_service, master::Master, service::Request, storage::Store};
    let (dir, store) = enrolled();
    let master = Master::create(dir.path(), PASSWORD).unwrap();
    let (mut header, previous_inner, private) = pending();
    let previous = VaultFile {
        header: header.clone(),
        ciphertext: String::new(),
    };
    let records = open_inner(&previous, &previous_inner, PASSWORD).unwrap();
    header.credential_id = Some(master.id);
    header.version = wv_core::offline_keys::VERSION;
    let inner = make_inner_for_header(&header, &records, master.token()).unwrap();
    let file = wv_core::offline_keys::seal(dir.path(), header, &inner, &random_key()).unwrap();
    Store::new(dir.path()).unwrap().insert(&file).unwrap();
    let before = serde_json::to_vec(&file).unwrap();
    for (correct_password, correct_reply, expected_success) in [
        (false, true, false),
        (true, false, false),
        (true, true, true),
    ] {
        let inputs = RefCell::new(std::collections::VecDeque::new());
        let mut events = Vec::new();
        let result = manual_service::execute(
            Request::Export {
                root: dir.path().into(),
                host: String::new(),
                vault_id: file.header.vault_id,
                password: PASSWORD.into(),
            },
            &mut |event| {
                assert!(!event.to_string().contains(&private));
                assert!(!event.to_string().contains(PASSWORD));
                if event["event"] == "manual_required" {
                    assert_eq!(event["purpose"], "export_private_key");
                    let mut collector = wv_core::airgap::Collector::default();
                    let mut packet = None;
                    for frame in event["frames"].as_array().unwrap() {
                        if let Some(text) = collector.push(frame.as_str().unwrap()).unwrap() {
                            packet = Some(text);
                        }
                    }
                    let session = PhoneSession::open(&packet.unwrap(), copy_phone(&store)).unwrap();
                    assert_eq!(
                        session.describe().unwrap()["operation"],
                        "export_private_key"
                    );
                    let (_, _, response) = session.prepare(PIN).unwrap();
                    inputs.borrow_mut().push_back(Zeroizing::new(
                        json!({"response":if correct_reply {response} else {"AAAA".into()}})
                            .to_string(),
                    ));
                } else if event["event"] == "secret_required" {
                    inputs.borrow_mut().push_back(Zeroizing::new(json!({"password":if correct_password {PASSWORD} else {"Incorrect PC password"}}).to_string()));
                } else {
                    panic!("Unexpected event");
                }
                events.push(event);
            },
            &mut |_| {
                inputs
                    .borrow_mut()
                    .pop_front()
                    .ok_or(wv_core::Error::Authentication)
            },
        );
        assert_eq!(result.is_ok(), expected_success);
        if let Ok(result) = result {
            assert_eq!(result["protocol"], "WalletVault/PrivateKeyExport/1");
            assert_eq!(result["key_format"], "solana_base58_keypair_64");
            let exported = result["record"]["private_key"].as_str().unwrap();
            assert_eq!(bs58::decode(exported).into_vec().unwrap().len(), 64);
            assert_eq!(
                wv_core::addresses::derive_address(&Network::Solana, exported).unwrap(),
                records[0].address
            );
        }
        assert_eq!(
            serde_json::to_vec(
                &Store::new(dir.path())
                    .unwrap()
                    .get(file.header.vault_id)
                    .unwrap()
            )
            .unwrap(),
            before
        );
        assert_eq!(events.len(), if correct_reply { 2 } else { 1 });
        assert_eq!(
            events
                .iter()
                .any(|event| event["event"] == "secret_required"),
            correct_reply
        );
    }
    assert!(manual_service::execute(
        Request::Export {
            root: dir.path().into(),
            host: String::new(),
            vault_id: file.header.vault_id,
            password: PASSWORD.into()
        },
        &mut |_| {},
        &mut |_| Err(wv_core::Error::Authentication)
    )
    .is_err());
}
#[test]
fn wrong_pin_modified_context_wrong_session_and_expiry_are_rejected() {
    let (dir, store) = enrolled();
    let (header, inner, _) = pending();
    let s = DesktopSession::start(
        dir.path(),
        &Approval::Seal {
            header: header.clone(),
            inner: encode(&inner),
        },
    )
    .unwrap();
    let original = serde_json::to_string(&s.packet).unwrap();
    let mut changed: Value = serde_json::from_str(&original).unwrap();
    changed["counter"] = json!(9999);
    assert!(PhoneSession::open(&changed.to_string(), copy_phone(&store)).is_err());
    assert!(PhoneSession::open(&original, copy_phone(&store))
        .unwrap()
        .prepare("00000000")
        .is_err());
    let (store, reply, _) = PhoneSession::open(&original, store)
        .unwrap()
        .prepare(PIN)
        .unwrap();
    let other = DesktopSession::start(
        dir.path(),
        &Approval::Seal {
            header: header.clone(),
            inner: encode(&inner),
        },
    )
    .unwrap();
    assert!(other.finish(&reply).is_err());
    assert!(s.finish("WV3C AAAA").is_err());
    let expired = DesktopSession::start_for(
        dir.path(),
        &Approval::Seal {
            header,
            inner: encode(&inner),
        },
        std::time::Duration::from_millis(1),
    )
    .unwrap();
    std::thread::sleep(std::time::Duration::from_millis(5));
    assert!(expired.finish(&reply).is_err());
    assert!(PhoneSession::open(&original, store).is_err());
}
#[test]
fn lost_creation_reply_can_recover_exact_file_without_new_financial_plaintext() {
    let (dir, store) = enrolled();
    let (header, inner, _) = pending();
    let (store, file) = seal(&dir, store, header.clone(), &inner);
    let (store, recovered) = seal(&dir, store, header.clone(), &inner);
    assert_eq!(
        serde_json::to_vec(&file).unwrap(),
        serde_json::to_vec(&recovered).unwrap()
    );
    let mut wrong = header;
    wrong.metadata.name = "changed pending data".into();
    let s = DesktopSession::start(
        dir.path(),
        &Approval::Seal {
            header: wrong,
            inner: encode(&inner),
        },
    )
    .unwrap();
    assert!(PhoneSession::open(&serde_json::to_string(&s.packet).unwrap(), store).is_err());
}
#[test]
fn enrollment_is_bound_to_specific_pc_challenge_and_root_never_reaches_pc() {
    let dir = TempDir::new().unwrap();
    let first = PairSession::start(dir.path()).unwrap();
    let challenge = serde_json::to_string(&first.challenge).unwrap();
    let (phone, reply) = phone_pair(&challenge, PIN, phone::initialize(PIN).unwrap()).unwrap();
    let other = PairSession::start(dir.path()).unwrap();
    assert!(other.finish(dir.path(), &reply).is_err());
    first.finish(dir.path(), &reply).unwrap();
    let stored = bounded_read(&dir.path().join("pair.pending"), 4096).unwrap();
    let root = unwrap_factor(&decode(phone.manual_root.as_ref().unwrap()).unwrap(), PIN).unwrap();
    assert!(!String::from_utf8_lossy(&stored).contains(&encode(root.as_ref())));
}

#[test]
fn missing_channel_secret_downgrade_and_valid_crc_but_forged_noise_are_rejected() {
    let (dir, store) = enrolled();
    let (header, inner, _) = pending();
    let session = DesktopSession::start(
        dir.path(),
        &Approval::Seal {
            header,
            inner: encode(&inner),
        },
    )
    .unwrap();
    let original = serde_json::to_string(&session.packet).unwrap();
    let mut without = copy_phone(&store);
    without
        .manual_channels
        .get_mut(&session.packet.desktop_public)
        .unwrap()
        .0 = encode(&[42u8; 32]);
    assert!(PhoneSession::open(&original, without).is_err());
    let mut downgraded: Value = serde_json::from_str(&original).unwrap();
    downgraded["protocol"] = json!("WalletVault/Airgap/1");
    assert!(PhoneSession::open(&downgraded.to_string(), copy_phone(&store)).is_err());
    let (store, reply, _) = PhoneSession::open(&original, store)
        .unwrap()
        .prepare(PIN)
        .unwrap();
    let mut forged = wv_core::manual_words::decode(&reply).unwrap();
    forged[79] ^= 1;
    // CRC is deliberately recomputed. Authentication must depend on Noise, not CRC.
    let encoded = wv_core::manual_words::code(&forged).unwrap();
    assert!(session.finish(&encoded).is_err());
    assert!(PhoneSession::open(&original, store).is_err());
    assert!(
        !wv_core::storage::bounded_read(&dir.path().join("phone.pairing"), 4096)
            .unwrap()
            .is_empty()
    );
}

#[test]
fn ten_minute_default_and_lower_density_second_pairing_qr_keep_legacy_compatibility() {
    use wv_core::airgap::{frame, Collector};
    let dir = TempDir::new().unwrap();
    let pair = PairSession::start(dir.path()).unwrap();
    assert_eq!(TTL, std::time::Duration::from_secs(600));
    assert_eq!(
        pair.challenge.expires_ms - pair.challenge.issued_ms,
        600_000
    );
    let mut legacy = pair.challenge.clone();
    legacy.expires_ms = legacy.issued_ms + 300_000;
    assert!(phone_pair(
        &serde_json::to_string(&legacy).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap()
    )
    .is_ok());
    legacy.expires_ms = legacy.issued_ms + 600_001;
    assert!(phone_pair(
        &serde_json::to_string(&legacy).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap()
    )
    .is_err());
    let (store, reply) = phone_pair(
        &serde_json::to_string(&pair.challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    let pending = pair.finish(dir.path(), &reply).unwrap();
    let code = pending["comparison_code"].as_str().unwrap();
    let confirm = DesktopSession::start(
        dir.path(),
        &Approval::ConfirmPair {
            comparison_code: code.into(),
        },
    )
    .unwrap();
    assert_eq!(
        confirm.packet.expires_ms - confirm.packet.issued_ms,
        600_000
    );
    let frames = confirm.packet.frames().unwrap();
    assert!(frames.len() > 1);
    assert!(frames.iter().all(|f| f.len() < 410));
    if let Ok(path) = std::env::var("WV_OPTICAL_FIXTURE") {
        // Optional local test handoff. Contains synthetic phone secrets: never publish it.
        std::fs::write(
            path,
            serde_json::to_vec(&json!({
                "store": store, "frames": frames, "comparison_code": code,
                "packet": confirm.packet, "pin": PIN
            }))
            .unwrap(),
        )
        .unwrap();
    }
    let mut collector = Collector::default();
    let mut text = None;
    for f in frames.iter().rev() {
        text = collector.push(f).unwrap();
    }
    let opened = PhoneSession::open(&text.unwrap(), store).unwrap();
    assert_eq!(opened.describe().unwrap()["operation"], "confirm_pair");
    let (_, comparison, response) = opened.prepare(PIN).unwrap();
    assert_eq!(comparison, code);
    assert!(response.is_empty());
    let largest = "x".repeat(120_000);
    let frames = frame(&largest).unwrap();
    assert!(frames.len() <= 180);
    let mut collector = Collector::default();
    let mut rebuilt = None;
    for f in frames {
        assert!(f.len() <= 1200);
        rebuilt = collector.push(&f).unwrap();
    }
    assert_eq!(rebuilt.as_deref(), Some(largest.as_str()));
}

#[test]
fn btc_and_evm_offline_signing_keeps_phone_approval_and_never_needs_an_endpoint() {
    use bitcoin::{absolute, consensus::serialize, Address, Amount, Transaction, TxOut};
    use std::{cell::RefCell, collections::VecDeque, str::FromStr};
    use wv_core::{manual_service, master::Master, service::Request, storage::Store};
    for (network, token) in [
        (Network::Bitcoin, false),
        (Network::Ethereum, false),
        (Network::Base, false),
        (Network::Arbitrum, false),
        (Network::Ethereum, true),
    ] {
        let (dir, phone) = enrolled();
        let master = Master::create(dir.path(), PASSWORD).unwrap();
        let private = format!("{:064x}", 1);
        let from = wv_core::addresses::derive_address(&network, &private).unwrap();
        let to = wv_core::addresses::derive_address(&network, &format!("{:064x}", 2)).unwrap();
        let btc = network == Network::Bitcoin;
        let asset = Asset {
            network: network.clone(),
            symbol: if btc {
                "BTC"
            } else if token {
                "USDC"
            } else {
                "ETH"
            }
            .into(),
            decimals: if btc {
                8
            } else if token {
                6
            } else {
                18
            },
            contract: token.then(|| "0x1111111111111111111111111111111111111111".into()),
        };
        let secret = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "Valueless offline signing fixture".into(),
            private_key: private.clone(),
            address: from.clone(),
            asset: asset.clone(),
        };
        let (mut header, _, _) = pending();
        header.credential_id = Some(master.id);
        header.version = wv_core::offline_keys::VERSION;
        header.metadata.records = vec![PublicRecord::from(&secret)];
        let inner = make_inner_for_header(&header, &[secret], master.token()).unwrap();
        let file = wv_core::offline_keys::seal(dir.path(), header, &inner, &random_key()).unwrap();
        Store::new(dir.path()).unwrap().insert(&file).unwrap();
        let plan = if btc {
            let previous = Transaction {
                version: bitcoin::transaction::Version::TWO,
                lock_time: absolute::LockTime::ZERO,
                input: vec![bitcoin::TxIn::default()],
                output: vec![TxOut {
                    value: Amount::from_sat(100_000),
                    script_pubkey: Address::from_str(&from)
                        .unwrap()
                        .assume_checked()
                        .script_pubkey(),
                }],
            };
            transactions::TransferPlan::Bitcoin {
                transfer: wv_core::bitcoin_transfer::Plan {
                    from: from.clone(),
                    to,
                    satoshis: 40_000,
                    fee_satoshis: 1000,
                    registered_change: None,
                    change_satoshis: 59_000,
                    inputs: vec![wv_core::bitcoin_transfer::Input {
                        txid: previous.compute_txid().to_string(),
                        vout: 0,
                        previous_transaction: hex::encode(serialize(&previous)),
                    }],
                },
            }
        } else {
            transactions::TransferPlan::Evm {
                network,
                from: from.clone(),
                to,
                amount: if token { "1000000" } else { "1000000000000000" }.into(),
                contract: asset.contract,
                nonce: 7,
                gas_limit: if token { 65000 } else { 21000 },
                gas_price: "1000000000".into(),
            }
        };
        let inputs = RefCell::new(VecDeque::new());
        let mut approvals = 0;
        let result = manual_service::execute(
            Request::SignTransfer {
                root: dir.path().into(),
                host: String::new(),
                vault_id: file.header.vault_id,
                plan: plan.clone(),
                endpoint: None,
                tron_api_key: None,
            },
            &mut |event| {
                assert!(!event.to_string().contains(&private));
                if event["event"] == "manual_required" {
                    approvals += 1;
                    let mut collector = wv_core::airgap::Collector::default();
                    let mut packet = None;
                    for frame in event["frames"].as_array().unwrap() {
                        if let Some(value) = collector.push(frame.as_str().unwrap()).unwrap() {
                            packet = Some(value);
                        }
                    }
                    let session = PhoneSession::open(&packet.unwrap(), copy_phone(&phone)).unwrap();
                    assert_eq!(session.describe().unwrap()["operation"], "sign_transfer");
                    let (_, _, reply) = session.prepare(PIN).unwrap();
                    inputs
                        .borrow_mut()
                        .push_back(Zeroizing::new(json!({"response":reply}).to_string()));
                } else if event["event"] == "secret_required" {
                    inputs
                        .borrow_mut()
                        .push_back(Zeroizing::new(json!({"password":PASSWORD}).to_string()));
                }
            },
            &mut |_| {
                inputs
                    .borrow_mut()
                    .pop_front()
                    .ok_or(wv_core::Error::Authentication)
            },
        )
        .unwrap();
        assert_eq!(approvals, 1);
        assert_eq!(result["network_freshness_checked"], false);
        assert_eq!(result["recent_blockhash_refreshed"], false);
        let signed: transactions::SignedTransfer =
            serde_json::from_value(result["signed"].clone()).unwrap();
        assert_eq!(signed.plan, plan);
        transactions::verify(&signed, &file.header.metadata.records[0]).unwrap();
        assert!(!result.to_string().contains(&private));
        assert!(!dir.path().join("transfers").exists());
    }
}

#[test]
fn desktop_snapshot_keeps_move_estimates_and_btc_change_intent() {
    use bitcoin::{absolute, consensus::serialize, Address, Amount, Transaction, TxIn, TxOut};
    use std::{
        io::{BufRead, BufReader, Write},
        net::TcpListener,
        str::FromStr,
        time::Duration,
    };
    use wv_core::{
        manual_service,
        service::{self, Request},
        storage::Store,
    };
    let (dir, phone) = enrolled();
    let (mut header, _, _) = pending();
    let secret = wv_core::phone::generate_private_key(&Network::Bitcoin).unwrap();
    let from = wv_core::addresses::derive_address(&Network::Bitcoin, &secret).unwrap();
    let recipient =
        wv_core::addresses::derive_address(&Network::Bitcoin, &format!("{:064x}", 7)).unwrap();
    let record = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Synthetic BTC".into(),
        address: from.clone(),
        private_key: secret.to_string(),
        asset: Asset {
            network: Network::Bitcoin,
            symbol: "BTC".into(),
            decimals: 8,
            contract: None,
        },
    };
    header.metadata.records = vec![PublicRecord::from(&record)];
    let vault_id = header.vault_id;
    let inner = make_inner_for_header(&header, &[record], PASSWORD).unwrap();
    let (_, file) = seal(&dir, phone, header, &inner);
    Store::new(dir.path()).unwrap().insert(&file).unwrap();
    let previous = Transaction {
        version: bitcoin::transaction::Version::TWO,
        lock_time: absolute::LockTime::ZERO,
        input: vec![TxIn::default()],
        output: vec![TxOut {
            value: Amount::from_sat(100_000),
            script_pubkey: Address::from_str(&from)
                .unwrap()
                .require_network(bitcoin::Network::Bitcoin)
                .unwrap()
                .script_pubkey(),
        }],
    };
    let txid = previous.compute_txid().to_string();
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = format!("http://{}", listener.local_addr().unwrap());
    let server = std::thread::spawn(move || {
        for expected in [
            "/block-height/0",
            "/fee-estimates",
            &format!("/address/{from}/utxo"),
            &format!("/tx/{txid}/hex"),
        ]
        .repeat(2)
        {
            let (mut stream, _) = listener.accept().unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            let mut reader = BufReader::new(&stream);
            let mut line = String::new();
            reader.read_line(&mut line).unwrap();
            assert_eq!(line.split_whitespace().nth(1), Some(expected));
            loop {
                line.clear();
                assert_ne!(reader.read_line(&mut line).unwrap(), 0);
                if line == "\r\n" {
                    break;
                }
            }
            let body = match expected {
                "/block-height/0" => {
                    "000000000019d6689c085ae165831e934ff763ae46a2a6c172b3f1b60a8ce26f".to_owned()
                }
                "/fee-estimates" => json!({"6":1}).to_string(),
                path if path.ends_with("/utxo") => {
                    json!([{"status":{"confirmed":true},"txid":txid,"vout":0,"value":100000}])
                        .to_string()
                }
                _ => hex::encode(serialize(&previous)),
            };
            write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                body.len(),
                body
            )
            .unwrap();
        }
    });
    let request = |protected_move| Request::PrepareTransfer {
        root: dir.path().to_owned(),
        vault_id,
        endpoint: endpoint.clone(),
        tron_api_key: None,
        recipient: recipient.clone(),
        amount: "0.0004".into(),
        maximum_bitcoin: false,
        protected_move,
    };
    assert!(service::execute(request(true), &mut |_| panic!()).is_err());
    let ordinary =
        manual_service::execute(request(false), &mut |_| panic!(), &mut |_| panic!()).unwrap();
    let movement =
        manual_service::execute_usb(request(true), &mut |_| panic!(), &mut |_| panic!()).unwrap();
    server.join().unwrap();
    assert!(ordinary.get("supplement").is_none());
    assert_eq!(movement["supplement"]["extra_fee"], "0");
    assert_eq!(ordinary["plan"], movement["plan"]);
    assert!(
        ordinary["plan"]["transfer"]["change_satoshis"]
            .as_u64()
            .unwrap()
            > 0
    );
    #[cfg(feature = "tpm-short")]
    {
        let plan = serde_json::from_value(ordinary["plan"]["transfer"].clone()).unwrap();
        let intent = wv_core::bitcoin_transfer::ChangeReview::intent(
            &plan,
            &file.header.metadata.records[0],
        )
        .unwrap();
        assert_eq!(ordinary["change_intent"], intent);
        assert_eq!(movement["change_intent"], intent);
    }
}
