//! Explicitly authorized small live SOL transfer check. Keys enter stdin only and are never logged.
//! This developer fixture intentionally holds test keys on a PC; it is NOT the production signer.
use serde::Deserialize;
use serde_json::json;
use std::io::{Read, Write};
use std::time::Duration;
use uuid::Uuid;
use wv_core::{
    balances::{fetch, Provider},
    format::*,
    transactions::{self, TransferPlan},
    Error, Result,
};
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};
#[derive(Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Input {
    first: String,
    second: String,
    mode: String,
}
fn rpc(method: &str, params: serde_json::Value) -> Result<serde_json::Value> {
    let client = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(15))
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|_| Error::Network)?;
    let result: serde_json::Value = client
        .post("https://solana-rpc.publicnode.com")
        .json(&json!({"jsonrpc":"2.0","id":1,"method":method,"params":params}))
        .send()
        .map_err(|_| Error::Network)?
        .error_for_status()
        .map_err(|_| Error::Network)?
        .json()
        .map_err(|_| Error::Network)?;
    if result.get("error").is_some() {
        return Err(Error::Network);
    }
    result.get("result").cloned().ok_or(Error::Network)
}
fn wait(id: &str) -> Result<()> {
    for _ in 0..15 {
        let status = rpc(
            "getSignatureStatuses",
            json!([[id],{"searchTransactionHistory":true}]),
        )?;
        if let Some(value) = status["value"].get(0).filter(|v| !v.is_null()) {
            if !value["err"].is_null() {
                return Err(Error::Invalid("on-chain transfer failed"));
            }
            if ["confirmed", "finalized"]
                .contains(&value["confirmationStatus"].as_str().unwrap_or(""))
            {
                return Ok(());
            }
        }
        std::thread::sleep(Duration::from_secs(1));
    }
    Err(Error::Invalid(
        "transaction confirmation uncertain; inspect expected id before retrying",
    ))
}
fn main() {
    if let Err(e) = run() {
        println!("{}", json!({"ok":false,"error":e.to_string()}));
        std::process::exit(1);
    }
}
fn run() -> Result<()> {
    let mut input = Zeroizing::new(String::new());
    std::io::stdin().take(2049).read_to_string(&mut input)?;
    if input.len() > 2048 {
        return Err(Error::Invalid("test input too large"));
    }
    let input: Input = serde_json::from_str(&input)?;
    if !["simulate", "roundtrip"].contains(&input.mode.as_str()) {
        return Err(Error::Invalid("invalid live check mode"));
    }
    let asset = Asset {
        network: Network::Solana,
        symbol: "SOL".into(),
        decimals: 9,
        contract: None,
    };
    let first = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Authorized SOL test 1".into(),
        private_key: input.first.clone(),
        asset: asset.clone(),
        address: wv_core::addresses::derive_address(&Network::Solana, &input.first)?,
    };
    let second = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Authorized SOL test 2".into(),
        private_key: input.second.clone(),
        asset,
        address: wv_core::addresses::derive_address(&Network::Solana, &input.second)?,
    };
    let provider = Provider {
        network: Network::Solana,
        endpoint: "https://solana-rpc.publicnode.com".into(),
        enabled: true,
        tron_api_key: None,
    };
    let before1 = fetch(&PublicRecord::from(&first), &provider)?;
    let before2 = fetch(&PublicRecord::from(&second), &provider)?;
    println!(
        "{}",
        json!({"phase":"before","from":first.address,"to":second.address,"first_lamports":before1.raw,"second_lamports":before2.raw})
    );
    if before2.raw != "0" {
        return Err(Error::Invalid(
            "second test address is not empty; refusing to mix existing funds",
        ));
    }
    let plan = transactions::prepare(
        &PublicRecord::from(&first),
        &provider,
        second.address.clone(),
        "0.001",
    )?;
    let fee = match &plan {
        TransferPlan::Solana { fee_lamports, .. } => *fee_lamports,
        _ => return Err(Error::Authentication),
    };
    if fee > 10_000 {
        return Err(Error::Invalid("test fee exceeds 10000-lamport cap"));
    }
    let signed = transactions::sign(&plan, &first)?;
    let simulation = rpc(
        "simulateTransaction",
        json!([signed.raw,{"encoding":"base64","sigVerify":true,"commitment":"confirmed"}]),
    )?;
    if !simulation["value"]["err"].is_null() {
        println!(
            "{}",
            json!({"phase":"simulation_failed","details":simulation["value"]["err"]})
        );
        return Err(Error::Invalid(
            "signed SOL simulation failed; nothing broadcast",
        ));
    }
    println!(
        "{}",
        json!({"phase":"simulation_passed","lamports":1_000_000,"fee_cap":10_000,"expected_txid":signed.txid,"broadcast":false})
    );
    std::io::stdout().flush()?;
    if input.mode == "simulate" {
        return Ok(());
    }
    // Emit the expected txid before broadcasting so network failure cannot hide the identifier.
    println!(
        "{}",
        json!({"phase":"broadcasting_outbound","txid":signed.txid})
    );
    std::io::stdout().flush()?;
    transactions::broadcast(&signed, &PublicRecord::from(&first), &provider)?;
    wait(&signed.txid)?;
    let second_balance = fetch(&PublicRecord::from(&second), &provider)?;
    if second_balance.raw != "1000000" {
        return Err(Error::Invalid(
            "unexpected test recipient balance; stop for inspection",
        ));
    }
    // This fixture supports the standard one-signature legacy transaction only; independently query its fee.
    let returning = transactions::prepare(
        &PublicRecord::from(&second),
        &provider,
        first.address.clone(),
        "0.000995",
    )?;
    if !matches!(
        &returning,
        TransferPlan::Solana {
            fee_lamports: 5000,
            ..
        }
    ) {
        return Err(Error::Invalid(
            "return fee changed; funds retained at second test address",
        ));
    }
    let signed_return = transactions::sign(&returning, &second)?;
    let simulation = rpc(
        "simulateTransaction",
        json!([signed_return.raw,{"encoding":"base64","sigVerify":true,"commitment":"confirmed"}]),
    )?;
    if !simulation["value"]["err"].is_null() {
        return Err(Error::Invalid(
            "return simulation failed; funds retained at second address",
        ));
    }
    println!(
        "{}",
        json!({"phase":"broadcasting_return","txid":signed_return.txid})
    );
    std::io::stdout().flush()?;
    transactions::broadcast(&signed_return, &PublicRecord::from(&second), &provider)?;
    wait(&signed_return.txid)?;
    let after1 = fetch(&PublicRecord::from(&first), &provider)?;
    let after2 = fetch(&PublicRecord::from(&second), &provider)?;
    println!(
        "{}",
        json!({"phase":"complete","outbound_txid":signed.txid,"return_txid":signed_return.txid,"first_lamports":after1.raw,"second_lamports":after2.raw,"outbound_lamports":1_000_000,"return_lamports":995_000,"fee_lamports":fee+5000,"production_offline_phone_tested":false})
    );
    Ok(())
}
