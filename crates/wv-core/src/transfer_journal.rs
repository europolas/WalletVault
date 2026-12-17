//! Public operational state only. An uncertain submission is never treated as safely retryable.
use crate::{
    balances::{client, rpc, Provider, DEFAULT_SOLANA, SOLANA_MAINNET_RPC},
    format::{Network, PublicRecord, MAX_DOCUMENT},
    storage::{atomic_create, atomic_replace, bounded_read},
    transactions::SignedTransfer,
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    path::Path,
    time::{SystemTime, UNIX_EPOCH},
};
use uuid::Uuid;
/// Indicative fiat minor-unit values captured at submission, never repriced on refresh.
/// This metadata is not a blockchain assertion or part of the signing intent.
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct FiatSnapshot {
    pub values: std::collections::BTreeMap<String, String>,
    pub quoted_unix: u64,
    pub source: String,
}
impl FiatSnapshot {
    fn validate(&self, now: u64) -> Result<()> {
        if self.values.is_empty()
            || self.values.len() > 64
            || self.source.is_empty()
            || self.source.len() > 96
            || self.source.chars().any(char::is_control)
            || self.quoted_unix > now.saturating_add(120)
            || now.saturating_sub(self.quoted_unix) > 600
            || self.values.iter().any(|(code, cents)| {
                code.len() != 3
                    || !code.bytes().all(|b| b.is_ascii_uppercase())
                    || cents.is_empty()
                    || cents.len() > 80
                    || !cents.bytes().all(|b| b.is_ascii_digit())
            })
        {
            return Err(Error::Invalid(
                "invalid or expired submission fiat snapshot",
            ));
        }
        Ok(())
    }
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Entry {
    pub id: Uuid,
    pub vault_id: Uuid,
    pub network: Network,
    pub txid: String,
    pub state: String,
    pub created_unix: u64,
    #[serde(default)]
    pub amount: String,
    #[serde(default)]
    pub symbol: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fiat: Option<FiatSnapshot>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub solana_receipt: Option<SolanaReceipt>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SolanaReceipt {
    pub recipient: String,
    pub lamports: u64,
    pub block_time: u64,
}
impl Entry {
    pub(crate) fn valid_solana_receipt(&self) -> bool {
        self.solana_receipt.as_ref().is_none_or(|receipt| {
            self.network == Network::Solana
                && self.state == "finalized"
                && self.symbol == "SOL"
                && receipt.lamports != 0
                && receipt.block_time <= 253_402_300_799
                && crate::addresses::validate_address(&Network::Solana, &receipt.recipient).is_ok()
        })
    }
}
fn path(root: &Path, id: Uuid) -> std::path::PathBuf {
    root.join("transactions").join(format!("{id}.json"))
}
pub fn before(
    root: &Path,
    vault_id: Uuid,
    record: &PublicRecord,
    signed: &SignedTransfer,
    fiat: Option<FiatSnapshot>,
) -> Result<Entry> {
    if list(root)?.len() >= 1000 {
        return Err(Error::Invalid(
            "transaction journal limit reached; archive history before sending",
        ));
    }
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| Error::Invalid("system clock"))?
        .as_secs();
    if let Some(value) = &fiat {
        value.validate(now)?;
    }
    let summary = signed.plan.summary(record)?;
    let entry = Entry {
        id: Uuid::new_v4(),
        vault_id,
        network: record.asset.network.clone(),
        txid: signed.txid.clone(),
        state: "submission_uncertain".into(),
        created_unix: now,
        amount: summary["amount"]
            .as_str()
            .ok_or(Error::Invalid("missing transfer amount"))?
            .into(),
        symbol: record.asset.symbol.clone(),
        fiat,
        solana_receipt: None,
    };
    atomic_create(&path(root, entry.id), &serde_json::to_vec(&entry)?)?;
    Ok(entry)
}
pub fn submitted(root: &Path, entry: &mut Entry) -> Result<()> {
    entry.state = "submitted".into();
    atomic_replace(&path(root, entry.id), &serde_json::to_vec(entry)?)?;
    Ok(())
}
pub fn list(root: &Path) -> Result<Vec<Entry>> {
    let dir = root.join("transactions");
    if !crate::profile_fs::exists(&dir) {
        return Ok(vec![]);
    }
    let mut entries = vec![];
    for entry in crate::profile_fs::read_dir(dir)? {
        let entry = entry?;
        if entry.path().extension().is_some_and(|e| e == "json") {
            if !entry.file_type()?.is_file() {
                return Err(Error::Invalid("invalid transaction history entry"));
            }
            let value: Entry =
                serde_json::from_slice(&bounded_read(&entry.path(), MAX_DOCUMENT.min(8192))?)?;
            if entry.file_name().to_string_lossy() != format!("{}.json", value.id)
                || !value.valid_solana_receipt()
            {
                return Err(Error::Invalid("history filename mismatch"));
            }
            entries.push(value);
            if entries.len() > 1000 {
                return Err(Error::Invalid("too many history entries"));
            }
        }
    }
    entries.sort_by_key(|e| std::cmp::Reverse(e.created_unix));
    Ok(entries)
}
const SOLANA_HISTORY_AFTER_SECS: u64 = 2 * 60;

fn solana_state(
    txid: &str,
    age_secs: u64,
    mut query: impl FnMut(&str, Value) -> Result<Value>,
) -> Result<&'static str> {
    let result = query(
        "getSignatureStatuses",
        json!([[txid], {"searchTransactionHistory": true}]),
    )?;
    let status = result["value"].get(0).ok_or(Error::Network)?;
    if status.is_null() {
        let transaction = query(
            "getTransaction",
            json!([txid, {
                "commitment": "finalized", "encoding": "jsonParsed", "maxSupportedTransactionVersion": 0
            }]),
        )?;
        if transaction.is_null() {
            return Ok(if age_secs >= SOLANA_HISTORY_AFTER_SECS {
                "provider_history_unavailable"
            } else {
                "not_found_or_pending"
            });
        }
        if transaction["slot"].as_u64().is_none()
            || transaction
                .pointer("/transaction/signatures/0")
                .and_then(Value::as_str)
                != Some(txid)
        {
            return Err(Error::Network);
        }
        return match transaction.pointer("/meta/err") {
            Some(Value::Null) => Ok("finalized"),
            Some(_) => Ok("failed"),
            None => Err(Error::Network),
        };
    }
    if !status.get("err").ok_or(Error::Network)?.is_null() {
        return Ok("failed");
    }
    match status["confirmationStatus"].as_str() {
        Some("finalized") => Ok("finalized"),
        Some("confirmed") => Ok("confirmed"),
        _ => Ok("processed"),
    }
}
pub fn refresh(root: &Path, id: Uuid, provider: &Provider) -> Result<Value> {
    refresh_with_receipt(root, id, provider, false)
}

