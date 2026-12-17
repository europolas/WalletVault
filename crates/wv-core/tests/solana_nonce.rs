use base64::{engine::general_purpose::STANDARD, Engine};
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
    offline_transfer::{Package, Payment},
    solana_nonce::Plan,
    transactions::{sign, validate_before_sign, verify, TransferPlan},
};
const SYSTEM: &str = "11111111111111111111111111111111";
fn public(index: u8) -> String {
    bs58::encode([index; 32]).into_string()
}
fn fixture(token: bool, create: bool) -> (SecretRecord, Plan) {
    let key = public(23);
    let from = wv_core::addresses::derive_address(&Network::Solana, &key).unwrap();
    let to = wv_core::addresses::derive_address(&Network::Solana, &public(24)).unwrap();
    let mint = public(26);
    let secret = SecretRecord {
        id: "synthetic-nonce-fixture".into(),
        label: "Synthetic nonce payment".into(),
        private_key: key,
        asset: Asset {
            network: Network::Solana,
            symbol: if token { "USDC" } else { "SOL" }.into(),
            contract: token.then_some(mint.clone()),
            decimals: if token { 6 } else { 9 },
        },
        address: from.clone(),
    };
    let payment = if token {
        TransferPlan::SolanaToken {
            transfer: wv_core::solana_token::Plan {
                from: from.clone(),
                to: to.clone(),
                mint: mint.clone(),
                source_ata: wv_core::solana_token::associated(&from, &mint).unwrap(),
                destination_ata: wv_core::solana_token::associated(&to, &mint).unwrap(),
                amount: 1_000_000,
                decimals: 6,
                create_destination: create,
                blockhash: public(27),
                fee_lamports: 5000,
                rent_lamports: if create { 2_039_280 } else { 0 },
            },
        }
    } else {
        TransferPlan::Solana {
            from,
            to,
            lamports: 10_000,
            blockhash: public(27),
            fee_lamports: 5000,
        }
    };
    (
        secret,
        Plan {
            nonce_account: public(25),
            payment: Box::new(payment),
        },
    )
}
#[test]
fn durable_nonce_packages_reconstruct_exact_native_and_spl_messages_and_signatures() {
    let mut vectors = vec![];
    for (token, create) in [(false, false), (true, false), (true, true)] {
        let (secret, p) = fixture(token, create);
        let r = PublicRecord::from(&secret);
        p.validate(&r).unwrap();
        let message = p.message().unwrap();
        let plan = TransferPlan::SolanaDurable {
            transfer: Box::new(p.clone()),
        };
        let unsigned = Package::unsigned(plan.clone());
        let summary = unsigned.inspect(&r).unwrap();
        assert_eq!(summary["summary"]["nonce_authority"], r.address);
        assert_eq!(summary["summary"]["valid_until_nonce_changes"], true);
        let signed = sign(&plan, &secret).unwrap();
        verify(&signed, &r).unwrap();
        assert!(!plan.supports_recent_blockhash_refresh());
        let packet = Package {
            payment: Payment::Signed {
                signed: signed.clone(),
            },
            ..unsigned
        };
        assert_eq!(packet.inspect(&r).unwrap()["signed"]["raw"], signed.raw);
        let mut changed = signed.clone();
        if let TransferPlan::SolanaDurable { transfer } = &mut changed.plan {
            transfer.nonce_account = public(28);
        }
        assert!(verify(&changed, &r).is_err());
        let mut changed = signed.clone();
        changed.raw = STANDARD.encode([0; 64]);
        assert!(verify(&changed, &r).is_err());
        vectors.push(json!({"token":token,"create":create,"plan":p,"sender":r.address,"message":STANDARD.encode(&message),"signed":signed.raw}));
    }
    if let Some(path) = std::env::var_os("WV_NONCE_GOLDEN_OUTPUT") {
        std::fs::write(path, serde_json::to_vec(&vectors).unwrap()).unwrap();
    }
}
#[test]
fn nonce_packages_reject_aliases_nesting_unknown_fields_and_recent_blockhash_only_payments() {
    let (secret, p) = fixture(false, false);
    let r = PublicRecord::from(&secret);
    let mut bad = p.clone();
    bad.nonce_account = r.address.clone();
    assert!(bad.validate(&r).is_err());
    let mut bad = p.clone();
    bad.nonce_account = public(1);
    if let TransferPlan::Solana { to, .. } = bad.payment.as_mut() {
        *to = public(1);
    }
    assert!(bad.validate(&r).is_err());
    let mut bad = p.clone();
    bad.nonce_account = SYSTEM.into();
    assert!(bad.validate(&r).is_err());
    let mut bad = p.clone();
    *bad.payment = TransferPlan::SolanaDurable {
        transfer: Box::new(p.clone()),
    };
    assert!(bad.validate(&r).is_err());
    assert!(Package::unsigned(*p.payment.clone()).inspect(&r).is_err());
    let mut bad = serde_json::to_value(&p).unwrap();
    bad["authority"] = json!("injected");
    assert!(serde_json::from_value::<Plan>(bad).is_err());
    let mut bad = serde_json::to_value(&p).unwrap();
    bad["payment"]["instructions"] = json!([]);
    assert!(serde_json::from_value::<Plan>(bad).is_err());
}
struct Server {
    url: String,
    stop: Arc<AtomicBool>,
    worker: Option<std::thread::JoinHandle<()>>,
    methods: Arc<Mutex<Vec<String>>>,
}
impl Server {
    fn new(handler: impl Fn(&Value) -> Value + Send + 'static) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let stop = Arc::new(AtomicBool::new(false));
        let done = stop.clone();
        let methods = Arc::new(Mutex::new(vec![]));
        let observed = methods.clone();
        let worker = std::thread::spawn(move || {
            while !done.load(Ordering::Relaxed) {
                let (mut stream, _) = match listener.accept() {
                    Ok(s) => s,
                    Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(2));
                        continue;
                    }
                    Err(_) => break,
                };
                stream.set_nonblocking(false).unwrap();
                stream
                    .set_read_timeout(Some(Duration::from_secs(3)))
                    .unwrap();
                let mut header = vec![];
                while !header.ends_with(b"\r\n\r\n") {
                    let mut byte = [0];
                    stream.read_exact(&mut byte).unwrap();
                    header.push(byte[0]);
                    assert!(header.len() < 8192);
                }
                let header = String::from_utf8(header).unwrap();
                let size = header
                    .lines()
                    .find_map(|l| {
                        l.to_lowercase()
                            .strip_prefix("content-length:")
                            .map(|s| s.trim().parse::<usize>().unwrap())
                    })
                    .unwrap();
                assert!(size < 8192);
                let mut bytes = vec![0; size];
                stream.read_exact(&mut bytes).unwrap();
                let request: Value = serde_json::from_slice(&bytes).unwrap();
                observed
                    .lock()
                    .unwrap()
                    .push(request["method"].as_str().unwrap().into());
                let body = json!({"jsonrpc":"2.0","id":request["id"],"result":handler(&request)})
                    .to_string();
                write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
            }
        });
        Self {
            url,
            stop,
            worker: Some(worker),
            methods,
        }
    }
}
impl Drop for Server {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        self.worker.take().unwrap().join().unwrap();
    }
}
#[test]
fn online_preparation_reads_stored_nonce_and_never_falls_back_when_nonce_fees_are_unavailable() {
    for fee_available in [true, false] {
        let (secret, _) = fixture(false, false);
        let record = PublicRecord::from(&secret);
        let sender = record.address.clone();
        let fees = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let calls = fees.clone();
        let server = Server::new(move |request| match request["method"].as_str().unwrap() {
            "getGenesisHash" => json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d"),
            "getLatestBlockhash" => json!({"value":{"blockhash":public(30)}}),
            "getFeeForMessage" => {
                let n = calls.fetch_add(1, Ordering::Relaxed);
                json!({"value":if fee_available||n==0{json!(5000)}else{Value::Null}})
            }
            "getBalance" => json!({"value":10_000_000}),
            "getAccountInfo" => {
                json!({"value":{"owner":SYSTEM,"executable":false,"data":{"parsed":{"type":"initialized","info":{"authority":sender,"blockhash":public(27)}}}}})
            }
            "simulateTransaction" => {
                assert_eq!(request["params"][1]["replaceRecentBlockhash"], false);
                json!({"value":{"err":Value::Null}})
            }
            method => panic!("unexpected preparation method {method}"),
        });
        let provider = Provider {
            network: Network::Solana,
            enabled: true,
            endpoint: server.url.clone(),
            tron_api_key: None,
        };
        let result = wv_core::solana_nonce::prepare(
            &record,
            &provider,
            public(25),
            wv_core::addresses::derive_address(&Network::Solana, &public(24)).unwrap(),
            "0.00001",
        );
        assert_eq!(result.is_ok(), fee_available);
        if let Ok(plan) = result {
            let summary = plan.summary(&record).unwrap();
            assert_eq!(summary["durable_nonce_value"], public(27));
            assert_eq!(summary["amount"], "0.00001");
        }
        assert!(!server
            .methods
            .lock()
            .unwrap()
            .iter()
            .any(|method| method == "sendTransaction"));
    }
}
#[test]
fn nonce_current_validation_rejects_replay_authority_fee_balance_rent_and_simulation_changes() {
    for (token, create) in [(false, false), (true, false), (true, true)] {
        for case in 0..10 {
            let (secret, p) = fixture(token, create);
            let record = PublicRecord::from(&secret);
            let sender = record.address.clone();
            let nonce = p.nonce_account.clone();
            let expected_message = p.message().unwrap();
            let mut calls = 0;
            let account_reads = Arc::new(std::sync::atomic::AtomicUsize::new(0));
            let reads = account_reads.clone();
            let server = Server::new(move |request| match request["method"].as_str().unwrap() {
                "getGenesisHash" => json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d"),
                "getAccountInfo" => {
                    assert_eq!(request["params"][0], nonce);
                    let n = reads.fetch_add(1, Ordering::Relaxed);
                    json!({"value":{"owner":if case==8{public(40)}else{SYSTEM.into()},"executable":false,"data":{"parsed":{"type":"initialized","info":{"authority":if case==1{public(41)}else{sender.clone()},"blockhash":if case==2||case==7&&n>0{public(29)}else{public(27)}}}}}})
                }
                "getFeeForMessage" => {
                    assert_eq!(
                        STANDARD
                            .decode(request["params"][0].as_str().unwrap())
                            .unwrap(),
                        expected_message
                    );
                    json!({"value":if case==3{6000}else{5000}})
                }
                "getBalance" => json!({"value":if case==4{1}else{10_000_000}}),
                "getTokenAccountBalance" => {
                    json!({"value":{"amount":if case==5{"1"}else{"1000000"},"decimals":6}})
                }
                "getMinimumBalanceForRentExemption" => {
                    json!(if case == 6 { 3_000_000 } else { 2_039_280 })
                }
                "simulateTransaction" => {
                    assert_eq!(request["params"][1]["replaceRecentBlockhash"], false);
                    let transaction = STANDARD
                        .decode(request["params"][0].as_str().unwrap())
                        .unwrap();
                    assert_eq!(&transaction[65..], expected_message);
                    json!({"value":{"err":if case==9{json!("InstructionError")}else{Value::Null}}})
                }
                other => panic!("unexpected RPC {other}"),
            });
            let plan = TransferPlan::SolanaDurable {
                transfer: Box::new(p),
            };
            let expected = case == 0 || case == 5 && !token || case == 6 && !create;
            assert_eq!(
                validate_before_sign(
                    &plan,
                    &record,
                    &Provider {
                        network: Network::Solana,
                        enabled: true,
                        endpoint: server.url.clone(),
                        tron_api_key: None
                    }
                )
                .is_ok(),
                expected,
                "token={token} create={create} case={case}"
            );
            calls += server.methods.lock().unwrap().len();
            assert!(calls <= 8);
            assert!(!server
                .methods
                .lock()
                .unwrap()
                .iter()
                .any(|m| m == "isBlockhashValid"
                    || m == "getLatestBlockhash"
                    || m == "sendTransaction"));
        }
    }
}
