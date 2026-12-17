use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    net::TcpListener,
};
use wv_core::{
    balances::Provider,
    format::{Asset, Network, PublicRecord},
};
fn mock(responses: Vec<Value>) -> (String, std::thread::JoinHandle<Vec<Value>>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = format!("http://{}", listener.local_addr().unwrap());
    let job = std::thread::spawn(move || {
        let mut requests = vec![];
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
            if !body.is_empty() {
                requests.push(serde_json::from_slice(&body).unwrap());
            }
            let body = serde_json::to_string(&response).unwrap();
            write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",body.len(),body).unwrap();
        }
        requests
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
fn solana_history_includes_received_failed_and_missing_detail_without_invented_balance() {
    let record = record(Network::Solana, "SOL", 9, None);
    let signature = bs58::encode([7u8; 64]).into_string();
    let failed = bs58::encode([8u8; 64]).into_string();
    let pending = bs58::encode([10u8; 64]).into_string();
    let (endpoint, job) = mock(vec![
        rpc(json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d")),
        rpc(json!([
        {"signature":signature,"slot":4,"err":null,"blockTime":1,"confirmationStatus":"finalized"},
        {"signature":failed,"slot":5,"err":{"InstructionError":[]},"blockTime":2,"confirmationStatus":"confirmed"},
        {"signature":pending,"slot":6,"err":null,"blockTime":3,"confirmationStatus":"confirmed"}
        ])),
        rpc(
            json!({"transaction":{"message":{"accountKeys":[{"pubkey":"other"},{"pubkey":record.address}]}},"meta":{"preBalances":[1,1000],"postBalances":[1,2000],"fee":5000}}),
        ),
        rpc(
            json!({"transaction":{"message":{"accountKeys":[{"pubkey":record.address}]}},"meta":{"preBalances":[10000],"postBalances":[5000],"fee":5000}}),
        ),
        rpc(Value::Null),
    ]);
    let provider = Provider {
        network: Network::Solana,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    job.join().unwrap();
    assert_eq!(result["entries"][0]["direction"], "Received");
    assert_eq!(result["entries"][0]["amount"], "0.000001");
    assert_eq!(result["entries"][1]["state"], "Failed");
    assert_eq!(result["entries"][2]["amount"], "—");
    assert!(result["next"].is_null());
}
#[test]
fn unsafe_history_cursor_is_rejected_before_network() {
    let record = record(Network::Bitcoin, "BTC", 8, None);
    let provider = Provider {
        network: Network::Bitcoin,
        endpoint: "http://127.0.0.1:1".into(),
        enabled: true,
        tron_api_key: None,
    };
    assert!(wv_core::public_history::fetch(&record, &provider, Some("../../other")).is_err());
}

#[test]
fn spl_incoming_history_queries_token_account_not_only_owner() {
    let mint = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";
    let record = record(Network::Solana, "USDC", 6, Some(mint.into()));
    let ata = wv_core::solana_token::associated(&record.address, mint).unwrap();
    let signature = bs58::encode([9u8; 64]).into_string();
    let (endpoint, job) = mock(vec![
        rpc(json!("5eykt4UsFv8P8NJdTREpY1vzqKqZKvdpKuc147dw2N9d")),
        rpc(json!({"value":[]})),
        rpc(
            json!([{"signature":signature,"err":null,"blockTime":10,"confirmationStatus":"finalized"}]),
        ),
        rpc(
            json!({"transaction":{"message":{"accountKeys":[{"pubkey":ata}]}},"meta":{"preTokenBalances":[],"postTokenBalances":[{"owner":record.address,"mint":mint,"uiTokenAmount":{"amount":"1250000"}}]}}),
        ),
    ]);
    let p = Provider {
        network: Network::Solana,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &p, None).unwrap();
    let requests = job.join().unwrap();
    assert_eq!(requests[2]["params"][0], ata);
    assert_eq!(result["entries"][0]["amount"], "1.25");
    assert_eq!(result["entries"][0]["direction"], "Received");
}

#[test]
fn erc20_history_sums_multiple_logs_in_one_transaction() {
    let record = record(
        Network::Ethereum,
        "USDC",
        6,
        Some("0xa0b86991c6218b36c1d19d4a2e9eb0ce3606eb48".into()),
    );
    let hash = format!("0x{}", "12".repeat(32));
    let event = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    let owner = format!(
        "0x{:0>64}",
        record.address.trim_start_matches("0x").to_lowercase()
    );
    let zero = format!("0x{}", "0".repeat(64));
    let (endpoint, job) = mock(vec![
        rpc(json!("0x1")),
        rpc(json!("0x1000")),
        rpc(json!([])),
        rpc(json!([
            {"address":record.asset.contract,"topics":[event,zero,owner],"logIndex":"0x0","transactionHash":hash,"data":"0xf4240","removed":false},
            {"address":record.asset.contract,"topics":[event,zero,owner],"logIndex":"0x1","transactionHash":hash,"data":"0x1e8480","removed":false}
        ])),
    ]);
    let provider = Provider {
        network: Network::Ethereum,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    job.join().unwrap();
    assert_eq!(result["entries"].as_array().unwrap().len(), 1);
    assert_eq!(result["entries"][0]["amount"], "3");
    assert_eq!(result["entries"][0]["direction"], "Received");
}

#[test]
fn erc20_rejects_wrong_events_assets_accounts_and_deduplicates_self_transfers() {
    let record = record(
        Network::Ethereum,
        "USDC",
        6,
        Some("0xa0b86991c6218b36c1d19d4a2e9eb0ce3606eb48".into()),
    );
    let event = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    let owner = format!(
        "0x{:0>64}",
        record.address.trim_start_matches("0x").to_lowercase()
    );
    let other = format!("0x{}", "0".repeat(64));
    let own = json!({"address":record.asset.contract,"topics":[event,owner,owner],"logIndex":"0x0","transactionHash":format!("0x{}","ab".repeat(32)),"data":"0xf4240","removed":false});
    let mut wrong_event = own.clone();
    wrong_event["topics"][0] = json!(other);
    let mut wrong_asset = own.clone();
    wrong_asset["address"] = json!("0x0000000000000000000000000000000000000001");
    let mut unrelated = own.clone();
    unrelated["topics"][1] = json!(other);
    unrelated["topics"][2] = json!(other);
    let (endpoint, job) = mock(vec![
        rpc(json!("0x1")),
        rpc(json!("0x1000")),
        rpc(json!([own, wrong_event, wrong_asset, unrelated])),
        rpc(json!([own])),
    ]);
    let provider = Provider {
        network: Network::Ethereum,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    job.join().unwrap();
    let rows = result["entries"].as_array().unwrap();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0]["direction"], "Self / activity");
    assert_eq!(rows[0]["amount"], "1");
}

fn tron_identity_responses(history: Value) -> Vec<Value> {
    vec![
        json!({"blockID":"00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc"}),
        json!({"block_header":{"raw_data":{"number":1234}}}),
        history,
    ]
}
#[test]
fn trc20_history_does_not_count_approvals_other_assets_nfts_or_unrelated_accounts_as_payments() {
    let contract = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";
    let record = record(Network::Tron, "USDT", 6, Some(contract.into()));
    let other = wv_core::addresses::derive_address(&Network::Tron, &format!("{:064x}", 2)).unwrap();
    let transfer = json!({"transaction_id":"a".repeat(64),"type":"Transfer","token_info":{"address":contract,"decimals":6},"from":other,"to":record.address,"value":"1250000","block_timestamp":1700000000000u64});
    let mut approval = transfer.clone();
    approval["type"] = json!("Approval");
    let mut another = transfer.clone();
    another["token_info"]["address"] = json!(other);
    let mut nft = transfer.clone();
    nft["token_info"]["decimals"] = json!(0);
    let mut unrelated = transfer.clone();
    unrelated["to"] = json!(other);
    let mut own = transfer.clone();
    own["transaction_id"] = json!("b".repeat(64));
    own["from"] = json!(record.address);
    let (endpoint, job) = mock(tron_identity_responses(
        json!({"data":[approval,another,nft,unrelated,own,transfer]}),
    ));
    let provider = Provider {
        network: Network::Tron,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    job.join().unwrap();
    let entries = result["entries"].as_array().unwrap();
    assert_eq!(entries.len(), 2);
    assert_eq!(entries[0]["direction"], "Self / activity");
    assert_eq!(entries[1]["direction"], "Received");
    assert_eq!(entries[1]["amount"], "1.25");
    assert_eq!(entries[1]["sender"], other);
}
#[test]
fn trx_history_verifies_actual_sender_and_recipient_even_if_provider_filter_is_wrong() {
    let record = record(Network::Tron, "TRX", 6, None);
    let other = wv_core::addresses::derive_address(&Network::Tron, &format!("{:064x}", 2)).unwrap();
    let owner = hex::encode(
        bs58::decode(&record.address)
            .with_check(None)
            .into_vec()
            .unwrap(),
    );
    let unrelated = hex::encode(bs58::decode(&other).with_check(None).into_vec().unwrap());
    let tx = |from: &str, to: &str| json!({"txID":"c".repeat(64),"ret":[{"contractRet":"SUCCESS"}],"blockNumber":123,"raw_data":{"contract":[{"type":"TransferContract","parameter":{"value":{"owner_address":from,"to_address":to,"amount":1}}}]}});
    let (endpoint, job) = mock(tron_identity_responses(
        json!({"data":[tx(&unrelated,&unrelated),tx(&owner,&owner),tx(&unrelated,&owner)]}),
    ));
    let provider = Provider {
        network: Network::Tron,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    job.join().unwrap();
    let entries = result["entries"].as_array().unwrap();
    assert_eq!(entries.len(), 2);
    assert_eq!(entries[0]["direction"], "Self / activity");
    assert_eq!(entries[1]["direction"], "Received");
    assert_eq!(entries[1]["sender"], other);
    assert_eq!(entries[1]["amount"], "0.000001");
}

#[test]
fn erc20_history_halves_on_large_http_bodies_and_provider_result_limits() {
    let contract = "0xa0b86991c6218b36c1d19d4a2e9eb0ce3606eb48";
    let record = record(Network::Ethereum, "USDC", 6, Some(contract.into()));
    let event = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    let owner = format!(
        "0x{:0>64}",
        record.address.trim_start_matches("0x").to_lowercase()
    );
    let transfer = |height: &str, hash: char| {
        json!({
            "address":contract,"topics":[event,owner,owner],"logIndex":"0x0",
            "transactionHash":format!("0x{}",hash.to_string().repeat(64)),
            "blockNumber":height,"data":"0xf4240","removed":false
        })
    };
    let large = rpc(json!("x".repeat(512 * 1024)));
    let range = json!({"jsonrpc":"2.0","id":1,"error":{
        "code":-32005,"message":"query returned more than 10000 results"
    }});
    // 8 blocks reduce to 4, then 2. Each completed range is queried twice.
    let newer = transfer("0x7", 'a');
    let older = transfer("0x3", 'b');
    let (endpoint, job) = mock(vec![
        rpc(json!("0x1")),
        rpc(json!("0x7")),
        large,
        rpc(json!([])),
        range,
        rpc(json!([newer])),
        rpc(json!([newer])),
        rpc(json!([])),
        rpc(json!([])),
        rpc(json!([older])),
        rpc(json!([older])),
        rpc(json!([])),
        rpc(json!([])),
    ]);
    let provider = Provider {
        network: Network::Ethereum,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    let requests = job.join().unwrap();
    let ranges: Vec<_> = requests[2..]
        .iter()
        .map(|request| {
            assert_eq!(request["method"], "eth_getLogs");
            let p = &request["params"][0];
            (
                p["fromBlock"].as_str().unwrap(),
                p["toBlock"].as_str().unwrap(),
            )
        })
        .collect();
    assert_eq!(
        ranges,
        vec![
            ("0x0", "0x7"),
            ("0x4", "0x7"),
            ("0x4", "0x7"),
            ("0x6", "0x7"),
            ("0x6", "0x7"),
            ("0x4", "0x5"),
            ("0x4", "0x5"),
            ("0x2", "0x3"),
            ("0x2", "0x3"),
            ("0x0", "0x1"),
            ("0x0", "0x1")
        ]
    );
    assert_eq!(result["entries"].as_array().unwrap().len(), 2);
    assert_eq!(result["entries"][0]["amount"], "1");
    assert_eq!(result["history_limited"], false);
    assert!(result["next"].is_null());
}

#[test]
fn erc20_partial_page_keeps_the_first_unread_block_as_continuation() {
    let contract = "0xa0b86991c6218b36c1d19d4a2e9eb0ce3606eb48";
    let record = record(Network::Ethereum, "USDC", 6, Some(contract.into()));
    let range = json!({"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"maximum block range exceeded"}});
    let (endpoint, job) = mock(vec![
        rpc(json!("0x1")),
        rpc(json!("0x3")),
        range.clone(),
        rpc(json!([])),
        rpc(json!([])),
        range.clone(),
        range.clone(),
        rpc(json!("0x1")),
        rpc(json!("0x3")),
        range,
    ]);
    let provider = Provider {
        network: Network::Ethereum,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let result = wv_core::public_history::fetch(&record, &provider, None).unwrap();
    assert_eq!(result["history_limited"], true);
    assert_eq!(result["next"], "1");
    let error = wv_core::public_history::fetch(&record, &provider, Some("0")).unwrap_err();
    assert_eq!(error.code(), "EVM_HISTORY_LIMITED");
    let requests = job.join().unwrap();
    assert_eq!(requests[6]["params"][0]["fromBlock"], "0x1");
    assert_eq!(requests[6]["params"][0]["toBlock"], "0x1");
    assert_eq!(requests[9]["params"][0]["toBlock"], "0x0");
}
