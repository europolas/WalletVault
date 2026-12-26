//! Disposable profiles only. No live wallet/provider/phone is accessed.
use serde_json::json;
use tempfile::TempDir;
use wv_core::{
    app_reset::{self, Session},
    manual_channel::*,
    phone::{self, PhoneStore},
    storage::{atomic_create, bounded_read},
};
const PIN: &str = "72645183";
const PASSWORD: &str = "Synthetic reset-only PC password 2026";
fn copy(s: &PhoneStore) -> PhoneStore {
    serde_json::from_slice(&serde_json::to_vec(s).unwrap()).unwrap()
}
fn paired() -> (TempDir, PhoneStore) {
    let dir = TempDir::new().unwrap();
    wv_core::master::Master::create(dir.path(), PASSWORD).unwrap();
    let challenge = PairSession::start(dir.path()).unwrap();
    let (store, reply) = phone_pair(
        &serde_json::to_string(&challenge.challenge).unwrap(),
        PIN,
        phone::initialize(PIN).unwrap(),
    )
    .unwrap();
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
        .prepare(PIN)
        .unwrap();
    atomic_create(
        &dir.path().join("phone.pairing"),
        &bounded_read(&dir.path().join("pair.pending"), 4096).unwrap(),
    )
    .unwrap();
    (dir, store)
}
fn call(session: &Session, store: PhoneStore) -> (PhoneStore, String, bool) {
    app_reset::phone(&serde_json::to_string(&session.packet).unwrap(), store, PIN).unwrap()
}
fn put(root: &std::path::Path, file: &str) {
    let path = root.join(file);
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, b"synthetic reset fixture").unwrap();
}
#[test]
fn two_phase_consent_rejects_splicing_replay_and_wrong_pin() {
    let (dir, store) = paired();
    let mut s = Session::start(dir.path(), PASSWORD, false, false).unwrap();
    assert!(Session::start(dir.path(), "wrong password", false, false).is_err());
    assert!(app_reset::phone(
        &serde_json::to_string(&s.packet).unwrap(),
        copy(&store),
        "99999999"
    )
    .is_err());
    let mut altered = serde_json::to_value(&s.packet).unwrap();
    altered["delete_monero"] = json!(true);
    assert!(app_reset::phone(&altered.to_string(), copy(&store), PIN).is_err());
    let (next, reply, erase) = call(&s, copy(&store));
    assert!(!erase);
    assert!(dir.path().join("vault.credential").exists());
    assert!(
        app_reset::phone(&serde_json::to_string(&s.packet).unwrap(), copy(&next), PIN).is_err()
    );
    assert!(!s.accept_prepare(dir.path(), &reply).unwrap());
    assert!(dir.path().join("vault.credential").exists());
    let other = Session::start(dir.path(), PASSWORD, false, true).unwrap();
    assert!(app_reset::phone(
        &serde_json::to_string(&other.packet)
            .unwrap()
            .replace("prepare", "commit"),
        copy(&next),
        PIN
    )
    .is_err());
    let (_, receipt, erase) = call(&s, next);
    assert!(erase);
    let outcome = s.accept_commit(dir.path(), &receipt).unwrap();
    assert_eq!(outcome["phone_reset"], true);
    assert!(!dir.path().join("vault.credential").exists());
}
#[test]
fn enrollment_authenticates_exact_phrase_and_never_deletes() {
    let (dir, store) = paired();
    let words = wv_core::full_backup::phrase(&store, PIN).unwrap();
    let mut s = Session::start(dir.path(), PASSWORD, true, false).unwrap();
    let (_, reply, erase) = call(&s, store);
    assert!(!erase);
    assert!(s.accept_prepare(dir.path(), &reply).unwrap());
    assert!(dir.path().join("phone.pairing").exists());
    let wrong = bip39::Mnemonic::from_entropy(&[0; 32]).unwrap().to_string();
    assert!(app_reset::lost_phone(dir.path(), PASSWORD, &wrong, false).is_err());
    assert!(app_reset::lost_phone(dir.path(), "wrong password", &words, false).is_err());
    assert!(dir.path().join("vault.credential").exists());
    let done = app_reset::lost_phone(dir.path(), PASSWORD, &words, false).unwrap();
    assert_eq!(done["reset_complete"], true);
    assert_eq!(done["phone_reset"], false);
}
#[test]
fn no_phrase_enrollment_means_no_lost_phone_reset() {
    let (dir, store) = paired();
    let words = wv_core::full_backup::phrase(&store, PIN).unwrap();
    assert!(app_reset::lost_phone(dir.path(), PASSWORD, &words, true).is_err());
    assert!(app_reset::unpaired(dir.path(), PASSWORD, true).is_err());
    assert!(app_reset::resume(dir.path(), PASSWORD).is_err());
    assert!(dir.path().join("phone.pairing").exists());
}
#[test]
fn approved_interrupted_reset_can_resume_preserving_public_blocks_and_backups() {
    let (dir, store) = paired();
    for f in [
        "monero/blocks/public.bin",
        "monero/watch/synthetic.dpapi",
        "desktop/providers.dpapi",
        "desktop/address-protection.dpapi",
        "desktop/transaction-notifications.json",
        "desktop/my-independent-notes.txt",
        "independent.wvbackup",
        "other.txt",
    ] {
        put(dir.path(), f);
    }
    let mut s = Session::start(dir.path(), PASSWORD, false, false).unwrap();
    let (_, reply, _) = call(&s, store);
    s.accept_prepare(dir.path(), &reply).unwrap();
    assert!(app_reset::resume(dir.path(), "wrong password").is_err());
    let done = app_reset::resume(dir.path(), PASSWORD).unwrap();
    assert_eq!(done["phone_reset"], false);
    assert!(dir.path().join("monero/blocks/public.bin").exists());
    for f in [
        "desktop/my-independent-notes.txt",
        "independent.wvbackup",
        "other.txt",
    ] {
        assert!(dir.path().join(f).exists());
    }
    assert!(!dir.path().join("monero/watch/synthetic.dpapi").exists());
    assert!(!dir.path().join("desktop/providers.dpapi").exists());
    assert!(!dir.path().join("desktop/address-protection.dpapi").exists());
    assert!(!dir
        .path()
        .join("desktop/transaction-notifications.json")
        .exists());
}
#[test]
fn unpaired_initial_profile_reset_clears_password_and_optional_blocks() {
    let dir = TempDir::new().unwrap();
    wv_core::master::Master::create(dir.path(), PASSWORD).unwrap();
    put(dir.path(), "monero/blocks/public.bin");
    assert!(app_reset::unpaired(dir.path(), "bad", true).is_err());
    let outcome = app_reset::unpaired(dir.path(), PASSWORD, true).unwrap();
    assert_eq!(outcome["reset_complete"], true);
    assert!(!dir.path().join("monero/blocks/public.bin").exists());
    assert!(!dir.path().join("vault.credential").exists());
}
#[cfg(unix)]
#[test]
fn linked_profile_is_rejected_without_following_external_files() {
    let (dir, store) = paired();
    let outside = TempDir::new().unwrap();
    put(outside.path(), "not-owned.txt");
    std::os::unix::fs::symlink(outside.path(), dir.path().join("monero")).unwrap();
    let mut s = Session::start(dir.path(), PASSWORD, false, true).unwrap();
    let (_, reply, _) = call(&s, store);
    s.accept_prepare(dir.path(), &reply).unwrap();
    assert!(app_reset::resume(dir.path(), PASSWORD).is_err());
    assert!(outside.path().join("not-owned.txt").exists());
    assert!(dir.path().join("vault.credential").exists());
}
#[test]
fn remote_reset_retains_only_cleanup_auth_until_server_deletion_is_confirmed() {
    let temp = TempDir::new().unwrap();
    let root = temp.path().join("ram-profile");
    wv_core::profile_fs::activate(&root, wv_core::profile_fs::Snapshot::default()).unwrap();
    {
        wv_core::master::Master::create(&root, PASSWORD).unwrap();
        wv_core::storage::atomic_create(&root.join("desktop/appearance.json"), b"{}").unwrap();
        let result = app_reset::unpaired(&root, PASSWORD, true).unwrap();
        assert_eq!(result["remote_deletion_required"], true);
        assert!(wv_core::profile_fs::exists(root.join("vault.credential")));
        assert!(wv_core::profile_fs::exists(root.join("reset.authorized")));
        assert!(!wv_core::profile_fs::exists(
            root.join("desktop/appearance.json")
        ));
        assert!(app_reset::resume(&root, PASSWORD).is_ok());
    }
    wv_core::profile_fs::clear();
}

