use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    net::TcpListener,
};
use wv_core::{
    balances::{fetch, Provider},
    format::{Asset, Network, PublicRecord},
};

fn mock(responses: Vec<Value>) -> (String, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = format!("http://{}", listener.local_addr().unwrap());
    let job = std::thread::spawn(move || {
        for response in responses {
            let (mut stream, _) = listener.accept().unwrap();
            stream
                .set_read_timeout(Some(std::time::Duration::from_secs(10)))
                .unwrap();
            let mut header = Vec::new();
            let mut byte = [0];
            while !header.ends_with(b"\r\n\r\n") {
                stream.read_exact(&mut byte).unwrap();
                header.push(byte[0]);
                assert!(header.len() < 16384);
            }
            let text = String::from_utf8(header).unwrap();
            let length = text
                .lines()
                .find_map(|l| {
                    l.to_ascii_lowercase()
                        .strip_prefix("content-length:")
                        .map(|s| s.trim().parse::<usize>().unwrap())
                })
                .unwrap_or(0);
            let mut body = vec![0; length];
            stream.read_exact(&mut body).unwrap();
            let body = serde_json::to_string(&response).unwrap();
            write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
        }
    });
    (endpoint, job)
}
fn record(network: Network, symbol: &str, decimals: u8, contract: Option<String>) -> PublicRecord {
    let private = if network == Network::Solana {
        bs58::encode([1_u8; 32]).into_string()
    } else {
        format!("{:064x}", 1)
    };
    PublicRecord {
        id: "test".into(),
        label: "synthetic".into(),
        address: wv_core::addresses::derive_address(&network, &private).unwrap(),
        asset: Asset {
            network,
            symbol: symbol.into(),
            contract,
            decimals,
        },
    }
}
fn rpc(result: Value) -> Value {
    json!({"jsonrpc":"2.0","id":1,"result":result})
}
#[test]
fn evm_balances_check_chain_and_keep_precision() {
    for (network, chain) in [
        (Network::Ethereum, "0x1"),
        (Network::Base, "0x2105"),
        (Network::Arbitrum, "0xa4b1"),
    ] {
        let (endpoint, job) = mock(vec![rpc(json!(chain)), rpc(json!("0xde0b6b3a7640001"))]);
        let record = record(network.clone(), "ETH", 18, None);
        let balance = fetch(
            &record,
            &Provider {
                network,
                endpoint,
                enabled: true,
                tron_api_key: None,
            },
        )
        .unwrap();
        assert_eq!(balance.amount, "1.000000000000000001");
        job.join().unwrap();
    }
    let (endpoint, job) = mock(vec![rpc(json!("0x1"))]);
    assert!(fetch(
        &record(Network::Base, "ETH", 18, None),
        &Provider {
            network: Network::Base,
            endpoint,
            enabled: true,
            tron_api_key: None
        }
    )
    .is_err());
    job.join().unwrap();
}
#[test]
fn erc20_decimals_and_network_are_validated() {
    let token = "0x1111111111111111111111111111111111111111".to_string();
    let (endpoint, job) = mock(vec![
        rpc(json!("0x1")),
        rpc(json!("0x6")),
        rpc(json!("0x12d687")),
    ]);
    assert_eq!(
        fetch(
            &record(Network::Ethereum, "USDC", 6, Some(token.clone())),
            &Provider {
                network: Network::Ethereum,
                endpoint,
                enabled: true,
                tron_api_key: None
            }
        )
        .unwrap()
        .amount,
        "1.234567"
    );
    job.join().unwrap();
    let (endpoint, job) = mock(vec![rpc(json!("0x1")), rpc(json!("0x12"))]);
    assert!(fetch(
        &record(Network::Ethereum, "USDC", 6, Some(token)),
        &Provider {
            network: Network::Ethereum,
            endpoint,
            enabled: true,
            tron_api_key: None
        }
    )
    .is_err());
    job.join().unwrap();
}
#[test]
fn bitcoin_tron_solana_native_and_token_balances() {
    let (endpoint, job) = mock(vec![
        json!({"chain_stats":{"funded_txo_sum":123456789,"spent_txo_sum":23456789}}),
    ]);
    assert_eq!(
        fetch(
            &record(Network::Bitcoin, "BTC", 8, None),
            &Provider {
                network: Network::Bitcoin,
                endpoint,
                enabled: true,
                tron_api_key: None
            }
        )
        .unwrap()
        .amount,
        "1"
    );
    job.join().unwrap();
    let (endpoint, job) = mock(vec![json!({"balance":1234567})]);
    assert_eq!(
        fetch(
            &record(Network::Tron, "TRX", 6, None),
            &Provider {
                network: Network::Tron,
                endpoint,
                enabled: true,
                tron_api_key: None
            }
        )
        .unwrap()
        .amount,
        "1.234567"
    );
    job.join().unwrap();
    let tron_contract =
        wv_core::addresses::derive_address(&Network::Tron, &format!("{:064x}", 2)).unwrap();
    let (endpoint, job) = mock(vec![
        json!({"result":{"result":true},"constant_result":["12d687"]}),
        json!({"result":{"result":true},"constant_result":["06"]}),
    ]);
    assert_eq!(
        fetch(
            &record(Network::Tron, "USDT", 6, Some(tron_contract)),
            &Provider {
                network: Network::Tron,
                endpoint,
                enabled: true,
                tron_api_key: None
            }
        )
        .unwrap()
        .amount,
        "1.234567"
    );
    job.join().unwrap();
    let (endpoint, job) = mock(vec![rpc(json!({"value":1000000001_u64}))]);
    assert_eq!(
        fetch(
            &record(Network::Solana, "SOL", 9, None),
            &Provider {
                network: Network::Solana,
                endpoint,
                enabled: true,
                tron_api_key: None
            }
        )
        .unwrap()
        .amount,
        "1.000000001"
    );
    job.join().unwrap();
    let mint = bs58::encode([3_u8; 32]).into_string();
    let usdc = record(Network::Solana, "USDC", 6, Some(mint.clone()));
    let account = |amount: &str| {
        json!({"account":{"data":{"parsed":{"info":{
            "mint":mint, "owner":usdc.address, "tokenAmount":{"amount":amount,"decimals":6}
        }}}}})
    };
    let (endpoint, job) = mock(vec![
        rpc(json!({"value":{"decimals":6}})),
        rpc(json!({"value":[account("1000001"),account("2")]})),
    ]);
    assert_eq!(
        fetch(
            &usdc,
            &Provider {
                network: Network::Solana,
                endpoint,
                enabled: true,
                tron_api_key: None
            }
        )
        .unwrap()
        .amount,
        "1.000003"
    );
    job.join().unwrap();
}
#[test]
fn disabled_provider_and_embedded_credentials_are_rejected() {
    let r = record(Network::Ethereum, "ETH", 18, None);
    for (endpoint, enabled) in [
        ("https://example.com", false),
        ("https://name:password@example.com", true),
        ("file:///tmp/data", true),
    ] {
        assert!(fetch(
            &r,
            &Provider {
                network: Network::Ethereum,
                endpoint: endpoint.into(),
                enabled,
                tron_api_key: None
            }
        )
        .is_err());
    }
}

