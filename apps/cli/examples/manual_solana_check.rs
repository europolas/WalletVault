//! Explicitly authorized tiny mainnet check through actual one-operation CLI children.
//! Developer-only phone emulator. No Android/physical QR security claim.
#[path = "../tests/support/mod.rs"]
#[allow(dead_code)]
mod support;
use serde::Deserialize;
use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    time::Duration,
};
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;
#[derive(Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Input {
    first: String,
    second: String,
}
const ENDPOINT: &str = "https://solana-rpc.publicnode.com";
fn rpc(endpoint: &str, method: &str, params: Value) -> Result<Value> {
    let result: Value = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(15))
        .redirect(reqwest::redirect::Policy::none())
        .build()?
        .post(endpoint)
        .json(&json!({"jsonrpc":"2.0","id":1,"method":method,"params":params}))
        .send()?
        .error_for_status()?
        .json()?;
    if result.get("error").is_some() {
        return Err("RPC rejected public test request".into());
    }
    Ok(result.get("result").ok_or("RPC result absent")?.clone())
}
fn checked(value: Value) -> Result<Value> {
    if value["ok"] != true {
        return Err("standalone CLI test action failed; no automatic retry".into());
    }
    Ok(value["data"].clone())
}
fn emit(value: Value) {
    println!("{value}");
    std::io::stdout().flush().unwrap();
}
fn wait(txid: &str, finalized: bool) -> Result<()> {
    for _ in 0..60 {
        let result = rpc(
            ENDPOINT,
            "getSignatureStatuses",
            json!([[txid],{"searchTransactionHistory":true}]),
        )?;
        let s = &result["value"][0];
        if !s.is_null() {
            if !s["err"].is_null() {
                return Err("on-chain transaction failed".into());
            }
            if s["confirmationStatus"] == "finalized"
                || !finalized && s["confirmationStatus"] == "confirmed"
            {
                return Ok(());
            }
        }
        std::thread::sleep(Duration::from_secs(1));
    }
    Err("confirmation uncertain; inspect emitted txid, do not blindly repeat".into())
}
fn main() {
    if let Err(e) = run() {
        emit(json!({"ok":false,"error":e.to_string()}));
        std::process::exit(1);
    }
}
fn run() -> Result<()> {
    let mut raw = Zeroizing::new(String::new());
    std::io::stdin().take(2049).read_to_string(&mut raw)?;
    if raw.len() > 2048 {
        return Err("oversized test input".into());
    }
    let mut input: Input = serde_json::from_str(&raw).map_err(|_| "invalid private test input")?;
    raw.zeroize();
    let root = tempfile::TempDir::new()?;
    let cli = std::env::current_exe()?
        .parent()
        .ok_or("example path")?
        .parent()
        .ok_or("release path")?
        .join(if cfg!(windows) {
            "walletvault-cli.exe"
        } else {
            "walletvault-cli"
        });
    let password = Zeroizing::new(wv_core::crypto::encode(
        wv_core::crypto::random_key().as_ref(),
    ));
    let mut rig = support::Rig::new(root.path(), &cli);
    rig.use_usb = true;
    let chain = rpc(ENDPOINT, "getGenesisHash", json!([]))?;
    if chain
        != rpc(
            "https://api.mainnet-beta.solana.com",
            "getGenesisHash",
            json!([]),
        )?
    {
        return Err("Solana mainnet provider identity mismatch".into());
    }
    checked(rig.run(json!({"action":"pair","host":""}), &password))?;
    let mut ids = vec![];
    for (label, mut key) in [
        (
            "Authorized SOL test 1",
            Zeroizing::new(std::mem::take(&mut input.first)),
        ),
        (
            "Authorized SOL test 2",
            Zeroizing::new(std::mem::take(&mut input.second)),
        ),
    ] {
        let request = json!({"action":"create","host":"","wallet_id":null,"name":label,"label":label,"asset":{"network":"solana","symbol":"SOL","contract":null,"decimals":9},"private_key":key.as_str(),"password":password.as_str(),"recovery_policy":"strict_pin"});
        key.zeroize();
        ids.push(checked(rig.run(request, &password))?["vault_id"].clone());
    }
    drop(input);
    let files = checked(rig.run(json!({"action":"status"}), &password))?["files"]
        .as_array()
        .ok_or("files")?
        .clone();
    let addresses: Vec<String> = ids
        .iter()
        .map(|id| {
            files
                .iter()
                .find(|f| f["header"]["vault_id"] == *id)
                .unwrap()["header"]["metadata"]["records"][0]["address"]
                .as_str()
                .unwrap()
                .into()
        })
        .collect();
    let balance = |rig: &mut support::Rig, id: &Value| -> Result<u64> {
        Ok(checked(rig.run(
            json!({"action":"balance","vault_id":id,"endpoint":ENDPOINT}),
            &password,
        ))?["raw"]
            .as_str()
            .ok_or("balance result")?
            .parse()?)
    };
    let before = [balance(&mut rig, &ids[0])?, balance(&mut rig, &ids[1])?];
    if before[1] != 0 || before[0] < 1_010_000 {
        return Err("test budget precondition failed".into());
    }
    emit(
        json!({"phase":"imported_double_cipher","phone_emulated":true,"before_lamports":before,"addresses":addresses,"genesis_hash":chain}),
    );
    let mut txids = vec![];
    let mut windows = vec![];
    for (sender, recipient, amount, expected_amount) in [
        (0, 1, "0.001", 1_000_000u64),
        (1, 0, "0.000995", 995_000u64),
    ] {
        rig.use_usb = sender == 1; // Exercise QR/code outbound and encrypted USB reply on return.
        let prepared = checked(rig.run(json!({"action":"prepare_transfer","vault_id":ids[sender],"endpoint":ENDPOINT,"recipient":addresses[recipient],"amount":amount}), &password))?;
        if prepared["plan"]["fee_lamports"] != 5000
            || prepared["plan"]["lamports"] != expected_amount
            || prepared["plan"]["to"] != addresses[recipient]
        {
            return Err("approved test fee/recipient/amount cap mismatch".into());
        }
        let signed = checked(rig.run(json!({"action":"sign_transfer","host":"","vault_id":ids[sender],"plan":prepared["plan"],"endpoint":ENDPOINT}), &password))?;
        if signed["network_freshness_checked"] != true {
            return Err("freshness check missing".into());
        }
        windows.push(signed["managed_secret_window_micros"].clone());
        let transaction = &signed["signed"];
        let simulation = rpc(
            ENDPOINT,
            "simulateTransaction",
            json!([transaction["raw"],{"encoding":"base64","sigVerify":true,"commitment":"confirmed"}]),
        )?;
        if !simulation["value"]["err"].is_null() {
            return Err("signed transaction simulation rejected; nothing broadcast".into());
        }
        let txid = transaction["txid"].as_str().ok_or("txid")?.to_string();
        emit(
            json!({"phase":"broadcasting","leg":sender,"txid":txid,"lamports":expected_amount,"fee_lamports":5000,"managed_secret_window_micros":signed["managed_secret_window_micros"]}),
        );
        checked(rig.run(json!({"action":"broadcast_transfer","vault_id":ids[sender],"endpoint":ENDPOINT,"signed":transaction}), &password))?;
        wait(&txid, false)?;
        if sender == 0 && balance(&mut rig, &ids[1])? != 1_000_000 {
            return Err("recipient balance unexpected; stop before return".into());
        }
        txids.push(txid);
    }
    for txid in &txids {
        wait(txid, true)?;
    }
    let after = [balance(&mut rig, &ids[0])?, balance(&mut rig, &ids[1])?];
    if after[1] != 0 || before[0].checked_sub(after[0]) != Some(10_000) {
        return Err("final fee/balance invariant mismatch".into());
    }
    let mut confirmations = vec![];
    for txid in &txids {
        let t = rpc(
            "https://api.mainnet-beta.solana.com",
            "getTransaction",
            json!([txid,{"encoding":"json","commitment":"finalized","maxSupportedTransactionVersion":0}]),
        )?;
        if t.is_null() || !t["meta"]["err"].is_null() || t["meta"]["fee"] != 5000 {
            return Err("independent finalized confirmation failed; do not rebroadcast".into());
        }
        confirmations
            .push(json!({"txid":txid,"slot":t["slot"],"fee":t["meta"]["fee"],"finalized":true}));
    }
    emit(
        json!({"phase":"complete","txids":txids,"before_lamports":before,"after_lamports":after,"total_fee_lamports":10_000,"managed_secret_windows_micros":windows,"independent_confirmations":confirmations,"phone_emulated":true,"physical_android_tested":false,"production_cli_path":true}),
    );
    Ok(())
}
