//! Disposable public-chain integration check: native wallet2 never creates a
//! local profile/cache/key/ringdb file while the SFTP profile is held in RAM.
use serde_json::json;
use wv_core::{
    balances::Provider,
    format::{Asset, Network, PublicRecord, SecretRecord},
    monero_pc, profile_fs,
};
fn main() -> Result<(), Box<dyn std::error::Error>> {
    let endpoint = std::env::args()
        .nth(1)
        .unwrap_or("http://127.0.0.1:18089".into());
    let provider = Provider {
        network: Network::Monero,
        endpoint,
        enabled: true,
        tron_api_key: None,
    };
    let tip = monero_pc::probe(&provider)?["height"].as_u64().unwrap();
    let owner = tempfile::TempDir::new()?;
    let cwd = std::env::current_dir()?;
    let root = owner.path().join("ram-profile-must-not-exist");
    std::env::set_current_dir(owner.path())?;
    profile_fs::activate(&root, profile_fs::Snapshot::default())?;
    let id = uuid::Uuid::new_v4();
    let raw = wv_core::monero_keys::generate()?;
    let mut key: serde_json::Value = serde_json::from_str(&raw)?;
    key["restore_height"] = json!(tip.saturating_sub(2));
    let record = SecretRecord {
        id: id.to_string(),
        label: "Disposable RAM scan check".into(),
        address: wv_core::monero_keys::derive_address(&raw)?,
        private_key: serde_json::to_string(&key)?,
        asset: Asset {
            network: Network::Monero,
            symbol: "XMR".into(),
            contract: None,
            decimals: 12,
        },
    };
    monero_pc::initialize(&root, id, &record, true)?;
    let mut previous = 0;
    for pass in 0..2 {
        let result = monero_pc::scan(&root, id, &PublicRecord::from(&record), &provider)?;
        assert!(result["scan_height"].as_u64().unwrap() >= previous);
        assert_eq!(result["engine"], "official-monero-wallet2");
        assert_eq!(result["scan_complete"], true);
        previous = result["scan_height"].as_u64().unwrap();
        assert!(!root.exists());
        assert_eq!(std::fs::read_dir(owner.path())?.count(), 0);
        let snapshot = profile_fs::snapshot();
        assert!(!snapshot.files.is_empty());
        profile_fs::clear();
        profile_fs::activate(&root, snapshot)?;
        println!(
            "{}",
            json!({"pass":pass,"saved_height":previous,"ram_snapshot_resume":true,"profile_directory_created":false,"local_key_cache_ringdb_log_files":0,"real_wallet_keys_used":false})
        );
    }
    profile_fs::clear();
    std::env::set_current_dir(cwd)?;
    Ok(())
}
