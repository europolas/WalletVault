use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    net::TcpListener,
    time::Duration,
};
use wv_core::{balances::Provider, format::*, transactions::*};

fn mock(calls: Vec<(&'static str, Value)>) -> (String, std::thread::JoinHandle<()>) {
    let socket = TcpListener::bind("127.0.0.1:0").unwrap();
    socket.set_nonblocking(true).unwrap();
    let endpoint = format!("http://{}", socket.local_addr().unwrap());
    let worker = std::thread::spawn(move || {
        for (method, response) in calls {
            let deadline = std::time::Instant::now() + Duration::from_secs(10);
            let mut stream = loop {
                match socket.accept() {
                    Ok((s, _)) => break s,
                    Err(e)
                        if e.kind() == std::io::ErrorKind::WouldBlock
                            && std::time::Instant::now() < deadline =>
                    {
                        std::thread::sleep(Duration::from_millis(5))
                    }
                    Err(e) => panic!("mock accept: {e}"),
                }
            };
            stream.set_nonblocking(false).unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            let mut head = Vec::new();
            let mut b = [0];
            while !head.ends_with(b"\r\n\r\n") {
                stream.read_exact(&mut b).unwrap();
                head.push(b[0]);
                assert!(head.len() < 16384);
            }
            let head = String::from_utf8(head).unwrap();
            let n = head
                .lines()
                .find_map(|l| {
                    l.to_lowercase()
                        .strip_prefix("content-length:")
                        .map(|n| n.trim().parse::<usize>().unwrap())
                })
                .unwrap();
            let mut bytes = vec![0; n];
            stream.read_exact(&mut bytes).unwrap();
            let request: Value = serde_json::from_slice(&bytes).unwrap();
            assert_eq!(request["method"], method);
            if method == "eth_estimateGas" {
                let data = request["params"][0]["data"].as_str().unwrap();
                assert!(data.starts_with("0xa9059cbb"));
                assert_eq!(data.len(), 138);
                assert_eq!(&data[data.len() - 64..], format!("{:064x}", 1000000));
                assert_eq!(request["params"][0]["value"], "0x0");
            }
            let text = json!({"jsonrpc":"2.0","id":1,"result":response}).to_string();
            write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: {}\r\n\r\n{}",text.len(),text).unwrap();
        }
    });
    (endpoint, worker)
}
#[test]
fn token_prepare_binds_decimals_balance_native_gas_and_exact_transfer_units() {
    let secret = SecretRecord {
        id: "test".into(),
        label: "Synthetic token".into(),
        address: wv_core::addresses::derive_address(&Network::Ethereum, &format!("{:064x}", 1))
            .unwrap(),
        private_key: format!("{:064x}", 1),
        asset: Asset {
            network: Network::Ethereum,
            symbol: "USDC".into(),
            contract: Some("0x1111111111111111111111111111111111111111".into()),
            decimals: 6,
        },
    };
    let record = PublicRecord::from(&secret);
    // Wrong decimals, insufficient token, insufficient gas, then successful plan.
    for case in 0..4 {
        let mut calls = vec![
            ("eth_chainId", json!("0x1")),
            ("eth_getTransactionCount", json!("0x7")),
            ("eth_gasPrice", json!("0x3e8")),
            ("eth_estimateGas", json!("0x10000")),
            ("eth_chainId", json!("0x1")),
            ("eth_call", json!(if case == 0 { "0x12" } else { "0x6" })),
        ];
        if case > 0 {
            calls.push((
                "eth_call",
                json!(if case == 1 { "0x0" } else { "0x989680" }),
            ));
        }
        if case > 1 {
            calls.push((
                "eth_getBalance",
                json!(if case == 2 { "0x0" } else { "0x100000000" }),
            ));
        }
        let (endpoint, worker) = mock(calls);
        let p = prepare(
            &record,
            &Provider {
                network: Network::Ethereum,
                endpoint,
                enabled: true,
                tron_api_key: None,
            },
            "0x2222222222222222222222222222222222222222".into(),
            "1",
        );
        if case == 3 {
            let p = p.unwrap();
            let TransferPlan::Evm {
                nonce,
                gas_limit,
                amount,
                ..
            } = &p
            else {
                panic!()
            };
            assert_eq!(*nonce, 7);
            assert_eq!(*gas_limit, 78643);
            assert_eq!(amount, "1000000");
            let signed = sign(&p, &secret).unwrap();
            verify(&signed, &record).unwrap();
        } else {
            assert!(p.is_err(), "case {case}");
        }
        worker.join().unwrap();
    }
}
