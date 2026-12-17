use serde_json::json;
use wv_core::{crypto::*, manual_channel::*, phone, storage::*, usb_return::*};
const PIN: &str = "72645183";
#[test]
fn hybrid_file_is_bound_to_request_and_private_session_and_never_contains_the_pairing_secret() {
    let dir = tempfile::TempDir::new().unwrap();
    let pair = PairSession::start_compact(dir.path()).unwrap();
    let inner = serde_json::to_string(&pair.challenge).unwrap();
    let session = Session::new(&inner).unwrap();
    let request = session.request().text().unwrap();
    let (store, words, phrase) =
        wv_core::usb_return::pair(&request, PIN, phone::initialize(PIN).unwrap()).unwrap();
    assert!(phrase.is_some());
    assert!(store.manual_desktops[&pair.challenge.desktop_public]);
    let payload = wv_core::manual_words::decode(&words).unwrap();
    assert_eq!(payload.len(), 80);
    assert_eq!(
        wv_core::manual_words::code(&payload)
            .unwrap()
            .split_whitespace()
            .skip(1)
            .count(),
        35
    );
    let file = seal(&request, &words).unwrap();
    assert!(!file.contains(&encode(&payload)) && !file.contains(&words));
    assert_eq!(comparison(&file).unwrap().split_whitespace().count(), 8);
    let reopened = session.open(&file).unwrap();
    assert_eq!(*reopened, words);
    let challenge = pair.challenge.clone();
    let pending = pair.finish(dir.path(), &reopened).unwrap();
    assert_eq!(pending["pending_pair"], true);
    let channel = decode(&store.manual_channels[&challenge.desktop_public].0).unwrap();
    let normal=json!({"protocol":"WalletVault/Manual/3","desktop_public":challenge.desktop_public,"issued_ms":challenge.issued_ms,"expires_ms":challenge.expires_ms}).to_string();
    let auth_session = Session::new_authenticated(&normal, Some(&channel)).unwrap();
    let mut authenticated = auth_session.request().clone();
    authenticated.verify_channel(&store).unwrap();
    authenticated.public_key = session.request().public_key.clone();
    assert!(authenticated.verify_channel(&store).is_err());
    let other_session = Session::new(&inner).unwrap();
    assert!(other_session.open(&file).is_err());
    let tamper_session = Session::new(&inner).unwrap();
    let tamper_file = seal(&tamper_session.request().text().unwrap(), &words).unwrap();
    let mut altered: serde_json::Value = serde_json::from_str(&tamper_file).unwrap();
    let mut ct = decode(altered["ciphertext"].as_str().unwrap()).unwrap();
    ct[0] ^= 1;
    altered["ciphertext"] = json!(encode(&ct));
    assert!(tamper_session.open(&altered.to_string()).is_err());
    assert_ne!(
        comparison(&altered.to_string()).unwrap(),
        comparison(&file).unwrap()
    );
    assert!(session.open(&" ".repeat(MAX_FILE + 1)).is_err());
    assert!(Request::parse(&json!({"protocol":REQUEST}).to_string()).is_err());
    assert!(session.open(&words).is_err());
}
#[test]
fn typed_compact_pairing_keeps_full_secret_and_mac_and_the_confirmation_round() {
    let dir = tempfile::TempDir::new().unwrap();
    let pair = PairSession::start_compact(dir.path()).unwrap();
    let (store, words) = phone_pair(
        &serde_json::to_string(&pair.challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    let mut bytes = wv_core::manual_words::decode(&words).unwrap();
    assert_eq!(bytes.len(), 80);
    bytes[40] ^= 1;
    assert!(pair
        .finish(dir.path(), &wv_core::manual_words::code(&bytes).unwrap())
        .is_err());
    let pair = PairSession::start_compact(dir.path()).unwrap();
    let (store, words) =
        phone_pair(&serde_json::to_string(&pair.challenge).unwrap(), PIN, store).unwrap();
    let p = pair.finish(dir.path(), &words).unwrap();
    assert!(!dir.path().join("phone.pairing").exists());
    let confirm = DesktopSession::start(
        dir.path(),
        &Approval::ConfirmPair {
            comparison_code: p["comparison_code"].as_str().unwrap().into(),
        },
    )
    .unwrap();
    let (store, _, _) = PhoneSession::open(&serde_json::to_string(&confirm.packet).unwrap(), store)
        .unwrap()
        .prepare(PIN)
        .unwrap();
    assert!(store.manual_desktops.values().all(|v| *v));
    atomic_create(
        &dir.path().join("phone.pairing"),
        &bounded_read(&dir.path().join("pair.pending"), 4096).unwrap(),
    )
    .unwrap();
    assert!(wv_core::offline_keys::capable(dir.path()));
}

#[test]
fn first_pairing_file_still_requires_the_independent_comparison() {
    use std::cell::RefCell;
    let root = tempfile::TempDir::new().unwrap();
    wv_core::master::Master::create(root.path(), "Synthetic USB setup password").unwrap();
    let input = RefCell::new(None);
    let result = wv_core::manual_service::execute_usb(
        wv_core::service::Request::Pair {
            root: root.path().into(),
            host: String::new(),
        },
        &mut |event| {
            let mut collect = wv_core::airgap::Collector::default();
            let mut text = None;
            for frame in event["frames"].as_array().unwrap() {
                text = collect.push(frame.as_str().unwrap()).unwrap();
            }
            let wire = text.unwrap();
            let (_, reply, _) =
                wv_core::usb_return::pair(&wire, PIN, phone::initialize(PIN).unwrap()).unwrap();
            let encrypted = seal(&wire, &reply).unwrap();
            *input.borrow_mut() = Some(zeroize::Zeroizing::new(
                json!({"response":encrypted,"file_compared":false}).to_string(),
            ));
        },
        &mut |_| Ok(input.borrow_mut().take().unwrap()),
    );
    assert!(result
        .unwrap_err()
        .to_string()
        .contains("Compare the USB file code"));
    assert!(!root.path().join("phone.pairing").exists());
    assert!(!root.path().join("pair.pending").exists());
}

#[test]
fn qr_enrollment_uses_hybrid_response_and_requires_file_code_comparison() {
    use std::cell::RefCell;
    for compare in [false, true] {
        let root = tempfile::TempDir::new().unwrap();
        wv_core::master::Master::create(root.path(), "Synthetic QR setup password").unwrap();
        let reply = RefCell::new(None);
        let result = wv_core::manual_service::execute(
            wv_core::service::Request::PairQrHybrid {
                root: root.path().into(),
            },
            &mut |event| {
                assert_eq!(event["purpose"], "pair");
                assert_eq!(event["qr_enrollment"], true);
                assert_eq!(event["file_comparison_required"], true);
                assert!(event.get("response_payload_bytes").is_none());
                let mut collector = wv_core::airgap::Collector::default();
                let mut wire = None;
                for frame in event["frames"].as_array().unwrap() {
                    wire = collector.push(frame.as_str().unwrap()).unwrap();
                }
                let wire = wire.unwrap();
                assert_eq!(wire, event["request_file"].as_str().unwrap());
                let (store, words, _) = pair(&wire, PIN, phone::initialize(PIN).unwrap()).unwrap();
                assert!(store.manual_desktops.values().all(|confirmed| *confirmed));
                *reply.borrow_mut() = Some(zeroize::Zeroizing::new(
                    json!({
                        "response": seal(&wire, &words).unwrap(),
                        "file_compared": compare,
                    })
                    .to_string(),
                ));
            },
            &mut |_| Ok(reply.borrow_mut().take().unwrap()),
        );
        assert_eq!(root.path().join("phone.pairing").exists(), compare);
        assert!(!root.path().join("pair.pending").exists());
        if compare {
            assert_eq!(result.unwrap()["transport"], "x_wing_encrypted_response");
        } else {
            assert!(result
                .unwrap_err()
                .to_string()
                .contains("Compare the USB file code"));
        }
    }
}
