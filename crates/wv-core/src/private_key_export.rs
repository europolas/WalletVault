//! Explicit plaintext export formats. Never called by status, Verify, or backups.
use crate::{format::*, Error, Result};
use zeroize::{Zeroize, Zeroizing};

pub(crate) fn document(file: &VaultFile, records: &[SecretRecord]) -> Result<serde_json::Value> {
    if records.len() != 1 {
        return Err(Error::Invalid("Select one key record for export"));
    }
    let mut record = records[0].clone();
    let format = match record.asset.network {
        Network::Solana => {
            let bytes = Zeroizing::new(
                bs58::decode(&record.private_key)
                    .into_vec()
                    .map_err(|_| Error::Authentication)?,
            );
            if bytes.len() != 32 && bytes.len() != 64 {
                return Err(Error::Authentication);
            }
            let seed = Zeroizing::new(
                <[u8; 32]>::try_from(&bytes[..32]).map_err(|_| Error::Authentication)?,
            );
            let pair =
                Zeroizing::new(ed25519_dalek::SigningKey::from_bytes(&seed).to_keypair_bytes());
            let exported = bs58::encode(&pair[..]).into_string();
            record.private_key.zeroize();
            record.private_key = exported;
            "solana_base58_keypair_64"
        }
        Network::Bitcoin => {
            let private = match bitcoin::PrivateKey::from_wif(&record.private_key) {
                Ok(key) => key,
                Err(_) => {
                    let bytes = Zeroizing::new(
                        hex::decode(record.private_key.trim_start_matches("0x"))
                            .map_err(|_| Error::Authentication)?,
                    );
                    bitcoin::PrivateKey::from_slice(&bytes, bitcoin::Network::Bitcoin)
                        .map_err(|_| Error::Authentication)?
                }
            };
            record.private_key.zeroize();
            record.private_key = private.to_wif();
            "bitcoin_wif"
        }
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            let exported = format!("0x{}", record.private_key.trim_start_matches("0x"));
            record.private_key.zeroize();
            record.private_key = exported;
            "evm_hex_32"
        }
        Network::Tron => "tron_hex_32",
        Network::Monero => "monero_keys_v1",
    };
    if crate::addresses::derive_address(&record.asset.network, &record.private_key)?
        != record.address
    {
        return Err(Error::Authentication);
    }
    Ok(
        serde_json::json!({"protocol":"WalletVault/PrivateKeyExport/1","vault_id":file.header.vault_id,"key_format":format,"record":record}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use uuid::Uuid;
    #[test]
    fn all_supported_networks_export_keys_matching_the_original_address() -> Result<()> {
        for network in [
            Network::Bitcoin,
            Network::Ethereum,
            Network::Base,
            Network::Arbitrum,
            Network::Solana,
            Network::Tron,
            Network::Monero,
        ] {
            let key = crate::phone::generate_private_key(&network)?;
            let record = SecretRecord {
                id: Uuid::new_v4().to_string(),
                label: "Synthetic export".into(),
                address: crate::addresses::derive_address(&network, &key)?,
                private_key: key.to_string(),
                asset: Asset {
                    network,
                    symbol: "TEST".into(),
                    contract: None,
                    decimals: 8,
                },
            };
            let file = VaultFile {
                header: OuterHeader {
                    magic: "WalletVault".into(),
                    version: crate::offline_keys::VERSION,
                    credential_id: Some(Uuid::new_v4()),
                    vault_id: Uuid::new_v4(),
                    wallet_id: Uuid::new_v4(),
                    recovery_policy: "strict_pin".into(),
                    revision: 1,
                    factor_epoch: 1,
                    nonce: String::new(),
                    metadata: Metadata {
                        name: "Synthetic export".into(),
                        records: vec![PublicRecord::from(&record)],
                    },
                    phone_only: false,
                },
                ciphertext: String::new(),
            };
            let exported = document(&file, std::slice::from_ref(&record))?;
            let value = exported["record"]["private_key"].as_str().unwrap();
            assert!(
                crate::addresses::derive_address(&record.asset.network, value)? == record.address
            );
            if record.asset.network == Network::Solana {
                assert_eq!(bs58::decode(value).into_vec().unwrap().len(), 64);
            }
            if record.asset.network == Network::Bitcoin {
                assert!(bitcoin::PrivateKey::from_wif(value).is_ok());
            }
            assert!(document(&file, &[record.clone(), record]).is_err());
        }
        Ok(())
    }
}
