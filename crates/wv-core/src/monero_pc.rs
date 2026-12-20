//! PC-only official wallet2 scanner and existing financial signing adapter.
//! DPAPI watch state may contain the private VIEW
//! key (explicitly permitted), never the spend key. Never send view keys to RPC.
use crate::{
    balances::Provider, crypto::*, format::*, monero_transfer::Plan, storage::*,
    transactions::SignedTransfer, Error, Result,
};
use monero_daemon_rpc::{HttpTransport, MoneroDaemon};
use monero_wallet::{
    address::{MoneroAddress, Network as XNetwork, SubaddressIndex},
    ed25519::{Point, Scalar},
    interface::prelude::*,
    ringct::{RctPrunable, RctType},
    send::{Change, Eventuality, SignableTransaction},
    transaction::{Input, Pruned, Timelock, Transaction},
    OutputWithDecoys, ViewPair, WalletOutput,
};
use rand::rngs::OsRng;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    collections::BTreeMap,
    io::Read,
    path::{Path, PathBuf},
    time::{SystemTime, UNIX_EPOCH},
};
use uuid::Uuid;
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};
#[path = "monero_cross_pc.rs"]
pub mod cross_pc;
#[path = "monero_official.rs"]
mod official;
pub(crate) const MAX_WATCH: usize = 32 * 1024 * 1024;
fn now() -> Result<u64> {
    Ok(SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| Error::Network)?
        .as_secs())
}
fn fail<T>(_: T) -> Error {
    Error::Invalid("Monero SDK or daemon rejected the operation")
}
fn address(s: &str) -> Result<MoneroAddress> {
    MoneroAddress::from_str(XNetwork::Mainnet, s).map_err(fail)
}
fn scalar(s: &str) -> Result<Zeroizing<Scalar>> {
    let b = Zeroizing::new(hex::decode(s).map_err(fail)?);
    let mut r = b.as_slice();
    let s = Scalar::read(&mut r).map_err(fail)?;
    if !r.is_empty() || s == Scalar::ZERO {
        return Err(Error::Authentication);
    }
    Ok(Zeroizing::new(s))
}
#[derive(Clone)]
pub struct Transport {
    client: reqwest::blocking::Client,
    base: reqwest::Url,
}
impl HttpTransport for Transport {
    async fn post(
        &self,
        route: &str,
        body: Vec<u8>,
        limit: Option<usize>,
    ) -> std::result::Result<Vec<u8>, InterfaceError> {
        let mut url = self.base.clone();
        url.set_path(&format!(
            "{}/{}",
            self.base.path().trim_end_matches('/'),
            route.trim_start_matches('/')
        ));
        let response = self
            .client
            .post(url)
            .header(
                "Content-Type",
                if route.ends_with(".bin") {
                    "application/octet-stream"
                } else {
                    "application/json"
                },
            )
            .body(body)
            .send()
            .map_err(|_| InterfaceError::InterfaceError("request failed".into()))?;
        let response = response
            .error_for_status()
            .map_err(|_| InterfaceError::InterfaceError("request rejected".into()))?;
        let max = limit.unwrap_or(64 * 1024 * 1024).min(64 * 1024 * 1024);
        let mut bytes = vec![];
        response
            .take((max + 1) as u64)
            .read_to_end(&mut bytes)
            .map_err(|_| InterfaceError::InterfaceError("response failed".into()))?;
        if bytes.len() > max {
            return Err(InterfaceError::InvalidInterface(
                "response size limit".into(),
            ));
        }
        Ok(bytes)
    }
}
pub type Daemon = MoneroDaemon<Transport>;
pub fn daemon(p: &Provider) -> Result<Daemon> {
    if p.network != Network::Monero || !p.enabled {
        return Err(Error::Invalid("Monero provider disabled or mismatched"));
    }
    let (client, base) = crate::balances::client(p)?;
    let transport = Transport { client, base };
    futures::executor::block_on(MoneroDaemon::new(transport)).map_err(fail)
}
fn rpc(p: &Provider, method: &str, params: Value) -> Result<Value> {
    let (c, mut u) = crate::balances::client(p)?;
    u.set_path(&format!("{}/json_rpc", u.path().trim_end_matches('/')));
    crate::balances::rpc(&c, &u, method, params)
}
fn require_synchronized(info: &Value, regtest: bool) -> Result<()> {
    if !regtest
        && (info["synchronized"] != true
            || info["busy_syncing"] == true
            || info["target_height"].as_u64().unwrap_or(0) > info["height"].as_u64().unwrap_or(0))
    {
        return Err(Error::Invalid("Monero daemon is not fully synchronized; wait for it to finish syncing or choose a synchronized mainnet node"));
    }
    Ok(())
}
#[cfg(test)]
mod sync_tests {
    use super::*;
    #[test]
    fn an_incomplete_local_chain_is_never_a_complete_balance_source() {
        assert!(require_synchronized(
            &json!({"synchronized":true,"busy_syncing":false,"height":100,"target_height":0}),
            false
        )
        .is_ok());
        for info in [
            json!({"synchronized":false,"height":100}),
            json!({"synchronized":true,"busy_syncing":true,"height":100}),
            json!({"synchronized":true,"height":100,"target_height":101}),
            json!({"height":100}),
        ] {
            assert!(require_synchronized(&info, false).is_err());
        }
        assert!(require_synchronized(&json!({"height":100}), true).is_ok());
    }
}
pub fn probe(p: &Provider) -> Result<Value> {
    let info = rpc(p, "get_info", json!({}))?;
    let regtest = cfg!(feature = "monero-regtest")
        && info["nettype"] == "fakechain"
        && matches!(
            reqwest::Url::parse(&p.endpoint)
                .ok()
                .and_then(|u| u.host_str().map(str::to_owned))
                .as_deref(),
            Some("127.0.0.1" | "localhost" | "[::1]")
        );
    if info["mainnet"] != true && !regtest || info["height"].as_u64().is_none() {
        return Err(Error::Invalid("Monero daemon is not mainnet"));
    }
    require_synchronized(&info, regtest)?;
    let version = rpc(p, "hard_fork_info", json!({}))?["version"]
        .as_u64()
        .ok_or(Error::Network)?;
    if !(15..=16).contains(&version) {
        return Err(Error::Invalid(
            "Monero consensus version unsupported by this reviewed adapter; update required",
        ));
    }
    Ok(
        json!({"reachable":true,"network":"monero","height":info["height"],"hard_fork":version,"local_scanning":true}),
    )
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Watched {
    serialized: String,
    height: u64,
    coinbase: bool,
    #[serde(default)]
    legacy: bool,
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Watch {
    address: String,
    view: String,
    restore_height: u64,
    next_height: u64,
    anchor: String,
    new_address: bool,
    #[zeroize(skip)]
    outputs: BTreeMap<String, Watched>,
    #[zeroize(skip)]
    images: BTreeMap<String, String>,
    subaddresses: Vec<(u32, u32)>,
    #[serde(default)]
    official: Option<official::Cache>,
    #[serde(default)]
    history: String,
}
fn watch_path(root: &Path, id: Uuid) -> PathBuf {
    root.join("monero/watch").join(format!("{id}.dpapi"))
}
fn read_protected<T: serde::de::DeserializeOwned>(path: &Path) -> Result<T> {
    let b = wv_platform::unprotect_local(&bounded_read(path, MAX_WATCH)?)?;
    Ok(serde_json::from_slice(&b)?)
}
fn write_protected(path: &Path, v: &impl Serialize) -> Result<()> {
    let b = Zeroizing::new(serde_json::to_vec(v)?);
    if b.len() > MAX_WATCH {
        return Err(Error::Invalid("Monero view state exceeds the protected profile limit; the last saved checkpoint is unchanged"));
    }
    let protected = wv_platform::protect_local(&b)?;
    if protected.len() > MAX_WATCH {
        return Err(Error::Invalid("Monero view state exceeds the protected profile limit; the last saved checkpoint is unchanged"));
    }
    match atomic_replace(path, &protected) {
        Err(Error::Io(e)) if crate::profile_fs::is_memory(path) && e.kind() == std::io::ErrorKind::QuotaExceeded =>
            Err(Error::Invalid("SFTP working profile limit reached (32 MiB or 8192 files). The last saved checkpoint is unchanged.")),
        result => result,
    }
}
fn read_watch(root: &Path, id: Uuid, r: &PublicRecord) -> Result<Watch> {
    let w: Watch = read_protected(&watch_path(root, id)).map_err(|_| {
        Error::Invalid("Monero view state unavailable; initialize it with phone approval")
    })?;
    if w.address != r.address {
        return Err(Error::Authentication);
    }
    Ok(w)
}
fn pair(w: &Watch) -> Result<ViewPair> {
    let a = address(&w.address)?;
    let pair = ViewPair::new(a.spend(), scalar(&w.view)?).map_err(fail)?;
    if pair.legacy_address(XNetwork::Mainnet).view() != a.view() {
        return Err(Error::Authentication);
    }
    Ok(pair)
}
pub fn initialize(root: &Path, id: Uuid, r: &SecretRecord, new_address: bool) -> Result<()> {
    if r.asset.network != Network::Monero {
        return Ok(());
    }
    let k: crate::monero_keys::MoneroKeys = serde_json::from_str(&r.private_key)?;
    let w = Watch {
        address: r.address.clone(),
        view: k.view.clone(),
        restore_height: k.restore_height,
        next_height: k.restore_height,
        anchor: String::new(),
        new_address,
        outputs: BTreeMap::new(),
        images: BTreeMap::new(),
        subaddresses: vec![],
        official: None,
        history: String::new(),
    };
    pair(&w)?;
    write_protected(&watch_path(root, id), &w)
}
fn output(s: &str) -> Result<WalletOutput> {
    let b = Zeroizing::new(decode(s)?);
    let mut reader = b.as_slice();
    let o = WalletOutput::read(&mut reader).map_err(fail)?;
    if !reader.is_empty() {
        return Err(Error::Authentication);
    }
    Ok(o)
}
fn output_id(o: &WalletOutput) -> String {
    format!(
        "{}:{}",
        hex::encode(o.transaction()),
        o.index_in_transaction()
    )
}
fn unlocked(v: &Watched, o: &WalletOutput, height: u64) -> bool {
    let base = v.height.saturating_add(if v.coinbase { 60 } else { 10 });
    height >= base
        && match o.additional_timelock() {
            Timelock::None => true,
            Timelock::Block(h) => height >= h as u64,
            Timelock::Time(_) => false,
        }
}
fn spent(p: &Provider, images: &[String]) -> Result<Vec<u64>> {
    if images.len() > 50000 {
        return Err(Error::Invalid("Monero key image count exceeds bounds"));
    }
    if images.is_empty() {
        return Ok(vec![]);
    }
    let (c, mut u) = crate::balances::client(p)?;
    u.set_path(&format!(
        "{}/is_key_image_spent",
        u.path().trim_end_matches('/')
    ));
    // Match official wallet2's bounded request cadence. Restricted monerod
    // accepts at most 5,000 images, while a valid watch may contain 50,000.
    // One invalid/partial chunk invalidates the complete result; no candidate
    // is treated as unspent merely because its status was not returned.
    let mut statuses = Vec::with_capacity(images.len());
    for chunk in images.chunks(1000) {
        let value = crate::balances::response_json(
            c.post(u.clone())
                .json(&json!({"key_images":chunk}))
                .send()
                .map_err(|_| Error::Network)?,
        )?;
        if value["status"] != "OK" {
            return Err(Error::Network);
        }
        let batch: Vec<u64> = serde_json::from_value(value["spent_status"].clone())?;
        if batch.len() != chunk.len() || batch.iter().any(|status| *status > 2) {
            return Err(Error::Network);
        }
        statuses.extend(batch);
    }
    Ok(statuses)
}
#[cfg(test)]
mod spent_tests {
    use super::*;
    use std::{
        io::{Read, Write},
        net::TcpListener,
    };
    fn server(bad_second: bool) -> (Provider, std::thread::JoinHandle<Vec<usize>>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let endpoint = format!("http://{}", listener.local_addr().unwrap());
        let worker = std::thread::spawn(move || {
            let mut sizes = vec![];
            for index in 0..if bad_second { 2 } else { 3 } {
                let (mut stream, _) = listener.accept().unwrap();
                stream
                    .set_read_timeout(Some(std::time::Duration::from_secs(5)))
                    .unwrap();
                let mut head = vec![];
                while !head.ends_with(b"\r\n\r\n") {
                    let mut b = [0];
                    stream.read_exact(&mut b).unwrap();
                    head.push(b[0]);
                    assert!(head.len() < 8192);
                }
                let header = String::from_utf8(head).unwrap();
                assert!(header.starts_with("POST /is_key_image_spent "));
                let size = header
                    .lines()
                    .find_map(|line| {
                        line.to_ascii_lowercase()
                            .strip_prefix("content-length:")
                            .map(|v| v.trim().parse::<usize>().unwrap())
                    })
                    .unwrap();
                assert!(size < 100000);
                let mut bytes = vec![0; size];
                stream.read_exact(&mut bytes).unwrap();
                let request: Value = serde_json::from_slice(&bytes).unwrap();
                let images = request["key_images"].as_array().unwrap();
                assert!(images.len() <= 1000);
                sizes.push(images.len());
                let statuses: Vec<u64> = images
                    .iter()
                    .map(|image| u64::from_str_radix(image.as_str().unwrap(), 16).unwrap() % 3)
                    .collect();
                let response = if bad_second && index == 1 {
                    json!({"status":"OK","spent_status":[0]})
                } else {
                    json!({"status":"OK","spent_status":statuses})
                }
                .to_string();
                write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
            }
            sizes
        });
        (
            Provider {
                network: Network::Monero,
                endpoint,
                enabled: true,
                tron_api_key: None,
            },
            worker,
        )
    }
    #[test]
    fn large_watch_uses_bounded_spent_queries_without_losing_order() {
        let images = (0..2501).map(|i| format!("{i:064x}")).collect::<Vec<_>>();
        let (provider, worker) = server(false);
        let statuses = spent(&provider, &images).unwrap();
        assert_eq!(worker.join().unwrap(), [1000, 1000, 501]);
        assert_eq!(statuses, (0..2501).map(|i| i % 3).collect::<Vec<_>>());
    }
    #[test]
    fn malformed_spent_chunk_never_becomes_a_partial_unspent_result() {
        let images = (0..2501).map(|i| format!("{i:064x}")).collect::<Vec<_>>();
        let (provider, worker) = server(true);
        assert!(spent(&provider, &images).is_err());
        assert_eq!(worker.join().unwrap(), [1000, 1000]);
    }
}

pub fn scan(root: &Path, id: Uuid, r: &PublicRecord, p: &Provider) -> Result<Value> {
    scan_with_progress(root, id, r, p, &mut |_| {})
}
pub fn history(root: &Path, id: Uuid, r: &PublicRecord, cursor: Option<&str>) -> Result<Value> {
    let w = read_watch(root, id, r)?;
    let payments: Vec<Value> = serde_json::from_str(if w.history.is_empty() {
        "[]"
    } else {
        &w.history
    })?;
    // wallet2 reports payments to distinct subaddresses separately. Show the
    // transaction's complete received amount, not whichever payment came first.
    let mut grouped = std::collections::BTreeMap::<(String, String), Value>::new();
    for payment in payments {
        let key = (
            payment["txid"].as_str().ok_or(Error::Network)?.to_string(),
            payment["direction"]
                .as_str()
                .ok_or(Error::Network)?
                .to_string(),
        );
        if let Some(previous) = grouped.get_mut(&key) {
            if previous["raw"] == "unknown" || payment["raw"] == "unknown" {
                previous["raw"] = json!("unknown");
            } else {
                let raw = |p: &Value| {
                    p["raw"]
                        .as_str()
                        .ok_or(Error::Network)?
                        .parse::<u128>()
                        .map_err(|_| Error::Network)
                };
                previous["raw"] = json!(raw(previous)?
                    .checked_add(raw(&payment)?)
                    .ok_or(Error::Network)?
                    .to_string());
            }
        } else {
            grouped.insert(key, payment);
        }
    }
    let mut all: Vec<Value> = grouped.into_values().collect();
    all.sort_by_key(|v| std::cmp::Reverse(v["time"].as_u64().unwrap_or(0)));
    let offset = cursor
        .unwrap_or("0")
        .parse::<usize>()
        .map_err(|_| Error::Invalid("invalid Monero history cursor"))?;
    if offset > all.len() {
        return Err(Error::Invalid("invalid Monero history cursor"));
    }
    let entries: Result<Vec<Value>> = all
        .iter()
        .skip(offset)
        .take(25)
        .map(|v| {
            let mut item = v.clone();
            item["amount"] = json!(if v["raw"] == "unknown" {
                "—".to_string()
            } else {
                crate::balances::format_units(v["raw"].as_str().ok_or(Error::Network)?, 12)?
            });
            item["symbol"] = json!("XMR");
            item["confirmations"] = json!(v["height"]
                .as_u64()
                .filter(|h| *h > 0)
                .map(|h| w.next_height.saturating_sub(h))
                .unwrap_or(0));
            Ok(item)
        })
        .collect();
    Ok(
        json!({"entries":entries?,"next":if offset+25<all.len(){Some((offset+25).to_string())}else{None},"scope":"Official local wallet2 history through saved scan height. Incoming requires view initialization; outgoing recognition requires verified key images and scan refresh.","scan_height":w.next_height}),
    )
}
pub fn scan_with_progress(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    event: &mut impl FnMut(Value),
) -> Result<Value> {
    official::scan(root, id, r, p, event)
}
/// Prepared view-only state. Load before financial decryption and save after cleanup.
pub struct ImageWork {
    watch: Watch,
    outputs: Vec<(String, WalletOutput)>,
}
impl ImageWork {
    pub fn load(root: &Path, id: Uuid, r: &PublicRecord) -> Result<Option<Self>> {
        if !crate::profile_fs::exists(watch_path(root, id)) {
            return Ok(None);
        }
        let watch = read_watch(root, id, r)?;
        let outputs = watch
            .outputs
            .iter()
            .map(|(id, v)| Ok((id.clone(), output(&v.serialized)?)))
            .collect::<Result<Vec<_>>>()?;
        Ok(Some(Self { watch, outputs }))
    }
    pub fn from_record(r: &SecretRecord) -> Result<Self> {
        let k: crate::monero_keys::MoneroKeys = serde_json::from_str(&r.private_key)?;
        let watch = Watch {
            address: r.address.clone(),
            view: k.view.clone(),
            restore_height: k.restore_height,
            next_height: k.restore_height,
            anchor: String::new(),
            new_address: false,
            outputs: BTreeMap::new(),
            images: BTreeMap::new(),
            subaddresses: vec![],
            official: None,
            history: String::new(),
        };
        pair(&watch)?;
        Ok(Self {
            watch,
            outputs: vec![],
        })
    }
    /// Pure local step inside the financial callback. No disk, network, KDF, or UI.
    pub fn compute(&mut self, r: &SecretRecord) -> Result<()> {
        if self.watch.address != r.address {
            return Err(Error::Authentication);
        }
        let k: crate::monero_keys::MoneroKeys = serde_json::from_str(&r.private_key)?;
        let spend = scalar(&k.spend)?;
        for (id, o) in &self.outputs {
            let secret: Zeroizing<curve25519_dalek::Scalar> =
                Zeroizing::new((*spend).into() + o.key_offset().into());
            if Point::from(&*secret * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE)
                != o.key()
            {
                return Err(Error::Authentication);
            }
            let ki =
                Point::from(*secret * Point::biased_hash(o.key().compress().to_bytes()).into())
                    .compress();
            self.watch
                .images
                .insert(id.clone(), hex::encode(ki.to_bytes()));
        }
        Ok(())
    }
    pub fn save(self, root: &Path, id: Uuid) -> Result<()> {
        write_protected(&watch_path(root, id), &self.watch)
    }
}
pub fn watch_available(root: &Path, id: Uuid) -> bool {
    crate::profile_fs::is_file(watch_path(root, id))
}
pub fn copy_watch(root: &Path, old: Uuid, new: Uuid, r: &PublicRecord) -> Result<()> {
    if crate::profile_fs::is_file(watch_path(root, old)) {
        let w = read_watch(root, old, r)?;
        write_protected(&watch_path(root, new), &w)?;
    }
    Ok(())
}
pub fn subaddress(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    account: u32,
    index: u32,
) -> Result<Value> {
    if account > 1 || index > 20 {
        return Err(Error::Invalid("subaddress index limit"));
    }
    let mut w = read_watch(root, id, r)?;
    let a = if let Some(s) = SubaddressIndex::new(account, index) {
        pair(&w)?.subaddress(XNetwork::Mainnet, s)
    } else {
        address(&w.address)?
    };
    if !w.subaddresses.contains(&(account, index)) {
        w.subaddresses.push((account, index));
        if w.subaddresses.len() > 1000 {
            return Err(Error::Invalid("registered subaddress limit"));
        }
        // This entire fixed lookahead is scanned from the start, and is
        // reproducible after restoring the double-encrypted financial shard.
        write_protected(&watch_path(root, id), &w)?;
    }
    Ok(json!({"address":a.to_string(),"account":account,"index":index,"rescan_required":false}))
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Prepared {
    #[zeroize(skip)]
    plan: Plan,
    vault_id: String,
    inputs: Vec<String>,
    input_ids: Vec<String>,
    outgoing: String,
    fee_rate: String,
}
fn prepared_path(root: &Path, id: Uuid) -> PathBuf {
    root.join("monero/prepared").join(format!("{id}.dpapi"))
}
pub fn prepare(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    to: String,
    amount: &str,
) -> Result<Plan> {
    prepare_selected(root, id, r, p, to, amount, None)
}
fn prepare_selected(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    to: String,
    amount: &str,
    selected: Option<&[String]>,
) -> Result<Plan> {
    let result = scan(root, id, r, p)?;
    if result["scan_complete"] != true || (selected.is_none() && result["balance_complete"] != true)
    {
        return Err(Error::Invalid(
            "finish Monero scan and authenticate missing key images before sending",
        ));
    }
    let amount = crate::transactions::parse_units(amount, 12)?
        .parse::<u64>()
        .map_err(fail)?;
    let w = read_watch(root, id, r)?;
    let d = daemon(p)?;
    let height = futures::executor::block_on(d.latest_block_number())
        .map_err(|_| Error::Invalid("Monero daemon could not provide a current height"))?;
    let fee_rate = futures::executor::block_on(d.fee_rate(FeePriority::Normal, 10_000_000))
        .map_err(|_| Error::Invalid("Monero daemon could not provide a current fee quote"))?;
    let candidates: Vec<_> = w
        .outputs
        .iter()
        .filter(|(k, _)| selected.is_none_or(|ids| ids.contains(k)))
        .map(|(k, v)| Ok((k, v, w.images.get(k).ok_or(Error::Authentication)?.clone())))
        .collect::<Result<Vec<_>>>()?;
    let statuses = spent(
        p,
        &candidates
            .iter()
            .map(|(_, _, i)| i.clone())
            .collect::<Vec<_>>(),
    )?;
    let mut inputs = vec![];
    let mut input_ids = vec![];
    let mut total = 0u64;
    let target = address(&to)?;
    let outgoing = random_key();
    for ((output_id, v, _), status) in candidates.into_iter().zip(statuses) {
        if status != 0 {
            continue;
        }
        if v.legacy {
            return Err(Error::Invalid("This balance includes pre-RingCT outputs; the current payment signer supports RingCT outputs only"));
        }
        let o = output(&v.serialized)?;
        if !unlocked(v, &o, height as u64 + 1) {
            continue;
        }
        total = total
            .checked_add(o.commitment().amount)
            .ok_or(Error::Network)?;
        inputs.push(
            futures::executor::block_on(OutputWithDecoys::new(&mut OsRng, &d, 16, height, o))
                .map_err(|error|match error {
                    monero_wallet::interface::TransactionsError::InterfaceError(monero_wallet::interface::InterfaceError::InternalError(message))=>Error::Invalid(match message.as_str(){
                        "not enough blocks to select decoys"|"not enough decoy candidates"=>"Monero daemon history has too few mature decoy candidates",
                        "hit decoy selection round limit"=>"Monero decoy selection reached its bounded retry limit; try preparing again",
                        _=>"Monero daemon returned inconsistent data while selecting decoys",
                    }),
                    _=>Error::Invalid("Monero daemon could not supply the requested decoy history"),
                })?,
        );
        input_ids.push(output_id.clone());
        if inputs.len() > 16 {
            return Err(Error::Invalid(
                "too many Monero inputs; consolidate a smaller payment",
            ));
        }
        if total <= amount {
            continue;
        }
        if let Ok(tx) = SignableTransaction::new(
            RctType::ClsagBulletproofPlus,
            outgoing.clone(),
            inputs.clone(),
            vec![(target, amount)],
            Change::new(pair(&w)?, None),
            vec![],
            fee_rate,
        ) {
            let fee = tx.necessary_fee();
            if total < amount.checked_add(fee).ok_or(Error::Network)? {
                continue;
            }
            if fee > 10_000_000_000 {
                return Err(Error::Invalid("Monero fee exceeds 0.01 XMR safety cap"));
            }
            let unsigned = Zeroizing::new(tx.serialize());
            let plan = Plan {
                id: Uuid::new_v4(),
                from: r.address.clone(),
                to,
                atomic: amount,
                fee_atomic: fee,
                expires_unix: now()? + 900,
                inputs_hash: digest(&unsigned),
            };
            plan.validate(r)?;
            write_protected(
                &prepared_path(root, plan.id),
                &Prepared {
                    plan: plan.clone(),
                    vault_id: id.to_string(),
                    inputs: inputs
                        .iter()
                        .map(|i| encode(&Zeroizing::new(i.serialize())))
                        .collect(),
                    input_ids,
                    outgoing: encode(outgoing.as_ref()),
                    fee_rate: encode(&fee_rate.serialize()),
                },
            )?;
            return Ok(plan);
        }
    }
    Err(Error::Invalid(
        "insufficient unlocked Monero balance including fee",
    ))
}
pub struct Signing {
    tx: Option<SignableTransaction>,
    expected: Eventuality,
    pub plan: Plan,
    rings: BTreeMap<String, OutputWithDecoys>,
}
fn payment_time(plan: &Plan) -> Result<u64> {
    let time = now()?;
    if time > plan.expires_unix {
        return Err(Error::Invalid("Monero payment plan expired; prepare again"));
    }
    Ok(time)
}
impl Signing {
    pub fn load(root: &Path, id: Uuid, r: &PublicRecord, plan: &Plan) -> Result<Self> {
        plan.validate(r)?;
        payment_time(plan)?;
        let p: Prepared = read_protected(&prepared_path(root, plan.id))?;
        let w = read_watch(root, id, r)?;
        Self::from_prepared(id, r, plan, &p, &w)
    }
    fn from_prepared(
        id: Uuid,
        r: &PublicRecord,
        plan: &Plan,
        p: &Prepared,
        w: &Watch,
    ) -> Result<Self> {
        plan.validate(r)?;
        let time = payment_time(plan)?;
        if plan.expires_unix > time.saturating_add(900) {
            return Err(Error::Invalid(
                "Monero payment expiry is outside the allowed 15-minute window; prepare again",
            ));
        }
        if p.plan != *plan
            || p.vault_id != id.to_string()
            || p.inputs.len() != p.input_ids.len()
            || p.inputs.is_empty()
            || p.inputs.len() > 16
        {
            return Err(Error::Authentication);
        }
        let mut inputs = vec![];
        let mut rings = BTreeMap::new();
        for (encoded, id) in p.inputs.iter().zip(&p.input_ids) {
            let b = Zeroizing::new(decode(encoded)?);
            let mut reader = b.as_slice();
            let input = OutputWithDecoys::read(&mut reader).map_err(fail)?;
            let owned = output(&w.outputs.get(id).ok_or(Error::Authentication)?.serialized)?;
            let image = w.images.get(id).ok_or(Error::Authentication)?.clone();
            if !reader.is_empty()
                || input.key() != owned.key()
                || input.key_offset() != owned.key_offset()
                || input.commitment().amount != owned.commitment().amount
                || input.commitment().mask != owned.commitment().mask
                || input.decoys().ring().len() != 16
                || input
                    .decoys()
                    .positions()
                    .get(usize::from(input.decoys().signer_index()))
                    != Some(&owned.index_on_blockchain())
                || input.decoys().signer_ring_members()
                    != [owned.key(), owned.commitment().commit()]
                || rings.contains_key(&image)
            {
                return Err(Error::Authentication);
            }
            rings.insert(image, input.clone());
            inputs.push(input);
        }
        let outgoing = Zeroizing::new(decode(&p.outgoing)?);
        let outgoing: Zeroizing<[u8; 32]> = Zeroizing::new(
            outgoing
                .as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        );
        let b = decode(&p.fee_rate)?;
        let mut bytes = b.as_slice();
        let rate = FeeRate::read(&mut bytes).map_err(fail)?;
        if !bytes.is_empty() {
            return Err(Error::Authentication);
        }
        // Rebuild recipient, amount, OWN change, ring type, and fee from typed intent.
        // Never trust an opaque serialized SignableTransaction to describe the payment.
        let tx = SignableTransaction::new(
            RctType::ClsagBulletproofPlus,
            outgoing,
            inputs,
            vec![(address(&plan.to)?, plan.atomic)],
            Change::new(pair(w)?, None),
            vec![],
            rate,
        )
        .map_err(fail)?;
        if digest(&Zeroizing::new(tx.serialize())) != plan.inputs_hash
            || tx.necessary_fee() != plan.fee_atomic
        {
            return Err(Error::Authentication);
        }
        Ok(Self {
            expected: Eventuality::from(tx.clone()),
            tx: Some(tx),
            plan: plan.clone(),
            rings,
        })
    }
    pub fn sign(&mut self, r: &SecretRecord) -> Result<SignedTransfer> {
        payment_time(&self.plan)?;
        if r.address != self.plan.from {
            return Err(Error::Authentication);
        }
        let k: crate::monero_keys::MoneroKeys = serde_json::from_str(&r.private_key)?;
        let spend = scalar(&k.spend)?;
        let tx = self
            .tx
            .take()
            .ok_or(Error::Authentication)?
            .sign(&mut OsRng, &spend)
            .map_err(fail)?;
        drop(spend);
        drop(k);
        payment_time(&self.plan)?;
        let raw = hex::encode(tx.serialize());
        let txid = hex::encode(tx.hash());
        Ok(SignedTransfer {
            plan: crate::transactions::TransferPlan::Monero {
                transfer: self.plan.clone(),
            },
            raw,
            txid,
            signature: String::new(),
            public_key: String::new(),
        })
    }
    pub fn verify(&self, s: &SignedTransfer) -> Result<Transaction> {
        payment_time(&self.plan)?;
        if s.plan
            != (crate::transactions::TransferPlan::Monero {
                transfer: self.plan.clone(),
            })
            || !s.signature.is_empty()
            || !s.public_key.is_empty()
        {
            return Err(Error::Authentication);
        }
        let b = hex::decode(&s.raw).map_err(fail)?;
        if b.len() > 100_000 {
            return Err(Error::Invalid("Monero signed transaction too large"));
        }
        let mut bytes = b.as_slice();
        let tx = Transaction::read(&mut bytes).map_err(fail)?;
        if !bytes.is_empty()
            || tx.serialize() != b
            || hex::encode(tx.hash()) != s.txid
            || !self
                .expected
                .matches(&Transaction::<Pruned>::from(tx.clone()))
        {
            return Err(Error::Authentication);
        }
        let Transaction::V2 {
            proofs: Some(proofs),
            ..
        } = &tx
        else {
            return Err(Error::Authentication);
        };
        let RctPrunable::Clsag {
            bulletproof,
            clsags,
            pseudo_outs,
        } = &proofs.prunable
        else {
            return Err(Error::Authentication);
        };
        if proofs.base.fee != self.plan.fee_atomic
            || clsags.len() != self.rings.len()
            || pseudo_outs.len() != clsags.len()
            || !bulletproof.verify(&mut OsRng, &proofs.base.commitments)
        {
            return Err(Error::Authentication);
        }
        let hash = tx.signature_hash().ok_or(Error::Authentication)?;
        let mut used = std::collections::HashSet::new();
        for ((input, clsag), pseudo) in tx.prefix().inputs.iter().zip(clsags).zip(pseudo_outs) {
            let Input::ToKey {
                amount,
                key_offsets,
                key_image,
            } = input
            else {
                return Err(Error::Authentication);
            };
            let image = hex::encode(key_image.to_bytes());
            let ring = self.rings.get(&image).ok_or(Error::Authentication)?;
            if amount.is_some()
                || !used.insert(image)
                || key_offsets.as_slice() != ring.decoys().offsets()
            {
                return Err(Error::Authentication);
            }
            clsag
                .verify(
                    ring.decoys()
                        .ring()
                        .iter()
                        .map(|p| [p[0].compress(), p[1].compress()])
                        .collect(),
                    key_image,
                    pseudo,
                    &hash,
                )
                .map_err(fail)?;
        }
        // Commitment conservation, including the public fee.
        let mut sum = curve25519_dalek::edwards::EdwardsPoint::default();
        for p in pseudo_outs {
            sum += p.decompress().ok_or(Error::Authentication)?.into();
        }
        for c in &proofs.base.commitments {
            sum -= c.decompress().ok_or(Error::Authentication)?.into();
        }
        let fee_commit =
            monero_wallet::ed25519::Commitment::new(Scalar::ZERO, self.plan.fee_atomic).commit();
        if sum != fee_commit.into() {
            return Err(Error::Authentication);
        }
        Ok(tx)
    }
}
pub fn validate_before_sign(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    plan: &Plan,
) -> Result<Signing> {
    probe(p)?;
    let b = scan(root, id, r, p)?;
    if b["scan_complete"] != true {
        return Err(Error::Invalid("Monero scanner is incomplete"));
    }
    // Reload AFTER refresh, so a reorg cannot preserve a removed source output
    // merely through a context loaded before the latest scan. Unrelated outputs
    // may still need images; this exact payment's image set is mandatory below.
    let s = Signing::load(root, id, r, plan)?;
    cross_pc::validate_signing_live(&s, p)?;
    if spent(p, &s.rings.keys().cloned().collect::<Vec<_>>())?
        .iter()
        .any(|s| *s != 0)
    {
        return Err(Error::Invalid(
            "Monero input has already been spent or is pending",
        ));
    }
    Ok(s)
}
pub fn broadcast(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    s: &SignedTransfer,
) -> Result<Value> {
    let crate::transactions::TransferPlan::Monero { transfer } = &s.plan else {
        return Err(Error::Authentication);
    };
    // An offline signature may be old while still cryptographically valid.
    // Refresh the authenticated view and spent state before publishing the
    // original bytes. Never rebuild or re-sign a stale transaction here.
    let signing = validate_before_sign(root, id, r, p, transfer)?;
    let tx = signing.verify(s)?;
    validate_current_fee(p, &tx, transfer.fee_atomic)?;
    futures::executor::block_on(daemon(p)?.publish_transaction(&tx)).map_err(fail)?;
    Ok(json!({"txid":s.txid,"state":"submitted","confirmed":false}))
}
fn require_fee_quote(rate: FeeRate, weight: usize, approved: u64) -> Result<()> {
    if rate.calculate_fee_from_weight(u64::try_from(weight).map_err(fail)?) > u128::from(approved) {
        return Err(Error::Invalid("The current Monero fee quote exceeds the approved fee; prepare and authorize a new payment without changing the old signed bytes"));
    }
    Ok(())
}
fn validate_current_fee(p: &Provider, tx: &Transaction, approved: u64) -> Result<()> {
    let rate = futures::executor::block_on(daemon(p)?.fee_rate(FeePriority::Normal, 10_000_000))
        .map_err(fail)?;
    require_fee_quote(rate, tx.weight(), approved)
}
