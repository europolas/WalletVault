//! Creates only deterministic, publicly known synthetic keys for UI tests. Never use these addresses for funds.
use uuid::Uuid;
use wv_core::{
    crypto::*,
    format::*,
    manual_channel::*,
    storage::{atomic_create, bounded_read, Store},
};
fn main() -> wv_core::Result<()> {
    let path = std::env::args()
        .nth(1)
        .expect("provide an isolated fixture output directory");
    let store = Store::new(std::path::Path::new(&path))?;
    if !store.list()?.is_empty() {
        return Err(wv_core::Error::Invalid(
            "UI fixture requires an empty isolated test directory",
        ));
    }
    let root = std::path::Path::new(&path);
    let pair = PairSession::start(root)?;
    let (phone, response) = phone_pair(
        &serde_json::to_string(&pair.challenge)?,
        "72645183",
        wv_core::phone::initialize("72645183")?,
    )?;
    let pending = pair.finish(root, &response)?;
    let confirm = DesktopSession::start(
        root,
        &Approval::ConfirmPair {
            comparison_code: pending["comparison_code"].as_str().unwrap().into(),
        },
    )?;
    PhoneSession::open(&serde_json::to_string(&confirm.packet)?, phone)?.prepare("72645183")?;
    atomic_create(
        &root.join("phone.pairing"),
        &bounded_read(&root.join("pair.pending"), 4096)?,
    )?;
    std::fs::remove_file(root.join("pair.pending"))?;
    let wallet_personal = Uuid::new_v4();
    let wallet_reserve = Uuid::new_v4();
    for (index, network) in [
        Network::Bitcoin,
        Network::Ethereum,
        Network::Solana,
        Network::Tron,
        Network::Base,
        Network::Arbitrum,
    ]
    .into_iter()
    .enumerate()
    {
        let (symbol, decimals) = match network {
            Network::Bitcoin => ("BTC", 8),
            Network::Solana => ("SOL", 9),
            Network::Tron => ("TRX", 6),
            Network::Arbitrum => ("USDC", 6),
            _ => ("ETH", 18),
        };
        let private = if network == Network::Solana {
            bs58::encode([1_u8; 32]).into_string()
        } else {
            format!("{:064x}", 1)
        };
        let record = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "Pagrindinis".into(),
            address: wv_core::addresses::derive_address(&network, &private)?,
            private_key: private,
            asset: Asset {
                network: network.clone(),
                symbol: symbol.into(),
                contract: if network == Network::Arbitrum {
                    Some("0x1111111111111111111111111111111111111111".into())
                } else {
                    None
                },
                decimals,
            },
        };
        let metadata = Metadata {
            name: if index < 3 { "Asmeninė" } else { "Rezervas" }.into(),
            records: vec![PublicRecord::from(&record)],
        };
        let wallet = if index < 3 {
            wallet_personal
        } else {
            wallet_reserve
        };
        let id = Uuid::new_v4();
        let header = OuterHeader {
            credential_id: None,
            phone_only: false,
            magic: "WalletVault".into(),
            version: 1,
            vault_id: id,
            wallet_id: wallet,
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: String::new(),
            metadata,
        };
        let inner = make_inner_for_header(&header, &[record], "Public synthetic password!")?;
        let file = seal_outer(header, &inner, &[17; 32])?;
        store.insert(&file)?;
    }
    println!("Synthetic fixtures only: 6 encrypted records; no real private keys.");
    Ok(())
}
