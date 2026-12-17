use serde_json::{json, Value};
use std::{
    io::{Read, Write},
    net::TcpListener,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use wv_core::{
    addresses::derive_address, balances::Provider, format::*, transactions::*, tron_transfer::Plan,
};
const GENESIS: &str = "00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc";
fn now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_millis() as i64
}
fn record(token: bool) -> SecretRecord {
    let key = format!("{:064x}", 1);
    SecretRecord {
        id: "test".into(),
        label: "Synthetic TRON".into(),
        address: derive_address(&Network::Tron, &key).unwrap(),
        asset: Asset {
            network: Network::Tron,
            symbol: if token { "USDT" } else { "TRX" }.into(),
            decimals: 6,
            contract: token
                .then(|| derive_address(&Network::Tron, &format!("{:064x}", 3)).unwrap()),
        },
        private_key: key,
    }
}
fn plan(record: &SecretRecord) -> Plan {
    let timestamp = now();
    Plan {
        from: record.address.clone(),
        to: derive_address(&Network::Tron, &format!("{:064x}", 2)).unwrap(),
        amount: "1000000".into(),
        contract: record.asset.contract.clone(),
        reference_height: "1234".into(),
        reference_hash: "1122334455667788".into(),
        timestamp,
        expiration: timestamp + 600000,
        fee_limit_sun: if record.asset.contract.is_some() {
            10000000
        } else {
            0
        },
        bandwidth_fee_sun: 400000,
        activation_fee_sun: 0,
    }
}
// Verify every HTTP method, path, provider key header and parsed request body.
// Bounded accept avoids a hanging test when the client correctly rejects early.
fn mock(exchanges: Vec<(&'static str, Value, Value)>) -> (String, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = format!("http://{}", listener.local_addr().unwrap());
    let worker = std::thread::spawn(move || {
        for (path, expected, response) in exchanges {
            let end = std::time::Instant::now() + Duration::from_secs(10);
            let mut stream = loop {
                match listener.accept() {
                    Ok((s, _)) => break s,
                    Err(e)
                        if e.kind() == std::io::ErrorKind::WouldBlock
                            && std::time::Instant::now() < end =>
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
            let mut header = Vec::new();
            let mut b = [0];
            while !header.ends_with(b"\r\n\r\n") {
                stream.read_exact(&mut b).unwrap();
                header.push(b[0]);
                assert!(header.len() < 16384);
            }
            let h = String::from_utf8(header).unwrap();
            assert!(h.starts_with(&format!("POST {path} HTTP/1.1")));
            assert!(h.to_lowercase().contains("tron-pro-api-key: synthetic-key"));
            let length = h
                .lines()
                .find_map(|l| {
                    l.to_lowercase()
                        .strip_prefix("content-length:")
                        .map(|n| n.trim().parse::<usize>().unwrap())
                })
                .unwrap();
            let mut body = vec![0; length];
            stream.read_exact(&mut body).unwrap();
            let body: Value = serde_json::from_slice(&body).unwrap();
            for (key, value) in expected.as_object().unwrap() {
                assert_eq!(&body[key], value, "{path} field {key}");
            }
            assert!(
                !String::from_utf8_lossy(&serde_json::to_vec(&body).unwrap())
                    .contains("private_key")
            );
            let text = response.to_string();
            write!(stream,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: {}\r\n\r\n{}",text.len(),text).unwrap();
        }
    });
    (endpoint, worker)
}
fn provider(endpoint: String) -> Provider {
    Provider {
        network: Network::Tron,
        endpoint,
        enabled: true,
        tron_api_key: Some("synthetic-key".into()),
    }
}
#[test]
fn narrow_tron_signer_rejects_any_payload_mutation_and_expired_transactions() {
    for token in [false, true] {
        let secret = record(token);
        let public = PublicRecord::from(&secret);
        let p = TransferPlan::Tron {
            transfer: plan(&secret),
        };
        let signed = sign(&p, &secret).unwrap();
        verify(&signed, &public).unwrap();
        assert_eq!(signed.signature.len(), 130);
        assert_eq!(signed.txid.len(), 64);
        let mut changed = signed.clone();
        if let TransferPlan::Tron { transfer } = &mut changed.plan {
            transfer.amount = "2".into();
        }
        assert!(verify(&changed, &public).is_err());
        let mut changed = signed.clone();
        changed.raw.push_str("1a00");
        assert!(verify(&changed, &public).is_err());
        let mut changed = signed.clone();
        changed.signature.replace_range(128.., "02");
        assert!(verify(&changed, &public).is_err());
        let mut expired = plan(&secret);
        expired.timestamp = now() - 700000;
        expired.expiration = expired.timestamp + 600000;
        assert!(sign(&TransferPlan::Tron { transfer: expired }, &secret).is_err());
        let mut p = json!(p);
        p["transfer"]["data"] = json!("095ea7b3");
        assert!(serde_json::from_value::<TransferPlan>(p).is_err());
    }
}
#[test]
fn offline_tron_package_preserves_bytes_and_checks_sender_signature_and_expiry() {
    use wv_core::offline_transfer::{Package, Payment};
    for token in [false, true] {
        let secret = record(token);
        let public = PublicRecord::from(&secret);
        let p = TransferPlan::Tron {
            transfer: plan(&secret),
        };
        let unsigned = Package::unsigned(p.clone());
        let read: Package =
            serde_json::from_slice(&serde_json::to_vec(&unsigned).unwrap()).unwrap();
        assert_eq!(
            read.inspect(&public).unwrap()["summary"]["symbol"],
            public.asset.symbol
        );
        let signature = sign(&p, &secret).unwrap();
        let signed = Package {
            payment: Payment::Signed {
                signed: signature.clone(),
            },
            ..unsigned.clone()
        };
        assert_eq!(
            signed.inspect(&public).unwrap()["signed"]["raw"],
            signature.raw
        );
        let mut changed = signature.clone();
        changed.raw.push_str("00");
        assert!(Package {
            payment: Payment::Signed { signed: changed },
            ..unsigned.clone()
        }
        .inspect(&public)
        .is_err());
        let mut foreign = public.clone();
        foreign.address = plan(&secret).to;
        assert!(read.inspect(&foreign).is_err());
        let mut expired = plan(&secret);
        expired.timestamp = now() - 700_000;
        expired.expiration = expired.timestamp + 600_000;
        assert!(Package::unsigned(TransferPlan::Tron { transfer: expired })
            .inspect(&public)
            .is_err());
    }
}
#[test]
fn tron_current_validation_checks_tapos_permission_and_fee_increase() {
    for case in 0..4 {
        let secret = record(false);
        let public = PublicRecord::from(&secret);
        let p = plan(&secret);
        let height = 90_000_001u64;
        let candidate = (height & !0xffff) | 0x1234;
        let id = format!(
            "{candidate:016x}{}{}",
            if case == 1 {
                "aabbccddeeff0099"
            } else {
                "1122334455667788"
            },
            "00".repeat(16)
        );
        let mut exchanges = vec![
            (
                "/wallet/getblock",
                json!({"detail":false}),
                json!({"block_header":{"raw_data":{"number":height}}}),
            ),
            (
                "/wallet/getblock",
                json!({"id_or_num":candidate.to_string(),"detail":false}),
                json!({"blockID":id}),
            ),
        ];
        if case != 1 {
            let account = if case == 2 {
                json!({"address":secret.address,"balance":10_000_000_000u64,"owner_permission":{"threshold":2,"keys":[{"address":secret.address,"weight":1}]}})
            } else {
                json!({"address":secret.address,"balance":10_000_000_000u64})
            };
            exchanges.extend([
                ("/walletsolidity/getblock",json!({"detail":false}),json!({"blockID":"00000000055d4a81112233445566778800000000000000000000000000000000","block_header":{"raw_data":{"number":height,"timestamp":now()-30_000}}})),
                ("/wallet/getchainparameters",json!({}),json!({"chainParameter":[{"key":"getTransactionFee","value":if case==3{10_000}else{1000}}]})),
                ("/wallet/getaccount",json!({"address":secret.address,"visible":true}),account),
            ]);
            if case != 2 {
                exchanges.push((
                    "/wallet/getaccount",
                    json!({"address":p.to,"visible":true}),
                    json!({"address":p.to}),
                ));
            }
        }
        let (url, worker) = mock(exchanges);
        let original = p.clone();
        assert_eq!(
            wv_core::tron_transfer::validate_current(&p, &public, &provider(url)).is_ok(),
            case == 0
        );
        assert_eq!(
            p, original,
            "freshness checking must not alter approved bytes"
        );
        worker.join().unwrap();
    }
}
#[test]
fn tron_native_prepare_broadcast_and_solidified_receipt_with_mock_provider() {
    let secret = record(false);
    let public = PublicRecord::from(&secret);
    let target = plan(&secret).to;
    let (url, worker) = mock(vec![
        (
            "/wallet/getblock",
            json!({"id_or_num":"0","detail":false}),
            json!({"blockID":GENESIS}),
        ),
        (
            "/wallet/getblock",
            json!({"detail":false}),
            json!({"block_header":{"raw_data":{"number":90000001}}}),
        ),
        (
            "/walletsolidity/getblock",
            json!({"detail":false}),
            json!({"blockID":"00000000055d4a81112233445566778800000000000000000000000000000000","block_header":{"raw_data":{"number":90000001,"timestamp":now()-30000}}}),
        ),
        (
            "/wallet/getchainparameters",
            json!({}),
            json!({"chainParameter":[{"key":"getTransactionFee","value":1000},{"key":"getCreateNewAccountFeeInSystemContract","value":1000000},{"key":"getCreateAccountFee","value":100000}]}),
        ),
        (
            "/wallet/getaccount",
            json!({"address":secret.address,"visible":true}),
            json!({"address":secret.address,"balance":10000000}),
        ),
        (
            "/wallet/getaccount",
            json!({"address":target,"visible":true}),
            json!({}),
        ),
    ]);
    let p = prepare(&public, &provider(url), target, "1").unwrap();
    worker.join().unwrap();
    let TransferPlan::Tron { transfer } = &p else {
        panic!()
    };
    assert_eq!(transfer.activation_fee_sun, 1000000);
    assert_eq!(transfer.bandwidth_fee_sun, 100000);
    assert_eq!(p.summary(&public).unwrap()["fee"], "1.1");
    let signed = sign(&p, &secret).unwrap();
    let (url, worker) = mock(vec![
        (
            "/wallet/getblock",
            json!({"id_or_num":"0","detail":false}),
            json!({"blockID":GENESIS}),
        ),
        (
            "/wallet/getblock",
            json!({"detail":false}),
            json!({"block_header":{"raw_data":{"number":90000001}}}),
        ),
        (
            "/wallet/broadcasthex",
            json!({"transaction":signed.raw}),
            json!({"result":true,"txid":signed.txid}),
        ),
    ]);
    assert_eq!(
        broadcast(&signed, &public, &provider(url)).unwrap()["confirmed"],
        false
    );
    worker.join().unwrap();
    let root = tempfile::tempdir().unwrap();
    let e = wv_core::transfer_journal::before(
        root.path(),
        uuid::Uuid::new_v4(),
        &public,
        &signed,
        None,
    )
    .unwrap();
    let (url, worker) = mock(vec![
        (
            "/wallet/getblock",
            json!({"id_or_num":"0","detail":false}),
            json!({"blockID":GENESIS}),
        ),
        (
            "/wallet/getblock",
            json!({"detail":false}),
            json!({"block_header":{"raw_data":{"number":90000001}}}),
        ),
        (
            "/walletsolidity/gettransactioninfobyid",
            json!({"value":signed.txid}),
            json!({"id":signed.txid,"blockNumber":90000000,"receipt":{}}),
        ),
    ]);
    let status = wv_core::transfer_journal::refresh(root.path(), e.id, &provider(url)).unwrap();
    assert_eq!(status["entry"]["state"], "solidified_success");
    assert_eq!(status["independently_verified"], false);
    worker.join().unwrap();
    assert_eq!(
        wv_core::transfer_journal::list(root.path()).unwrap()[0].state,
        "solidified_success"
    );
}

#[test]
fn trc20_simulation_false_and_wrong_chain_are_rejected() {
    let secret = record(true);
    let public = PublicRecord::from(&secret);
    let target = plan(&secret).to;
    for success in [true, false] {
        let (url, worker) = mock(vec![
            (
                "/wallet/getblock",
                json!({"id_or_num":"0","detail":false}),
                json!({"blockID":GENESIS}),
            ),
            (
                "/wallet/getblock",
                json!({"detail":false}),
                json!({"block_header":{"raw_data":{"number":90000001}}}),
            ),
            (
                "/walletsolidity/getblock",
                json!({"detail":false}),
                json!({"blockID":"00000000055d4a81112233445566778800000000000000000000000000000000","block_header":{"raw_data":{"number":90000001,"timestamp":now()-30000}}}),
            ),
            (
                "/wallet/getchainparameters",
                json!({}),
                json!({"chainParameter":[{"key":"getTransactionFee","value":1000},{"key":"getEnergyFee","value":100}]}),
            ),
            (
                "/wallet/getaccount",
                json!({"address":secret.address}),
                json!({"address":secret.address,"balance":100000000}),
            ),
            (
                "/wallet/getaccount",
                json!({"address":target}),
                json!({"address":target}),
            ),
            (
                "/wallet/triggerconstantcontract",
                json!({"function_selector":"balanceOf(address)"}),
                json!({"result":{"result":true},"constant_result":[format!("{:064x}",10000000)]}),
            ),
            (
                "/wallet/triggerconstantcontract",
                json!({"function_selector":"decimals()"}),
                json!({"result":{"result":true},"constant_result":[format!("{:064x}",6)]}),
            ),
            (
                "/wallet/triggerconstantcontract",
                json!({"function_selector":"transfer(address,uint256)","contract_address":secret.asset.contract}),
                json!({"result":{"result":true},"energy_used":65000,"constant_result":[format!("{:064x}",u8::from(success))],"transaction":{"ret":[{"ret":"SUCCESS"}]}}),
            ),
        ]);
        let result = prepare(&public, &provider(url), target.clone(), "1");
        if success {
            let p = result.unwrap();
            let TransferPlan::Tron { transfer } = &p else {
                panic!()
            };
            assert_eq!(transfer.fee_limit_sun, 9750000);
            assert_eq!(transfer.activation_fee_sun, 0);
            let signed = sign(&p, &secret).unwrap();
            verify(&signed, &public).unwrap();
        } else {
            assert!(result.is_err());
        }
        worker.join().unwrap();
    }
    let (url, worker) = mock(vec![(
        "/wallet/getblock",
        json!({"id_or_num":"0","detail":false}),
        json!({"blockID":"shasta-wrong-genesis"}),
    )]);
    assert!(prepare(&public, &provider(url), target, "1").is_err());
    worker.join().unwrap();
}

#[test]
fn native_max_uses_small_headers_and_reserves_bandwidth_for_the_larger_amount() {
    let secret = record(false);
    let public = PublicRecord::from(&secret);
    let target = plan(&secret).to;
    let prepare_amount = |amount: &str| {
        let (url, worker) = mock(vec![
            (
                "/wallet/getblock",
                json!({"id_or_num":"0","detail":false}),
                json!({"blockID":GENESIS}),
            ),
            (
                "/wallet/getblock",
                json!({"detail":false}),
                json!({"block_header":{"raw_data":{"number":90000001}}}),
            ),
            (
                "/walletsolidity/getblock",
                json!({"detail":false}),
                json!({"blockID":"00000000055d4a81112233445566778800000000000000000000000000000000","block_header":{"raw_data":{"number":90000001,"timestamp":now()-30000}}}),
            ),
            (
                "/wallet/getchainparameters",
                json!({}),
                json!({"chainParameter":[{"key":"getTransactionFee","value":1000}]}),
            ),
            (
                "/wallet/getaccount",
                json!({"address":secret.address,"visible":true}),
                json!({"address":secret.address,"balance":5_000_008}),
            ),
            (
                "/wallet/getaccount",
                json!({"address":target,"visible":true}),
                json!({"address":target}),
            ),
        ]);
        let plan = prepare(&public, &provider(url), target.clone(), amount).unwrap();
        worker.join().unwrap();
        let TransferPlan::Tron { transfer } = plan else {
            panic!("Expected a TRX plan")
        };
        transfer
    };
    let quote = prepare_amount("1");
    let maximum = 5_000_008 - quote.bandwidth_fee_sun;
    let max_text = format!("{}.{:06}", maximum / 1_000_000, maximum % 1_000_000);
    let max_plan = prepare_amount(&max_text);
    assert_eq!(max_plan.amount, maximum.to_string());
    assert_eq!(max_plan.bandwidth_fee_sun, quote.bandwidth_fee_sun);
}

#[test]
fn oversized_tron_provider_response_has_a_safe_error_code() {
    let secret = record(false);
    let public = PublicRecord::from(&secret);
    let (url, worker) = mock(vec![(
        "/wallet/getblock",
        json!({"id_or_num":"0","detail":false}),
        json!({"unused":"0".repeat(512 * 1024)}),
    )]);
    let error = prepare(&public, &provider(url), plan(&secret).to, "1").unwrap_err();
    assert_eq!(error.code(), "RPC_RESPONSE_TOO_LARGE");
    worker.join().unwrap();
}
