use serde_json::{json, Value};
use tempfile::TempDir;
use uuid::Uuid;
use wv_core::{
    crypto::*,
    format::*,
    manual_channel::*,
    manual_service,
    phone::{self, PhoneStore},
    service::Request,
    storage::{atomic_create, bounded_read, Store},
};
const PIN: &str = "72645183";
const PASSWORD: &str = "Synthetic offline wallet password 2026";
fn copy(store: &PhoneStore) -> PhoneStore {
    serde_json::from_slice(&serde_json::to_vec(store).unwrap()).unwrap()
}
fn pair(dir: &TempDir, store: PhoneStore, pin: &str) -> PhoneStore {
    wv_core::master::Master::create(dir.path(), PASSWORD).unwrap();
    let challenge = PairSession::start(dir.path()).unwrap();
    let (store, reply) = phone_pair(
        &serde_json::to_string(&challenge.challenge).unwrap(),
        pin,
        store,
    )
    .unwrap();
    let decoded = wv_core::manual_words::decode(&reply).unwrap();
    assert_eq!(decoded.len(), 113);
    let pending = challenge.finish(dir.path(), &reply).unwrap();
    let session = DesktopSession::start(
        dir.path(),
        &Approval::ConfirmPair {
            comparison_code: pending["comparison_code"].as_str().unwrap().into(),
        },
    )
    .unwrap();
    let (store, _, _) = PhoneSession::open(&serde_json::to_string(&session.packet).unwrap(), store)
        .unwrap()
        .prepare(pin)
        .unwrap();
    atomic_create(
        &dir.path().join("phone.pairing"),
        &bounded_read(&dir.path().join("pair.pending"), 4096).unwrap(),
    )
    .unwrap();
    store
}
fn create(dir: &TempDir, network: Network, policy: &str) -> VaultFile {
    let (symbol, decimals) = match network {
        Network::Bitcoin => ("BTC", 8),
        Network::Solana => ("SOL", 9),
        Network::Tron => ("TRX", 6),
        Network::Monero => ("XMR", 12),
        _ => ("ETH", 18),
    };
    let result = manual_service::execute(
        Request::CreateOffline {
            transfer_tokens: false,
            restore_height: 0,
            root: dir.path().into(),
            wallet_id: None,
            name: "Offline synthetic wallet".into(),
            label: symbol.into(),
            asset: Asset {
                network,
                symbol: symbol.into(),
                contract: None,
                decimals,
            },
            password: PASSWORD.into(),
            recovery_policy: policy.into(),
        },
        &mut |_| panic!("No phone or network event is permitted during offline creation"),
        &mut |_| panic!("No phone response is permitted during offline creation"),
    )
    .unwrap();
    assert_eq!(result["double_encrypted"], true);
    assert_eq!(result["phone_required_during_creation"], false);
    assert!(!result.to_string().contains("private_key"));
    Store::new(dir.path())
        .unwrap()
        .get(Uuid::parse_str(result["vault_id"].as_str().unwrap()).unwrap())
        .unwrap()
}
fn approve(
    dir: &TempDir,
    store: PhoneStore,
    file: &VaultFile,
    pin: &str,
) -> (PhoneStore, zeroize::Zeroizing<[u8; 32]>) {
    let session = DesktopSession::start(
        dir.path(),
        &Approval::Unlock {
            file: file.clone(),
            approval: Intent::Verify,
        },
    )
    .unwrap();
    let (store, _, code) =
        PhoneSession::open(&serde_json::to_string(&session.packet).unwrap(), store)
            .unwrap()
            .prepare(pin)
            .unwrap();
    let key = session.finish(&code).unwrap();
    (store, key)
}
#[test]
fn all_requested_networks_create_fully_encrypted_without_phone_or_rpc_and_unlock_only_with_factors()
{
    let dir = TempDir::new().unwrap();
    let mut store = pair(&dir, phone::initialize(PIN).unwrap(), PIN);
    for network in [
        Network::Bitcoin,
        Network::Ethereum,
        Network::Solana,
        Network::Tron,
        Network::Monero,
    ] {
        let file = create(&dir, network.clone(), "strict_pin");
        assert_eq!(file.header.version, 2);
        let address = &file.header.metadata.records[0].address;
        wv_core::addresses::validate_address(&network, address).unwrap();
        assert!(open_outer(&file, &[0; 32]).is_err());
        let (updated, key) = approve(&dir, store, &file, PIN);
        store = updated;
        let inner = open_outer(&file, &key).unwrap();
        assert!(open_inner(&file, &inner, "wrong password").is_err());
        let master = wv_core::master::Master::for_file(dir.path(), PASSWORD, &file).unwrap();
        let records = open_inner(&file, &inner, master.token()).unwrap();
        assert_eq!(records[0].address, *address);
        assert!(!serde_json::to_string(&file)
            .unwrap()
            .contains(&records[0].private_key));
    }
}
#[test]
fn pre_creation_phone_root_backup_recovers_future_keys_without_creating_new_user_pins() {
    let dir = TempDir::new().unwrap();
    let original = pair(&dir, phone::initialize(PIN).unwrap(), PIN);
    // Backup before any wallet exists: it must still cover future offline strict creations.
    let (backup, recovery) = phone::backup_factors(&original, PIN).unwrap();
    assert_eq!(
        serde_json::from_str::<Value>(&backup).unwrap()["version"],
        2
    );
    let strict = create(&dir, Network::Solana, "strict_pin");
    let fresh_pin = "82645173";
    assert!(phone::restore_factors_rekey(
        phone::initialize(fresh_pin).unwrap(),
        &backup,
        &recovery,
        "00000000",
        fresh_pin
    )
    .is_err());
    let restored = phone::restore_factors_rekey(
        phone::initialize(fresh_pin).unwrap(),
        &backup,
        &recovery,
        PIN,
        fresh_pin,
    )
    .unwrap();
    assert!(restored.offline_no_backup_root.is_none());
    assert!(restored.factors.is_empty());
    let replacement = TempDir::new().unwrap();
    let restored = pair(&replacement, restored, fresh_pin);
    let (_restored, key) = approve(&replacement, restored, &strict, fresh_pin);
    let inner = open_outer(&strict, &key).unwrap();
    let master = wv_core::master::Master::for_file(dir.path(), PASSWORD, &strict).unwrap();
    assert!(open_inner(&strict, &inner, master.token()).is_ok());
}
#[test]
fn wrong_pin_wrong_phone_capsule_tampering_and_metadata_downgrade_are_rejected() {
    let dir = TempDir::new().unwrap();
    let original = pair(&dir, phone::initialize(PIN).unwrap(), PIN);
    let file = create(&dir, Network::Solana, "strict_pin");
    let mut wrong = phone::initialize(PIN).unwrap();
    assert!(wv_core::offline_keys::register(&file, &mut wrong, PIN).is_err());
    assert!(wv_core::offline_keys::register(&file, &mut copy(&original), "00000000").is_err());
    let mut changed = file.clone();
    changed.header.recovery_policy = "no_factor_backup".into();
    assert!(wv_core::offline_keys::register(&changed, &mut copy(&original), PIN).is_err());
    for field in ["wrapped", "body"] {
        let mut document: Value =
            serde_json::from_slice(&decode(&file.ciphertext).unwrap()).unwrap();
        let mut bytes = decode(document[field].as_str().unwrap()).unwrap();
        bytes[10] ^= 1;
        document[field] = json!(encode(&bytes));
        let mut changed = file.clone();
        changed.ciphertext = encode(&serde_json::to_vec(&document).unwrap());
        let mut phone = copy(&original);
        assert!(wv_core::offline_keys::register(&changed, &mut phone, PIN).is_err());
        assert!(phone.factors.is_empty());
    }
    let mut changed = file.clone();
    changed.header.metadata.name = "attacker".into();
    assert!(wv_core::offline_keys::register(&changed, &mut copy(&original), PIN).is_err());
    let (registered, _) = approve(&dir, original, &file, PIN);
    let mut changed = file.clone();
    changed.header.revision += 1;
    let mut registered = registered;
    assert!(wv_core::offline_keys::register(&changed, &mut registered, PIN).is_ok());
    let session = DesktopSession::start(
        dir.path(),
        &Approval::Unlock {
            file: changed,
            approval: Intent::Verify,
        },
    )
    .unwrap();
    assert!(
        PhoneSession::open(&serde_json::to_string(&session.packet).unwrap(), registered)
            .unwrap()
            .prepare(PIN)
            .is_err()
    );
}

