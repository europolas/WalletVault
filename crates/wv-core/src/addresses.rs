use crate::format::Network;
use crate::{Error, Result};
use sha3::{Digest, Keccak256};
use std::str::FromStr;
use zeroize::Zeroizing;

fn secret32(text: &str) -> Result<Zeroizing<[u8; 32]>> {
    let mut result = Zeroizing::new([0; 32]);
    hex::decode_to_slice(text.strip_prefix("0x").unwrap_or(text), result.as_mut())
        .map_err(|_| Error::Invalid("Enter a 32-byte private key as 64 hexadecimal characters. An optional 0x prefix is accepted."))?;
    Ok(result)
}

pub fn derive_address(network: &Network, text: &str) -> Result<String> {
    if matches!(network, Network::Monero) {
        return crate::monero_keys::derive_address(text);
    }
    if text.len() > 256 {
        return Err(Error::Invalid("private key too long"));
    }
    match network {
        Network::Bitcoin => {
            use bitcoin::{
                secp256k1::Secp256k1, Address, CompressedPublicKey, KnownHrp, PrivateKey,
            };
            let mut key = if let Ok(key) = PrivateKey::from_wif(text) {
                if key.network != bitcoin::NetworkKind::Main || !key.compressed {
                    return Err(Error::Invalid(
                        "only compressed mainnet Bitcoin WIF is supported",
                    ));
                }
                key
            } else {
                let secret = secret32(text)?;
                PrivateKey::new(
                    bitcoin::secp256k1::SecretKey::from_slice(secret.as_ref())
                        .map_err(|_| Error::Invalid("invalid secp256k1 private key"))?,
                    bitcoin::Network::Bitcoin,
                )
            };
            let public = CompressedPublicKey::try_from(key.public_key(&Secp256k1::new()));
            key.inner.non_secure_erase();
            let public = public.map_err(|_| Error::Invalid("uncompressed Bitcoin key"))?;
            Ok(Address::p2wpkh(&public, KnownHrp::Mainnet).to_string())
        }
        Network::Solana => {
            let bytes = Zeroizing::new(
                bs58::decode(text)
                    .into_vec()
                    .map_err(|_| Error::Invalid("invalid Solana Base58 private key"))?,
            );
            if bytes.len() != 32 && bytes.len() != 64 {
                return Err(Error::Invalid(
                    "Solana key must decode to a 32-byte seed or 64-byte keypair",
                ));
            }
            let seed: &[u8; 32] = bytes[..32]
                .try_into()
                .map_err(|_| Error::Invalid("Solana key length"))?;
            let key = ed25519_dalek::SigningKey::from_bytes(seed);
            let public = key.verifying_key().to_bytes();
            if bytes.len() == 64 && public.as_slice() != &bytes[32..] {
                return Err(Error::Invalid(
                    "Solana keypair public half does not match the seed",
                ));
            }
            Ok(bs58::encode(public).into_string())
        }
        Network::Monero => unreachable!(),
        Network::Ethereum | Network::Base | Network::Arbitrum | Network::Tron => {
            let secret = secret32(text)?;
            let mut key = bitcoin::secp256k1::SecretKey::from_slice(secret.as_ref())
                .map_err(|_| Error::Invalid("invalid secp256k1 private key"))?;
            let public = bitcoin::secp256k1::PublicKey::from_secret_key(
                &bitcoin::secp256k1::Secp256k1::new(),
                &key,
            )
            .serialize_uncompressed();
            key.non_secure_erase();
            let hash = Keccak256::digest(&public[1..]);
            if matches!(network, Network::Tron) {
                let mut payload = vec![0x41];
                payload.extend_from_slice(&hash[12..]);
                Ok(bs58::encode(payload).with_check().into_string())
            } else {
                Ok(format!("0x{}", hex::encode(&hash[12..])))
            }
        }
    }
}

pub fn validate_address(network: &Network, address: &str) -> Result<()> {
    match network {
        Network::Bitcoin => {
            bitcoin::Address::from_str(address)
                .map_err(|_| Error::Invalid("invalid Bitcoin address"))?
                .require_network(bitcoin::Network::Bitcoin)
                .map_err(|_| Error::Invalid("Bitcoin address is not mainnet"))?;
        }
        Network::Solana => {
            let bytes = bs58::decode(address)
                .into_vec()
                .map_err(|_| Error::Invalid("invalid Solana address"))?;
            if bytes.len() != 32 {
                return Err(Error::Invalid("Solana address must be 32 bytes"));
            }
        }
        Network::Tron => {
            tron_hex(address)?;
        }
        Network::Monero => {
            crate::monero_keys::validate_address(address)?;
        }
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            let bytes = address
                .strip_prefix("0x")
                .and_then(|x| hex::decode(x).ok())
                .ok_or(Error::Invalid("invalid EVM address"))?;
            if bytes.len() != 20 {
                return Err(Error::Invalid("EVM address must be 20 bytes"));
            }
            // Uniform-case addresses are unchecksummed. A mixed-case address
            // must satisfy EIP-55 on every caller, including CLI/send previews.
            let body = &address[2..];
            if body.bytes().any(|c| c.is_ascii_lowercase())
                && body.bytes().any(|c| c.is_ascii_uppercase())
            {
                let hash = hex::encode(Keccak256::digest(body.to_ascii_lowercase().as_bytes()));
                if body
                    .bytes()
                    .zip(hash.bytes())
                    .any(|(c, h)| c.is_ascii_alphabetic() && c.is_ascii_uppercase() != (h >= b'8'))
                {
                    return Err(Error::Invalid("EVM address checksum does not match"));
                }
            }
        }
    }
    Ok(())
}

#[cfg(feature = "tpm-short")]
pub(crate) fn for_display(network: &Network, address: &str) -> String {
    if !matches!(
        network,
        Network::Ethereum | Network::Base | Network::Arbitrum
    ) || validate_address(network, address).is_err()
    {
        return address.to_owned();
    }
    let body = address[2..].to_ascii_lowercase();
    let hash = hex::encode(Keccak256::digest(body.as_bytes()));
    let mut formatted = String::from("0x");
    formatted.extend(body.bytes().zip(hash.bytes()).map(|(byte, digit)| {
        char::from(if digit >= b'8' {
            byte.to_ascii_uppercase()
        } else {
            byte
        })
    }));
    formatted
}
pub(crate) fn validate_recipient(network: &Network, address: &str) -> Result<()> {
    validate_address(network, address)?;
    let burn = match network {
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            address.eq_ignore_ascii_case("0x0000000000000000000000000000000000000000")
                || address.eq_ignore_ascii_case("0x000000000000000000000000000000000000dead")
        }
        Network::Tron => address == "T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb",
        _ => false,
    };
    if burn {
        return Err(Error::Invalid("The recipient is a known burn address"));
    }
    Ok(())
}

pub fn tron_hex(address: &str) -> Result<String> {
    let bytes = bs58::decode(address)
        .with_check(None)
        .into_vec()
        .map_err(|_| Error::Invalid("invalid TRON address checksum"))?;
    if bytes.len() != 21 || bytes[0] != 0x41 {
        return Err(Error::Invalid("invalid TRON address prefix"));
    }
    Ok(hex::encode(bytes))
}
