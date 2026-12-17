use crate::format::*;
use crate::{Error, Result};
use argon2::{Algorithm, Argon2, Params, Version};
use base64::{engine::general_purpose::STANDARD, Engine};
use chacha20poly1305::aead::{Aead, KeyInit, Payload};
use chacha20poly1305::{XChaCha20Poly1305, XNonce};
use rand::{rngs::OsRng, RngCore};
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};

pub const KDF_PROFILE: &str = "argon2id-v19-m65536-t3-p4";

pub fn random_key() -> Zeroizing<[u8; 32]> {
    let mut key = Zeroizing::new([0_u8; 32]);
    OsRng.fill_bytes(key.as_mut());
    key
}

fn nonce() -> [u8; 24] {
    let mut value = [0; 24];
    OsRng.fill_bytes(&mut value);
    value
}

pub fn encode(bytes: &[u8]) -> String {
    STANDARD.encode(bytes)
}

pub fn decode(text: &str) -> Result<Vec<u8>> {
    if text.len() > MAX_DOCUMENT {
        return Err(Error::Invalid("encoded field too large"));
    }
    STANDARD
        .decode(text)
        .map_err(|_| Error::Invalid("invalid base64"))
}

fn decode_fixed<const N: usize>(text: &str) -> Result<[u8; N]> {
    decode(text)?
        .try_into()
        .map_err(|_| Error::Invalid("invalid field length"))
}

pub(crate) fn derive(password: &[u8], salt: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    let mut key = Zeroizing::new([0; 32]);
    let params = Params::new(65536, 3, 4, Some(32)).map_err(|_| Error::Invalid("KDF profile"))?;
    let mut memory = Zeroizing::new(vec![argon2::Block::default(); params.block_count()]);
    Argon2::new(Algorithm::Argon2id, Version::V0x13, params)
        .hash_password_into_with_memory(password, salt, key.as_mut(), &mut *memory)
        .map_err(|_| Error::Authentication)?;
    Ok(key)
}

fn aad<T: serde::Serialize>(domain: &[u8], header: &T) -> Result<Vec<u8>> {
    let mut bytes = domain.to_vec();
    bytes.extend_from_slice(&serde_json::to_vec(header)?);
    Ok(bytes)
}

pub(crate) fn encrypt(key: &[u8; 32], iv: &[u8; 24], plain: &[u8], aad: &[u8]) -> Result<Vec<u8>> {
    XChaCha20Poly1305::new(key.into())
        .encrypt(XNonce::from_slice(iv), Payload { msg: plain, aad })
        .map_err(|_| Error::Authentication)
}

pub(crate) fn decrypt(
    key: &[u8; 32],
    iv: &[u8; 24],
    encrypted: &[u8],
    aad: &[u8],
) -> Result<Zeroizing<Vec<u8>>> {
    XChaCha20Poly1305::new(key.into())
        .decrypt(
            XNonce::from_slice(iv),
            Payload {
                msg: encrypted,
                aad,
            },
        )
        .map(Zeroizing::new)
        .map_err(|_| Error::Authentication)
}

pub fn make_inner(
    id: Uuid,
    revision: u64,
    metadata: &Metadata,
    records: &[SecretRecord],
    password: &str,
    wallet_id: Uuid,
    recovery_policy: &str,
) -> Result<Zeroizing<Vec<u8>>> {
    let header = OuterHeader {
        credential_id: None,
        magic: "WalletVault".into(),
        version: VERSION,
        vault_id: id,
        wallet_id,
        recovery_policy: recovery_policy.into(),
        revision,
        factor_epoch: 1,
        nonce: String::new(),
        metadata: metadata.clone(),
        phone_only: false,
    };
    make_inner_for_header(&header, records, password)
}

pub fn make_inner_for_header(
    outer: &OuterHeader,
    records: &[SecretRecord],
    password: &str,
) -> Result<Zeroizing<Vec<u8>>> {
    PreparedInner::new(outer, password)?.seal(records)
}

