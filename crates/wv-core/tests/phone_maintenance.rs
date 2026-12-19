//! Disposable phone/desktop stores. No financial key is generated or unlocked.
use serde_json::json;
use tempfile::TempDir;
use wv_core::{
    manual_channel as channel, phone,
    phone_maintenance::{DesktopSession, PhoneSession},
    Result,
};
const PIN: &str = "72645183";
const NEXT: &str = "18456327";
fn fixture() -> (TempDir, phone::PhoneStore) {
    let root = TempDir::new().unwrap();
    wv_core::master::Master::create(root.path(), "Synthetic phone maintenance password").unwrap();
    let pair = channel::PairSession::start_compact(root.path()).unwrap();
    let (mut store, reply) = channel::phone_pair(
        &serde_json::to_string(&pair.challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
    store
        .manual_desktops
        .insert(pair.challenge.desktop_public.clone(), true);
    pair.finish(root.path(), &reply).unwrap();
    std::fs::rename(
        root.path().join("pair.pending"),
        root.path().join("phone.pairing"),
    )
    .unwrap();
    (root, store)
}
fn copy(store: &phone::PhoneStore) -> phone::PhoneStore {
    serde_json::from_slice(&serde_json::to_vec(store).unwrap()).unwrap()
}
#[test]
fn exact_changed_store_produces_full_nonfinancial_receipt_and_consumes_counter() {
    let (root, store) = fixture();
    let desktop = DesktopSession::start(root.path()).unwrap();
    let packet = desktop.packet.text().unwrap();
    let mut changed = json!(desktop.packet);
    changed["nonce"] = json!(wv_core::crypto::encode(&[3; 32]));
    assert!(PhoneSession::open(&changed.to_string(), copy(&store), PIN).is_err());
    assert!(PhoneSession::open(&packet, copy(&store), "11111111").is_err());
    let pending = PhoneSession::open(&packet, copy(&store), PIN).unwrap();
    let unchanged = copy(pending.pending_store().unwrap());
    assert!(pending.complete(&unchanged).is_err());
    let session = PhoneSession::open(&packet, store, PIN).unwrap();
    let pending = copy(session.pending_store().unwrap());
    let changed = phone::change_pin(pending, PIN, NEXT).unwrap();
    assert!(PhoneSession::open(&packet, copy(&changed), NEXT).is_err());
    let receipt = session.complete(&changed).unwrap();
    assert_eq!(wv_core::manual_words::decode(&receipt).unwrap().len(), 32);
    assert!(receipt.len() > 12);
    let other = DesktopSession::start(root.path()).unwrap();
    assert!(other.finish(&receipt).is_err());
    let result = desktop.finish(&receipt).unwrap();
    assert_eq!(result["pin_change_complete"], true);
    assert_eq!(result["financial_keys_opened"], false);
    assert!(!result.to_string().contains("pin_verifier"));
}
#[test]
fn cli_maintenance_uses_only_the_paired_completion_channel() {
    let (root, store) = fixture();
    let mut outgoing = String::new();
    let state = std::cell::RefCell::new(Some(store));
    let event = std::cell::RefCell::new(None);
    let result = wv_core::manual_service::execute(
        serde_json::from_value(json!({"action":"phone_maintenance","root":root.path()})).unwrap(),
        &mut |message| {
            assert_eq!(message["purpose"], "change_pin");
            assert_eq!(message["response_payload_bytes"], 32);
            let mut collector = wv_core::airgap::Collector::default();
            for frame in message["frames"].as_array().unwrap() {
                if let Some(packet) = collector.push(frame.as_str().unwrap()).unwrap() {
                    *event.borrow_mut() = Some(packet);
                }
            }
        },
        &mut |_| -> Result<zeroize::Zeroizing<String>> {
            let packet = event.borrow_mut().take().unwrap();
            let phone = PhoneSession::open(&packet, state.borrow_mut().take().unwrap(), PIN)?;
            let pending = copy(phone.pending_store()?);
            let changed = phone::change_pin(pending, PIN, NEXT)?;
            outgoing = phone.complete(&changed)?;
            Ok(zeroize::Zeroizing::new(
                json!({"response":outgoing}).to_string(),
            ))
        },
    )
    .unwrap();
    assert_eq!(result["phone_receipt_verified"], true);
    assert!(!root.path().join("reset.authorized").exists());
    let vaults = root.path().join("vaults");
    assert!(!vaults.exists() || vaults.read_dir().unwrap().next().is_none());
}

#[test]
fn usb_pin_change_delivers_an_authenticated_request_and_verifies_the_full_receipt() {
    let (root, store) = fixture();
    let state = std::cell::RefCell::new(Some(store));
    let password_requested = std::cell::Cell::new(false);
    let outgoing = std::cell::RefCell::new(None);
    let result = wv_core::manual_service::execute_usb(
        serde_json::from_value(
            json!({"action":"phone_maintenance","root":root.path(),"require_pc_confirmation":true}),
        )
        .unwrap(),
        &mut |message| {
            if message["event"] == "secret_required" {
                assert_eq!(message["field"], "password");
                password_requested.set(true);
                return;
            }
            assert_eq!(message["purpose"], "change_pin");
            assert_eq!(message["response_transport"], "encrypted_usb_file");
            let wire = message["request_file"].as_str().unwrap();
            let request = wv_core::usb_return::Request::parse(wire).unwrap();
            let original = state.borrow_mut().take().unwrap();
            request.verify_channel(&original).unwrap();
            let mut tampered = request.clone();
            tampered.authentication = wv_core::crypto::encode(&[0; 32]);
            assert!(tampered.verify_channel(&original).is_err());
            let mut mismatched = serde_json::to_value(&request).unwrap();
            mismatched["expires_ms"] = json!(request.expires_ms + 1);
            assert!(wv_core::usb_return::Request::parse(&mismatched.to_string()).is_err());
            let session = PhoneSession::open(&request.request, original, PIN).unwrap();
            let changed =
                phone::change_pin(copy(session.pending_store().unwrap()), PIN, NEXT).unwrap();
            let receipt = session.complete(&changed).unwrap();
            assert_eq!(wv_core::manual_words::decode(&receipt).unwrap().len(), 32);
            let shortened = wv_core::manual_words::code(&[0; 16]).unwrap();
            assert!(wv_core::usb_return::seal(wire, &shortened).is_err());
            let encrypted = wv_core::usb_return::seal(wire, &receipt).unwrap();
            *outgoing.borrow_mut() = Some(zeroize::Zeroizing::new(
                json!({"response":encrypted,"file_compared":false}).to_string(),
            ));
            *state.borrow_mut() = Some(changed);
        },
        &mut |_| {
            if password_requested.get() {
                return Ok(zeroize::Zeroizing::new(
                    json!({"password":"Synthetic phone maintenance password"}).to_string(),
                ));
            }
            Ok(outgoing.borrow_mut().take().unwrap())
        },
    )
    .unwrap();
    assert!(password_requested.get());
    assert_eq!(result["pin_change_complete"], true);
    assert_eq!(result["phone_receipt_verified"], true);
    assert_eq!(result["financial_keys_opened"], false);
    let changed = state.borrow();
    assert!(phone::verify_pin(changed.as_ref().unwrap(), NEXT).is_ok());
    assert!(phone::verify_pin(changed.as_ref().unwrap(), PIN).is_err());
}

#[test]
fn pairing_check_requires_the_paired_phone_pin_method_and_fresh_request() {
    use wv_core::phone_maintenance::{approve_pairing_type, check_pairing_request, PairingCheck};
    let (root, mut store) = fixture();
    let first = PairingCheck::start(root.path(), false).unwrap();
    let request = first.request().unwrap();
    assert!(check_pairing_request(&request, &store, true).is_err());
    assert!(check_pairing_request(&request, &phone::initialize(PIN).unwrap(), false).is_err());
    let altered = request.replace("use_qr", "use_usb");
    assert!(check_pairing_request(&altered, &store, true).is_err());
    assert!(PhoneSession::open(&request, copy(&store), PIN).is_err());
    assert!(approve_pairing_type(&request, &mut store, false, NEXT).is_err());
    let code = approve_pairing_type(&request, &mut store, false, PIN).unwrap();
    assert_eq!(code.len(), 12);
    assert!(approve_pairing_type(&request, &mut store, false, PIN).is_err());
    assert!(PairingCheck::start(root.path(), false)
        .unwrap()
        .finish(&code)
        .is_err());
    assert!(PairingCheck::start(root.path(), true)
        .unwrap()
        .finish(&code)
        .is_err());
    first.finish(&code).unwrap();
}
