use super::{list, row, text};
use crate::{
    balances::{format_units, hex_to_decimal, rpc},
    format::PublicRecord,
    Error, Result,
};
use reqwest::{blocking::Client, Url};
use serde_json::{json, Value};
use std::{
    collections::{BTreeMap, BTreeSet},
    time::{Duration, Instant},
};

const TRANSFER: &str = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
const PAGE_BLOCKS: u64 = 2_000;
const REQUEST_BUDGET: usize = 16;
const LOG_BUDGET: usize = 4_096;
const PAGE_BUDGET: Duration = Duration::from_secs(75);

pub(super) fn history(
    record: &PublicRecord,
    contract: &str,
    http: &Client,
    url: &Url,
    end: u64,
) -> Result<Value> {
    let floor = end.saturating_sub(PAGE_BLOCKS - 1);
    let account = format!(
        "0x{:0>64}",
        record.address.trim_start_matches("0x").to_lowercase()
    );
    let filters = [
        json!([TRANSFER, account]),
        json!([TRANSFER, Value::Null, account]),
    ];
    let mut high = end;
    let mut width = (end - floor) + 1;
    let mut completed_start = None;
    let mut log_count = 0;
    let mut requests = REQUEST_BUDGET;
    let deadline = Instant::now() + PAGE_BUDGET;
    let mut amounts = BTreeMap::<(String, &str), u128>::new();
    let mut sources = BTreeMap::new();
    let mut seen = BTreeSet::new();

    'page: while requests >= filters.len() {
        let low = high.saturating_sub(width - 1).max(floor);
        let mut results = Vec::with_capacity(filters.len());
        let mut result_count = 0;
        for filter in &filters {
            if Instant::now() >= deadline {
                break 'page;
            }
            requests -= 1;
            let response = rpc(
                http,
                url,
                "eth_getLogs",
                json!([{
                    "address": contract, "fromBlock": format!("0x{low:x}"),
                    "toBlock": format!("0x{high:x}"), "topics": filter
                }]),
            );
            match response {
                Ok(result) => {
                    result_count += list(&result)?.len();
                    results.push(result);
                }
                Err(error)
                    if matches!(
                        error.code(),
                        "RPC_RESPONSE_TOO_LARGE" | "RPC_LOG_RANGE_TOO_LARGE"
                    ) =>
                {
                    if low == high {
                        break 'page;
                    }
                    width = (high - low).div_ceil(2);
                    continue 'page;
                }
                Err(error) => return Err(error),
            }
        }
        if log_count + result_count > LOG_BUDGET {
            if low == high || log_count > 0 {
                break;
            }
            width = (high - low).div_ceil(2);
            continue;
        }
        log_count += result_count;
        // A range contributes only after both queries completed. Its cursor
        // advances exactly once, including when a self transfer appears twice.
        for log in results
            .iter()
            .map(list)
            .collect::<Result<Vec<_>>>()?
            .into_iter()
            .flatten()
        {
            if log["removed"] == true
                || !log["address"]
                    .as_str()
                    .is_some_and(|a| a.eq_ignore_ascii_case(contract))
            {
                continue;
            }
            let Some(topics) = log["topics"].as_array() else {
                continue;
            };
            if topics.len() != 3
                || topics[0] != TRANSFER
                || topics.iter().any(|v| {
                    v.as_str().is_none_or(|v| {
                        v.len() != 66
                            || !v.starts_with("0x")
                            || !v[2..].bytes().all(|b| b.is_ascii_hexdigit())
                    })
                })
            {
                continue;
            }
            if let Some(block) = log.get("blockNumber") {
                let height = block
                    .as_str()
                    .and_then(|b| u64::from_str_radix(b.strip_prefix("0x")?, 16).ok());
                if !height.is_some_and(|h| (low..=high).contains(&h)) {
                    continue;
                }
            }
            let from = topics[1]
                .as_str()
                .is_some_and(|v| v.eq_ignore_ascii_case(&account));
            let to = topics[2]
                .as_str()
                .is_some_and(|v| v.eq_ignore_ascii_case(&account));
            let direction = match (from, to) {
                (true, true) => "Self / activity",
                (true, false) => "Sent",
                (false, true) => "Received",
                (false, false) => continue,
            };
            let txid = text(log, "transactionHash")?.to_ascii_lowercase();
            let index = u64::from_str_radix(text(log, "logIndex")?.trim_start_matches("0x"), 16)
                .map_err(|_| Error::Network)?;
            if !seen.insert((txid.clone(), index)) {
                continue;
            }
            let amount = hex_to_decimal(text(log, "data")?)?
                .parse::<u128>()
                .map_err(|_| Error::Network)?;
            if direction == "Received" {
                let origin = topics[1].as_str().and_then(|topic| {
                    let account = topic.strip_prefix("0x000000000000000000000000")?;
                    let block =
                        u64::from_str_radix(log["blockNumber"].as_str()?.strip_prefix("0x")?, 16)
                            .ok()?;
                    (!account.bytes().all(|b| b == b'0'))
                        .then(|| (format!("0x{}", account.to_ascii_lowercase()), block))
                });
                sources
                    .entry(txid.clone())
                    .and_modify(|previous| {
                        if *previous != origin {
                            *previous = None;
                        }
                    })
                    .or_insert(origin);
            }
            let total = amounts.entry((txid, direction)).or_default();
            *total = total.checked_add(amount).ok_or(Error::Network)?;
        }
        completed_start = Some(low);
        if low == floor {
            break;
        }
        high = low - 1;
    }

    let start = completed_start.ok_or(Error::Invalid(
        "provider limits prevented a complete history page",
    ))?;
    let limited = start > floor;
    let entries = amounts
        .into_iter()
        .map(|((txid, direction), amount)| {
            let mut item = row(
                &txid,
                direction,
                format_units(&amount.to_string(), record.asset.decimals)?,
                &record.asset.symbol,
                "Confirmed",
                0,
                1,
            );
            if direction == "Received" {
                if let Some(Some((sender, block))) = sources.get(&txid) {
                    item["sender"] = json!(sender);
                    item["block"] = json!(block);
                }
            }
            Ok(item)
        })
        .collect::<Result<Vec<_>>>()?;
    let scope = format!("Blocks {start}–{end}. Load older for earlier blocks.");
    Ok(json!({
        "entries": entries, "next": start.checked_sub(1).map(|height| height.to_string()),
        "scope": scope, "history_limited": limited
    }))
}