#[test]
fn reset_consent_and_commit_cross_authenticated_encrypted_usb_sessions() {
    let (dir, mut phone) = paired();
    let mut reset = Session::start(dir.path(), PASSWORD, false, true).unwrap();
    let channel = zeroize::Zeroizing::new(
        wv_core::crypto::decode(
            &phone
                .manual_channels
                .get(&reset.packet.desktop_public)
                .unwrap()
                .0,
        )
        .unwrap(),
    );
    for commit in [false, true] {
        let transport = wv_core::usb_return::Session::new_authenticated(
            &serde_json::to_string(&reset.packet).unwrap(),
            Some(channel.as_ref()),
        )
        .unwrap();
        let request = transport.request().text().unwrap();
        transport.request().verify_channel(&phone).unwrap();
        let mut changed: serde_json::Value = serde_json::from_str(&request).unwrap();
        changed["authentication"] = json!("AAAA");
        assert!(wv_core::usb_return::Request::parse(&changed.to_string())
            .and_then(|r| r.verify_channel(&phone))
            .is_err());
        let (next, response, erase) =
            app_reset::phone(&transport.request().request, phone, PIN).unwrap();
        phone = next;
        assert_eq!(erase, commit);
        let sealed = wv_core::usb_return::seal(&request, &response).unwrap();
        let opened = transport.open(&sealed).unwrap();
        assert!(transport.open(&sealed).is_err());
        if commit {
            let done = reset.accept_commit(dir.path(), &opened).unwrap();
            assert_eq!(done["phone_reset"], true);
            assert!(!dir.path().join("phone.pairing").exists());
            return;
        } else {
            assert!(!reset.accept_prepare(dir.path(), &opened).unwrap());
            assert!(dir.path().join("vault.credential").exists());
        }
    }
    panic!("final USB commit did not run");
}
