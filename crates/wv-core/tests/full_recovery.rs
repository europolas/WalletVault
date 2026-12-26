use serde_json::json;
use tempfile::TempDir;
use uuid::Uuid;
use wv_core::{
    crypto::*,
    format::*,
    full_backup::*,
    manual_channel::*,
    manual_service,
    phone::{self, PhoneStore},
    service::Request,
    storage::*,
};
const PIN: &str = "72645183";
const PASSWORD: &str = "Synthetic recovery password 2026";
fn copy(store: &PhoneStore) -> PhoneStore {
    serde_json::from_slice(&serde_json::to_vec(store).unwrap()).unwrap()
}
fn enroll(root: &TempDir) -> PhoneStore {
    wv_core::master::Master::create(root.path(), PASSWORD).unwrap();
    let phone = phone::initialize(PIN).unwrap();
    let session = PairSession::start(root.path()).unwrap();
    let (phone, reply) = phone_pair(
        &serde_json::to_string(&session.challenge).unwrap(),
        PIN,
        phone,
    )
    .unwrap();
    let pending = session.finish(root.path(), &reply).unwrap();
    let confirmation = DesktopSession::start(
        root.path(),
        &Approval::ConfirmPair {
            comparison_code: pending["comparison_code"].as_str().unwrap().into(),
        },
    )
    .unwrap();
    let (phone, _, _) =
        PhoneSession::open(&serde_json::to_string(&confirmation.packet).unwrap(), phone)
            .unwrap()
            .prepare(PIN)
            .unwrap();
    atomic_create(
        &root.path().join("phone.pairing"),
        &bounded_read(&root.path().join("pair.pending"), 4096).unwrap(),
    )
    .unwrap();
    phone
}
fn create_key(root: &TempDir) -> VaultFile {
    let result = manual_service::execute(
        Request::CreateOffline {
            transfer_tokens: false,
            restore_height: 0,
            root: root.path().into(),
            wallet_id: None,
            name: "Synthetic recovery wallet".into(),
            label: "SOL".into(),
            asset: Asset {
                network: Network::Solana,
                symbol: "SOL".into(),
                contract: None,
                decimals: 9,
            },
            password: PASSWORD.into(),
            recovery_policy: "strict_pin".into(),
        },
        &mut |_| panic!(),
        &mut |_| panic!(),
    )
    .unwrap();
    Store::new(root.path())
        .unwrap()
        .get(Uuid::parse_str(result["vault_id"].as_str().unwrap()).unwrap())
        .unwrap()
}
#[test]
fn full_restore_requires_all_three_and_proves_root_ownership_before_any_write() {
    let source = TempDir::new().unwrap();
    let phone = enroll(&source);
    let file = create_key(&source);
    let words = phrase(&phone, PIN).unwrap();
    assert_eq!(words.split_whitespace().count(), 24);
    assert!(phrase(&phone, "12345678").is_err());
    let recipient = wv_core::address_book::Recipient {
        name: "Recovery contact".into(),
        asset: wv_core::format::Asset {
            network: wv_core::format::Network::Ethereum,
            symbol: "ETH".into(),
            contract: None,
            decimals: 18,
        },
        address: "0x7e5f4552091a69125d5dfcb7b8c2659029395bdf".into(),
    };
    wv_core::address_book::save(source.path(), None, 0, recipient.clone()).unwrap();
    wv_core::organization::update(
        source.path(),
        file.header.vault_id,
        file.header.revision,
        0,
        PASSWORD,
        "Restored record label".into(),
        file.header.wallet_id,
    )
    .unwrap();
    let backup = source.path().join("full.wvbackup");
    create(source.path(), &backup, PASSWORD).unwrap();
    let bytes = bounded_read(&backup, MAX_BACKUP).unwrap();
    assert!(!String::from_utf8_lossy(&bytes).contains(words.as_str()));
    let dest = TempDir::new().unwrap();
    assert!(RecoverySession::start(dest.path(), &backup, "wrong password").is_err());
    assert!(!dest.path().join("manual.identity").exists());
    let session = RecoverySession::start(dest.path(), &backup, PASSWORD).unwrap();
    let packet = serde_json::to_string(&session.packet).unwrap();
    assert!(phone_recover(&packet, &words, "12345678", None).is_err());
    let mut wrong = words.split_whitespace().collect::<Vec<_>>();
    wrong.swap(0, 1);
    assert!(phone_recover(&packet, &wrong.join(" "), PIN, None).is_err());
    // A caller who merely copies the expected public identity cannot invent the proof.
    let mut forged = vec![1u8; 145];
    let public = json!(session.packet.header)["strict_public"]
        .as_str()
        .unwrap()
        .to_owned();
    forged[33..65].copy_from_slice(&hex::decode(public).unwrap());
    assert!(session
        .finish(dest.path(), &wv_core::manual_words::code(&forged).unwrap())
        .is_err());
    assert!(Store::new(dest.path()).unwrap().list().unwrap().is_empty());
    assert!(!dest.path().join("phone.pairing").exists());
    let session = RecoverySession::start(dest.path(), &backup, PASSWORD).unwrap();
    let packet = serde_json::to_string(&session.packet).unwrap();
    let (phone, _, response) = phone_recover(&packet, &words, PIN, None).unwrap();
    assert_eq!(wv_core::manual_words::decode(&response).unwrap().len(), 145);
    let result = session.finish(dest.path(), &response).unwrap();
    assert_eq!(result["paired"], true);
    assert_eq!(result["restored"], 1);
    assert_eq!(
        wv_core::organization::load(dest.path()).unwrap().entries[&file.header.vault_id].label,
        "Restored record label"
    );
    assert_eq!(
        wv_core::address_book::load(dest.path()).unwrap().entries[0].recipient,
        recipient
    );
    assert_eq!(
        serde_json::to_vec(
            &Store::new(dest.path())
                .unwrap()
                .get(file.header.vault_id)
                .unwrap()
        )
        .unwrap(),
        serde_json::to_vec(&file).unwrap()
    );
    let request = DesktopSession::start(
        dest.path(),
        &Approval::Unlock {
            file: file.clone(),
            approval: Intent::Verify,
        },
    )
    .unwrap();
    let (phone, _, reply) =
        PhoneSession::open(&serde_json::to_string(&request.packet).unwrap(), phone)
            .unwrap()
            .prepare(PIN)
            .unwrap();
    let key = request.finish(&reply).unwrap();
    let inner = open_outer(&file, &key).unwrap();
    assert!(with_inner_records(&file, &inner, "wrong password", |_| Ok(())).is_err());
    with_inner_records(
        &file,
        &inner,
        wv_core::master::Master::for_file(dest.path(), PASSWORD, &file)
            .unwrap()
            .token(),
        |r| {
            assert_eq!(r[0].address, file.header.metadata.records[0].address);
            Ok(())
        },
    )
    .unwrap();
    assert!(RecoverySession::start(dest.path(), &backup, PASSWORD).is_err());
    assert!(phone.manual_desktops.values().any(|v| *v));
}
#[test]
fn pin_change_changes_phrase_old_phrase_still_recovers_old_backup() {
    let source = TempDir::new().unwrap();
    let phone = enroll(&source);
    create_key(&source);
    let original = phrase(&phone, PIN).unwrap();
    let archive = source.path().join("full.wvbackup");
    create(source.path(), &archive, PASSWORD).unwrap();
    let changed = phone::change_pin(copy(&phone), PIN, "83517264").unwrap();
    let next = phrase(&changed, "83517264").unwrap();
    assert_ne!(*original, *next);
    let dest = TempDir::new().unwrap();
    let session = RecoverySession::start(dest.path(), &archive, PASSWORD).unwrap();
    let packet = serde_json::to_string(&session.packet).unwrap();
    assert_eq!(
        validate_recovery_phrase("incorrect phrase")
            .unwrap_err()
            .code(),
        "RECOVERY_PHRASE_INVALID"
    );
    assert!(validate_recovery_phrase(&original).is_ok());
    assert_eq!(
        phone_recover(&packet, &original, "83517264", None)
            .err()
            .unwrap()
            .code(),
        "RECOVERY_CREDENTIALS_MISMATCH"
    );
    assert!(phone_recover(&packet, &next, PIN, None).is_err());
    let (_, _, reply) = phone_recover(&packet, &original, PIN, None).unwrap();
    session.finish(dest.path(), &reply).unwrap();
    // A phrase/PIN pair identifies the unchanged root, not an archive-time PIN lock.
    let next_dest = TempDir::new().unwrap();
    let next_session = RecoverySession::start(next_dest.path(), &archive, PASSWORD).unwrap();
    let (_, _, next_reply) = phone_recover(
        &serde_json::to_string(&next_session.packet).unwrap(),
        &next,
        "83517264",
        None,
    )
    .unwrap();
    next_session.finish(next_dest.path(), &next_reply).unwrap();
}
#[test]
fn archive_tampering_and_wrong_session_cannot_restore() {
    let source = TempDir::new().unwrap();
    let phone = enroll(&source);
    create_key(&source);
    let words = phrase(&phone, PIN).unwrap();
    let backup = source.path().join("full.wvbackup");
    create(source.path(), &backup, PASSWORD).unwrap();
    let a = TempDir::new().unwrap();
    let b = TempDir::new().unwrap();
    let sa = RecoverySession::start(a.path(), &backup, PASSWORD).unwrap();
    let sb = RecoverySession::start(b.path(), &backup, PASSWORD).unwrap();
    let (_, _, reply) = phone_recover(
        &serde_json::to_string(&sa.packet).unwrap(),
        &words,
        PIN,
        None,
    )
    .unwrap();
    assert!(sb.finish(b.path(), &reply).is_err());
    assert!(Store::new(b.path()).unwrap().list().unwrap().is_empty());
    let mut bad: serde_json::Value =
        serde_json::from_slice(&bounded_read(&backup, MAX_BACKUP).unwrap()).unwrap();
    let mut ciphertext = bad["ciphertext"].as_str().unwrap().to_owned();
    let first = if ciphertext.starts_with('A') {
        'B'
    } else {
        'A'
    };
    ciphertext.replace_range(..1, &first.to_string());
    bad["ciphertext"] = json!(ciphertext);
    let damaged = source.path().join("damaged.wvbackup");
    atomic_create(&damaged, &serde_json::to_vec(&bad).unwrap()).unwrap();
    let c = TempDir::new().unwrap();
    assert!(matches!(
        RecoverySession::start(c.path(), &damaged, PASSWORD),
        Err(wv_core::Error::Invalid("Backup file is damaged"))
    ));
    bad.as_object_mut().unwrap().remove("content_tag");
    let stripped = source.path().join("stripped.wvbackup");
    atomic_create(&stripped, &serde_json::to_vec(&bad).unwrap()).unwrap();
    assert!(matches!(
        RecoverySession::start(c.path(), &stripped, PASSWORD),
        Err(wv_core::Error::Invalid("Backup file is damaged"))
    ));
    assert!(!c.path().join("phone.pairing").exists());
    assert!(Store::new(c.path()).unwrap().list().unwrap().is_empty());
}
