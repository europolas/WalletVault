mod support;
use serde_json::json;
use support::{Rig, PASSWORD};
#[test]
fn real_child_pair_import_late_password_sign_and_reject_wrong_password() {
    let root = tempfile::TempDir::new().unwrap();
    let mut rig = Rig::new(
        root.path(),
        std::path::Path::new(env!("CARGO_BIN_EXE_walletvault-cli")),
    );
    assert_eq!(
        rig.run(
            json!({"action":"set_pc_password","password":PASSWORD}),
            PASSWORD
        )["ok"],
        true
    );
    assert_eq!(
        rig.run(json!({"action":"pair","host":""}), PASSWORD)["data"]["paired"],
        true
    );
    let created=rig.run(json!({"action":"create","host":"","wallet_id":null,"name":"CLI synthetic","label":"SOL","asset":{"network":"solana","symbol":"SOL","contract":null,"decimals":9},"private_key":"","password":PASSWORD,"recovery_policy":"strict_pin"}),PASSWORD);
    assert_eq!(created["ok"], true);
    let id = created["data"]["vault_id"].clone();
    let status = rig.run(json!({"action":"status"}), PASSWORD);
    let file = &status["data"]["files"][0];
    assert_eq!(file["header"]["phone_only"].as_bool(), None);
    let from = file["header"]["metadata"]["records"][0]["address"]
        .as_str()
        .unwrap();
    let to = wv_core::addresses::derive_address(
        &wv_core::format::Network::Solana,
        "11111111111111111111111111111111",
    )
    .unwrap();
    let plan = json!({"kind":"solana","from":from,"to":to,"lamports":10000,"blockhash":from,"fee_lamports":5000});
    let request = json!({"action":"sign_transfer","host":"","vault_id":id,"plan":plan});
    let signed = rig.run(request.clone(), PASSWORD);
    assert_eq!(signed["ok"], true, "{}", signed["error"]);
    assert!(
        signed["data"]["managed_secret_window_micros"]
            .as_u64()
            .unwrap()
            > 0
    );
    let transfer = serde_json::from_value(signed["data"]["signed"].clone()).unwrap();
    let record = serde_json::from_value(file["header"]["metadata"]["records"][0].clone()).unwrap();
    wv_core::transactions::verify(&transfer, &record).unwrap();
    assert_eq!(rig.run(request, "wrong-password")["ok"], false);
    assert!(rig
        .reviewed
        .iter()
        .any(|d| d["transfer"]["recipient"] == to));
    assert_eq!(
        rig.run(json!({"action":"confirm_pair","code":"anything"}), PASSWORD)["ok"],
        false
    );
    let mut exported = rig.run(
        json!({"action":"export","host":"","vault_id":id,"password":PASSWORD}),
        PASSWORD,
    );
    assert_eq!(exported["ok"], true);
    let secret = zeroize::Zeroizing::new(
        exported["data"]["record"]["private_key"]
            .as_str()
            .unwrap()
            .to_owned(),
    );
    assert_eq!(
        wv_core::addresses::derive_address(&wv_core::format::Network::Solana, &secret).unwrap(),
        from
    );
    assert!(rig
        .reviewed
        .iter()
        .any(|review| review["operation"] == "export_private_key"));
    let approvals = rig.reviewed.len();
    let duplicate=rig.run(json!({"action":"create","host":"","wallet_id":null,"name":"CLI synthetic duplicate",
        "label":"Duplicate SOL","asset":{"network":"solana","symbol":"SOL","contract":null,"decimals":9},
        "private_key":secret.as_str(),"password":PASSWORD,"recovery_policy":"strict_pin"}),PASSWORD);
    assert_eq!(duplicate["code"], "RECORD_ADDRESS_DUPLICATE");
    assert_eq!(
        rig.reviewed.len(),
        approvals,
        "duplicate must be rejected before requesting phone approval"
    );
    assert_eq!(
        rig.run(json!({"action":"status"}), PASSWORD)["data"]["files"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
    if let Some(serde_json::Value::String(value)) = exported.pointer_mut("/data/record/private_key")
    {
        use zeroize::Zeroize;
        value.zeroize();
    }
}

#[test]
fn common_password_change_covers_every_record_and_full_restore_needs_no_record_passwords() {
    use support::PIN;
    let source = tempfile::TempDir::new().unwrap();
    let dest = tempfile::TempDir::new().unwrap();
    let source_root = source.path().join("data");
    let destination_root = dest.path().join("data");
    let exe = std::path::Path::new(env!("CARGO_BIN_EXE_walletvault-cli"));
    let mut rig = Rig::new(&source_root, exe);
    assert_eq!(
        rig.run(
            json!({"action":"set_pc_password","password":PASSWORD}),
            PASSWORD
        )["ok"],
        true
    );
    assert_eq!(
        rig.run(json!({"action":"pair","host":""}), PASSWORD)["ok"],
        true
    );
    let phrase = wv_core::full_backup::phrase(rig.phone.as_ref().unwrap(), PIN).unwrap();
    for (network, symbol, decimals) in [("solana", "SOL", 9), ("ethereum", "ETH", 18)] {
        let created=rig.run(json!({"action":"create_offline","wallet_id":null,"name":"Common credential fixture","label":symbol,"asset":{"network":network,"symbol":symbol,"contract":null,"decimals":decimals},"password":PASSWORD,"recovery_policy":"strict_pin"}),PASSWORD);
        assert_eq!(created["ok"], true, "{}", created["error"]);
    }
    let before = wv_core::storage::Store::new(&source_root)
        .unwrap()
        .list()
        .unwrap();
    assert_eq!(before.len(), 2);
    assert_eq!(
        before[0].header.credential_id,
        before[1].header.credential_id
    );
    assert!(before[0].header.credential_id.is_some());
    let wrong=rig.run(json!({"action":"create_offline","wallet_id":null,"name":"Rejected new password","label":"SOL","asset":{"network":"solana","symbol":"SOL","contract":null,"decimals":9},"password":"different per-record password","recovery_policy":"strict_pin"}),PASSWORD);
    assert_eq!(wrong["ok"], false);
    assert_eq!(
        wv_core::storage::Store::new(&source_root)
            .unwrap()
            .list()
            .unwrap()
            .len(),
        2
    );
    let next = "New common WalletVault password 2026";
    assert_eq!(rig.run(json!({"action":"change_vault_password","old_password":"incorrect-old-password","new_password":next}),PASSWORD)["ok"],false);
    let changed = rig.run(
        json!({"action":"change_vault_password","old_password":PASSWORD,"new_password":next}),
        PASSWORD,
    );
    assert_eq!(changed["ok"], true, "{}", changed["error"]);
    assert_eq!(changed["data"]["financial_keys_opened"], false);
    assert_eq!(
        serde_json::to_vec(&before).unwrap(),
        serde_json::to_vec(
            &wv_core::storage::Store::new(&source_root)
                .unwrap()
                .list()
                .unwrap()
        )
        .unwrap()
    );
    for file in &before {
        assert_eq!(
            rig.run(
                json!({"action":"verify","host":"","vault_id":file.header.vault_id,"password":""}),
                PASSWORD
            )["ok"],
            false
        );
        assert_eq!(
            rig.run(
                json!({"action":"verify","host":"","vault_id":file.header.vault_id,"password":""}),
                next
            )["ok"],
            true
        );
    }
    let settings=serde_json::to_vec(&json!({"version":2,"networks":{"ethereum":{"providerId":"custom","endpoint":"https://example.invalid","apiKey":"synthetic-provider-key","tronHeader":false}}})).unwrap();
    wv_core::storage::atomic_create(
        &source.path().join("providers.dpapi"),
        &wv_platform::protect_local(&settings).unwrap(),
    )
    .unwrap();
    wv_core::storage::atomic_create(
        &source.path().join("appearance.json"),
        br#"{"theme":"dark"}"#,
    )
    .unwrap();
    let audit=b"{\"action\":\"create_offline\",\"success\":true}\n{\"action\":\"change_vault_password\",\"success\":true}\n";
    wv_core::storage::atomic_create(&source.path().join("logs/operations.jsonl"), audit).unwrap();
    let history = wv_core::transfer_journal::Entry {
        id: uuid::Uuid::new_v4(),
        vault_id: before[0].header.vault_id,
        network: wv_core::format::Network::Solana,
        txid: "3".repeat(88),
        state: "submission_uncertain".into(),
        created_unix: 0,
        amount: "0.01".into(),
        symbol: "SOL".into(),
        solana_receipt: None,
        fiat: Some(wv_core::transfer_journal::FiatSnapshot {
            values: [("USD".into(), "123".into())].into(),
            quoted_unix: 1,
            source: "Synthetic test".into(),
        }),
    };
    wv_core::storage::atomic_create(
        &source_root
            .join("transactions")
            .join(format!("{}.json", history.id)),
        &serde_json::to_vec(&history).unwrap(),
    )
    .unwrap();
    let archive = source.path().join("full.wvbackup");
    assert_eq!(
        rig.run(
            json!({"action":"backup_full","output":archive,"password":PASSWORD}),
            PASSWORD
        )["ok"],
        false
    );
    assert!(!archive.exists());
    assert_eq!(
        rig.run(
            json!({"action":"backup_full","output":archive,"password":next}),
            PASSWORD
        )["ok"],
        true
    );
    let mut restored = Rig::new(&destination_root, exe);
    restored.phone = None;
    restored.recovery_phrase = Some(phrase);
    let result = restored.run(
        json!({"action":"restore_full","input":archive,"password":next}),
        PASSWORD,
    );
    assert_eq!(result["ok"], true, "{}", result["error"]);
    assert_eq!(result["data"]["paired"], true);
    assert_eq!(result["data"]["restored"], 2);
    assert_eq!(
        *wv_platform::unprotect_local(
            &wv_core::storage::bounded_read(
                &destination_root.join("desktop/providers.dpapi"),
                65536
            )
            .unwrap()
        )
        .unwrap(),
        settings
    );
    assert_eq!(
        wv_core::storage::bounded_read(
            &destination_root.join("desktop/logs/operations.jsonl"),
            65536
        )
        .unwrap(),
        audit
    );
    assert_eq!(
        wv_core::storage::bounded_read(&destination_root.join("desktop/appearance.json"), 65536)
            .unwrap(),
        br#"{"theme":"dark"}"#
    );
    assert_eq!(
        serde_json::to_vec(&wv_core::transfer_journal::list(&destination_root).unwrap()).unwrap(),
        serde_json::to_vec(&vec![history]).unwrap()
    );
    for file in before {
        assert_eq!(
            restored.run(
                json!({"action":"verify","host":"","vault_id":file.header.vault_id,"password":""}),
                next
            )["ok"],
            true
        );
    }
}

#[test]
fn usb_only_pair_create_approve_backup_recover_and_sign_use_the_real_encrypted_file_transport() {
    let source = tempfile::TempDir::new().unwrap();
    let dest = tempfile::TempDir::new().unwrap();
    let exe = std::path::Path::new(env!("CARGO_BIN_EXE_walletvault-cli"));
    let mut rig = Rig::new(&source.path().join("data"), exe);
    rig.use_usb = true;
    assert_eq!(
        rig.run(
            json!({"action":"set_pc_password","password":PASSWORD}),
            PASSWORD
        )["ok"],
        true
    );
    assert_eq!(
        rig.run(json!({"action":"pair","host":""}), PASSWORD)["ok"],
        true
    );
    let phrase = wv_core::full_backup::phrase(rig.phone.as_ref().unwrap(), support::PIN).unwrap();
    let created=rig.run(json!({"action":"create_offline","wallet_id":null,"name":"USB test wallet","label":"SOL","asset":{"network":"solana","symbol":"SOL","contract":null,"decimals":9},"password":PASSWORD,"recovery_policy":"strict_pin"}),PASSWORD);
    assert_eq!(created["ok"], true, "{}", created["error"]);
    let id = created["data"]["vault_id"].clone();
    assert_eq!(
        rig.run(
            json!({"action":"verify","host":"","vault_id":id,"password":""}),
            PASSWORD
        )["ok"],
        true
    );
    let archive = source.path().join("whole.wvbackup");
    assert_eq!(
        rig.run(
            json!({"action":"backup_full","output":archive,"password":PASSWORD}),
            PASSWORD
        )["ok"],
        true
    );
    let mut replacement = Rig::new(&dest.path().join("data"), exe);
    replacement.use_usb = true;
    replacement.phone = None;
    replacement.recovery_phrase = Some(phrase);
    let restored = replacement.run(
        json!({"action":"restore_full","input":archive,"password":PASSWORD}),
        PASSWORD,
    );
    assert_eq!(restored["ok"], true, "{}", restored["error"]);
    assert_eq!(
        replacement.run(
            json!({"action":"verify","host":"","vault_id":id,"password":""}),
            PASSWORD
        )["ok"],
        true
    );
    let file = wv_core::storage::Store::new(&dest.path().join("data"))
        .unwrap()
        .list()
        .unwrap()
        .remove(0);
    let from = &file.header.metadata.records[0].address;
    let to = wv_core::addresses::derive_address(
        &wv_core::format::Network::Solana,
        "11111111111111111111111111111111",
    )
    .unwrap();
    let plan = json!({"kind":"solana","from":from,"to":to,"lamports":10000,"blockhash":from,"fee_lamports":5000});
    let signed = replacement.run(
        json!({"action":"sign_transfer","host":"","vault_id":id,"plan":plan}),
        PASSWORD,
    );
    assert_eq!(signed["ok"], true, "{}", signed["error"]);
    let transfer = serde_json::from_value(signed["data"]["signed"].clone()).unwrap();
    wv_core::transactions::verify(&transfer, &file.header.metadata.records[0]).unwrap();
}
