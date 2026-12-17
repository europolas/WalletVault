use crate::format::{validate_asset, Network, PublicRecord};
use crate::{Error, Result};
use reqwest::blocking::Client;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::io::Read;
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use zeroize::Zeroize;

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Provider {
    pub network: Network,
    pub endpoint: String,
    pub enabled: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tron_api_key: Option<String>,
}

impl Drop for Provider {
    fn drop(&mut self) {
        self.endpoint.zeroize();
        self.tron_api_key.zeroize();
    }
}

#[derive(Debug, Serialize, Deserialize)]
pub struct Balance {
    pub record_id: String,
    pub raw: String,
    pub amount: String,
    pub symbol: String,
    pub checked_unix: u64,
}

pub fn format_units(digits: &str, decimals: u8) -> Result<String> {
    if digits.is_empty()
        || digits.len() > 78
        || !digits.bytes().all(|b| b.is_ascii_digit())
        || decimals > 30
    {
        return Err(Error::Invalid("invalid balance units"));
    }
    let significant = digits.trim_start_matches('0');
    let significant = if significant.is_empty() {
        "0"
    } else {
        significant
    };
    if decimals == 0 {
        return Ok(significant.into());
    }
    let padded = format!("{:0>width$}", significant, width = decimals as usize + 1);
    let (whole, fraction) = padded.split_at(padded.len() - decimals as usize);
    let fraction = fraction.trim_end_matches('0');
    Ok(if fraction.is_empty() {
        whole.into()
    } else {
        format!("{whole}.{fraction}")
    })
}

pub fn hex_to_decimal(text: &str) -> Result<String> {
    let text = text.strip_prefix("0x").unwrap_or(text);
    if text.is_empty() || text.len() > 64 {
        return Err(Error::Invalid("invalid uint256"));
    }
    let mut digits = vec![0_u32];
    for c in text.chars() {
        let mut carry = c
            .to_digit(16)
            .ok_or(Error::Invalid("invalid balance hex"))?;
        for digit in &mut digits {
            let value = *digit * 16 + carry;
            *digit = value % 10;
            carry = value / 10;
        }
        while carry > 0 {
            digits.push(carry % 10);
            carry /= 10;
        }
    }
    while digits.len() > 1 && digits.last() == Some(&0) {
        digits.pop();
    }
    Ok(digits
        .into_iter()
        .rev()
        .map(|d| char::from_digit(d, 10).unwrap_or('0'))
        .collect())
}

pub(crate) fn client(provider: &Provider) -> Result<(Client, reqwest::Url)> {
    let endpoint = &provider.endpoint;
    let url = reqwest::Url::parse(endpoint).map_err(|_| Error::Invalid("invalid provider URL"))?;
    let local = matches!(url.host_str(), Some("localhost" | "127.0.0.1" | "[::1]"));
    if (url.scheme() != "https" && !(local && url.scheme() == "http"))
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
    {
        return Err(Error::Invalid(
            "provider requires HTTPS, or HTTP on loopback, without embedded credentials",
        ));
    }
    let mut headers = reqwest::header::HeaderMap::new();
    if let Some(key) = &provider.tron_api_key {
        if provider.network != Network::Tron
            || key.is_empty()
            || key.len() > 1024
            || !key.bytes().all(|c| (33..=126).contains(&c))
        {
            return Err(Error::Invalid(
                "invalid TRON provider API key configuration",
            ));
        }
        let mut value = reqwest::header::HeaderValue::from_str(key)
            .map_err(|_| Error::Invalid("invalid provider API key"))?;
        value.set_sensitive(true);
        headers.insert("TRON-PRO-API-KEY", value);
    }
    let client = Client::builder()
        .default_headers(headers)
        .user_agent(concat!("WalletVault/", env!("CARGO_PKG_VERSION")))
        .timeout(Duration::from_secs(15))
        .connect_timeout(Duration::from_secs(5))
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|_| Error::Network)?;
    Ok((client, url))
}

