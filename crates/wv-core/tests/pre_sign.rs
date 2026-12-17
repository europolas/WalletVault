//! Adversarial public-chain freshness checks must fail before any financial unlock.
use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    net::TcpListener,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    time::Duration,
};
use wv_core::{
    balances::Provider,
    format::*,
    transactions::{validate_before_sign, TransferPlan},
};
struct Server {
    endpoint: String,
    stop: Arc<AtomicBool>,
    thread: Option<std::thread::JoinHandle<()>>,
    calls: Arc<Mutex<Vec<String>>>,
}
impl Server {
    fn new(handler: impl Fn(&str) -> Value + Send + 'static) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let endpoint = format!("http://{}", listener.local_addr().unwrap());
        let stop = Arc::new(AtomicBool::new(false));
        let stopped = stop.clone();
        let calls = Arc::new(Mutex::new(vec![]));
        let logged = calls.clone();
        let thread = std::thread::spawn(move || {
            while !stopped.load(Ordering::Relaxed) {
                let (mut stream, _) = match listener.accept() {
                    Ok(s) => s,
                    Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(2));
                        continue;
                    }
                    Err(_) => break,
                };
                // Winsock accepted sockets inherit the listener's nonblocking mode.
                stream.set_nonblocking(false).unwrap();
                stream
                    .set_read_timeout(Some(Duration::from_secs(2)))
                    .unwrap();
                let mut header = vec![];
                while !header.ends_with(b"\r\n\r\n") {
                    let mut b = [0];
                    if stream.read_exact(&mut b).is_err() {
                        return;
                    }
                    header.push(b[0]);
                    assert!(header.len() < 8192);
                }
                let header = String::from_utf8(header).unwrap();
                let size = header
                    .lines()
                    .find_map(|l| {
                        l.to_ascii_lowercase()
                            .strip_prefix("content-length:")
                            .map(|v| v.trim().parse::<usize>().unwrap())
                    })
                    .unwrap();
                assert!(size < 8192);
                let mut body = vec![0; size];
                stream.read_exact(&mut body).unwrap();
                let request: Value = serde_json::from_slice(&body).unwrap();
                let method = request["method"].as_str().unwrap();
                logged.lock().unwrap().push(method.into());
                let response = serde_json::to_vec(
                    &json!({"jsonrpc":"2.0","id":request["id"],"result":handler(method)}),
                )
                .unwrap();
                write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",response.len()).unwrap();
                stream.write_all(&response).unwrap();
            }
        });
        Self {
            endpoint,
            stop,
            thread: Some(thread),
            calls,
        }
    }
}
impl Drop for Server {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        self.thread.take().unwrap().join().unwrap();
    }
}
fn sol() -> (PublicRecord, TransferPlan) {
    let from = "11111111111111111111111111111111".to_string();
    let to = wv_core::addresses::derive_address(&Network::Solana, &"1".repeat(32)).unwrap();
    let r = PublicRecord {
        id: uuid::Uuid::new_v4().to_string(),
        label: "public fixture".into(),
        asset: Asset {
            network: Network::Solana,
            symbol: "SOL".into(),
            contract: None,
            decimals: 9,
        },
        address: from.clone(),
    };
    let p = TransferPlan::Solana {
        from,
        to,
        lamports: 10000,
        blockhash: "11111111111111111111111111111111".into(),
        fee_lamports: 5000,
    };
    (r, p)
}
#[test]
fn sol_success_expired_blockhash_changed_fee_and_balance() {
    for case in 0..4 {
        let server = Server::new(move |method| match method {
            "getGenesisHash" => json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d"),
            "isBlockhashValid" => json!({"value":case!=1}),
            "getFeeForMessage" => json!({"value":if case==2{6000}else{5000}}),
            "getBalance" => json!({"value":if case==3{14000}else{20000}}),
            other => panic!("unexpected RPC {other}"),
        });
        let (record, plan) = sol();
        let provider = Provider {
            network: Network::Solana,
            endpoint: server.endpoint.clone(),
            enabled: true,
            tron_api_key: None,
        };
        assert_eq!(
            validate_before_sign(&plan, &record, &provider).is_ok(),
            case == 0
        );
        let calls = server.calls.lock().unwrap();
        assert_eq!(calls[0], "getGenesisHash");
        assert_eq!(calls[1], "isBlockhashValid");
        assert_eq!(
            calls.len(),
            match case {
                1 => 2,
                2 => 3,
                _ => 4,
            }
        );
    }
}
#[test]
fn evm_changed_nonce_rejected_before_balance_or_signing() {
    let server = Server::new(|method| match method {
        "eth_chainId" => json!("0x1"),
        "eth_getTransactionCount" => json!("0x2"),
        other => panic!("unexpected RPC {other}"),
    });
    let address = "0x1111111111111111111111111111111111111111";
    let record = PublicRecord {
        id: uuid::Uuid::new_v4().to_string(),
        label: "fixture".into(),
        address: address.into(),
        asset: Asset {
            network: Network::Ethereum,
            symbol: "ETH".into(),
            contract: None,
            decimals: 18,
        },
    };
    let plan = TransferPlan::Evm {
        network: Network::Ethereum,
        from: address.into(),
        to: "0x2222222222222222222222222222222222222222".into(),
        amount: "1".into(),
        contract: None,
        nonce: 1,
        gas_limit: 21000,
        gas_price: "1".into(),
    };
    let provider = Provider {
        network: Network::Ethereum,
        endpoint: server.endpoint.clone(),
        enabled: true,
        tron_api_key: None,
    };
    assert!(validate_before_sign(&plan, &record, &provider).is_err());
    assert_eq!(
        *server.calls.lock().unwrap(),
        vec!["eth_chainId", "eth_getTransactionCount"]
    );
}

