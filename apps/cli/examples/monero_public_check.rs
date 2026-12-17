//! Read-only public blocks; disposable unfunded synthetic watch, never real wallet keys.
use serde_json::json;
use wv_core::{
    balances::Provider,
    format::{Asset, Network, PublicRecord, SecretRecord},
    monero_pc,
};
fn main() -> Result<(), Box<dyn std::error::Error>> {
    let endpoint = std::env::args()
        .nth(1)
        .unwrap_or("http://127.0.0.1:18089".into());
    let p = Provider {
        network: Network::Monero,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let info = monero_pc::probe(&p)?;
    let tip = info["height"].as_u64().unwrap();
    for height in [0, tip.saturating_sub(2)] {
        let root = tempfile::TempDir::new()?;
        let id = uuid::Uuid::new_v4();
        let raw = wv_core::monero_keys::generate()?;
        let mut key: serde_json::Value = serde_json::from_str(&raw)?;
        key["restore_height"] = json!(height);
        let record = SecretRecord {
            id: id.to_string(),
            label: "Read-only synthetic provider check".into(),
            address: wv_core::monero_keys::derive_address(&raw)?,
            private_key: serde_json::to_string(&key)?,
            asset: Asset {
                network: Network::Monero,
                symbol: "XMR".into(),
                contract: None,
                decimals: 12,
            },
        };
        monero_pc::initialize(root.path(), id, &record, true)?;
        let mut previous = 0;
        let mut completed = false;
        for pass in 0..if height == 0 { 2 } else { 30 } {
            let started = std::time::Instant::now();
            let mut saved = previous;
            let mut first = None;
            let mut events = 0;
            let mut batches = 0;
            let value = monero_pc::scan_with_progress(
                root.path(),
                id,
                &PublicRecord::from(&record),
                &p,
                &mut |e| {
                    events += 1;
                    if e["phase"] == "ready" {
                        first = e["saved_height"].as_u64();
                    }
                    if let Some(h) = e["saved_height"].as_u64() {
                        assert!(h >= saved);
                        saved = h;
                        assert!(e["scan_height"].as_u64().unwrap() >= saved);
                    }
                    if e["phase"] == "saved" {
                        batches += 1;
                    }
                    },
            )?;
            assert_eq!(first, Some(previous));
            assert_eq!(saved, value["scan_height"].as_u64().unwrap());
            assert!(saved > previous || value["scan_complete"] == true);
            if height == 0 {
                assert_eq!(value["balance_complete"], false);
            } else if value["balance_complete"] == true {
                assert_eq!(value["raw"], "0");
            }
            println!(
                "{}",
                json!({"restore_height":height,"pass":pass,"start_height":previous,"saved_height":saved,"chain_height":value["chain_height"],"elapsed_ms":started.elapsed().as_millis(),"progress_events":events,"saved_batches":batches,"rpc_bytes_measured":false,"resume_and_monotonic_progress_checked":true,"balance_complete":value["balance_complete"],"scan_phase":value["scan_phase"],"cache_chain_offset":value["cache_chain_offset"],"real_wallet_keys_used":false})
            );
            previous = saved;
            if completed {
                break;
            }
            if value["balance_complete"] == true {
                completed = true;
            }
        }
    }
    Ok(())
}
