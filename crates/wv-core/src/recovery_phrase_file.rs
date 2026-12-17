//! Offline, password-encrypted backup of the 24-word WalletVault recovery
//! phrase. The format holds no PIN, PC password, phone state or wallet keys.
use crate::{crypto, Error, Result};
use bip39::{Language, Mnemonic};
use rand::{rngs::OsRng, RngCore};
use zeroize::Zeroizing;

// Version 1 fixes the KDF to WalletVault's Argon2id profile and the AEAD to
// XChaCha20-Poly1305. The magic/version are authenticated as associated data.
const DOMAIN: &[u8] = b"WalletVault/RecoveryPhrase/1\0";
const SALT_LEN: usize = 16;
const NONCE_LEN: usize = 24;
const CIPHERTEXT_LEN: usize = 32 + 16;
const FILE_LEN: usize = DOMAIN.len() + SALT_LEN + NONCE_LEN + CIPHERTEXT_LEN;

fn password_in_range(password: &str) -> bool {
    password.chars().count() >= 16 && password.len() <= 1024
}

pub fn seal(words: &str, password: &str) -> Result<Vec<u8>> {
    if words.len() > 256 || !password_in_range(password) {
        return Err(Error::Invalid(
            "Choose an export password of at least 16 characters",
        ));
    }
    let phrase = Mnemonic::parse_in_normalized(Language::English, words.trim())
        .map_err(|_| Error::Authentication)?;
    let entropy = Zeroizing::new(phrase.to_entropy());
    if entropy.len() != 32 {
        return Err(Error::Invalid("WalletVault recovery requires 24 words"));
    }
    let mut salt = [0; SALT_LEN];
    let mut nonce = [0; NONCE_LEN];
    OsRng.fill_bytes(&mut salt);
    OsRng.fill_bytes(&mut nonce);
    let key = crypto::derive(password.as_bytes(), &salt)?;
    let ciphertext = crypto::encrypt(&key, &nonce, &entropy, DOMAIN)?;
    let mut file = Vec::with_capacity(FILE_LEN);
    file.extend_from_slice(DOMAIN);
    file.extend_from_slice(&salt);
    file.extend_from_slice(&nonce);
    file.extend_from_slice(&ciphertext);
    Ok(file)
}

pub fn open(file: &[u8], password: &str) -> Result<Zeroizing<String>> {
    if file.len() != FILE_LEN || !file.starts_with(DOMAIN) || !password_in_range(password) {
        return Err(Error::Authentication);
    }
    let (salt, rest) = file[DOMAIN.len()..].split_at(SALT_LEN);
    let (nonce, ciphertext) = rest.split_at(NONCE_LEN);
    let nonce = nonce.try_into().map_err(|_| Error::Authentication)?;
    let key = crypto::derive(password.as_bytes(), salt)?;
    let entropy = crypto::decrypt(&key, nonce, ciphertext, DOMAIN)?;
    let phrase = Mnemonic::from_entropy(&entropy).map_err(|_| Error::Authentication)?;
    Ok(Zeroizing::new(phrase.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn portable_file_requires_its_password_and_authenticated_ciphertext() -> Result<()> {
        let words = Mnemonic::from_entropy(&[42; 32]).unwrap().to_string();
        let password = "An independent synthetic password";
        let mut file = seal(&words, password)?;
        assert_eq!(*open(&file, password)?, words);
        assert_ne!(seal(&words, password)?, file);
        assert!(open(&file, "Wrong synthetic password").is_err());
        assert!(open(&file[..file.len() - 1], password).is_err());
        file[FILE_LEN - 1] ^= 1;
        assert!(open(&file, password).is_err());
        assert!(seal(&words, "123456").is_err());
        Ok(())
    }
}
