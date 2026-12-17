use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    net::{TcpListener, TcpStream},
    sync::{
        atomic::{AtomicBool, AtomicUsize, Ordering},
        Arc, Mutex,
    },
    thread::JoinHandle,
    time::{Duration, Instant},
};
use wv_core::{
    balances::Provider,
    format::{Asset, Network, PublicRecord},
};
const GENESIS: &str = "5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d";
struct Mock {
    endpoint: String,
    stopped: Arc<AtomicBool>,
    requests: Arc<Mutex<Vec<(Value, Instant)>>>,
    maximum: Arc<AtomicUsize>,
    job: Option<JoinHandle<()>>,
}
impl Mock {
    fn new(handler: impl Fn(&Value) -> (u16, Value, Duration) + Send + Sync + 'static) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let endpoint = format!("http://{}", listener.local_addr().unwrap());
        let stopped = Arc::new(AtomicBool::new(false));
        let requests = Arc::new(Mutex::new(vec![]));
        let maximum = Arc::new(AtomicUsize::new(0));
        let active = Arc::new(AtomicUsize::new(0));
        let (stop, log, max) = (stopped.clone(), requests.clone(), maximum.clone());
        let handler = Arc::new(handler);
        let job = std::thread::spawn(move || {
            let mut jobs = vec![];
            while !stop.load(Ordering::Acquire) {
                let mut stream = match listener.accept() {
                    Ok((stream, _)) => stream,
                    Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(2));
                        continue;
                    }
                    Err(e) => panic!("mock accept: {e}"),
                };
                // Winsock can inherit the listener's nonblocking mode. The
                // request handler deliberately uses blocking read_exact/write.
                stream.set_nonblocking(false).unwrap();
                let (log, max, active, handler) =
                    (log.clone(), max.clone(), active.clone(), handler.clone());
                jobs.push(std::thread::spawn(move||{
                    let request=read(&mut stream);log.lock().unwrap().push((request.clone(),Instant::now()));
                    let count=active.fetch_add(1,Ordering::AcqRel)+1;max.fetch_max(count,Ordering::AcqRel);
                    let (status,response,delay)=handler(&request);std::thread::sleep(delay);
                    let body=serde_json::to_string(&response).unwrap();
                    write!(stream,"HTTP/1.1 {status} Test\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",body.len()).unwrap();
                    active.fetch_sub(1,Ordering::AcqRel);
                }));
            }
            for job in jobs {
                job.join().unwrap();
            }
        });
        Self {
            endpoint,
            stopped,
            requests,
            maximum,
            job: Some(job),
        }
    }
    fn provider(&self) -> Provider {
        Provider {
            network: Network::Solana,
            endpoint: self.endpoint.clone(),
            enabled: true,
            tron_api_key: None,
        }
    }
    fn calls(&self, method: &str) -> Vec<(Value, Instant)> {
        self.requests
            .lock()
            .unwrap()
            .iter()
            .filter(|(v, _)| v["method"] == method)
            .cloned()
            .collect()
    }
}
impl Drop for Mock {
    fn drop(&mut self) {
        self.stopped.store(true, Ordering::Release);
        if let Some(job) = self.job.take() {
            if let Err(panic) = job.join() {
                // Preserve a server failure, but never replace an existing
                // assertion failure with a second panic during destruction.
                if !std::thread::panicking() {
                    std::panic::resume_unwind(panic);
                }
            }
        }
    }
}
fn read(stream: &mut TcpStream) -> Value {
    stream
        .set_read_timeout(Some(Duration::from_secs(10)))
        .unwrap();
    let mut header = vec![];
    let mut byte = [0];
    while !header.ends_with(b"\r\n\r\n") {
        stream.read_exact(&mut byte).unwrap();
        header.push(byte[0]);
        assert!(header.len() < 16384);
    }
    let header = String::from_utf8(header).unwrap();
    let length = header
        .lines()
        .find_map(|line| {
            line.to_ascii_lowercase()
                .strip_prefix("content-length:")
                .map(|v| v.trim().parse::<usize>().unwrap())
        })
        .unwrap();
    let mut body = vec![0; length];
    stream.read_exact(&mut body).unwrap();
    serde_json::from_slice(&body).unwrap()
}
fn record(contract: Option<String>) -> PublicRecord {
    PublicRecord {
        id: "synthetic".into(),
        label: "Synthetic history".into(),
        address: wv_core::addresses::derive_address(
            &Network::Solana,
            &bs58::encode([1; 32]).into_string(),
        )
        .unwrap(),
        asset: Asset {
            network: Network::Solana,
            symbol: if contract.is_some() { "USDC" } else { "SOL" }.into(),
            contract,
            decimals: 9,
        },
    }
}
fn signature(index: u8) -> String {
    bs58::encode([index; 64]).into_string()
}
fn reference(index: u8) -> Value {
    json!({"signature":signature(index),"slot":u64::from(index),"err":null,"blockTime":u64::from(index),"confirmationStatus":"finalized"})
}
fn rpc(value: Value) -> Value {
    json!({"jsonrpc":"2.0","id":1,"result":value})
}
fn ok(value: Value) -> (u16, Value, Duration) {
    (200, rpc(value), Duration::ZERO)
}
#[test]
fn slow_sol_details_overlap_with_bounded_pacing_and_duplicate_work_is_removed() {
    let record = record(None);
    let address = record.address.clone();
    let mut references = (1..=9).map(reference).collect::<Vec<_>>();
    references.push(reference(1));
    let mock = Mock::new(move |request| match request["method"].as_str().unwrap() {
        "getGenesisHash" => ok(json!(GENESIS)),
        "getSignaturesForAddress" => {
            assert_eq!(request["params"][1]["limit"], 10);
            ok(json!(references))
        }
        "getTransaction" => {
            assert_eq!(
                request["params"][1],
                json!({"encoding":"jsonParsed","commitment":"confirmed","maxSupportedTransactionVersion":0})
            );
            let index = (1..=9)
                .find(|i| signature(*i) == request["params"][0])
                .unwrap();
            (
                200,
                rpc(
                    json!({"transaction":{"message":{"accountKeys":[{"pubkey":"other"},{"pubkey":address}]}},"meta":{"preBalances":[0,0],"postBalances":[0,u64::from(index)*1_000_000_000],"fee":5000}}),
                ),
                Duration::from_millis(450),
            )
        }
        method => panic!("unexpected RPC {method}"),
    });
    let start = Instant::now();
    let result = wv_core::public_history::fetch(&record, &mock.provider(), None).unwrap();
    let elapsed = start.elapsed();
    let calls = mock.calls("getTransaction");
    assert_eq!(calls.len(), 9);
    assert_eq!(
        mock.maximum.load(Ordering::Acquire),
        2,
        "serial detail fetching must overlap, but never launch a burst"
    );
    for pair in calls.windows(2) {
        assert!(
            pair[1].1.duration_since(pair[0].1) >= Duration::from_millis(150),
            "RPC launch pacing disappeared"
        );
    }
    let rows = result["entries"].as_array().unwrap();
    assert_eq!(rows.len(), 9);
    for (index, row) in rows.iter().enumerate() {
        assert_eq!(row["txid"], signature(index as u8 + 1));
        assert_eq!(row["amount"], (index + 1).to_string());
        assert_eq!(row["direction"], "Received");
    }
    assert_eq!(result["next"], signature(1));
    println!("SOL_HISTORY_DELAYED: 9 unique details, max 2 in flight, elapsed {} ms; serial simulated detail delay alone 4050 ms",elapsed.as_millis());
}
#[test]
fn spl_account_queries_overlap_and_keep_per_account_continuations_and_shared_signature_dedup() {
    let mint = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";
    let mut record = record(Some(mint.into()));
    record.asset.decimals = 6;
    let owner = record.address.clone();
    let ata = wv_core::solana_token::associated(&owner, mint).unwrap();
    let auxiliary = bs58::encode([2; 32]).into_string();
    let extra = auxiliary.clone();
    let associated = ata.clone();
    let mock = Mock::new(move |request| match request["method"].as_str().unwrap() {
        "getGenesisHash" => ok(json!(GENESIS)),
        "getTokenAccountsByOwner" => ok(
            json!({"value":[{"pubkey":extra,"account":{"data":{"parsed":{"info":{"owner":owner,"mint":mint}}}}}]}),
        ),
        "getSignaturesForAddress" => {
            assert_eq!(request["params"][1]["limit"], 4);
            let values = if request["params"][0] == associated {
                (1..=4).map(reference).collect::<Vec<_>>()
            } else {
                assert_eq!(request["params"][0], extra);
                vec![reference(1)]
            };
            (200, rpc(json!(values)), Duration::from_millis(450))
        }
        "getTransaction" => ok(
            json!({"meta":{"preTokenBalances":[],"postTokenBalances":[{"owner":owner,"mint":mint,"uiTokenAmount":{"amount":"1250000"}}]}}),
        ),
        method => panic!("unexpected RPC {method}"),
    });
    let result = wv_core::public_history::fetch(&record, &mock.provider(), None).unwrap();
    assert_eq!(mock.calls("getSignaturesForAddress").len(), 2);
    assert_eq!(mock.calls("getTransaction").len(), 4);
    assert_eq!(mock.maximum.load(Ordering::Acquire), 2);
    let rows = result["entries"].as_array().unwrap();
    assert_eq!(rows.len(), 4);
    assert!(rows
        .iter()
        .all(|row| row["amount"] == "1.25" && row["direction"] == "Received"));
    use base64::Engine;
    let cursor = base64::engine::general_purpose::URL_SAFE_NO_PAD
        .decode(result["next"].as_str().unwrap())
        .unwrap();
    let cursor: Value = serde_json::from_slice(&cursor).unwrap();
    assert_eq!(cursor, json!({ata:signature(4)}));
}
#[test]
fn rate_limit_stops_new_detail_launches_without_retry_or_partial_success() {
    for delay in [Duration::ZERO, Duration::from_millis(450)] {
        let record = record(None);
        let mock = Mock::new(move |request| match request["method"].as_str().unwrap() {
            "getGenesisHash" => ok(json!(GENESIS)),
            "getSignaturesForAddress" => ok(json!((1..=10).map(reference).collect::<Vec<_>>())),
            "getTransaction" => (429, json!({"error":"quota"}), delay),
            method => panic!("unexpected RPC {method}"),
        });
        let error = wv_core::public_history::fetch(&record, &mock.provider(), None)
            .unwrap_err()
            .to_string();
        assert!(error.contains("429"));
        assert_eq!(
            mock.calls("getTransaction").len(),
            if delay.is_zero() { 1 } else { 2 }
        );
        assert!(mock.maximum.load(Ordering::Acquire) <= 2);
    }
}
#[test]
fn unbounded_or_malformed_signature_pages_fail_before_detail_rpc() {
    for malformed in [false, true] {
        let record = record(None);
        let mock = Mock::new(move |request| match request["method"].as_str().unwrap() {
            "getGenesisHash" => ok(json!(GENESIS)),
            "getSignaturesForAddress" => ok(if malformed {
                json!([{"signature":"invalid"}])
            } else {
                json!((1..=11).map(reference).collect::<Vec<_>>())
            }),
            method => panic!("unexpected RPC {method}"),
        });
        assert!(wv_core::public_history::fetch(&record, &mock.provider(), None).is_err());
        assert!(mock.calls("getTransaction").is_empty());
    }
}