#[test]
fn stablecoin_presets_generate_offline_and_monero_preserves_selected_restore_height() {
    let dir = TempDir::new().unwrap();
    let mut phone = pair(&dir, phone::initialize(PIN).unwrap(), PIN);
    let presets: Vec<Asset> =
        serde_json::from_str(include_str!("../../../apps/windows/TokenAssets.json")).unwrap();
    assert_eq!(presets.len(), 7);
    for asset in presets.into_iter().chain([Asset {
        network: Network::Monero,
        symbol: "XMR".into(),
        contract: None,
        decimals: 12,
    }]) {
        validate_asset(&asset).unwrap();
        let height = if asset.network == Network::Monero {
            42
        } else {
            0
        };
        let expected = asset.clone();
        let result = manual_service::execute(
            Request::CreateOffline {
                transfer_tokens: false,
                root: dir.path().into(),
                wallet_id: None,
                name: "Synthetic token wallet".into(),
                label: asset.symbol.clone(),
                asset,
                password: PASSWORD.into(),
                recovery_policy: "strict_pin".into(),
                restore_height: height,
            },
            &mut |_| panic!("Offline creation requested interaction"),
            &mut |_| panic!("Offline creation requested phone"),
        )
        .unwrap();
        let file = Store::new(dir.path())
            .unwrap()
            .get(Uuid::parse_str(result["vault_id"].as_str().unwrap()).unwrap())
            .unwrap();
        assert_eq!(file.header.metadata.records[0].asset, expected);
        let (updated, key) = approve(&dir, phone, &file, PIN);
        phone = updated;
        let inner = open_outer(&file, &key).unwrap();
        let master = wv_core::master::Master::for_file(dir.path(), PASSWORD, &file).unwrap();
        let records = open_inner(&file, &inner, master.token()).unwrap();
        assert_eq!(
            wv_core::addresses::derive_address(&expected.network, &records[0].private_key).unwrap(),
            records[0].address
        );
        if expected.network == Network::Monero {
            let keys: Value = serde_json::from_str(&records[0].private_key).unwrap();
            assert_eq!(keys["restore_height"], 42);
        }
        assert!(!serde_json::to_string(&file)
            .unwrap()
            .contains(&records[0].private_key));
    }
}