fn solana_receipt(tx: &Value, entry: &Entry) -> Option<SolanaReceipt> {
    if tx["slot"].as_u64().is_none()
        || tx
            .pointer("/transaction/signatures/0")
            .and_then(Value::as_str)
            != Some(&entry.txid)
        || tx.pointer("/meta/err") != Some(&Value::Null)
    {
        return None;
    }
    let message = &tx["transaction"]["message"];
    let keys = message["accountKeys"].as_array()?;
    let sender = keys.first()?["pubkey"].as_str()?;
    let outer = message["instructions"].as_array()?;
    let inner = tx["meta"]["innerInstructions"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|group| group["instructions"].as_array())
        .flatten();
    let mut recipient = None;
    let mut lamports = 0u64;
    for instruction in outer.iter().chain(inner) {
        let transfer = &instruction["parsed"]["info"];
        if instruction["programId"] != "11111111111111111111111111111111"
            || instruction["parsed"]["type"] != "transfer"
            || transfer["source"] != sender
        {
            continue;
        }
        let destination = transfer["destination"].as_str()?;
        // The journal represents a payment to one recipient. Multiple
        // instructions can fund that recipient without making a second payment.
        if recipient.is_some_and(|previous| previous != destination) {
            return None;
        }
        recipient = Some(destination);
        lamports = lamports.checked_add(transfer["lamports"].as_u64()?)?;
    }
    let recipient = recipient?;
    let index = keys.iter().position(|key| key["pubkey"] == recipient)?;
    if index == 0
        || lamports == 0
        || tx["meta"]["postBalances"][index]
            .as_u64()?
            .checked_sub(tx["meta"]["preBalances"][index].as_u64()?)?
            != lamports
    {
        return None;
    }
    crate::addresses::validate_address(&Network::Solana, recipient).ok()?;
    Some(SolanaReceipt {
        recipient: recipient.to_owned(),
        lamports,
        block_time: tx["blockTime"]
            .as_u64()
            .filter(|time| *time <= 253_402_300_799)
            .unwrap_or(entry.created_unix),
    })
}