fn rate_limited(value: &Value) -> bool {
    if value["statusCode"] == json!(429) || value["error"]["code"] == json!(429) {
        return true;
    }
    let error = value.get("Error").or_else(|| value.get("error"));
    let text = error
        .and_then(Value::as_str)
        .or_else(|| error.and_then(|v| v["message"].as_str()))
        .unwrap_or("")
        .to_ascii_lowercase();
    [
        "rate limit",
        "frequency limit",
        "too many requests",
        "quota exceeded",
    ]
    .iter()
    .any(|part| text.contains(part))
}
fn pace_tron(base: &reqwest::Url) {
    use std::{
        collections::HashMap,
        sync::{Mutex, OnceLock},
        time::Instant,
    };
    static CALLS: OnceLock<Mutex<HashMap<String, Instant>>> = OnceLock::new();
    let mut calls = CALLS
        .get_or_init(|| Mutex::new(HashMap::new()))
        .lock()
        .unwrap_or_else(|p| p.into_inner());
    let key = format!(
        "{}:{}",
        base.host_str().unwrap_or(""),
        base.port_or_known_default().unwrap_or(0)
    );
    if let Some(last) = calls.get(&key) {
        let elapsed = last.elapsed();
        if elapsed < Duration::from_millis(1300) {
            std::thread::sleep(Duration::from_millis(1300) - elapsed);
        }
    }
    calls.insert(key, Instant::now());
}
pub(crate) fn response_json(response: reqwest::blocking::Response) -> Result<Value> {
    match response.status().as_u16() {
        401 | 403 => {
            let mut body = Vec::new();
            response
                .take(512 * 1024 + 1)
                .read_to_end(&mut body)
                .map_err(|_| Error::Network)?;
            if body.len() <= 512 * 1024
                && serde_json::from_slice::<Value>(&body).is_ok_and(|value| rate_limited(&value))
            {
                return Err(Error::Invalid(
                    "provider rate limit reached (429); wait or check your provider plan",
                ));
            }
            return Err(Error::Invalid("provider rejected access (401/403); check API credentials and account restrictions"));
        }
        413 => return Err(Error::Invalid("provider response too large")),
        429 => {
            return Err(Error::Invalid(
                "provider rate limit reached (429); wait or check your provider plan",
            ))
        }
        _ => {}
    }
    let response = response.error_for_status().map_err(|_| Error::Network)?;
    let mut bytes = Vec::new();
    response
        .take(512 * 1024 + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| Error::Network)?;
    if bytes.len() > 512 * 1024 {
        return Err(Error::Invalid("provider response too large"));
    }
    let value: Value = serde_json::from_slice(&bytes).map_err(|_| Error::Network)?;
    if rate_limited(&value) {
        return Err(Error::Invalid(
            "provider rate limit reached (429); wait or check your provider plan",
        ));
    }
    Ok(value)
}

pub(crate) fn rpc(
    client: &Client,
    endpoint: &reqwest::Url,
    method: &str,
    params: Value,
) -> Result<Value> {
    let response = response_json(
        client
            .post(endpoint.clone())
            .json(&json!({"jsonrpc":"2.0","id":1,"method":method,"params":params}))
            .send()
            .map_err(|_| Error::Network)?,
    )?;
    if response.get("id") != Some(&json!(1)) || response.get("jsonrpc") != Some(&json!("2.0")) {
        return Err(Error::Network);
    }
    if let Some(error) = response.get("error") {
        if method == "eth_getLogs" && logs_range_limited(error) {
            return Err(Error::Invalid("provider log range is too large"));
        }
        return Err(Error::Network);
    }
    response.get("result").cloned().ok_or(Error::Network)
}

fn logs_range_limited(error: &Value) -> bool {
    let Some(message) = error["message"].as_str() else {
        return false;
    };
    let message = message.to_ascii_lowercase();
    [
        "query returned more than",
        "too many results",
        "too many logs",
        "log response size exceeded",
        "response size limit",
        "response too large",
        "maximum block range",
        "max block range",
        "limited to a",
        "please limit the query",
        "exceeds the range",
        "range is too wide",
        "range too large",
    ]
    .iter()
    .any(|marker| message.contains(marker))
        || (message.contains("block range")
            && ["limit", "exceed", "too large", "too wide"]
                .iter()
                .any(|word| message.contains(word)))
}

pub(crate) fn tron_post(
    client: &Client,
    base: &reqwest::Url,
    path: &str,
    body: Value,
) -> Result<Value> {
    pace_tron(base);
    let mut url = base.clone();
    url.set_path(&format!("{}/{}", base.path().trim_end_matches('/'), path));
    let value = response_json(
        client
            .post(url)
            .json(&body)
            .send()
            .map_err(|_| Error::Network)?,
    )?;
    if value.get("Error").is_some() || value.get("error").is_some() {
        return Err(Error::Network);
    }
    Ok(value)
}