/// Derive replacement K1 before opening the old financial key, keeping KDF
/// work outside the plaintext window during password rotation/migration.
pub(crate) struct PreparedInner {
    header: InnerHeader,
    metadata: Metadata,
    key: Zeroizing<[u8; 32]>,
    iv: [u8; 24],
}
impl PreparedInner {
    pub(crate) fn new(outer: &OuterHeader, password: &str) -> Result<Self> {
        outer.metadata.validate()?;
        if password.len() < 12 || password.len() > 1024 {
            return Err(Error::Invalid(
                "password must contain 12 to 1024 UTF-8 bytes",
            ));
        }
        let mut salt = [0; 16];
        OsRng.fill_bytes(&mut salt);
        let iv = nonce();
        let header = InnerHeader {
            version: VERSION,
            wallet_id: outer.wallet_id,
            recovery_policy: outer.recovery_policy.clone(),
            vault_id: outer.vault_id,
            revision: outer.revision,
            metadata_hash: digest(&serde_json::to_vec(&outer.metadata)?),
            kdf_profile: KDF_PROFILE.into(),
            salt: encode(&salt),
            nonce: encode(&iv),
            phone_only: outer.phone_only,
        };
        let key = derive(password.as_bytes(), &salt)?;
        Ok(Self {
            header,
            metadata: outer.metadata.clone(),
            key,
            iv,
        })
    }
    pub(crate) fn seal(self, records: &[SecretRecord]) -> Result<Zeroizing<Vec<u8>>> {
        if records.iter().map(PublicRecord::from).collect::<Vec<_>>() != self.metadata.records {
            return Err(Error::Invalid("public and secret records mismatch"));
        }
        let plain = Zeroizing::new(serde_json::to_vec(records)?);
        let ciphertext = encrypt(
            &self.key,
            &self.iv,
            &plain,
            &aad(b"WalletVault/inner/v1\0", &self.header)?,
        )?;
        Ok(Zeroizing::new(serde_json::to_vec(&InnerFile {
            header: self.header,
            ciphertext: encode(&ciphertext),
        })?))
    }
}

pub fn open_inner(file: &VaultFile, inner: &[u8], password: &str) -> Result<Vec<SecretRecord>> {
    file.header.validate()?;
    if inner.len() > MAX_DOCUMENT || password.len() > 1024 {
        return Err(Error::Invalid("oversized inner payload or password"));
    }
    let packet: InnerFile = serde_json::from_slice(inner)?;
    let header = &packet.header;
    if header.phone_only != file.header.phone_only
        || header.wallet_id != file.header.wallet_id
        || header.recovery_policy != file.header.recovery_policy
        || header.version != VERSION
        || header.vault_id != file.header.vault_id
        || header.revision != file.header.revision
        || header.metadata_hash != digest(&serde_json::to_vec(&file.header.metadata)?)
        || header.kdf_profile != KDF_PROFILE
    {
        return Err(Error::Authentication);
    }
    let key = derive(password.as_bytes(), &decode_fixed::<16>(&header.salt)?)?;
    let plain = decrypt(
        &key,
        &decode_fixed::<24>(&header.nonce)?,
        &decode(&packet.ciphertext)?,
        &aad(b"WalletVault/inner/v1\0", header)?,
    )?;
    let mut records: Vec<SecretRecord> = serde_json::from_slice(&plain)?;
    let public: Vec<_> = records.iter().map(PublicRecord::from).collect();
    if public != file.header.metadata.records {
        records.zeroize();
        return Err(Error::Authentication);
    }
    for record in &records {
        let address = crate::addresses::derive_address(&record.asset.network, &record.private_key)?;
        if address != record.address {
            return Err(Error::Authentication);
        }
    }
    Ok(records)
}

/// Random-nonce outer sealing, also used by historical phone-only formats.
pub fn seal_outer(mut header: OuterHeader, inner: &[u8], key: &[u8; 32]) -> Result<VaultFile> {
    header.nonce = encode(&nonce());
    seal_outer_with_nonce(header, inner, key)
}

/// Manual protocol chooses the nonce before the QR request so both roles compute
/// exactly the same authenticated file. A changed plaintext must get a new key/nonce.
pub fn seal_outer_with_nonce(
    header: OuterHeader,
    inner: &[u8],
    key: &[u8; 32],
) -> Result<VaultFile> {
    header.validate()?;
    if inner.len() > MAX_DOCUMENT / 2 {
        return Err(Error::Invalid("inner payload too large"));
    }
    let packet: InnerFile = serde_json::from_slice(inner)?;
    if packet.header.phone_only != header.phone_only
        || packet.header.wallet_id != header.wallet_id
        || packet.header.recovery_policy != header.recovery_policy
        || packet.header.vault_id != header.vault_id
        || packet.header.revision != header.revision
        || packet.header.metadata_hash != digest(&serde_json::to_vec(&header.metadata)?)
    {
        return Err(Error::Authentication);
    }
    let iv = decode_fixed::<24>(&header.nonce)?;
    let ciphertext = encrypt(key, &iv, inner, &aad(b"WalletVault/outer/v1\0", &header)?)?;
    Ok(VaultFile {
        header,
        ciphertext: encode(&ciphertext),
    })
}

/// Financial plaintext exists only inside this synchronous callback. Password KDF
/// completes first; caller must perform no network/UI waits in the callback.
/// Timing describes Rust-owned buffer lifetime, never all OS/library copies.
pub fn with_inner_records<T>(
    file: &VaultFile,
    inner: &[u8],
    password: &str,
    operation: impl FnOnce(&[SecretRecord]) -> Result<T>,
) -> Result<(T, u128)> {
    with_inner_records_until(file, inner, password, None, operation)
}