pub fn refresh_with_receipt(
    root: &Path,
    id: Uuid,
    provider: &Provider,
    include_receipt: bool,
) -> Result<Value> {
    let original = bounded_read(&path(root, id), 8192)?;
    let mut entry: Entry = serde_json::from_slice(&original)?;
    if entry.id != id || entry.network != provider.network {
        return Err(Error::Invalid("history network mismatch"));
    }
    crate::balances::probe(provider)?;
    let (http, url) = client(provider)?;
    entry.state = match entry.network {
        Network::Tron => {
            if entry.txid.len() != 64 || hex::decode(&entry.txid).is_err() {
                return Err(Error::Invalid("invalid TRON transaction id"));
            }
            let receipt = crate::balances::tron_post(
                &http,
                &url,
                "walletsolidity/gettransactioninfobyid",
                json!({"value":entry.txid}),
            )?;
            if receipt.as_object().is_some_and(|o| o.is_empty()) {
                if matches!(
                    entry.state.as_str(),
                    "solidified_success" | "solidified_failed"
                ) {
                    entry.state.as_str()
                } else {
                    "not_found_or_pending"
                }
            } else {
                if receipt["id"] != entry.txid || receipt["blockNumber"].as_u64().is_none() {
                    return Err(Error::Network);
                }
                if receipt["result"] == "FAILED"
                    || receipt["receipt"]["result"]
                        .as_str()
                        .is_some_and(|s| s != "SUCCESS")
                {
                    "solidified_failed"
                } else if receipt["result"]
                    .as_str()
                    .is_some_and(|s| s != "SUCCESS" && s != "SUCESS")
                {
                    return Err(Error::Network);
                } else {
                    "solidified_success"
                }
            }
        }
        Network::Solana => {
            if bs58::decode(&entry.txid)
                .into_vec()
                .map_or(true, |b| b.len() != 64)
            {
                return Err(Error::Invalid("invalid SOL transaction id"));
            }
            let age = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map_err(|_| Error::Invalid("system clock"))?
                .as_secs()
                .saturating_sub(entry.created_unix);
            let mut transaction = None;
            let mut state = if entry.state == "finalized" {
                "finalized"
            } else {
                solana_state(&entry.txid, age, |method, params| {
                    let result = rpc(&http, &url, method, params)?;
                    if method == "getTransaction" {
                        transaction = Some(result.clone());
                    }
                    Ok(result)
                })?
            };
            // Early journal versions did not write the asset symbol. Resolve
            // it from the sending record so an SPL entry cannot become SOL.
            if include_receipt && entry.symbol.is_empty() {
                if let Ok(wallet) = crate::storage::Store::read_only(root).get(entry.vault_id) {
                    if let Some(record) = wallet.header.metadata.records.first() {
                        if record.asset.network == Network::Solana
                            && record.asset.symbol == "SOL"
                            && record.asset.contract.is_none()
                        {
                            entry.symbol = "SOL".into();
                        }
                    }
                }
            }
            let needs_receipt =
                include_receipt && entry.symbol == "SOL" && entry.solana_receipt.is_none();
            if state == "finalized" && needs_receipt && transaction.is_none() {
                transaction = get_solana_transaction(&http, &url, &entry.txid, "finalized").ok();
            }
            if matches!(
                state,
                "provider_history_unavailable" | "not_found_or_pending" | "confirmed"
            ) {
                if let Ok(confirmed) = get_solana_transaction(&http, &url, &entry.txid, "confirmed")
                {
                    if valid_solana_transaction(&confirmed, &entry.txid)
                        && confirmed.pointer("/meta/err") == Some(&Value::Null)
                    {
                        state = "confirmed";
                    }
                }
            }
            // Only the built-in public endpoint has a paired archive route.
            // Never send an address, credential, or custom provider URL to it.
            if provider.endpoint.trim_end_matches('/') == DEFAULT_SOLANA
                && age >= SOLANA_HISTORY_AFTER_SECS
                && (matches!(
                    state,
                    "provider_history_unavailable"
                        | "not_found_or_pending"
                        | "confirmed"
                        | "processed"
                ) || state == "finalized"
                    && needs_receipt
                    && transaction
                        .as_ref()
                        .and_then(|tx| solana_receipt(tx, &entry))
                        .is_none())
            {
                let archive = Provider {
                    network: Network::Solana,
                    endpoint: SOLANA_MAINNET_RPC.into(),
                    enabled: true,
                    tron_api_key: None,
                };
                if let Ok((archive_http, archive_url)) = client(&archive) {
                    if rpc(&archive_http, &archive_url, "getGenesisHash", json!([]))
                        .is_ok_and(|hash| hash == "5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d")
                    {
                        if state != "finalized" {
                            let archived = solana_state(&entry.txid, age, |method, params| {
                                let result = rpc(&archive_http, &archive_url, method, params)?;
                                if method == "getTransaction"
                                    && valid_solana_transaction(&result, &entry.txid)
                                {
                                    transaction = Some(result.clone());
                                }
                                Ok(result)
                            });
                            if let Ok(archived @ ("finalized" | "failed")) = archived {
                                state = archived;
                            }
                        }
                        // A saved finalized status needs the archived transaction
                        // itself. A separate status lookup can be missing or rate limited.
                        if state == "finalized"
                            && needs_receipt
                            && transaction
                                .as_ref()
                                .and_then(|tx| solana_receipt(tx, &entry))
                                .is_none()
                        {
                            transaction = get_solana_transaction(
                                &archive_http,
                                &archive_url,
                                &entry.txid,
                                "finalized",
                            )
                            .ok();
                        }
                    }
                }
            }
            if state == "finalized" && needs_receipt {
                entry.solana_receipt = transaction
                    .as_ref()
                    .and_then(|tx| solana_receipt(tx, &entry));
            }
            if entry.state == "failed"
                || entry.state == "confirmed"
                    && matches!(
                        state,
                        "processed" | "not_found_or_pending" | "provider_history_unavailable"
                    )
            {
                entry.state.as_str()
            } else {
                state
            }
        }
        Network::Bitcoin => {
            if entry.txid.len() != 64 || hex::decode(&entry.txid).is_err() {
                return Err(Error::Invalid("invalid BTC transaction id"));
            }
            let status = crate::bitcoin_transfer::json_get(
                &http,
                &url,
                &format!("tx/{}/status", entry.txid),
            )?;
            match status["confirmed"].as_bool() {
                Some(true) => "included",
                Some(false) => "mempool",
                None => return Err(Error::Network),
            }
        }
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            if !entry.txid.starts_with("0x")
                || hex::decode(&entry.txid[2..]).map_or(true, |b| b.len() != 32)
            {
                return Err(Error::Invalid("invalid EVM transaction id"));
            }
            let receipt = rpc(
                &http,
                &url,
                "eth_getTransactionReceipt",
                json!([entry.txid]),
            )?;
            if receipt.is_null() {
                "not_found_or_pending"
            } else {
                match receipt["status"].as_str() {
                    Some("0x1") => "included_success",
                    Some("0x0") => "included_failed",
                    _ => return Err(Error::Network),
                }
            }
        }
        _ => return Err(Error::Invalid("transaction status adapter unavailable")),
    }
    .into();
    let updated = serde_json::to_vec(&entry)?;
    if updated != original {
        atomic_replace(&path(root, id), &updated)?;
    }
    Ok(json!({"entry":entry,"source":"configured_provider","independently_verified":false}))
}