pub(crate) fn tron_block_header(
    client: &Client,
    endpoint: &reqwest::Url,
    solidified: bool,
    height: Option<u64>,
) -> Result<Value> {
    let path = if solidified {
        "walletsolidity/getblock"
    } else {
        "wallet/getblock"
    };
    let query = match height {
        Some(height) => json!({"id_or_num": height.to_string(), "detail": false}),
        None => json!({"detail": false}),
    };
    tron_post(client, endpoint, path, query)
}

pub(crate) const DEFAULT_SOLANA: &str = "https://solana-rpc.publicnode.com";
pub(crate) const SOLANA_MAINNET_RPC: &str = "https://api.mainnet-beta.solana.com";
const SOLANA_MAINNET_GENESIS: &str = "5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d";

fn verify_solana_mainnet(client: &Client, endpoint: &reqwest::Url) -> Result<()> {
    if rpc(client, endpoint, "getGenesisHash", json!([]))?.as_str() != Some(SOLANA_MAINNET_GENESIS)
    {
        return Err(Error::Invalid("RPC is not connected to Solana mainnet"));
    }
    Ok(())
}

fn solana_token_units(
    client: &Client,
    endpoint: &reqwest::Url,
    record: &PublicRecord,
    mint: &str,
) -> Result<String> {
    let supply = rpc(
        client,
        endpoint,
        "getTokenSupply",
        json!([mint,{"commitment":"confirmed"}]),
    )?;
    if supply["value"]["decimals"].as_u64() != Some(record.asset.decimals.into()) {
        return Err(Error::Invalid("Solana mint decimals mismatch"));
    }
    let result = rpc(
        client,
        endpoint,
        "getTokenAccountsByOwner",
        json!([record.address,{"mint":mint},{"encoding":"jsonParsed","commitment":"confirmed"}]),
    )?;
    let accounts = result["value"].as_array().ok_or(Error::Network)?;
    let mut total = 0u128;
    for account in accounts {
        let info = &account["account"]["data"]["parsed"]["info"];
        if info["mint"].as_str() != Some(mint)
            || info["owner"].as_str() != Some(record.address.as_str())
            || info["tokenAmount"]["decimals"].as_u64() != Some(record.asset.decimals.into())
        {
            return Err(Error::Network);
        }
        let amount = info["tokenAmount"]["amount"]
            .as_str()
            .ok_or(Error::Network)?
            .parse::<u64>()
            .map_err(|_| Error::Network)?;
        total = total
            .checked_add(u128::from(amount))
            .ok_or(Error::Network)?;
    }
    Ok(total.to_string())
}

fn solana_token_balance(
    use_builtin_fallback: bool,
    primary: impl FnOnce() -> Result<String>,
    fallback: impl FnOnce() -> Result<String>,
) -> Result<String> {
    match primary() {
        Err(error) if use_builtin_fallback && error.code() == "RPC_ACCESS_DENIED" => fallback(),
        result => result,
    }
}