#[test]
fn record_organization_and_password_only_delete_preserve_other_ciphertexts() {
    let dir = TempDir::new().unwrap();
    let _phone = pair(&dir, phone::initialize(PIN).unwrap(), PIN);
    let a = create(&dir, Network::Ethereum, "strict_pin");
    let b = create(&dir, Network::Solana, "strict_pin");
    let store = Store::new(dir.path()).unwrap();
    let before = serde_json::to_vec(&store.get(a.header.vault_id).unwrap()).unwrap();
    let update = |password: &str, expected| {
        manual_service::execute(
            Request::UpdateRecord {
                root: dir.path().into(),
                vault_id: a.header.vault_id,
                expected_revision: a.header.revision,
                organization_revision: expected,
                password: password.into(),
                label: "Renamed savings key".into(),
                wallet_id: b.header.wallet_id,
            },
            &mut |_| panic!("No phone required for metadata"),
            &mut |_| panic!("No phone required"),
        )
    };
    assert!(update("wrong", 0).is_err());
    assert!(!dir.path().join(wv_core::organization::FILE).exists());
    update(PASSWORD, 0).unwrap();
    assert!(update(PASSWORD, 0).is_err());
    let org = wv_core::organization::load(dir.path()).unwrap();
    assert_eq!(
        org.entries[&a.header.vault_id].wallet_id,
        b.header.wallet_id
    );
    assert_eq!(org.entries[&a.header.vault_id].label, "Renamed savings key");
    assert_eq!(
        before,
        serde_json::to_vec(&store.get(a.header.vault_id).unwrap()).unwrap()
    );
    // The same actions must mutate the RAM/SFTP snapshot, never create a local profile.
    let ram = dir.path().join("absent-ram-profile");
    let mut snapshot = wv_core::profile_fs::Snapshot::default();
    for relative in [
        "vault.credential".to_string(),
        wv_core::organization::FILE.to_string(),
        format!("vaults/{}.wvlt", a.header.vault_id),
        format!("vaults/{}.wvlt", b.header.vault_id),
    ] {
        snapshot.files.insert(
            relative.clone(),
            encode(&std::fs::read(dir.path().join(relative)).unwrap()),
        );
    }
    wv_core::profile_fs::activate(&ram, snapshot).unwrap();
    struct ClearRam;
    impl Drop for ClearRam {
        fn drop(&mut self) {
            wv_core::profile_fs::clear();
        }
    }
    let clear = ClearRam;
    let checkpoints = std::rc::Rc::new(std::cell::Cell::new(0));
    let observed = checkpoints.clone();
    wv_core::profile_fs::set_checkpoint(move |_| {
        observed.set(observed.get() + 1);
        Ok(())
    });
    manual_service::execute(
        Request::UpdateRecord {
            root: ram.clone(),
            vault_id: a.header.vault_id,
            expected_revision: a.header.revision,
            organization_revision: 1,
            password: PASSWORD.into(),
            label: "RAM/SFTP label".into(),
            wallet_id: b.header.wallet_id,
        },
        &mut |_| panic!(),
        &mut |_| panic!(),
    )
    .unwrap();
    manual_service::execute(
        Request::DeleteRecord {
            root: ram.clone(),
            vault_id: a.header.vault_id,
            expected_revision: a.header.revision,
            password: PASSWORD.into(),
        },
        &mut |_| panic!(),
        &mut |_| panic!(),
    )
    .unwrap();
    let exported = wv_core::profile_fs::snapshot();
    assert!(!exported
        .files
        .contains_key(&format!("vaults/{}.wvlt", a.header.vault_id)));
    assert!(exported
        .files
        .contains_key(&format!("vaults/{}.wvlt", b.header.vault_id)));
    assert!(exported.files.contains_key(wv_core::organization::FILE));
    assert!(checkpoints.get() >= 2);
    assert!(!ram.exists());
    drop(clear);
    let delete = |password: &str, revision| {
        manual_service::execute(
            Request::DeleteRecord {
                root: dir.path().into(),
                vault_id: a.header.vault_id,
                expected_revision: revision,
                password: password.into(),
            },
            &mut |_| panic!("No phone required for deletion"),
            &mut |_| panic!("No phone required"),
        )
    };
    assert!(delete("wrong", a.header.revision).is_err());
    assert!(delete(PASSWORD, a.header.revision + 1).is_err());
    assert!(store.get(a.header.vault_id).is_ok());
    delete(PASSWORD, a.header.revision).unwrap();
    assert!(store.get(a.header.vault_id).is_err());
    assert_eq!(store.list().unwrap().len(), 1);
    assert_eq!(
        serde_json::to_vec(&b).unwrap(),
        serde_json::to_vec(&store.get(b.header.vault_id).unwrap()).unwrap()
    );
}