fn valid_solana_transaction(transaction: &Value, signature: &str) -> bool {
    transaction["slot"].as_u64().is_some()
        && transaction
            .pointer("/transaction/signatures/0")
            .and_then(Value::as_str)
            == Some(signature)
        && transaction.pointer("/meta/err").is_some()
}

fn get_solana_transaction(
    http: &reqwest::blocking::Client,
    url: &reqwest::Url,
    signature: &str,
    commitment: &str,
) -> Result<Value> {
    rpc(
        http,
        url,
        "getTransaction",
        json!([signature, {
            "commitment":commitment,"encoding":"jsonParsed","maxSupportedTransactionVersion":0
        }]),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        format::{Asset, PublicRecord},
        transactions::TransferPlan,
    };
    #[test]
    fn older_solana_status_uses_finalized_history_without_guessing() {
        let signature = bs58::encode([42u8; 64]).into_string();
        let finalized = |sig: &str, err: Value| json!({"slot": 42, "transaction":{"signatures":[sig]}, "meta":{"err":err}});
        for (transaction, expected) in [
            (finalized(&signature, Value::Null), Ok("finalized")),
            (
                finalized(
                    &signature,
                    json!({"InstructionError":[0,"InvalidArgument"]}),
                ),
                Ok("failed"),
            ),
            (Value::Null, Ok("provider_history_unavailable")),
            (finalized("other-signature", Value::Null), Err(())),
            (
                json!({"slot":42,"transaction":{"signatures":[signature]}}),
                Err(()),
            ),
        ] {
            let mut calls = 0;
            let state = solana_state(&signature, SOLANA_HISTORY_AFTER_SECS, |method, params| {
                calls += 1;
                if calls == 1 {
                    assert_eq!(method, "getSignatureStatuses");
                    assert_eq!(
                        params,
                        json!([[signature],{"searchTransactionHistory":true}])
                    );
                    return Ok(json!({"value":[null]}));
                }
                assert_eq!(method, "getTransaction");
                assert_eq!(params[0], signature);
                assert_eq!(params[1]["commitment"], "finalized");
                Ok(transaction.clone())
            });
            assert_eq!(calls, 2);
            assert_eq!(state.map_err(|_| ()), expected);
        }
        assert_eq!(
            solana_state(&signature, 0, |method, _| {
                assert_eq!(method, "getSignatureStatuses");
                Ok(json!({"value":[{"err":null,"confirmationStatus":"finalized"}]}))
            })
            .unwrap(),
            "finalized"
        );
        assert_eq!(
            solana_state(&signature, SOLANA_HISTORY_AFTER_SECS - 1, |method, _| {
                Ok(if method == "getSignatureStatuses" {
                    json!({"value":[null]})
                } else {
                    Value::Null
                })
            })
            .unwrap(),
            "not_found_or_pending"
        );
    }

    #[test]
    fn solana_receipt_requires_finalized_matching_transfer_and_recipient_credit() {
        let recipient = bs58::encode([2u8; 32]).into_string();
        let sender = bs58::encode([1u8; 32]).into_string();
        let signature = bs58::encode([42u8; 64]).into_string();
        let entry = Entry {
            id: Uuid::new_v4(),
            vault_id: Uuid::new_v4(),
            network: Network::Solana,
            txid: signature.clone(),
            state: "finalized".into(),
            created_unix: 100,
            amount: "0.001".into(),
            symbol: "SOL".into(),
            fiat: None,
            solana_receipt: None,
        };
        let mut tx = json!({
            "slot":42,"blockTime":110,
            "transaction":{"signatures":[signature],"message":{
                "accountKeys":[{"pubkey":sender},{"pubkey":recipient}],
                "instructions":[{"programId":"11111111111111111111111111111111",
                    "parsed":{"type":"transfer","info":{"source":sender,"destination":recipient,"lamports":1000000}}}]
            }},
            "meta":{"err":null,"preBalances":[1005000,100],"postBalances":[0,1000100]}
        });
        let receipt = solana_receipt(&tx, &entry).unwrap();
        assert_eq!(
            (
                receipt.recipient.as_str(),
                receipt.lamports,
                receipt.block_time
            ),
            (recipient.as_str(), 1_000_000, 110)
        );
        let entry = Entry {
            solana_receipt: Some(receipt),
            ..entry
        };
        assert!(
            serde_json::from_slice::<Entry>(&serde_json::to_vec(&entry).unwrap())
                .unwrap()
                .valid_solana_receipt()
        );
        let original = tx.clone();
        let mut inner = tx["transaction"]["message"]["instructions"][0].clone();
        inner["parsed"]["info"]["lamports"] = json!(400000);
        tx["transaction"]["message"]["instructions"][0]["parsed"]["info"]["lamports"] =
            json!(600000);
        tx["meta"]["innerInstructions"] = json!([{"index":0,"instructions":[inner.clone()]}]);
        assert_eq!(solana_receipt(&tx, &entry).unwrap().lamports, 1_000_000);
        inner["parsed"]["info"]["lamports"] = json!(1000000);
        tx["transaction"]["message"]["instructions"] = json!([{"programId":"other"}]);
        tx["meta"]["innerInstructions"][0]["instructions"][0] = inner;
        assert_eq!(solana_receipt(&tx, &entry).unwrap().lamports, 1_000_000);
        let mut other = tx["meta"]["innerInstructions"][0]["instructions"][0].clone();
        other["parsed"]["info"]["destination"] = json!(bs58::encode([3u8; 32]).into_string());
        tx["meta"]["innerInstructions"][0]["instructions"]
            .as_array_mut()
            .unwrap()
            .push(other);
        assert!(solana_receipt(&tx, &entry).is_none());
        tx = original;
        tx["meta"]["postBalances"][1] = json!(101);
        assert!(solana_receipt(&tx, &entry).is_none());
        tx["meta"]["postBalances"][1] = json!(1000100);
        tx["transaction"]["signatures"][0] = json!("different");
        assert!(solana_receipt(&tx, &entry).is_none());
    }

    fn fixture() -> (PublicRecord, SignedTransfer, FiatSnapshot) {
        let from = bs58::encode([1u8; 32]).into_string();
        let record = PublicRecord {
            id: "public-fixture".into(),
            label: "Synthetic".into(),
            address: from.clone(),
            asset: Asset {
                network: Network::Solana,
                symbol: "SOL".into(),
                contract: None,
                decimals: 9,
            },
        };
        let signed = SignedTransfer {
            plan: TransferPlan::Solana {
                from,
                to: bs58::encode([2u8; 32]).into_string(),
                lamports: 123456789,
                blockhash: bs58::encode([3u8; 32]).into_string(),
                fee_lamports: 5000,
            },
            raw: String::new(),
            txid: "synthetic-transaction".into(),
            signature: String::new(),
            public_key: String::new(),
        };
        let fiat = FiatSnapshot {
            values: [("USD".into(), "1234".into()), ("EUR".into(), "1100".into())].into(),
            quoted_unix: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_secs(),
            source: "Synthetic provider".into(),
        };
        (record, signed, fiat)
    }
    #[test]
    fn frozen_submission_value_and_exact_amount_survive_journal_updates() {
        let root = tempfile::tempdir().unwrap();
        let (record, signed, fiat) = fixture();
        let mut entry = before(
            root.path(),
            Uuid::new_v4(),
            &record,
            &signed,
            Some(fiat.clone()),
        )
        .unwrap();
        assert_eq!(entry.amount, "0.123456789");
        assert_eq!(entry.symbol, "SOL");
        assert_eq!(list(root.path()).unwrap()[0].fiat, Some(fiat.clone()));
        submitted(root.path(), &mut entry).unwrap();
        let saved = &list(root.path()).unwrap()[0];
        assert_eq!(saved.fiat, Some(fiat));
        assert_eq!(saved.state, "submitted");
        assert_eq!(saved.amount, entry.amount);
    }
    #[test]
    fn no_quote_keeps_the_crypto_amount_without_inventing_zero_fiat() {
        let root = tempfile::tempdir().unwrap();
        let (record, signed, _) = fixture();
        let entry = before(root.path(), Uuid::new_v4(), &record, &signed, None).unwrap();
        assert_eq!(entry.amount, "0.123456789");
        assert!(entry.fiat.is_none());
        assert!(serde_json::to_value(&entry).unwrap().get("fiat").is_none());
    }
    #[test]
    fn rejects_stale_future_and_malformed_quotes_before_creating_a_submission() {
        let root = tempfile::tempdir().unwrap();
        let (record, signed, fiat) = fixture();
        let mut bad = fiat.clone();
        bad.quoted_unix -= 601;
        assert!(before(root.path(), Uuid::new_v4(), &record, &signed, Some(bad)).is_err());
        let mut bad = fiat.clone();
        bad.quoted_unix += 121;
        assert!(before(root.path(), Uuid::new_v4(), &record, &signed, Some(bad)).is_err());
        for (code, value) in [
            ("USD", "-1"),
            ("USD", "1.23"),
            ("usd", "123"),
            ("BADCODE", "123"),
        ] {
            let mut bad = fiat.clone();
            bad.values = [(code.into(), value.into())].into();
            assert!(before(root.path(), Uuid::new_v4(), &record, &signed, Some(bad)).is_err());
        }
        assert!(list(root.path()).unwrap().is_empty());
    }
}
