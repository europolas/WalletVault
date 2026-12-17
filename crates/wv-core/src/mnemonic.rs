//! Standard, explicit derivation paths. Not a brainwallet and not a Monero mnemonic converter.
use crate::{format::Network, Error, Result};
use hmac::{Hmac, Mac};
use sha2::Sha512;
use std::str::FromStr;
use zeroize::{Zeroize, Zeroizing};

pub fn generate() -> Result<Zeroizing<String>> {
    let entropy = crate::crypto::random_key();
    let mnemonic = bip39::Mnemonic::from_entropy(&entropy[..])
        .map_err(|_| Error::Invalid("mnemonic entropy"))?;
    Ok(Zeroizing::new(mnemonic.to_string()))
}
pub fn path(network: &Network) -> Result<&'static str> {
    match network {
        Network::Bitcoin => Ok("m/84'/0'/0'/0/0"),
        Network::Ethereum | Network::Base | Network::Arbitrum => Ok("m/44'/60'/0'/0/0"),
        Network::Tron => Ok("m/44'/195'/0'/0/0"),
        Network::Solana => Ok("m/44'/501'/0'/0'"),
        Network::Monero => Err(Error::Invalid(
            "BIP39 is not a Monero mnemonic; use a typed XMR key backup",
        )),
    }
}
pub fn derive(words: &str, passphrase: &str, network: &Network) -> Result<Zeroizing<String>> {
    if words.len() > 2048 || passphrase.len() > 1024 {
        return Err(Error::Invalid("mnemonic or passphrase too large"));
    }
    let mnemonic = bip39::Mnemonic::parse_in(bip39::Language::English, words)
        .map_err(|_| Error::Invalid("invalid English BIP39 words or checksum"))?;
    let seed = Zeroizing::new(mnemonic.to_seed(passphrase));
    if *network == Network::Solana {
        let secret = slip10_ed25519(&seed[..], &[44, 501, 0, 0])?;
        Ok(Zeroizing::new(bs58::encode(&secret[..]).into_string()))
    } else {
        let path = bitcoin::bip32::DerivationPath::from_str(path(network)?)
            .map_err(|_| Error::Invalid("invalid derivation path"))?;
        let secp = bitcoin::secp256k1::Secp256k1::new();
        let mut master = bitcoin::bip32::Xpriv::new_master(bitcoin::Network::Bitcoin, &seed[..])
            .map_err(|_| Error::Authentication)?;
        let child = master.derive_priv(&secp, &path);
        master.private_key.non_secure_erase();
        let mut child = child.map_err(|_| Error::Authentication)?;
        let output = Zeroizing::new(hex::encode(child.private_key.secret_bytes()));
        child.private_key.non_secure_erase();
        Ok(output)
    }
}
fn slip10_ed25519(seed: &[u8], path: &[u32]) -> Result<Zeroizing<[u8; 32]>> {
    type H = Hmac<Sha512>;
    let mut mac = H::new_from_slice(b"ed25519 seed").map_err(|_| Error::Authentication)?;
    mac.update(seed);
    let mut state = Zeroizing::new([0u8; 64]);
    state.copy_from_slice(&mac.finalize().into_bytes());
    for index in path {
        if *index >= 0x80000000 {
            return Err(Error::Invalid("invalid hardened child index"));
        }
        let mut mac = H::new_from_slice(&state[32..]).map_err(|_| Error::Authentication)?;
        mac.update(&[0]);
        mac.update(&state[..32]);
        mac.update(&(index | 0x80000000).to_be_bytes());
        let mut output = mac.finalize().into_bytes();
        state.copy_from_slice(&output);
        output.zeroize();
    }
    let mut key = Zeroizing::new([0u8; 32]);
    key.copy_from_slice(&state[..32]);
    Ok(key)
}
pub fn import(network: &Network, text: &str) -> Result<Zeroizing<String>> {
    if let Some(words) = text.strip_prefix("monero25:") {
        if *network != Network::Monero {
            return Err(Error::Invalid("Monero words cannot be imported as BIP39"));
        }
        return crate::monero_keys::from_legacy_words(words);
    }
    if let Some(words) = text.strip_prefix("bip39:") {
        return derive(words, "", network);
    }
    #[derive(serde::Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
    #[serde(deny_unknown_fields)]
    struct Input {
        kind: String,
        words: String,
        passphrase: String,
    }
    if text.starts_with("{\"kind\":\"bip39\"") {
        let input: Input = serde_json::from_str(text)?;
        if input.kind != "bip39" {
            return Err(Error::Invalid("invalid mnemonic input kind"));
        }
        return derive(&input.words, &input.passphrase, network);
    }
    Ok(Zeroizing::new(text.to_string()))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn standard_vectors_and_paths() {
        // Published SLIP-0010 ed25519 test vector 1, master and m/0'.
        let seed = hex::decode("000102030405060708090a0b0c0d0e0f").unwrap();
        assert_eq!(
            hex::encode(&slip10_ed25519(&seed, &[]).unwrap()[..]),
            "2b4be7f19ee27bbf30c667b642d5f4aa69fd169872f8fc3059c08ebae2eb19e7"
        );
        assert_eq!(
            hex::encode(&slip10_ed25519(&seed, &[0]).unwrap()[..]),
            "68e0fe46dfb67e368c75379acec591dad19df3cde26e63b93a8e704f1dade7a3"
        );
        let words="abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
        let key = derive(words, "", &Network::Ethereum).unwrap();
        assert_eq!(
            crate::addresses::derive_address(&Network::Ethereum, &key).unwrap(),
            "0x9858effd232b4033e47d90003d41ec34ecaeda94"
        );
        assert!(derive(words, "", &Network::Monero).is_err());
        assert!(derive("abandon ".repeat(12).as_str(), "", &Network::Ethereum).is_err());
        assert_ne!(
            *derive(words, "extra", &Network::Solana).unwrap(),
            *derive(words, "", &Network::Solana).unwrap()
        );
    }
}
