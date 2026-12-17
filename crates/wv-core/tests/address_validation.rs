use wv_core::{
    address_book::Recipient,
    addresses::{derive_address, validate_address},
    format::{Asset, Network, PublicRecord},
    transactions::TransferPlan,
};

#[test]
fn mixed_case_checksum_policy_is_shared_by_preview_recipient_and_payment_plan() {
    for network in [Network::Ethereum, Network::Base, Network::Arbitrum] {
        let asset = Asset {
            network: network.clone(),
            symbol: "ETH".into(),
            contract: None,
            decimals: 18,
        };
        let from = derive_address(&network, &format!("{:064x}", 1)).unwrap();
        for (address, valid) in [
            ("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAed", true),
            ("0x5aAeb6053F3E94C9b9A09f33669435E7Ef1BeAED", false),
            ("0x5aaeb6053f3e94c9b9a09f33669435e7ef1beaed", true),
            ("0x5AAEB6053F3E94C9B9A09F33669435E7EF1BEAED", true),
            ("not-an-address", false),
        ] {
            assert_eq!(validate_address(&network, address).is_ok(), valid);
            assert_eq!(
                Recipient {
                    name: "Synthetic recipient".into(),
                    asset: asset.clone(),
                    address: address.into()
                }
                .validate()
                .is_ok(),
                valid
            );
            let record = PublicRecord {
                id: uuid::Uuid::new_v4().to_string(),
                label: "ETH".into(),
                asset: asset.clone(),
                address: from.clone(),
            };
            let plan = TransferPlan::Evm {
                network: network.clone(),
                from: from.clone(),
                to: address.into(),
                amount: "1".into(),
                contract: None,
                nonce: 0,
                gas_limit: 21000,
                gas_price: "1".into(),
            };
            assert_eq!(plan.validate(&record).is_ok(), valid);
        }
    }
}

#[test]
fn common_validator_keeps_mainnet_and_other_network_checks() {
    for network in [Network::Bitcoin, Network::Solana, Network::Tron] {
        let key = if network == Network::Solana {
            bs58::encode([1; 32]).into_string()
        } else {
            format!("{:064x}", 1)
        };
        let address = derive_address(&network, &key).unwrap();
        assert!(validate_address(&network, &address).is_ok());
        assert!(validate_address(&network, "not-an-address").is_err());
        // SOL has no checksum: removing one character can still encode a
        // different valid 32-byte address. Use a definitely short vector.
        let truncated = &address[..address.len() / 2];
        assert!(validate_address(&network, truncated).is_err());
    }
}