pub fn fetch(record: &PublicRecord, provider: &Provider) -> Result<Balance> {
    if !provider.enabled || provider.network != record.asset.network {
        return Err(Error::Invalid(
            "provider is disabled or belongs to another network",
        ));
    }
    validate_asset(&record.asset)?;
    crate::addresses::validate_address(&record.asset.network, &record.address)?;
    let (client, endpoint) = client(provider)?;
    let raw = match record.asset.network {
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            let remote_chain = rpc(&client, &endpoint, "eth_chainId", json!([]))?;
            let chain = hex_to_decimal(remote_chain.as_str().ok_or(Error::Network)?)?;
            if Some(chain.parse::<u64>().map_err(|_| Error::Network)?)
                != record.asset.network.chain_id()
            {
                return Err(Error::Invalid("RPC is connected to the wrong EVM chain"));
            }
            if let Some(contract) = &record.asset.contract {
                let decimals = rpc(
                    &client,
                    &endpoint,
                    "eth_call",
                    json!([{"to":contract,"data":"0x313ce567"},"latest"]),
                )?;
                if hex_to_decimal(decimals.as_str().ok_or(Error::Network)?)?
                    != record.asset.decimals.to_string()
                {
                    return Err(Error::Invalid(
                        "token decimals do not match the configured asset",
                    ));
                }
                let data = format!("0x70a08231{:0>64}", record.address.trim_start_matches("0x"));
                let value = rpc(
                    &client,
                    &endpoint,
                    "eth_call",
                    json!([{"to":contract,"data":data},"latest"]),
                )?;
                hex_to_decimal(value.as_str().ok_or(Error::Network)?)?
            } else {
                let value = rpc(
                    &client,
                    &endpoint,
                    "eth_getBalance",
                    json!([record.address, "latest"]),
                )?;
                hex_to_decimal(value.as_str().ok_or(Error::Network)?)?
            }
        }
        Network::Solana => {
            if let Some(mint) = &record.asset.contract {
                solana_token_balance(
                    provider.endpoint.trim_end_matches('/') == DEFAULT_SOLANA,
                    || solana_token_units(&client, &endpoint, record, mint),
                    || {
                        let fallback =
                            reqwest::Url::parse(SOLANA_MAINNET_RPC).map_err(|_| Error::Network)?;
                        verify_solana_mainnet(&client, &fallback)?;
                        solana_token_units(&client, &fallback, record, mint)
                    },
                )?
            } else {
                rpc(
                    &client,
                    &endpoint,
                    "getBalance",
                    json!([record.address,{"commitment":"confirmed"}]),
                )?["value"]
                    .as_u64()
                    .ok_or(Error::Network)?
                    .to_string()
            }
        }
        Network::Tron => {
            if let Some(contract) = &record.asset.contract {
                let owner = crate::addresses::tron_hex(&record.address)?;
                let parameter = format!("{:0>64}", &owner[2..]);
                let result = tron_post(
                    &client,
                    &endpoint,
                    "wallet/triggerconstantcontract",
                    json!({"owner_address":contract,"contract_address":contract,"function_selector":"balanceOf(address)","parameter":parameter,"visible":true}),
                )?;
                if result["result"]["result"] != json!(true) {
                    return Err(Error::Network);
                }
                let decimals = tron_post(
                    &client,
                    &endpoint,
                    "wallet/triggerconstantcontract",
                    json!({"owner_address":contract,"contract_address":contract,"function_selector":"decimals()","visible":true}),
                )?;
                if hex_to_decimal(
                    decimals["constant_result"][0]
                        .as_str()
                        .ok_or(Error::Network)?,
                )? != record.asset.decimals.to_string()
                {
                    return Err(Error::Invalid("TRC-20 decimals mismatch"));
                }
                hex_to_decimal(
                    result["constant_result"][0]
                        .as_str()
                        .ok_or(Error::Network)?,
                )?
            } else {
                let result = tron_post(
                    &client,
                    &endpoint,
                    "wallet/getaccount",
                    json!({"address":record.address,"visible":true}),
                )?;
                // A valid account not yet activated has no balance field.
                if result.get("Error").is_some() || result.get("error").is_some() {
                    return Err(Error::Network);
                }
                result
                    .get("balance")
                    .map_or(Ok(0), |v| v.as_u64().ok_or(Error::Network))?
                    .to_string()
            }
        }
        Network::Monero => {
            return Err(Error::Invalid(
                "Monero needs authenticated local scanning; use the standalone PC scanner",
            ))
        }
        Network::Bitcoin => {
            let mut url = endpoint.clone();
            url.set_path(&format!(
                "{}/address/{}",
                endpoint.path().trim_end_matches('/'),
                record.address
            ));
            let result = response_json(client.get(url).send().map_err(|_| Error::Network)?)?;
            let funded = result["chain_stats"]["funded_txo_sum"]
                .as_u64()
                .ok_or(Error::Network)?;
            let spent = result["chain_stats"]["spent_txo_sum"]
                .as_u64()
                .ok_or(Error::Network)?;
            // Only confirmed balance is reported; pending UTXOs are deliberately excluded.
            funded.checked_sub(spent).ok_or(Error::Network)?.to_string()
        }
    };
    Ok(Balance {
        record_id: record.id.clone(),
        amount: format_units(&raw, record.asset.decimals)?,
        raw,
        symbol: record.asset.symbol.clone(),
        checked_unix: SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|_| Error::Network)?
            .as_secs(),
    })
}