#[test]
fn batch_items_share_one_wallet_and_create_independent_encrypted_keys() {
    let dir = TempDir::new().unwrap();
    let mut phone = pair(&dir, phone::initialize(PIN).unwrap(), PIN);
    let wallet = Uuid::new_v4();
    let mut addresses = std::collections::BTreeSet::new();
    let mut ids = std::collections::BTreeSet::new();
    for network in [Network::Ethereum, Network::Solana] {
        for index in 1..=2 {
            let asset = Asset {
                network: network.clone(),
                symbol: if network == Network::Solana {
                    "SOL"
                } else {
                    "ETH"
                }
                .into(),
                contract: None,
                decimals: if network == Network::Solana { 9 } else { 18 },
            };
            let result = manual_service::execute(
                Request::CreateOffline {
                    transfer_tokens: false,
                    root: dir.path().into(),
                    wallet_id: Some(wallet),
                    name: "Batch wallet".into(),
                    label: format!("Main {index}"),
                    asset,
                    password: PASSWORD.into(),
                    recovery_policy: "strict_pin".into(),
                    restore_height: 0,
                },
                &mut |_| panic!("Batch needs no phone"),
                &mut |_| panic!("Batch needs no response"),
            )
            .unwrap();
            assert_eq!(result["wallet_id"], wallet.to_string());
            assert!(!result.to_string().contains("private_key"));
            let id = Uuid::parse_str(result["vault_id"].as_str().unwrap()).unwrap();
            assert!(ids.insert(id));
            let file = Store::new(dir.path()).unwrap().get(id).unwrap();
            assert_eq!(file.header.wallet_id, wallet);
            assert_eq!(
                file.header.metadata.records[0].label,
                format!("Main {index}")
            );
            assert!(addresses.insert(file.header.metadata.records[0].address.clone()));
            let (next, key) = approve(&dir, phone, &file, PIN);
            phone = next;
            let inner = open_outer(&file, &key).unwrap();
            let master = wv_core::master::Master::for_file(dir.path(), PASSWORD, &file).unwrap();
            let secret = open_inner(&file, &inner, master.token()).unwrap();
            assert!(!serde_json::to_string(&file)
                .unwrap()
                .contains(&secret[0].private_key));
        }
    }
    assert_eq!(Store::new(dir.path()).unwrap().list().unwrap().len(), 4);
}
