use serde_json::{json, Value};
use uuid::Uuid;
use wv_core::{
    airgap::*,
    format::*,
    phone::{self, LocalSecrets},
    service::{self, Request},
    storage::Store,
};
const PIN: &str = "00123456";
#[test]
fn optical_pair_create_sign_restore_and_replay_rejection_without_tcp() {
    let root = tempfile::tempdir().unwrap();
    let challenge = start_pair(root.path()).unwrap();
    let (mut phone, response) = phone_pair(
        &serde_json::to_string(&challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    let result = finish_pair(
        root.path(),
        &challenge,
        &serde_json::to_string(&response).unwrap(),
    )
    .unwrap();
    service::execute(
        Request::ConfirmPair {
            root: root.path().into(),
            code: result["comparison_code"].as_str().unwrap().into(),
        },
        &mut |_| {},
    )
    .unwrap();
    let wallet = Uuid::new_v4();
    let id = Uuid::new_v4();
    let request = json!({"operation":"create_on_phone","vault_id":id,"record_id":Uuid::new_v4(),"wallet_id":wallet,"name":"Synthetic","label":"Airgap","recovery_policy":"strict_pin","asset":{"network":"solana","symbol":"SOL","decimals":9,"contract":null}});
    let desktop = DesktopSession::start(root.path(), request).unwrap();
    let frames = desktop.packet.frames().unwrap();
    let mut collector = Collector::default();
    let mut assembled = None;
    for text in frames.iter().rev() {
        assembled = collector.push(text).unwrap();
    }
    let packet = assembled.unwrap();
    let session = PhoneSession::open(&packet, phone).unwrap();
    let (updated, response) = session
        .prepare(
            PIN,
            &LocalSecrets {
                new_password: String::new(),
                password: "Synthetic password 123!".into(),
                private_key: bs58::encode([7u8; 32]).into_string(),
            },
        )
        .unwrap();
    phone = updated;
    let result = desktop
        .finish(&serde_json::to_string(&response).unwrap())
        .unwrap();
    let file: VaultFile = serde_json::from_value(result["payload"].clone()).unwrap();
    Store::new(root.path()).unwrap().insert(&file).unwrap();
    assert!(PhoneSession::open(
        &packet,
        serde_json::from_value(serde_json::to_value(&phone).unwrap()).unwrap()
    )
    .is_err());
    let plan = wv_core::transactions::TransferPlan::Solana {
        from: file.header.metadata.records[0].address.clone(),
        to: bs58::encode([8u8; 32]).into_string(),
        lamports: 123,
        fee_lamports: 5000,
        blockhash: bs58::encode([9u8; 32]).into_string(),
    };
    let desktop = DesktopSession::start(
        root.path(),
        json!({"operation":"sign_transfer","file":file,"plan":plan}),
    )
    .unwrap();
    let session =
        PhoneSession::open(&serde_json::to_string(&desktop.packet).unwrap(), phone).unwrap();
    let (_, response) = session
        .prepare(
            PIN,
            &LocalSecrets {
                new_password: String::new(),
                password: "Synthetic password 123!".into(),
                private_key: String::new(),
            },
        )
        .unwrap();
    let result = desktop
        .finish(&serde_json::to_string(&response).unwrap())
        .unwrap();
    let signed = serde_json::from_value(result["payload"].clone()).unwrap();
    wv_core::transactions::verify(&signed, &file.header.metadata.records[0]).unwrap();
}
#[test]
fn tampering_wrong_identity_mixed_frames_and_unpaired_phone_fail_closed() {
    let root = tempfile::tempdir().unwrap();
    let challenge = start_pair(root.path()).unwrap();
    let (phone, response) = phone_pair(
        &serde_json::to_string(&challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    let result = finish_pair(
        root.path(),
        &challenge,
        &serde_json::to_string(&response).unwrap(),
    )
    .unwrap();
    service::execute(
        Request::ConfirmPair {
            root: root.path().into(),
            code: result["comparison_code"].as_str().unwrap().into(),
        },
        &mut |_| {},
    )
    .unwrap();
    let desktop = DesktopSession::start(
        root.path(),
        json!({"operation":"verify_on_phone","file":{}}),
    )
    .unwrap();
    let mut bad = desktop.packet.clone();
    bad.session_id = Uuid::new_v4();
    assert!(PhoneSession::open(
        &serde_json::to_string(&bad).unwrap(),
        serde_json::from_value(serde_json::to_value(&phone).unwrap()).unwrap()
    )
    .is_err());
    assert!(PhoneSession::open(
        &serde_json::to_string(&desktop.packet).unwrap(),
        phone::initialize(PIN).unwrap()
    )
    .is_err());
    let many = frame(&"a".repeat(2000)).unwrap();
    let different = frame(&"b".repeat(2000)).unwrap();
    let mut collector = Collector::default();
    assert!(collector.push(&many[0]).unwrap().is_none());
    assert!(collector.push(&different[1]).is_err());
    assert!(Collector::default()
        .push("WVQR1|x|0|1000000000000|x|A")
        .is_err());
    // Pairing cannot reset an authenticated desktop's replay counter.
    assert!(phone_pair(&serde_json::to_string(&challenge).unwrap(), PIN, phone).is_err());
}
#[test]
fn qr_execute_commits_only_authenticated_expected_public_record() {
    let root = tempfile::tempdir().unwrap();
    let challenge = start_pair(root.path()).unwrap();
    let (mut phone, response) = phone_pair(
        &serde_json::to_string(&challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    let result = finish_pair(
        root.path(),
        &challenge,
        &serde_json::to_string(&response).unwrap(),
    )
    .unwrap();
    service::execute(
        Request::ConfirmPair {
            root: root.path().into(),
            code: result["comparison_code"].as_str().unwrap().into(),
        },
        &mut |_| {},
    )
    .unwrap();
    let mut frames = Vec::<String>::new();
    let result = execute(
        Request::CreateOnPhone {
            root: root.path().into(),
            host: String::new(),
            wallet_id: None,
            name: "Synthetic".into(),
            label: "Generated".into(),
            asset: Asset {
                network: Network::Monero,
                symbol: "XMR".into(),
                contract: None,
                decimals: 12,
            },
            recovery_policy: "strict_pin".into(),
        },
        &mut |event| {
            frames = serde_json::from_value(event["frames"].clone()).unwrap();
        },
        &mut || {
            // Callback ordering is exercised separately; captured request is handed off below through shared state.
            Err(wv_core::Error::Invalid("cancelled optical request"))
        },
    );
    assert!(result.is_err());
    assert!(Store::new(root.path()).unwrap().list().unwrap().is_empty());
    let mut collector = Collector::default();
    let mut text = None;
    for f in &frames {
        text = collector.push(f).unwrap();
    }
    let session = PhoneSession::open(&text.unwrap(), phone).unwrap();
    let (updated, response) = session
        .prepare(
            PIN,
            &LocalSecrets {
                new_password: String::new(),
                password: "Synthetic password 123!".into(),
                private_key: String::new(),
            },
        )
        .unwrap();
    phone = updated;
    let text = serde_json::to_string(&response).unwrap();
    let wire: Value = serde_json::from_str(&text).unwrap();
    assert!(wire.get("private_key").is_none());
    assert_eq!(phone.factors.len(), 1);
}

#[test]
fn dropped_qr_response_can_recover_the_exact_phone_cached_encrypted_file() {
    use std::cell::RefCell;
    let root = tempfile::tempdir().unwrap();
    let challenge = start_pair(root.path()).unwrap();
    let (phone, response) = phone_pair(
        &serde_json::to_string(&challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    let paired = finish_pair(
        root.path(),
        &challenge,
        &serde_json::to_string(&response).unwrap(),
    )
    .unwrap();
    service::execute(
        Request::ConfirmPair {
            root: root.path().into(),
            code: paired["comparison_code"].as_str().unwrap().into(),
        },
        &mut |_| {},
    )
    .unwrap();
    let frames = RefCell::new(Vec::<String>::new());
    let phone = RefCell::new(Some(phone));
    let creation = execute(
        Request::CreateOnPhone {
            root: root.path().into(),
            host: String::new(),
            wallet_id: None,
            name: "Synthetic".into(),
            label: "Recover me".into(),
            asset: Asset {
                network: Network::Solana,
                symbol: "SOL".into(),
                decimals: 9,
                contract: None,
            },
            recovery_policy: "strict_pin".into(),
        },
        &mut |event| {
            *frames.borrow_mut() = serde_json::from_value(event["frames"].clone()).unwrap()
        },
        &mut || {
            let mut collector = Collector::default();
            let mut packet = None;
            for f in &*frames.borrow() {
                packet = collector.push(f)?;
            }
            let session = PhoneSession::open(&packet.unwrap(), phone.borrow_mut().take().unwrap())?;
            let (updated, _lost_response) = session.prepare(
                PIN,
                &LocalSecrets {
                    password: "Synthetic password 123!".into(),
                    private_key: bs58::encode([7u8; 32]).into_string(),
                    new_password: String::new(),
                },
            )?;
            *phone.borrow_mut() = Some(updated);
            Err(wv_core::Error::Invalid("injected dropped optical response"))
        },
    );
    assert!(creation.is_err());
    let pending = wv_core::airgap::pending(root.path()).unwrap();
    assert_eq!(pending.len(), 1);
    let id = Uuid::parse_str(pending[0]["vault_id"].as_str().unwrap()).unwrap();
    let expected = serde_json::to_vec(
        phone
            .borrow()
            .as_ref()
            .unwrap()
            .delivery_cache
            .get(&id)
            .unwrap(),
    )
    .unwrap();
    let recovered = execute(
        Request::RecoverPending {
            root: root.path().into(),
            host: String::new(),
            vault_id: id,
        },
        &mut |event| {
            *frames.borrow_mut() = serde_json::from_value(event["frames"].clone()).unwrap()
        },
        &mut || {
            let mut collector = Collector::default();
            let mut packet = None;
            for f in &*frames.borrow() {
                packet = collector.push(f)?;
            }
            let session = PhoneSession::open(&packet.unwrap(), phone.borrow_mut().take().unwrap())?;
            let (updated, response) = session.prepare(PIN, &LocalSecrets::default())?;
            *phone.borrow_mut() = Some(updated);
            Ok(serde_json::to_string(&response)?)
        },
    )
    .unwrap();
    assert_eq!(recovered["recovered"], true);
    assert!(wv_core::airgap::pending(root.path()).unwrap().is_empty());
    assert_eq!(
        serde_json::to_vec(&Store::new(root.path()).unwrap().get(id).unwrap()).unwrap(),
        expected
    );
}
