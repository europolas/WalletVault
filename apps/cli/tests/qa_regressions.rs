mod support;
use serde_json::{json, Value};
use std::{
    io::Write,
    process::{Command, Stdio},
};
use support::{Rig, PASSWORD};

#[test]
fn help_lists_supported_modes_and_argument_errors_exit_nonzero() {
    let exe = env!("CARGO_BIN_EXE_walletvault-cli");
    for args in [vec![], vec!["--help"], vec!["-h"]] {
        let output = Command::new(exe).args(args).output().unwrap();
        assert!(output.status.success());
        let help = String::from_utf8(output.stdout).unwrap();
        for mode in ["--manual", "--usb", "--memory-manual", "--memory-usb"] {
            assert!(help.contains(mode));
        }
        assert!(help.contains("disabled"));
    }
    for args in [vec!["--not-a-real-flag"], vec!["--manual", "unexpected"]] {
        let output = Command::new(exe).args(args).output().unwrap();
        assert_eq!(output.status.code(), Some(2));
        let result: Value = serde_json::from_slice(&output.stdout).unwrap();
        assert_eq!(result["ok"], false);
    }
}

fn operation(request: Value) -> (std::process::ExitStatus, Value) {
    let mut child = Command::new(env!("CARGO_BIN_EXE_walletvault-cli"))
        .arg("--manual")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    writeln!(child.stdin.take().unwrap(), "{request}").unwrap();
    let output = child.wait_with_output().unwrap();
    let result = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .filter_map(|line| serde_json::from_str::<Value>(line).ok())
        .find(|value| value.get("ok").is_some())
        .unwrap();
    (output.status, result)
}

#[test]
fn check_backup_failures_preserve_structured_error_and_exit_one() {
    let temp = tempfile::tempdir().unwrap();
    let missing = temp.path().join("missing.wvbackup");
    let (status, result) = operation(
        json!({"action":"check_backup","root":temp.path().join("isolated"),"input":missing}),
    );
    assert_eq!(status.code(), Some(1));
    assert_eq!(result["ok"], false);
    assert_eq!(result["code"], "FILE_NOT_FOUND");
    assert!(result["error"].as_str().unwrap().contains("NotFound"));
    let invalid = temp.path().join("invalid.wvbackup");
    std::fs::write(&invalid, b"not a WalletVault backup").unwrap();
    let (status, result) = operation(
        json!({"action":"check_backup","root":temp.path().join("isolated"),"input":invalid}),
    );
    assert_eq!(status.code(), Some(1));
    assert_eq!(result["ok"], false);
    assert_eq!(result["code"], "BACKUP_INVALID_JSON");
    assert!(result["error"].as_str().unwrap().contains("document"));
}

#[test]
fn backup_error_codes_describe_only_provable_document_classes() {
    let temp = tempfile::tempdir().unwrap();
    for (index, (bytes, code)) in [
        ("", "BACKUP_INCOMPLETE_JSON"),
        ("{\"header\":", "BACKUP_INCOMPLETE_JSON"),
        ("not-json", "BACKUP_INVALID_JSON"),
        ("[]", "BACKUP_NOT_WALLETVAULT"),
        (
            "{\"header\":{\"magic\":\"other\",\"version\":1}}",
            "BACKUP_MAGIC_MISMATCH",
        ),
        (
            "{\"header\":{\"magic\":\"WalletVaultFullBackup\",\"version\":99}}",
            "BACKUP_UNSUPPORTED_VERSION",
        ),
        (
            "{\"header\":{\"magic\":\"WalletVaultFullBackup\",\"version\":1}}",
            "BACKUP_INVALID_STRUCTURE",
        ),
    ]
    .iter()
    .enumerate()
    {
        let input = temp.path().join(format!("synthetic-{index}.wvbackup"));
        std::fs::write(&input, bytes).unwrap();
        let (status, result) = operation(
            json!({"action":"check_backup","root":temp.path().join("isolated"),"input":input}),
        );
        assert_eq!(status.code(), Some(1));
        assert_eq!(result["code"], *code);
        assert!(!result.to_string().contains("expected_length"));
    }
}

#[test]
fn cli_address_preview_agrees_with_common_eip55_validator() {
    let temp = tempfile::tempdir().unwrap();
    for (address, expected) in [
        ("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", true),
        ("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAED", false),
        ("0x5aaeb6053f3e94c9b9a09f33669435e7ef1beaed", true),
        ("not-an-address", false),
    ] {
        let (status, result) = operation(
            json!({"action":"validate_address","root":temp.path(),"network":"ethereum","address":address}),
        );
        assert!(status.success());
        assert_eq!(result["ok"], true);
        assert_eq!(result["data"]["valid"], expected);
    }
}

#[test]
fn cryptographically_wrong_approvals_never_request_a_pc_password() {
    let temp = tempfile::tempdir().unwrap();
    let mut rig = Rig::new(
        temp.path(),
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
        rig.run(json!({"action":"pair","host":""}), PASSWORD)["ok"],
        true
    );
    let created = rig.run(json!({"action":"create_offline","wallet_id":null,"name":"Approval-order fixture","label":"SOL","asset":{"network":"solana","symbol":"SOL","contract":null,"decimals":9},"password":PASSWORD,"recovery_policy":"strict_pin"}),PASSWORD);
    assert_eq!(created["ok"], true);
    let id = created["data"]["vault_id"].clone();
    let status = rig.run(json!({"action":"status"}), PASSWORD);
    let from = status["data"]["files"][0]["header"]["metadata"]["records"][0]["address"]
        .as_str()
        .unwrap();
    let recipient = wv_core::addresses::derive_address(
        &wv_core::format::Network::Solana,
        "11111111111111111111111111111111",
    )
    .unwrap();
    let plan = json!({"kind":"solana","from":from,"to":recipient,"lamports":10000,"blockhash":from,"fee_lamports":5000});
    let sign = json!({"action":"sign_transfer","host":"","vault_id":id,"plan":plan});
    for request in [
        json!({"action":"verify","host":"","vault_id":id,"password":""}),
        json!({"action":"export","host":"","vault_id":id,"password":""}),
        sign.clone(),
    ] {
        rig.corrupt_next_approval = true;
        let result = rig.run(request, PASSWORD);
        assert_eq!(result["ok"], false);
        assert_eq!(rig.password_prompts, 0);
        assert_eq!(rig.last_exit_code, Some(1));
    }
    assert_eq!(rig.run(sign, PASSWORD)["ok"], true);
    assert_eq!(rig.password_prompts, 1);
}
