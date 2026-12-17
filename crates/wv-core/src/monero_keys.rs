//! Monero keys are typed secrets inside the encrypted record, never public metadata.
//! Address/key encoding is delegated to rust-monero, not Bitcoin Base58.
use crate::{Error, Result};
use monero::{Address, Network, PrivateKey, PublicKey};
use serde::{Deserialize, Serialize};
use std::str::FromStr;
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub struct MoneroKeys {
    pub format: String,
    pub spend: String,
    pub view: String,
    pub restore_height: u64,
}

fn parse_scalar(text: &str) -> Result<PrivateKey> {
    let bytes =
        Zeroizing::new(hex::decode(text).map_err(|_| Error::Invalid("invalid Monero key hex"))?);
    if bytes.len() != 32 || bytes.iter().all(|b| *b == 0) {
        return Err(Error::Invalid(
            "Monero key must be a nonzero canonical 32-byte scalar",
        ));
    }
    PrivateKey::from_slice(&bytes).map_err(|_| Error::Invalid("noncanonical Monero scalar"))
}

pub fn derive_address(text: &str) -> Result<String> {
    if text.len() > 1024 {
        return Err(Error::Invalid("Monero key document too large"));
    }
    let keys: MoneroKeys = serde_json::from_str(text)?;
    if keys.format != "monero-keys-v1" {
        return Err(Error::Invalid("unsupported Monero secret format"));
    }
    let mut spend = parse_scalar(&keys.spend)?;
    let view_result = parse_scalar(&keys.view);
    if view_result.is_err() {
        spend.scalar.zeroize();
    }
    let mut view = view_result?;
    let address = Address::standard(
        Network::Mainnet,
        PublicKey::from_private_key(&spend),
        PublicKey::from_private_key(&view),
    );
    spend.scalar.zeroize();
    view.scalar.zeroize();
    Ok(address.to_string())
}

pub fn validate_address(text: &str) -> Result<()> {
    let address = Address::from_str(text)
        .map_err(|_| Error::Invalid("invalid Monero address or checksum"))?;
    if address.network != Network::Mainnet {
        return Err(Error::Invalid("Monero address is not mainnet"));
    }
    Ok(())
}

pub fn generate() -> Result<Zeroizing<String>> {
    // Rejection sampling produces uniform nonzero canonical scalars (no modulo bias).
    fn scalar() -> Zeroizing<String> {
        loop {
            let bytes = crate::crypto::random_key();
            if let Ok(mut key) = PrivateKey::from_slice(bytes.as_ref()) {
                if bytes.iter().any(|b| *b != 0) {
                    let text = Zeroizing::new(hex::encode(&bytes[..]));
                    key.scalar.zeroize();
                    return text;
                }
                key.scalar.zeroize();
            }
        }
    }
    let keys = MoneroKeys {
        format: "monero-keys-v1".into(),
        spend: scalar().to_string(),
        view: scalar().to_string(),
        restore_height: 0,
    };
    Ok(Zeroizing::new(serde_json::to_string(&keys)?))
}

/// Legacy 25-word English Monero mnemonic, no seed offset. Other schemes are explicitly refused.
pub fn from_legacy_words(text: &str) -> Result<Zeroizing<String>> {
    if text.len() > 2048 || !text.is_ascii() {
        return Err(Error::Invalid("invalid Monero mnemonic size or language"));
    }
    let words: Vec<_> = text.split_ascii_whitespace().collect();
    if words.len() != 25 {
        return Err(Error::Invalid("expected exactly 25 English Monero words; BIP39, Polyseed and seed offsets are different formats"));
    }
    let list: Vec<_> = include_str!("wordlists/monero-english.txt")
        .lines()
        .collect();
    let mut indices = Zeroizing::new(Vec::with_capacity(25));
    for word in &words {
        indices.push(
            list.iter()
                .position(|w| w == word)
                .ok_or(Error::Invalid("unknown Monero mnemonic word"))? as u64,
        );
    }
    let prefixes = Zeroizing::new(words[..24].iter().map(|w| &w[..3]).collect::<String>());
    let check = crc32fast::hash(prefixes.as_bytes()) as usize % 24;
    if words[24] != words[check] {
        return Err(Error::Invalid("Monero mnemonic checksum mismatch"));
    }
    let mut spend = Zeroizing::new([0u8; 32]);
    for (i, group) in indices[..24].as_chunks::<3>().0.iter().enumerate() {
        let n = 1626u64;
        let value = group[0]
            + n * ((n + group[1] - group[0]) % n)
            + n * n * ((n + group[2] - group[1]) % n);
        let value = u32::try_from(value)
            .map_err(|_| Error::Invalid("noncanonical Monero mnemonic triple"))?;
        spend[i * 4..i * 4 + 4].copy_from_slice(&value.to_le_bytes());
    }
    let hex = Zeroizing::new(hex::encode(&spend[..]));
    let mut canonical = parse_scalar(&hex)?;
    canonical.scalar.zeroize();
    let mut view = monero::cryptonote::hash::Hash::hash_to_scalar(&spend[..]);
    let keys = MoneroKeys {
        format: "monero-keys-v1".into(),
        spend: hex.to_string(),
        view: hex::encode(view.as_bytes()),
        restore_height: 0,
    };
    view.scalar.zeroize();
    Ok(Zeroizing::new(serde_json::to_string(&keys)?))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn official_legacy_seed_address_and_view_key_vector() {
        let words="aunt knuckle italics moisture hawk thorn iris abort chlorine smog uphill glass aptitude nowhere sewage plywood dual relic fierce divers anvil nodes bubble cabin abort";
        let secret = from_legacy_words(words).unwrap();
        let keys: MoneroKeys = serde_json::from_str(&secret).unwrap();
        assert_eq!(
            keys.view,
            "4130fa26463d9451781771a8baa5d0b8085c47c4500cefe4746bab48f1d15903"
        );
        assert_eq!(derive_address(&secret).unwrap(),"4B15ZjveuttEaTmfZjLVioPVw7bfSmRLpSgB33CJbuC6BoGtZrug9TDAmhZEWD6XoFDGz55bgzisT9Dnv61sbsA6Sa47TYu");
        assert!(from_legacy_words(&words.replacen("aunt", "abbey", 1)).is_err());
        assert!(from_legacy_words("abandon ".repeat(25).as_str()).is_err());
    }
}
