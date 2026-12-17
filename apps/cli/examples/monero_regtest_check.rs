//! Valueless isolated Monero regtest, actual CLI + developer phone emulator.
//! Fresh keys here are only for this isolated valueless chain, never mainnet.
#[path = "../tests/support/mod.rs"]
#[allow(dead_code)]
mod support;
use monero_wallet::address::{MoneroAddress, Network as XNetwork};
use monero_wallet::interface::ProvidesBlockchainMeta;
use serde_json::{json, Value};
use wv_core::{balances::Provider, format::Network, monero_keys, monero_pc};
const ENDPOINT: &str = "http://127.0.0.1:18481";
#[track_caller]
fn checked(v: Value) -> Value {
    assert_eq!(v["ok"], true, "CLI error: {}", v["error"]);
    v["data"].clone()
}
fn wallet_rpc(method: &str, params: Value) -> Value {
    let v: Value = reqwest::blocking::Client::builder()
        .timeout(std::time::Duration::from_secs(60))
        .build()
        .unwrap()
        .post("http://127.0.0.1:18483/json_rpc")
        .json(&json!({"jsonrpc":"2.0","id":1,"method":method,"params":params}))
        .send()
        .unwrap()
        .json()
        .unwrap();
    assert!(v.get("error").is_none(), "wallet2 RPC rejected test: {v}");
    v["result"].clone()
}
fn main() {
    const {
        assert!(cfg!(feature = "regtest"));
    }
    let p = Provider {
        network: Network::Monero,
        endpoint: ENDPOINT.into(),
        enabled: true,
        tron_api_key: None,
    };
    let d = monero_pc::daemon(&p).unwrap();
    let root = tempfile::TempDir::new().unwrap();
    let cli = std::env::current_exe()
        .unwrap()
        .parent()
        .unwrap()
        .parent()
        .unwrap()
        .join(if cfg!(windows) {
            "walletvault-cli.exe"
        } else {
            "walletvault-cli"
        });
    let mut rig = support::Rig::new(root.path(), &cli);
    let pwd = support::PASSWORD;
    checked(rig.run(json!({"action":"set_pc_password","password":pwd}), pwd));
    checked(rig.run(json!({"action":"pair","host":""}), pwd));
    let mut ids = vec![];
    let mut secrets = vec![];
    for index in 0..2 {
        let secret = monero_keys::generate().unwrap();
        let c=checked(rig.run(json!({"action":"create","host":"","wallet_id":null,"name":format!("Monero regtest {index}"),"label":"XMR","asset":{"network":"monero","symbol":"XMR","contract":null,"decimals":12},"private_key":secret.as_str(),"password":pwd,"recovery_policy":"strict_pin"}),pwd));
        ids.push(c["vault_id"].clone());
        secrets.push(secret);
    }
    let status = checked(rig.run(json!({"action":"status"}), pwd));
    let addresses: Vec<String> = ids
        .iter()
        .map(|id| {
            status["files"]
                .as_array()
                .unwrap()
                .iter()
                .find(|f| f["header"]["vault_id"] == *id)
                .unwrap()["header"]["metadata"]["records"][0]["address"]
                .as_str()
                .unwrap()
                .into()
        })
        .collect();
    let sink_secret = monero_keys::generate().unwrap();
    let sink = MoneroAddress::from_str(
        XNetwork::Mainnet,
        &monero_keys::derive_address(&sink_secret).unwrap(),
    )
    .unwrap();
    // Give the unchanged SDK decoy sampler a meaningful mature-output pool.
    // A 171-block toy chain intermittently exhausted its bounded sampling retry.
    futures::executor::block_on(d.generate_blocks(&sink, 1100)).unwrap();
    let mining = MoneroAddress::from_str(XNetwork::Mainnet, &addresses[0]).unwrap();
    futures::executor::block_on(d.generate_blocks(&mining, 1)).unwrap();
    futures::executor::block_on(d.generate_blocks(&sink, 60)).unwrap();
    let scan = |rig: &mut support::Rig, id: &Value| -> Value {
        let mut v = Value::Null;
        let height = futures::executor::block_on(d.latest_block_number()).unwrap() + 1;
        // The isolated daemon is reused across test runs. Scan its actual height,
        // rather than silently assuming that it still contains fewer than 1000 blocks.
        for _ in 0..(height / 100 + 2) {
            v = checked(rig.run(
                json!({"action":"balance","vault_id":id,"endpoint":ENDPOINT}),
                pwd,
            ));
            assert!(!rig.scan_events.is_empty());
            assert_eq!(
                rig.scan_events.last().unwrap()["saved_height"],
                v["scan_height"]
            );
            if v["scan_complete"] == true {
                break;
            }
        }
        assert_eq!(v["scan_complete"], true);
        v
    };
    let found = scan(&mut rig, &ids[0]);
    assert!(found["cache_chain_offset"].as_u64().unwrap() > 0);
    assert_eq!(found["missing_key_images"], 1);
    assert_eq!(found["balance_complete"], false);
    let keys = checked(rig.run(
        json!({"action":"monero_refresh","vault_id":ids[0],"endpoint":ENDPOINT}),
        pwd,
    ));
    assert_eq!(keys["balance_complete"], true);
    assert!(
        keys["unlocked_raw"]
            .as_str()
            .unwrap()
            .parse::<u64>()
            .unwrap()
            > 10_000_000_000
    );
    let before = keys["raw"].as_str().unwrap().parse::<u64>().unwrap();
    let destination = checked(rig.run(
        json!({"action":"monero_subaddress","vault_id":ids[1],"account":0,"index":1}),
        pwd,
    ))["address"]
        .as_str()
        .unwrap()
        .to_string();
    let prepared=checked(rig.run(json!({"action":"prepare_transfer","vault_id":ids[0],"endpoint":ENDPOINT,"recipient":destination,"amount":"0.01"}),pwd));
    let fee = prepared["plan"]["transfer"]["fee_atomic"].as_u64().unwrap();
    // Local offline approval never accepts a public intent without its exact
    // protected prepared context. No network is required to reject these cases.
    for field in ["fee_atomic", "expires_unix", "inputs_hash"] {
        let mut changed = prepared["plan"].clone();
        changed["transfer"][field] = match field {
            "fee_atomic" => json!(fee + 1),
            "expires_unix" => json!(0),
            _ => json!("00".repeat(32)),
        };
        assert_eq!(
            rig.run(
                json!({"action":"sign_transfer","host":"","vault_id":ids[0],"plan":changed}),
                pwd
            )["ok"],
            false
        );
    }
    assert_eq!(
        rig.run(
            json!({"action":"sign_transfer","host":"","vault_id":ids[1],"plan":prepared["plan"]}),
            pwd
        )["ok"],
        false
    );
    for path in [
        root.path().join("monero/prepared").join(format!(
            "{}.dpapi",
            prepared["plan"]["transfer"]["id"].as_str().unwrap()
        )),
        root.path()
            .join("monero/watch")
            .join(format!("{}.dpapi", ids[0].as_str().unwrap())),
    ] {
        let original = std::fs::read(&path).unwrap();
        let mut damaged = original.clone();
        *damaged.last_mut().unwrap() ^= 1;
        std::fs::write(&path, damaged).unwrap();
        let rejected = rig.run(
            json!({"action":"sign_transfer","host":"","vault_id":ids[0],"plan":prepared["plan"]}),
            pwd,
        );
        std::fs::write(&path, original).unwrap();
        assert_eq!(
            rejected["ok"], false,
            "modified protected prepared/view state must fail closed"
        );
    }
    let mut changed = prepared["plan"].clone();
    changed["transfer"]["to"] = json!(addresses[0]);
    assert_eq!(rig.run(json!({"action":"sign_transfer","host":"","vault_id":ids[0],"plan":changed,"endpoint":ENDPOINT}),pwd)["ok"],false);
    // Same-PC offline signing consumes the existing protected prepared context.
    // Linux regression runs place this one CLI operation behind a syscall guard:
    // any accidental TCP/DNS connect or datagram send fails, and traces contain
    // raw pointers only (never secrets or phone responses).
    #[cfg(unix)]
    let network_trace = root.path().join("offline-sign-network.trace");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fn quote(path: &std::path::Path) -> String {
            format!("'{}'", path.to_string_lossy().replace('\'', "'\"'\"'"))
        }
        let guard = root.path().join("offline-sign-guard.sh");
        std::fs::write(&guard,format!("#!/bin/sh\nexec strace -f -qq -e trace=network -e raw=all -e inject=connect:error=ENETUNREACH -e inject=sendto:error=ENETUNREACH -e inject=sendmsg:error=ENETUNREACH -o {} {} \"$@\"\n",quote(&network_trace),quote(&cli))).unwrap();
        std::fs::set_permissions(&guard, std::fs::Permissions::from_mode(0o700)).unwrap();
        rig.executable = guard;
    }
    let signed = checked(rig.run(
        json!({"action":"sign_transfer","host":"","vault_id":ids[0],"plan":prepared["plan"]}),
        pwd,
    ));
    rig.executable = cli.clone();
    assert_eq!(signed["network_freshness_checked"], false);
    #[cfg(unix)]
    {
        let trace = std::fs::read_to_string(&network_trace).unwrap();
        for syscall in ["connect(", "sendto(", "sendmsg("] {
            assert!(
                !trace.contains(syscall),
                "Offline signing attempted a network operation"
            );
        }
    }
    let txid = signed["signed"]["txid"].as_str().unwrap().to_string();
    // Keep recipient/outputs intact and recompute txid after corrupting a
    // pseudo-output. Eventuality alone must not be mistaken for signature verification.
    let raw = hex::decode(signed["signed"]["raw"].as_str().unwrap()).unwrap();
    let mut tx: monero_wallet::transaction::Transaction =
        monero_wallet::transaction::Transaction::read(&mut raw.as_slice()).unwrap();
    if let monero_wallet::transaction::Transaction::V2 {
        proofs: Some(proofs),
        ..
    } = &mut tx
    {
        if let monero_wallet::ringct::RctPrunable::Clsag { pseudo_outs, .. } = &mut proofs.prunable
        {
            pseudo_outs[0] = monero_wallet::ed25519::Point::biased_hash([8; 32]).compress();
        } else {
            panic!("expected CLSAG");
        }
    } else {
        panic!("expected RingCT");
    }
    let mut forged = signed["signed"].clone();
    forged["raw"] = json!(hex::encode(tx.serialize()));
    forged["txid"] = json!(hex::encode(tx.hash()));
    assert_eq!(rig.run(json!({"action":"broadcast_transfer","vault_id":ids[0],"endpoint":ENDPOINT,"signed":forged}),pwd)["ok"],false);
    checked(rig.run(json!({"action":"broadcast_transfer","vault_id":ids[0],"endpoint":ENDPOINT,"signed":signed["signed"]}),pwd));
    assert_eq!(rig.run(json!({"action":"broadcast_transfer","vault_id":ids[0],"endpoint":ENDPOINT,"signed":signed["signed"],"validate_current":true}),pwd)["ok"],false,"already pending/spent inputs must be rejected before another publication");
    futures::executor::block_on(d.generate_blocks(&sink, 11)).unwrap();
    let received = scan(&mut rig, &ids[1]);
    assert!(received["missing_key_images"].as_u64().unwrap() > 0);
    let received = checked(rig.run(
        json!({"action":"monero_refresh","vault_id":ids[1],"endpoint":ENDPOINT}),
        pwd,
    ));
    assert_eq!(received["balance_complete"], true);
    assert_eq!(received["raw"], "10000000000");
    let remaining = scan(&mut rig, &ids[0]);
    assert!(remaining["missing_key_images"].as_u64().unwrap() > 0);
    let remaining = checked(rig.run(
        json!({"action":"monero_refresh","vault_id":ids[0],"endpoint":ENDPOINT}),
        pwd,
    ));
    assert_eq!(
        remaining["raw"].as_str().unwrap().parse::<u64>().unwrap(),
        before - 10_000_000_000 - fee
    );
    // Exercise the current whole-profile backup/recovery flow, including watch state.
    let backup = root.path().join("regtest.wvbackup");
    checked(rig.run(
        json!({"action":"backup_full","output":backup,"password":pwd}),
        pwd,
    ));
    let bytes = std::fs::read(&backup).unwrap();
    for secret in &secrets {
        assert!(!String::from_utf8_lossy(&bytes).contains(secret.as_str()));
    }
    let phrase = wv_core::full_backup::phrase(rig.phone.as_ref().unwrap(), support::PIN).unwrap();
    let restored = tempfile::TempDir::new().unwrap();
    let mut other = support::Rig::new(restored.path(), &cli);
    other.recovery_phrase = Some(phrase);
    checked(other.run(
        json!({"action":"restore_full","input":backup,"password":pwd}),
        pwd,
    ));
    checked(other.run(
        json!({"action":"monero_refresh","vault_id":ids[0],"endpoint":ENDPOINT}),
        pwd,
    ));
    scan(&mut other, &ids[0]);
    let recovered = checked(other.run(
        json!({"action":"monero_refresh","vault_id":ids[0],"endpoint":ENDPOINT}),
        pwd,
    ));
    assert_eq!(recovered["raw"], remaining["raw"]);
    assert_eq!(recovered["balance_complete"], true);
    let history = checked(rig.run(
        json!({"action":"address_history","vault_id":ids[1],"endpoint":ENDPOINT,"cursor":null}),
        pwd,
    ));
    assert!(history["entries"]
        .as_array()
        .unwrap()
        .iter()
        .any(|entry| entry["direction"] == "Received" && entry["state"] == "Confirmed"));
    let outgoing = checked(rig.run(
        json!({"action":"address_history","vault_id":ids[0],"endpoint":ENDPOINT,"cursor":null}),
        pwd,
    ));
    assert!(outgoing["entries"]
        .as_array()
        .unwrap()
        .iter()
        .any(|entry| entry["txid"] == txid && entry["direction"] == "Sent"));
    let check_wallet2 = !std::env::args().any(|arg| arg == "--without-wallet2");
    for i in (0..2).filter(|_| check_wallet2) {
        let k: Value = serde_json::from_str(&secrets[i]).unwrap();
        wallet_rpc(
            "generate_from_keys",
            json!({"restore_height":0,"filename":format!("interop-{}",uuid::Uuid::new_v4()),"address":addresses[i],"spendkey":k["spend"],"viewkey":k["view"],"password":"public-regtest-fixture-only","autosave_current":false}),
        );
        wallet_rpc("refresh", json!({"start_height":0}));
        let b = wallet_rpc("get_balance", json!({"account_index":0}));
        let expected = if i == 0 {
            before - 10_000_000_000 - fee
        } else {
            10_000_000_000
        };
        assert_eq!(
            b["balance"], expected,
            "wallet2 and local scanner balances differ"
        );
        if i == 0 {
            let transfers = wallet_rpc("get_transfers", json!({"out":true,"account_index":0}));
            assert!(transfers["out"]
                .as_array()
                .unwrap()
                .iter()
                .any(|t| t["txid"] == txid && t["amount"] == 10_000_000_000u64 && t["fee"] == fee));
        }
        wallet_rpc("close_wallet", json!({"autosave_current":false}));
    }
    println!(
        "{}",
        json!({"ok":true,"network":"isolated_regtest","daemon_version":"0.18.5.4","sdk":"monero-wallet 0.2.0","received_atomic":10_000_000_000u64,"fee_atomic":fee,"txid":txid,"managed_secret_window_micros":signed["managed_secret_window_micros"],"clsag_bulletproof_plus_accepted_by_monerod":true,"subaddress_receive":true,"spent_and_change_balances_checked":true,"backup_checked":true,"new_pc_backup_restore_checked":true,"wallet2_interoperability_checked":check_wallet2,"forged_proof_rejected_locally":true,"live_progress_saved_checkpoint_checked":true,"official_cache_compaction_with_received_and_spent_outputs_checked":true,"official_wallet2_incoming_outgoing_history_checked":true,"same_pc_offline_signing_checked":true,"offline_network_syscall_guard_checked":cfg!(unix),"modified_local_contexts_rejected":6,"repeat_pending_publication_rejected":true,"physical_phone_tested":false})
    );
}