/// Checks the configured protocol without sending a user's wallet address.
/// This is a point-in-time connectivity check, not an availability guarantee.
pub fn probe(provider: &Provider) -> Result<Value> {
    if !provider.enabled {
        return Err(Error::Invalid("provider is disabled"));
    }
    let (client, endpoint) = client(provider)?;
    match provider.network {
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            let chain = rpc(&client, &endpoint, "eth_chainId", json!([]))?;
            let chain = hex_to_decimal(chain.as_str().ok_or(Error::Network)?)?;
            if Some(chain.parse::<u64>().map_err(|_| Error::Network)?)
                != provider.network.chain_id()
            {
                return Err(Error::Invalid("RPC is connected to the wrong EVM chain"));
            }
        }
        Network::Solana => verify_solana_mainnet(&client, &endpoint)?,
        Network::Tron => {
            let genesis = tron_block_header(&client, &endpoint, false, Some(0))?;
            if genesis["blockID"]
                != "00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc"
            {
                return Err(Error::Invalid("RPC is not connected to TRON mainnet"));
            }
            let block = tron_block_header(&client, &endpoint, false, None)?;
            if block["block_header"]["raw_data"]["number"]
                .as_u64()
                .is_none()
            {
                return Err(Error::Invalid(
                    "provider did not return a TRON FullNode block",
                ));
            }
        }
        Network::Monero => {
            #[cfg(feature = "monero-pc")]
            return crate::monero_pc::probe(provider);
            #[cfg(not(feature = "monero-pc"))]
            return Err(Error::Invalid(
                "Monero scanner is available only in the PC adapter",
            ));
        }
        Network::Bitcoin => {
            let mut url = endpoint.clone();
            url.set_path(&format!(
                "{}/block-height/0",
                endpoint.path().trim_end_matches('/')
            ));
            let response = client.get(url).send().map_err(|_| Error::Network)?;
            let response = response.error_for_status().map_err(|_| Error::Network)?;
            let mut bytes = Vec::new();
            response
                .take(129)
                .read_to_end(&mut bytes)
                .map_err(|_| Error::Network)?;
            if bytes.len() > 128
                || bytes != b"000000000019d6689c085ae165831e934ff763ae46a2a6c172b3f1b60a8ce26f"
            {
                return Err(Error::Invalid(
                    "provider is not a Bitcoin mainnet Esplora API",
                ));
            }
        }
    }
    Ok(json!({"reachable":true,"network":provider.network}))
}

#[cfg(test)]
mod new_account_tests {
    #[test]
    fn embedded_rate_limit_is_an_error_not_a_zero_balance() {
        assert!(super::rate_limited(
            &serde_json::json!({"Error":"The key exceeds the frequency limit"})
        ));
        assert!(super::rate_limited(
            &serde_json::json!({"success":false,"statusCode":429})
        ));
        assert!(!super::rate_limited(
            &serde_json::json!({"result":{"result":true},"constant_result":["0"]})
        ));
        assert!(!super::rate_limited(
            &serde_json::json!({"Error":"Unknown account"})
        ));
    }
    use super::*;
    use std::{
        io::{Read, Write},
        net::TcpListener,
        thread,
    };
    const USDC_MINT: &str = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";

    fn synthetic_usdc() -> PublicRecord {
        PublicRecord {
            id: "p183-synthetic".into(),
            label: "Synthetic USDC balance".into(),
            asset: crate::format::Asset {
                network: Network::Solana,
                symbol: "USDC".into(),
                decimals: 6,
                contract: Some(USDC_MINT.into()),
            },
            address: bs58::encode([42u8; 32]).into_string(),
        }
    }

