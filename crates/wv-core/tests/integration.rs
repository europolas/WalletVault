use serde_json::{json, Value};
use std::sync::{Arc, Mutex};
use uuid::Uuid;
use wv_core::{
    format::*,
    phone::PhoneStore,
    protocol::{self, Challenge},
    service::{self, Request},
};

type Phone = Arc<Mutex<PhoneStore>>;
fn run(request: Request, phone: Phone, pin: &str) -> wv_core::Result<Value> {
    let pin = pin.to_string();
    let mut jobs = Vec::new();
    let result = service::execute(request, &mut |event| {
        let challenge: Challenge = serde_json::from_value(event["challenge"].clone()).unwrap();
        let phone = phone.clone();
        let pin = pin.clone();
        jobs.push(std::thread::spawn(move || -> wv_core::Result<()> {
            let private = hex::decode(&phone.lock().unwrap().identity_private).unwrap();
            let (mut channel, _) = protocol::connect(&challenge, &private)?;
            let request = channel.receive()?;
            assert_eq!(request["session_id"], challenge.session_id.to_string());
            assert_eq!(request["operation"], challenge.operation);
            let current =
                serde_json::from_value(serde_json::to_value(&*phone.lock().unwrap()).unwrap())
                    .unwrap();
            let prepared =
                wv_core::phone::prepare(&request, &pin, current, &challenge.desktop_public)?;
            // Simulate durable phone persistence before releasing the response. Real Android adds its OS envelope.
            *phone.lock().unwrap() = prepared.store;
            channel.send(&prepared.response)?;
            let ack = channel.receive()?;
            assert_eq!(ack["committed"], true);
            Ok(())
        }));
    });
    for job in jobs {
        let _ = job.join().unwrap();
    }
    result
}

#[test]
fn two_process_roles_pair_import_multiple_keys_unlock_and_recover() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("desktop");
    std::fs::create_dir_all(&root).unwrap();
    wv_core::master::Master::create(&root, "Synthetic password 123!").unwrap();
    let phone: Phone = Arc::new(Mutex::new(wv_core::phone::initialize("00123456").unwrap()));
    let result = run(
        Request::Pair {
            root: root.clone(),
            host: "127.0.0.1".into(),
        },
        phone.clone(),
        "00123456",
    )
    .unwrap();
    service::execute(
        Request::ConfirmPair {
            root: root.clone(),
            code: result["comparison_code"].as_str().unwrap().into(),
        },
        &mut |_| {},
    )
    .unwrap();
    let wallet = Uuid::new_v4();
    let mut ids = Vec::new();
    for (n, network) in [Network::Ethereum, Network::Base].into_iter().enumerate() {
        let result = run(
            Request::Create {
                root: root.clone(),
                host: "127.0.0.1".into(),
                wallet_id: Some(wallet),
                name: "Synthetic multi-key".into(),
                label: format!("Key {n}"),
                asset: Asset {
                    network,
                    symbol: "ETH".into(),
                    contract: None,
                    decimals: 18,
                },
                private_key: format!("{:064x}", n + 1),
                password: "Synthetic password 123!".into(),
                recovery_policy: "strict_pin".into(),
            },
            phone.clone(),
            "00123456",
        )
        .unwrap();
        let id = Uuid::parse_str(result["vault_id"].as_str().unwrap()).unwrap();
        ids.push(id);
        let verified = run(
            Request::Verify {
                root: root.clone(),
                host: "127.0.0.1".into(),
                vault_id: id,
                password: "Synthetic password 123!".into(),
            },
            phone.clone(),
            "00123456",
        )
        .unwrap();
        assert_eq!(verified["verified"], true);
        assert!(verified.get("exported").is_none());
    }
    assert_eq!(phone.lock().unwrap().factors.len(), 2);
    let (factor_backup, recovery) =
        wv_core::phone::backup_factors(&phone.lock().unwrap(), "00123456").unwrap();
    assert!(wv_core::phone::restore_factors(
        wv_core::phone::initialize("00123456").unwrap(),
        &factor_backup,
        &recovery,
        "99123456"
    )
    .is_err());
    let restored = wv_core::phone::restore_factors(
        wv_core::phone::initialize("00123456").unwrap(),
        &factor_backup,
        &recovery,
        "00123456",
    )
    .unwrap();
    assert_eq!(restored.factors.len(), 2);
    assert!(restored.desktops.is_empty());
    assert!(run(
        Request::Verify {
            root: root.clone(),
            host: "127.0.0.1".into(),
            vault_id: ids[0],
            password: "Incorrect password!".into()
        },
        phone.clone(),
        "00123456"
    )
    .is_err());
    let exported = run(
        Request::Export {
            root: root.clone(),
            host: "127.0.0.1".into(),
            vault_id: ids[0],
            password: "Synthetic password 123!".into(),
        },
        phone.clone(),
        "00123456",
    )
    .unwrap();
    assert_eq!(
        exported["exported"][0]["private_key"],
        format!("{:064x}", 1)
    );
    service::execute(Request::ResetPairing { root: root.clone() }, &mut |_| {}).unwrap();
    let recovered_phone: Phone = Arc::new(Mutex::new(restored));
    let paired = run(
        Request::Pair {
            root: root.clone(),
            host: "127.0.0.1".into(),
        },
        recovered_phone.clone(),
        "00123456",
    )
    .unwrap();
    service::execute(
        Request::ConfirmPair {
            root: root.clone(),
            code: paired["comparison_code"].as_str().unwrap().into(),
        },
        &mut |_| {},
    )
    .unwrap();
    let verified = run(
        Request::Verify {
            root: root.clone(),
            host: "127.0.0.1".into(),
            vault_id: ids[0],
            password: "Synthetic password 123!".into(),
        },
        recovered_phone,
        "00123456",
    )
    .unwrap();
    assert_eq!(verified["verified"], true);
    assert!(run(
        Request::Verify {
            root: root.clone(),
            host: "127.0.0.1".into(),
            vault_id: ids[0],
            password: "Synthetic password 123!".into()
        },
        phone,
        "00123456"
    )
    .is_err());
    // No factor material is persisted in the desktop directory.
    for entry in std::fs::read_dir(&root).unwrap() {
        let entry = entry.unwrap();
        if entry.file_type().unwrap().is_file() {
            let name = entry.file_name();
            assert!(!name.to_string_lossy().contains("factor"));
        }
    }
}

#[test]
fn phone_rejects_unknown_desktop_before_using_a_factor() {
    let request = json!({"operation":"verify","session_id":Uuid::new_v4().to_string(),"file":{}});
    assert!(wv_core::phone::prepare(
        &request,
        "00123456",
        wv_core::phone::initialize("00123456").unwrap(),
        "unknown"
    )
    .is_err());
}