pub fn with_inner_records_until<T>(
    file: &VaultFile,
    inner: &[u8],
    password: &str,
    deadline: Option<std::time::Instant>,
    operation: impl FnOnce(&[SecretRecord]) -> Result<T>,
) -> Result<(T, u128)> {
    file.header.validate()?;
    if inner.len() > MAX_DOCUMENT || password.len() > 1024 {
        return Err(Error::Invalid("oversized inner payload or password"));
    }
    let packet: InnerFile = serde_json::from_slice(inner)?;
    let h = &packet.header;
    if h.phone_only != file.header.phone_only
        || h.wallet_id != file.header.wallet_id
        || h.recovery_policy != file.header.recovery_policy
        || h.version != VERSION
        || h.vault_id != file.header.vault_id
        || h.revision != file.header.revision
        || h.metadata_hash != digest(&serde_json::to_vec(&file.header.metadata)?)
        || h.kdf_profile != KDF_PROFILE
    {
        return Err(Error::Authentication);
    }
    let mut key = derive(password.as_bytes(), &decode_fixed::<16>(&h.salt)?)?;
    let iv = decode_fixed::<24>(&h.nonce)?;
    let encrypted = decode(&packet.ciphertext)?;
    let authenticated = aad(b"WalletVault/inner/v1\0", h)?;
    if deadline.is_some_and(|end| std::time::Instant::now() >= end) {
        return Err(Error::Invalid(
            "session expired before financial decryption",
        ));
    }
    let started = std::time::Instant::now();
    let result = (|| {
        let mut plain = decrypt(&key, &iv, &encrypted, &authenticated)?;
        let records: Zeroizing<Vec<SecretRecord>> = Zeroizing::new(serde_json::from_slice(&plain)?);
        plain.zeroize();
        if records.iter().map(PublicRecord::from).collect::<Vec<_>>()
            != file.header.metadata.records
        {
            return Err(Error::Authentication);
        }
        for record in records.iter() {
            if crate::addresses::derive_address(&record.asset.network, &record.private_key)?
                != record.address
            {
                return Err(Error::Authentication);
            }
        }
        operation(&records)
    })();
    key.zeroize();
    let micros = started.elapsed().as_micros();
    result.map(|value| (value, micros))
}

/// Removes only the outer layer. The result remains password-encrypted.
pub fn open_outer(file: &VaultFile, key: &[u8; 32]) -> Result<Zeroizing<Vec<u8>>> {
    file.header.validate()?;
    #[cfg(feature = "tpm-short")]
    if file.header.version == crate::tpm_short::FILE_VERSION {
        return crate::tpm_short::LabRecord::from_vault(file)?.open_with(key);
    }
    decrypt(
        key,
        &decode_fixed::<24>(&file.header.nonce)?,
        &crate::offline_keys::outer_body(file)?,
        &aad(b"WalletVault/outer/v1\0", &file.header)?,
    )
}

/// Phone-local PIN envelope. The platform must add an OS-authenticated device wrapper.
pub fn wrap_factor(key: &[u8; 32], pin: &str) -> Result<Vec<u8>> {
    if !(4..=8).contains(&pin.len()) || !pin.bytes().all(|c| c.is_ascii_digit()) {
        return Err(Error::Invalid("PIN must contain 4 to 8 digits"));
    }
    let mut salt = [0; 16];
    OsRng.fill_bytes(&mut salt);
    let iv = nonce();
    let kpin = derive(pin.as_bytes(), &salt)?;
    let encrypted = encrypt(&kpin, &iv, key, b"WalletVault/phone-factor/v1")?;
    Ok([salt.as_slice(), iv.as_slice(), encrypted.as_slice()].concat())
}

pub fn unwrap_factor(envelope: &[u8], pin: &str) -> Result<Zeroizing<[u8; 32]>> {
    if envelope.len() != 88
        || !(4..=8).contains(&pin.len())
        || !pin.bytes().all(|c| c.is_ascii_digit())
    {
        return Err(Error::Authentication);
    }
    let kpin = derive(pin.as_bytes(), &envelope[..16])?;
    let iv: &[u8; 24] = envelope[16..40]
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let mut plain = decrypt(&kpin, iv, &envelope[40..], b"WalletVault/phone-factor/v1")?;
    let mut key = Zeroizing::new([0; 32]);
    key.copy_from_slice(&plain);
    plain.zeroize();
    Ok(key)
}

/// Fixed Argon2id profile for the separately salted SFTP bootstrap/profile envelopes.
pub fn storage_password_key(password: &[u8], salt: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    if password.is_empty() || password.len() > 1024 || salt.len() != 16 {
        return Err(Error::Authentication);
    }
    derive(password, salt)
}