    #[test]
    fn solana_usdc_distinguishes_empty_accounts_from_errors_and_sums_funded_accounts() {
        let record = synthetic_usdc();
        let account = |amount: &str| {
            json!({"account":{"data":{"parsed":{"info":{
                "owner":record.address,"mint":USDC_MINT,"tokenAmount":{"amount":amount,"decimals":6}
            }}}}})
        };
        let replies = [
            json!({"value":[]}),
            json!({"value":[account("100001"),account("900000")]}),
            json!({"value":null}),
        ];
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let provider = Provider {
            network: Network::Solana,
            endpoint: format!("http://{}", listener.local_addr().unwrap()),
            enabled: true,
            tron_api_key: None,
        };
        let task = thread::spawn(move || {
            for accounts in replies {
                for result in [json!({"value":{"decimals":6}}), accounts] {
                    let (mut stream, _) = listener.accept().unwrap();
                    stream
                        .set_read_timeout(Some(Duration::from_secs(3)))
                        .unwrap();
                    let mut request = [0; 4096];
                    assert!(stream.read(&mut request).unwrap() > 0);
                    let reply = json!({"jsonrpc":"2.0","id":1,"result":result}).to_string();
                    write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}", reply.len(), reply).unwrap();
                }
            }
        });
        let empty = fetch(&record, &provider).unwrap();
        assert_eq!(
            (empty.amount.as_str(), empty.symbol.as_str()),
            ("0", "USDC")
        );
        assert_eq!(fetch(&record, &provider).unwrap().amount, "1.000001");
        assert!(fetch(&record, &provider).is_err());
        task.join().unwrap();
    }

    #[test]
    fn solana_spl_fallback_is_limited_to_builtin_access_denial() {
        let denied = || {
            Err(Error::Invalid("provider rejected access (401/403); check API credentials and account restrictions"))
        };
        assert_eq!(
            solana_token_balance(true, denied, || Ok("0".into())).unwrap(),
            "0"
        );
        assert_eq!(
            solana_token_balance(false, denied, || panic!("custom endpoint fell back"))
                .unwrap_err()
                .code(),
            "RPC_ACCESS_DENIED"
        );
        let limited = || {
            Err(Error::Invalid(
                "provider rate limit reached (429); wait or check your provider plan",
            ))
        };
        assert_eq!(
            solana_token_balance(true, limited, || panic!("rate-limited endpoint fell back"))
                .unwrap_err()
                .code(),
            "RPC_RATE_LIMITED"
        );
        assert!(solana_token_balance(true, denied, || Err(Error::Network)).is_err());
    }

    #[test]
    #[ignore = "read-only check against live Solana RPCs"]
    fn publicnode_solana_usdc_balance_for_synthetic_unfunded_owner() {
        let balance = fetch(
            &synthetic_usdc(),
            &Provider {
                network: Network::Solana,
                endpoint: DEFAULT_SOLANA.into(),
                enabled: true,
                tron_api_key: None,
            },
        )
        .unwrap();
        assert_eq!(
            (balance.amount.as_str(), balance.symbol.as_str()),
            ("0", "USDC")
        );
        println!("{} {}", balance.amount, balance.symbol);
    }

    #[test]
    fn trc20_read_uses_contract_as_caller_and_requested_owner_in_abi_parameter() {
        let server = TcpListener::bind("127.0.0.1:0").unwrap();
        let address = server.local_addr().unwrap();
        let contract = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";
        let owner = "T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb";
        let task = thread::spawn(move || {
            for index in 0..2 {
                let (mut stream, _) = server.accept().unwrap();
                stream
                    .set_read_timeout(Some(Duration::from_secs(5)))
                    .unwrap();
                let mut data = vec![];
                let mut buf = [0; 1024];
                let body = loop {
                    let n = stream.read(&mut buf).unwrap();
                    assert!(n > 0);
                    data.extend_from_slice(&buf[..n]);
                    if let Some(end) = data.windows(4).position(|w| w == b"\r\n\r\n") {
                        let head = String::from_utf8_lossy(&data[..end]);
                        let length: usize = head
                            .lines()
                            .find_map(|s| {
                                s.to_ascii_lowercase()
                                    .strip_prefix("content-length:")
                                    .map(|n| n.trim().parse().unwrap())
                            })
                            .unwrap();
                        if data.len() >= end + 4 + length {
                            break serde_json::from_slice::<Value>(
                                &data[end + 4..end + 4 + length],
                            )
                            .unwrap();
                        }
                    }
                };
                assert_eq!(body["owner_address"], contract);
                assert_eq!(body["contract_address"], contract);
                assert_eq!(body["visible"], true);
                if index == 0 {
                    assert_eq!(body["function_selector"], "balanceOf(address)");
                    assert_eq!(body["parameter"], "0".repeat(64));
                } else {
                    assert_eq!(body["function_selector"], "decimals()");
                }
                let reply =
                    json!({"result":{"result":true},"constant_result":[if index==0{"0"}else{"6"}]})
                        .to_string();
                write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",reply.len(),reply).unwrap();
            }
        });
        let record = PublicRecord {
            id: "synthetic".into(),
            label: "unactivated account".into(),
            asset: crate::format::Asset {
                network: Network::Tron,
                symbol: "USDT".into(),
                contract: Some(contract.into()),
                decimals: 6,
            },
            address: owner.into(),
        };
        let result = fetch(
            &record,
            &Provider {
                network: Network::Tron,
                endpoint: format!("http://{address}"),
                enabled: true,
                tron_api_key: None,
            },
        )
        .unwrap();
        assert_eq!(result.amount, "0");
        task.join().unwrap();
    }
}