type CapturedRequests = std::sync::Arc<std::sync::Mutex<Vec<String>>>;

fn capture_http(
    responses: Vec<(u16, String, String)>,
) -> (String, CapturedRequests, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = format!("http://{}", listener.local_addr().unwrap());
    let captured = std::sync::Arc::new(std::sync::Mutex::new(Vec::new()));
    let output = captured.clone();
    let job = std::thread::spawn(move || {
        for (status, extra_headers, body) in responses {
            let deadline = std::time::Instant::now() + std::time::Duration::from_secs(10);
            let (mut stream, _) = loop {
                match listener.accept() {
                    Ok(value) => break value,
                    Err(e)
                        if e.kind() == std::io::ErrorKind::WouldBlock
                            && std::time::Instant::now() < deadline =>
                    {
                        std::thread::sleep(std::time::Duration::from_millis(10))
                    }
                    Err(e) => panic!("mock accept failed: {e}"),
                }
            };
            // Accepted sockets inherit nonblocking mode on Windows.
            stream.set_nonblocking(false).unwrap();
            stream
                .set_read_timeout(Some(std::time::Duration::from_secs(5)))
                .unwrap();
            let mut bytes = Vec::new();
            let mut byte = [0];
            while !bytes.ends_with(b"\r\n\r\n") {
                stream.read_exact(&mut byte).unwrap();
                bytes.push(byte[0]);
                assert!(bytes.len() < 16_384);
            }
            let head = String::from_utf8(bytes).unwrap();
            let length = head
                .lines()
                .find_map(|line| {
                    line.to_ascii_lowercase()
                        .strip_prefix("content-length:")
                        .map(|n| n.trim().parse::<usize>().unwrap())
                })
                .unwrap_or(0);
            let mut request_body = vec![0; length];
            stream.read_exact(&mut request_body).unwrap();
            output
                .lock()
                .unwrap()
                .push(head + &String::from_utf8(request_body).unwrap());
            write!(stream, "HTTP/1.1 {status} Test\r\nContent-Length: {}\r\nConnection: close\r\n{extra_headers}\r\n{body}", body.len()).unwrap();
        }
    });
    (endpoint, captured, job)
}

