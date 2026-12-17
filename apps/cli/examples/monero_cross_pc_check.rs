//! Disposable fakechain only: separate profiles, separate emulated phones, actual
//! hardened CLI processes. No real funds or user profiles are accessed.
#[path = "../tests/support/mod.rs"]
#[allow(dead_code)]
mod support;
use monero_wallet::address::{MoneroAddress, Network as XNetwork};
use serde_json::{json, Value};
use wv_core::{balances::Provider, format::Network, monero_keys, monero_pc};
fn checked(v: Value) -> Value {
    assert_eq!(v["ok"], true, "{}", v["error"]);
    v["data"].clone()
}
fn rpc(url: &str, method: &str, params: Value) -> Value {
    let v: Value = reqwest::blocking::Client::builder()
        .timeout(std::time::Duration::from_secs(60))
        .build()
        .unwrap()
        .post(url)
        .json(&json!({"jsonrpc":"2.0","id":"0","method":method,"params":params}))
        .send()
        .unwrap()
        .json()
        .unwrap();
    assert!(
        v.get("error").is_none(),
        "RPC rejected disposable test: {}",
        v["error"]
    );
    v["result"].clone()
}
fn main() {
    const {
        assert!(cfg!(feature = "regtest"));
    }
    let endpoint = std::env::var("WV_XPC_DAEMON").unwrap();
    let wallet = std::env::var("WV_XPC_WALLET_RPC").unwrap();
    let p = Provider {
        network: Network::Monero,
        endpoint: endpoint.clone(),
        enabled: true,
        tron_api_key: None,
    };
    let d = monero_pc::daemon(&p).unwrap();
    let area = tempfile::TempDir::new().unwrap();
    let cli = std::env::current_exe()
        .unwrap()
        .parent()
        .unwrap()
        .parent()
        .unwrap()
        .join("walletvault-cli");
    let mut online = support::Rig::new(&area.path().join("online"), &cli);
    let mut offline = support::Rig::new(&area.path().join("offline"), &cli);
    // Online SFTP-style profile uses only the production --memory-manual
    // checkpoint/ack pipe; the backing root must never be created on disk.
    let memory_online = std::env::var("WV_XPC_STORAGE").unwrap_or_else(|_| "memory".into());
    assert!(matches!(memory_online.as_str(), "memory" | "local"));
    let memory_online = memory_online == "memory";
    if memory_online {
        online.memory_profile = Some(json!({"files":{}}));
    }
    let pwd = support::PASSWORD;
    let secret = monero_keys::generate().unwrap();
    let keys: monero_keys::MoneroKeys = serde_json::from_str(&secret).unwrap();
    let address = monero_keys::derive_address(&secret).unwrap();
    let mut ids = vec![];
    for rig in [&mut online, &mut offline] {
        checked(rig.run(json!({"action":"set_pc_password","password":pwd}), pwd));
        checked(rig.run(json!({"action":"pair","host":""}), pwd));
        ids.push(checked(rig.run(json!({"action":"create","host":"","wallet_id":null,"name":"Disposable cross-PC test","label":"XMR","asset":{"network":"monero","symbol":"XMR","contract":null,"decimals":12},"private_key":secret.as_str(),"password":pwd,"recovery_policy":"strict_pin"}),pwd))["vault_id"].clone());
    }
    let mine_secret = monero_keys::generate().unwrap();
    let mine_keys: monero_keys::MoneroKeys = serde_json::from_str(&mine_secret).unwrap();
    let mining = monero_keys::derive_address(&mine_secret).unwrap();
    let mining = MoneroAddress::from_str(XNetwork::Mainnet, &mining).unwrap();
    futures::executor::block_on(d.generate_blocks(&mining, 1100)).unwrap();
    rpc(
        &wallet,
        "generate_from_keys",
        json!({"filename":"mining","address":mining.to_string(),"spendkey":mine_keys.spend,"viewkey":mine_keys.view,"password":"","restore_height":0}),
    );
    rpc(&wallet, "refresh", json!({}));
    let funded = rpc(
        &wallet,
        "transfer",
        json!({"destinations":[{"address":address,"amount":100_000_000_000u64}],"get_tx_key":false}),
    );
    assert!(funded["tx_hash"].as_str().is_some());
    futures::executor::block_on(d.generate_blocks(&mining, 15)).unwrap();
    let mut found = Value::Null;
    for _ in 0..20 {
        found = checked(online.run(
            json!({"action":"balance","vault_id":ids[0],"endpoint":endpoint}),
            pwd,
        ));
        if found["scan_complete"] == true {
            break;
        }
    }
    assert_eq!(found["scan_complete"], true);
    assert_eq!(found["missing_key_images"], 1);
    let run = |rig: &mut support::Rig, id: &Value, command: Value| {
        checked(rig.run(
            json!({"action":"monero_cross_pc","vault_id":id,"command":command}),
            pwd,
        ))
    };
    if memory_online {
        let before = online.memory_profile.clone();
        online.reject_checkpoint = true;
        assert_eq!(
            online.run(
                json!({"action":"monero_cross_pc","vault_id":ids[0],"command":{"step":"begin"}}),
                pwd
            )["ok"],
            false
        );
        assert_eq!(
            online.memory_profile, before,
            "rejected SFTP acknowledgement committed exchange state"
        );
    }
    let descriptor = run(&mut online, &ids[0], json!({"step":"begin"}))["descriptor"].clone();
    let session = descriptor["session_id"].clone();
    run(
        &mut offline,
        &ids[1],
        json!({"step":"join","descriptor":descriptor}),
    );
    assert_eq!(offline.run(json!({"action":"monero_cross_pc","vault_id":ids[1],"command":{"step":"join","descriptor":descriptor}}),pwd)["ok"],false);
    let outputs = run(
        &mut online,
        &ids[0],
        json!({"step":"export_outputs","endpoint":endpoint,"session_id":session}),
    )["packet"]
        .clone();
    let denied_cli = area.path().join("offline-cli");
    let trace = area.path().join("network-syscalls");
    use std::os::unix::fs::PermissionsExt;
    std::fs::write(&denied_cli,format!("#!/bin/sh\nexec strace -qq -f -e trace=connect,sendto,sendmsg -e raw=connect,sendto,sendmsg -e inject=connect:error=ENETUNREACH -e inject=sendto:error=ENETUNREACH -e inject=sendmsg:error=ENETUNREACH -o '{}' '{}' \"$@\"\n",trace.display(),cli.display())).unwrap();
    std::fs::set_permissions(&denied_cli, std::fs::Permissions::from_mode(0o700)).unwrap();
    offline.executable = denied_cli;
    let watch_path = offline
        .root
        .join("monero/watch")
        .join(format!("{}.dpapi", ids[1].as_str().unwrap()));
    let original_watch = std::fs::read(&watch_path).unwrap();
    std::fs::write(&watch_path, b"corrupt-disposable-state").unwrap();
    let damaged = run(&mut offline, &ids[1], json!({"step":"list"}));
    assert_eq!(damaged["view_initialized"], false);
    assert_eq!(damaged["view_state"], "repair_required");
    assert_eq!(offline.run(json!({"action":"monero_cross_pc","vault_id":ids[1],"command":{"step":"initialize_view"}}),pwd)["ok"],false);
    assert_eq!(
        std::fs::read(&watch_path).unwrap(),
        b"corrupt-disposable-state"
    );
    std::fs::remove_file(&watch_path).unwrap();
    let initialized = run(&mut offline, &ids[1], json!({"step":"initialize_view"}));
    assert_eq!(initialized["view_initialized"], true);
    assert!(
        std::fs::read_to_string(&trace).unwrap().is_empty(),
        "offline view initialization attempted network IO"
    );
    drop(original_watch);
    let images = run(
        &mut offline,
        &ids[1],
        json!({"step":"images","packet":outputs}),
    )["packet"]
        .clone();
    assert!(
        std::fs::read_to_string(&trace).unwrap().is_empty(),
        "offline image computation attempted network IO"
    );
    let review = offline.reviewed.last().unwrap();
    assert_eq!(review["operation"], "monero_exchange_images");
    assert_eq!(review["exchange"]["output_count"], 1);
    assert_eq!(review["exchange"]["exchange_session"], session);
    assert_eq!(offline.run(json!({"action":"monero_cross_pc","vault_id":ids[1],"command":{"step":"images","packet":outputs}}),pwd)["ok"],false);
    let restored = run(
        &mut offline,
        &ids[1],
        json!({"step":"last","session_id":session}),
    );
    assert_eq!(restored["packet"], images);
    let imported = run(
        &mut online,
        &ids[0],
        json!({"step":"import_images","endpoint":endpoint,"packet":images}),
    );
    assert_eq!(imported["imported"], 1);
    // Read only this disposable test's own protected state to feed the stock
    // wallet2 RPC verifier. No production API exports plaintext key images.
    let relative = format!("monero/cross-pc/{}.dpapi", session.as_str().unwrap());
    let protected = if let Some(profile) = &online.memory_profile {
        wv_core::crypto::decode(profile["files"][&relative].as_str().unwrap()).unwrap()
    } else {
        std::fs::read(online.root.join(&relative)).unwrap()
    };
    let private_state = wv_platform::unprotect_local(&protected).unwrap();
    let private_state: Value = serde_json::from_slice(&private_state).unwrap();
    let proof = &private_state["images"][0];
    rpc(&wallet, "close_wallet", json!({}));
    rpc(
        &wallet,
        "generate_from_keys",
        json!({"filename":"proof-verifier","address":address,"viewkey":keys.view,"password":"","restore_height":0}),
    );
    rpc(&wallet, "refresh", json!({}));
    let accepted = rpc(
        &wallet,
        "import_key_images",
        json!({"offset":0,"signed_key_images":[{"key_image":proof["key_image"],"signature":proof["signature"]}]}),
    );
    assert_eq!(accepted["unspent"], 100_000_000_000u64);
    let recipient_secret = monero_keys::generate().unwrap();
    let recipient = monero_keys::derive_address(&recipient_secret).unwrap();
    let payment = run(
        &mut online,
        &ids[0],
        json!({"step":"prepare","endpoint":endpoint,"session_id":session,"recipient":recipient,"amount":"0.02"}),
    );
    assert_eq!(
        payment["summary"]["expires_unix"],
        payment["plan"]["transfer"]["expires_unix"]
    );
    let approvals = offline.reviewed.len();
    let review = run(
        &mut offline,
        &ids[1],
        json!({"step":"review_payment","packet":payment["packet"]}),
    );
    assert_eq!(review["summary"], payment["summary"]);
    assert_eq!(review["summary"]["amount"], "0.02");
    assert_eq!(review["network_freshness_checked"], false);
    assert_eq!(
        offline.reviewed.len(),
        approvals,
        "review unexpectedly opened a financial approval"
    );
    assert_eq!(
        review["session_summary"]["sessions"][0]["state"],
        "offline_import_payment"
    );
    assert!(
        std::fs::read_to_string(&trace).unwrap().is_empty(),
        "offline review attempted network IO"
    );
    let signed = run(
        &mut offline,
        &ids[1],
        json!({"step":"sign","packet":payment["packet"]}),
    );
    assert!(
        std::fs::read_to_string(&trace).unwrap().is_empty(),
        "offline signing attempted network IO"
    );
    assert_eq!(signed["network_freshness_checked"], false);
    let review = offline.reviewed.last().unwrap();
    assert_eq!(review["operation"], "sign_transfer");
    assert_eq!(review["transfer"]["recipient"], recipient);
    assert_eq!(review["transfer"]["amount"], "0.02");
    assert_eq!(offline.run(json!({"action":"monero_cross_pc","vault_id":ids[1],"command":{"step":"sign","packet":payment["packet"]}}),pwd)["ok"],false);
    let restored = run(
        &mut offline,
        &ids[1],
        json!({"step":"last","session_id":session}),
    );
    assert_eq!(restored["packet"], signed["packet"]);
    let returned = run(
        &mut online,
        &ids[0],
        json!({"step":"import_signed","endpoint":endpoint,"packet":signed["packet"]}),
    );
    assert_eq!(returned["broadcast"], false);
    let recovered = run(
        &mut online,
        &ids[0],
        json!({"step":"recover_signed","endpoint":endpoint,"session_id":session}),
    );
    assert_eq!(recovered["signed"], returned["signed"]);
    let broadcast=checked(online.run(json!({"action":"broadcast_transfer","vault_id":ids[0],"endpoint":endpoint,"signed":returned["signed"],"validate_current":true}),pwd));
    assert_eq!(broadcast["state"], "submitted");
    futures::executor::block_on(d.generate_blocks(&mining, 12)).unwrap();
    // Stock wallet2 independently sees the exact payment and residual source balance.
    rpc(&wallet, "close_wallet", json!({}));
    rpc(
        &wallet,
        "generate_from_keys",
        json!({"filename":"source","address":address,"spendkey":keys.spend,"viewkey":keys.view,"password":"","restore_height":0}),
    );
    rpc(&wallet, "refresh", json!({}));
    let outgoing = rpc(
        &wallet,
        "get_transfer_by_txid",
        json!({"txid":returned["signed"]["txid"]}),
    );
    assert_eq!(outgoing["transfer"]["amount"], 20_000_000_000u64);
    let fee = payment["plan"]["transfer"]["fee_atomic"].as_u64().unwrap();
    assert_eq!(outgoing["transfer"]["fee"], fee);
    let balance = rpc(&wallet, "get_balance", json!({}));
    assert_eq!(
        balance["balance"],
        100_000_000_000u64 - 20_000_000_000 - fee
    );
    let eligible = run(
        &mut online,
        &ids[0],
        json!({"step":"eligible_outputs","endpoint":endpoint}),
    );
    let available = eligible["outputs"].as_array().unwrap();
    assert_eq!(
        available.len(),
        1,
        "already-spent source output remained selectable"
    );
    assert_ne!(available[0]["output_id"], proof["output_id"]);
    if memory_online {
        assert!(online.checkpoint_count > 10);
        assert!(!online.root.exists(), "memory profile left a disk root");
    } else {
        assert_eq!(online.checkpoint_count, 0);
        assert!(online.root.exists());
    }
    println!("MONERO_CROSS_PC_PASS: storage={}; distinct profiles/phones; RingCT witnesses independently rescanned; stock wallet2 proof import; exact phone intent; offline images/review/sign syscall-denied; review preserves stage; replays rejected; exact ciphertext and signed-result crash recovery; original-byte broadcast; stock wallet2 recipient/amount/fee/change; RAM checkpoint acknowledgements {}{}",if memory_online { "memory" } else { "local" },online.checkpoint_count,if memory_online { "; rejected-save rollback; no disk profile root" } else { "" });
}