#[test]
fn explicitly_approved_solana_refresh_changes_only_blockhash_and_keeps_fee_checks() {
    for token in [false, true] {
        for changed_fee in [false, true] {
            let fresh_hash = bs58::encode([7; 32]).into_string();
            let expected_hash = fresh_hash.clone();
            let server = Server::new(move |method| match method {
                "getGenesisHash" => json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d"),
                "getLatestBlockhash" => {
                    json!({"value":{"blockhash":expected_hash,"lastValidBlockHeight":500}})
                }
                "isBlockhashValid" => json!({"value":true}),
                "getFeeForMessage" => json!({"value":if changed_fee {6000}else{5000}}),
                "getBalance" => json!({"value":10000000}),
                "getTokenAccountBalance" => json!({"value":{"amount":"1000000","decimals":6}}),
                other => panic!("Unexpected public RPC {other}"),
            });
            let (mut record, mut plan) = sol();
            if token {
                let mint = bs58::encode([8; 32]).into_string();
                let (from, to) = match plan {
                    TransferPlan::Solana { from, to, .. } => (from, to),
                    _ => unreachable!(),
                };
                record.asset.contract = Some(mint.clone());
                record.asset.symbol = "TEST".into();
                record.asset.decimals = 6;
                plan = TransferPlan::SolanaToken {
                    transfer: wv_core::solana_token::Plan {
                        source_ata: wv_core::solana_token::associated(&from, &mint).unwrap(),
                        destination_ata: wv_core::solana_token::associated(&to, &mint).unwrap(),
                        from,
                        to,
                        mint,
                        amount: 12345,
                        decimals: 6,
                        create_destination: false,
                        blockhash: "11111111111111111111111111111111".into(),
                        fee_lamports: 5000,
                        rent_lamports: 0,
                    },
                };
            }
            let provider = Provider {
                network: Network::Solana,
                endpoint: server.endpoint.clone(),
                enabled: true,
                tron_api_key: None,
            };
            let result =
                wv_core::transactions::refresh_recent_solana_blockhash(&plan, &record, &provider);
            if changed_fee {
                assert!(result.is_err());
                continue;
            }
            let result = result.unwrap();
            let mut actual = serde_json::to_value(result).unwrap();
            let approved = serde_json::to_value(&plan).unwrap();
            let path = if token {
                "/transfer/blockhash"
            } else {
                "/blockhash"
            };
            assert_eq!(actual.pointer(path).unwrap(), &json!(fresh_hash));
            *actual.pointer_mut(path).unwrap() = approved.pointer(path).unwrap().clone();
            assert_eq!(
                actual, approved,
                "No recipient, amount, fee, rent, account or instruction field may change"
            );
            assert_eq!(server.calls.lock().unwrap()[1], "getLatestBlockhash");
        }
    }
}