fn json_responses(values: Vec<Value>) -> Vec<(u16, String, String)> {
    values
        .into_iter()
        .map(|value| {
            (
                200,
                "Content-Type: application/json\r\n".into(),
                value.to_string(),
            )
        })
        .collect()
}

#[test]
fn tron_api_key_is_header_only_for_native_and_token_calls() {
    let token = "synthetic-trongrid-token";
    let (endpoint, captured, job) = capture_http(json_responses(vec![
        json!({"balance":1234567}),
        json!({"result":{"result":true},"constant_result":["12d687"]}),
        json!({"constant_result":["06"]}),
    ]));
    let provider = Provider {
        network: Network::Tron,
        endpoint,
        enabled: true,
        tron_api_key: Some(token.into()),
    };
    assert_eq!(
        fetch(&record(Network::Tron, "TRX", 6, None), &provider)
            .unwrap()
            .amount,
        "1.234567"
    );
    let contract =
        wv_core::addresses::derive_address(&Network::Tron, &format!("{:064x}", 2)).unwrap();
    assert_eq!(
        fetch(&record(Network::Tron, "USDT", 6, Some(contract)), &provider)
            .unwrap()
            .amount,
        "1.234567"
    );
    job.join().unwrap();
    let requests = captured.lock().unwrap();
    assert_eq!(requests.len(), 3);
    for request in requests.iter() {
        let (head, body) = request.split_once("\r\n\r\n").unwrap();
        assert!(head
            .to_ascii_lowercase()
            .contains(&format!("tron-pro-api-key: {token}")));
        assert!(!head.lines().next().unwrap().contains(token));
        assert!(!body.contains(token));
    }
}

#[test]
fn invalid_or_misrouted_api_keys_are_rejected_before_network_access() {
    for (network, key) in [
        (Network::Ethereum, "valid-token"),
        (Network::Tron, ""),
        (Network::Tron, "key\r\ninjected: header"),
        (Network::Tron, "key with spaces"),
    ] {
        let provider = Provider {
            network,
            endpoint: "https://example.com".into(),
            enabled: true,
            tron_api_key: Some(key.into()),
        };
        assert!(wv_core::balances::probe(&provider).is_err());
    }
    let legacy: Provider = serde_json::from_value(
        json!({"network":"ethereum","endpoint":"https://example.com","enabled":true}),
    )
    .unwrap();
    assert!(legacy.tron_api_key.is_none());
}

#[test]
fn provider_probe_checks_network_without_sending_wallet_addresses() {
    for (network, response) in [
        (Network::Ethereum, rpc(json!("0x1"))),
        (Network::Base, rpc(json!("0x2105"))),
        (Network::Arbitrum, rpc(json!("0xa4b1"))),
        (
            Network::Solana,
            rpc(json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d")),
        ),
        (
            Network::Tron,
            json!({"block_header":{"raw_data":{"number":123}}}),
        ),
    ] {
        let responses = if network == Network::Tron {
            vec![
                json!({"blockID":"00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc"}),
                response,
            ]
        } else {
            vec![response]
        };
        let (endpoint, captured, job) = capture_http(json_responses(responses));
        let provider = Provider {
            network: network.clone(),
            endpoint,
            enabled: true,
            tron_api_key: None,
        };
        assert!(wv_core::balances::probe(&provider).unwrap()["reachable"]
            .as_bool()
            .unwrap());
        job.join().unwrap();
        let requests = captured.lock().unwrap();
        let body: Value =
            serde_json::from_str(requests[0].split_once("\r\n\r\n").unwrap().1).unwrap();
        if network == Network::Tron {
            assert!(requests
                .iter()
                .all(|request| request.starts_with("POST /wallet/getblock HTTP/1.1")));
            assert_eq!(body, json!({"id_or_num":"0","detail":false}));
            assert_eq!(
                serde_json::from_str::<Value>(requests[1].split_once("\r\n\r\n").unwrap().1)
                    .unwrap(),
                json!({"detail":false})
            );
        } else {
            assert_eq!(body["params"], json!([]));
        }
    }
    let (endpoint, captured, job) = capture_http(vec![(
        200,
        String::new(),
        "000000000019d6689c085ae165831e934ff763ae46a2a6c172b3f1b60a8ce26f".into(),
    )]);
    assert!(wv_core::balances::probe(&Provider {
        network: Network::Bitcoin,
        endpoint,
        enabled: true,
        tron_api_key: None
    })
    .is_ok());
    job.join().unwrap();
    assert!(captured.lock().unwrap()[0].starts_with("GET /block-height/0 "));
    for (network, response) in [
        (Network::Base, rpc(json!("0x1"))),
        (Network::Solana, rpc(json!("wrong-genesis"))),
        (Network::Tron, json!({"Error":"no access"})),
    ] {
        let (endpoint, _, job) = capture_http(json_responses(vec![response]));
        assert!(wv_core::balances::probe(&Provider {
            network,
            endpoint,
            enabled: true,
            tron_api_key: None
        })
        .is_err());
        job.join().unwrap();
    }
}

#[test]
fn provider_auth_errors_rate_limits_and_redirects_keep_credentials_private() {
    for status in [401, 403, 429, 500] {
        let (endpoint, _, job) = capture_http(vec![(
            status,
            String::new(),
            "secret-api-token-should-not-be-returned".into(),
        )]);
        let error = wv_core::balances::probe(&Provider {
            network: Network::Ethereum,
            endpoint: format!("{endpoint}/secret-api-token"),
            enabled: true,
            tron_api_key: None,
        })
        .unwrap_err();
        assert!(!error.to_string().contains("secret-api-token"));
        assert_eq!(
            error.code(),
            match status {
                429 => "RPC_RATE_LIMITED",
                401 | 403 => "RPC_ACCESS_DENIED",
                _ => "RPC_UNAVAILABLE",
            }
        );
        job.join().unwrap();
    }
    let target = TcpListener::bind("127.0.0.1:0").unwrap();
    target.set_nonblocking(true).unwrap();
    let (endpoint, _, job) = capture_http(vec![(
        302,
        format!("Location: http://{}/leak\r\n", target.local_addr().unwrap()),
        "{}".into(),
    )]);
    assert!(wv_core::balances::probe(&Provider {
        network: Network::Tron,
        endpoint,
        enabled: true,
        tron_api_key: Some("synthetic-private-api-key".into())
    })
    .is_err());
    job.join().unwrap();
    assert_eq!(
        target.accept().unwrap_err().kind(),
        std::io::ErrorKind::WouldBlock
    );
}

#[test]
fn explicit_rate_limit_in_a_forbidden_response_is_distinct_from_auth_failure() {
    let (endpoint, _, job) = capture_http(vec![(
        403,
        String::new(),
        json!({"success":false,"error":"The key exceeds the frequency limit","statusCode":429})
            .to_string(),
    )]);
    let error = wv_core::balances::fetch(
        &record(Network::Ethereum, "ETH", 18, None),
        &Provider {
            network: Network::Ethereum,
            endpoint,
            enabled: true,
            tron_api_key: None,
        },
    )
    .unwrap_err()
    .to_string();
    job.join().unwrap();
    assert!(error.contains("429"), "Unexpected sanitized error: {error}");
    assert!(!error.contains("The key"));
}

#[test]
fn local_address_validation_is_read_only_and_checks_all_networks() {
    let temporary = tempfile::tempdir().unwrap();
    let root = temporary.path().join("absent-profile");
    for network in [
        Network::Bitcoin,
        Network::Ethereum,
        Network::Base,
        Network::Arbitrum,
        Network::Solana,
        Network::Monero,
        Network::Tron,
    ] {
        let address = if network == Network::Monero {
            wv_core::monero_keys::derive_address(&wv_core::monero_keys::generate().unwrap())
                .unwrap()
        } else {
            record(network.clone(), "NATIVE", 0, None).address
        };
        for (address, expected) in [
            (address, true),
            ("invalid address".to_string(), false),
            ("x".repeat(201), false),
        ] {
            let result = wv_core::service::execute(
                wv_core::service::Request::ValidateAddress {
                    root: root.clone(),
                    network: network.clone(),
                    address,
                    recipient: false,
                },
                &mut |_| panic!("Public validation must not request authentication"),
            )
            .unwrap();
            assert_eq!(result["valid"], expected);
            assert!(
                !root.exists(),
                "Public validation must not create or lock a profile"
            );
        }
    }
    for (network, address) in [
        (
            Network::Ethereum,
            "0x0000000000000000000000000000000000000000",
        ),
        (Network::Tron, "T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb"),
    ] {
        let result = wv_core::service::execute(
            wv_core::service::Request::ValidateAddress {
                root: root.clone(),
                network,
                address: address.into(),
                recipient: true,
            },
            &mut |_| panic!("Recipient validation must not request authentication"),
        )
        .unwrap();
        assert_eq!(result["valid"], false);
        assert_eq!(result["code"], "RECIPIENT_BURN_ADDRESS");
        assert!(!root.exists());
    }
}
