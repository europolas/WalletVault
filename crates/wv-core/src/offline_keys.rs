//! Offline PC generation: password layer + random K2 layer, with K2 sealed to a
//! phone-provisioned public key using standard Noise Npsk0. No private phone key on PC.
use crate::{crypto::*, format::*, phone::PhoneStore, Error, Result};
use serde::{Deserialize, Serialize};
use std::path::Path;
use zeroize::Zeroizing;
pub const VERSION: u32 = 2;
const PATTERN: &str = "Noise_Npsk0_25519_ChaChaPoly_SHA256";

pub fn public(root: &[u8; 32]) -> Result<Vec<u8>> {
    let private = private(root)?;
    use snow::resolvers::CryptoResolver;
    let mut dh = snow::resolvers::DefaultResolver
        .resolve_dh(&snow::params::DHChoice::Curve25519)
        .ok_or(Error::Authentication)?;
    dh.set(private.as_ref());
    Ok(dh.pubkey().to_vec())
}
pub(crate) fn private(root: &[u8; 32]) -> Result<Zeroizing<[u8; 32]>> {
    crate::manual_channel::mac(root, b"WalletVault/offline-factor/private/v1\0", b"key")
}
pub fn root_id(root: &[u8; 32]) -> Result<String> {
    Ok(digest(&public(root)?))
}
pub fn ensure_roots(store: &mut PhoneStore, pin: &str) -> Result<(Vec<u8>, Vec<u8>)> {
    if store.manual_root.is_none() {
        store.manual_root = Some(encode(&wrap_factor(&random_key(), pin)?));
    }
    if store.offline_no_backup_root.is_none() {
        store.offline_no_backup_root = Some(encode(&wrap_factor(&random_key(), pin)?));
    }
    let strict = unwrap_factor(
        &decode(store.manual_root.as_ref().ok_or(Error::Authentication)?)?,
        pin,
    )?;
    let device = unwrap_factor(
        &decode(
            store
                .offline_no_backup_root
                .as_ref()
                .ok_or(Error::Authentication)?,
        )?,
        pin,
    )?;
    Ok((public(&strict)?, public(&device)?))
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Envelope {
    version: u32,
    issuer: String,
    strict_id: String,
    recipient_id: String,
    wrapped: String,
    body: String,
}
fn context(header: &OuterHeader, envelope: &Envelope) -> Result<Vec<u8>> {
    Ok(serde_json::to_vec(&(
        "WalletVault/offline-factor/v1",
        header,
        &envelope.issuer,
        &envelope.strict_id,
        &envelope.recipient_id,
    ))?)
}
fn parse(file: &VaultFile) -> Result<Envelope> {
    if file.header.version != VERSION || file.header.phone_only {
        return Err(Error::Authentication);
    }
    let value: Envelope = serde_json::from_slice(&decode(&file.ciphertext)?)?;
    if value.version != 1
        || [&value.issuer, &value.strict_id, &value.recipient_id]
            .iter()
            .any(|s| hex::decode(s).map_or(true, |b| b.len() != 32))
        || decode(&value.wrapped)?.len() != 80
        || decode(&value.body)?.len() < 16
    {
        return Err(Error::Authentication);
    }
    Ok(value)
}
pub fn outer_body(file: &VaultFile) -> Result<Zeroizing<Vec<u8>>> {
    Ok(Zeroizing::new(if file.header.version == VERSION {
        decode(&parse(file)?.body)?
    } else {
        decode(&file.ciphertext)?
    }))
}
pub fn validate(file: &VaultFile) -> Result<()> {
    let _ = parse(file)?;
    Ok(())
}

pub fn seal(root: &Path, header: OuterHeader, inner: &[u8], key: &[u8; 32]) -> Result<VaultFile> {
    // identity/pairing validation includes the local DPAPI key and matching PC identity.
    let (pairing, channel) = crate::manual_channel::pairing_data(root, false)?;
    let issuer = pairing["desktop_public"]
        .as_str()
        .ok_or(Error::Authentication)?
        .to_owned();
    let strict = hex::decode(
        pairing["offline_strict_public"]
            .as_str()
            .ok_or(Error::Invalid(
                "Pair phone with the latest app once to enable offline key creation",
            ))?,
    )
    .map_err(|_| Error::Authentication)?;
    let recipient = if header.recovery_policy == "strict_pin" {
        strict.clone()
    } else {
        hex::decode(
            pairing["offline_no_backup_public"]
                .as_str()
                .ok_or(Error::Authentication)?,
        )
        .map_err(|_| Error::Authentication)?
    };
    if strict.len() != 32 || recipient.len() != 32 {
        return Err(Error::Authentication);
    }
    let sealed = seal_outer_with_nonce(header, inner, key)?;
    let mut envelope = Envelope {
        version: 1,
        issuer,
        strict_id: digest(&strict),
        recipient_id: digest(&recipient),
        wrapped: String::new(),
        body: sealed.ciphertext,
    };
    let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
        .remote_public_key(&recipient)
        .psk(0, &channel)
        .prologue(&context(&sealed.header, &envelope)?)
        .build_initiator()
        .map_err(|_| Error::Authentication)?;
    let mut output = [0u8; 128];
    let n = noise
        .write_message(key, &mut output)
        .map_err(|_| Error::Authentication)?;
    if n != 80 {
        return Err(Error::Authentication);
    }
    envelope.wrapped = encode(&output[..n]);
    Ok(VaultFile {
        header: sealed.header,
        ciphertext: encode(&serde_json::to_vec(&envelope)?),
    })
}
fn strict_root(store: &PhoneStore, id: &str, pin: &str) -> Result<Zeroizing<[u8; 32]>> {
    if let Some(wrapped) = &store.manual_root {
        let root = unwrap_factor(&decode(wrapped)?, pin)?;
        if root_id(&root)? == id {
            return Ok(root);
        }
    }
    let root = unwrap_factor(
        &decode(
            store
                .offline_recovery_roots
                .get(id)
                .ok_or(Error::Authentication)?,
        )?,
        pin,
    )?;
    if root_id(&root)? != id {
        return Err(Error::Authentication);
    }
    Ok(root)
}
pub fn register(file: &VaultFile, store: &mut PhoneStore, pin: &str) -> Result<()> {
    if file.header.version != VERSION || store.factors.contains_key(&file.header.vault_id) {
        return Ok(());
    }
    crate::phone::verify_pin(store, pin)?;
    if store.factors.len() >= MAX_KEYS * 4 {
        return Err(Error::Invalid("phone factor limit reached"));
    }
    let envelope = parse(file)?;
    let strict = strict_root(store, &envelope.strict_id, pin)?;
    let recipient = if file.header.recovery_policy == "strict_pin" {
        Zeroizing::new(*strict)
    } else {
        unwrap_factor(
            &decode(
                store
                    .offline_no_backup_root
                    .as_ref()
                    .ok_or(Error::Authentication)?,
            )?,
            pin,
        )?
    };
    if root_id(&recipient)? != envelope.recipient_id {
        return Err(Error::Authentication);
    }
    let channel = crate::manual_channel::mac(
        strict.as_ref(),
        b"WalletVault/manual-channel/v3\0",
        envelope.issuer.as_bytes(),
    )?;
    let private = private(&recipient)?;
    let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
        .local_private_key(private.as_ref())
        .psk(0, channel.as_ref())
        .prologue(&context(&file.header, &envelope)?)
        .build_responder()
        .map_err(|_| Error::Authentication)?;
    let mut output = Zeroizing::new([0u8; 128]);
    let n = noise
        .read_message(&decode(&envelope.wrapped)?, output.as_mut())
        .map_err(|_| Error::Authentication)?;
    if n != 32 {
        return Err(Error::Authentication);
    }
    let key: &[u8; 32] = output[..32].try_into().map_err(|_| Error::Authentication)?;
    let _still_encrypted_inner = open_outer(file, key)?;
    store.factors.insert(
        file.header.vault_id,
        crate::phone::factor_for(file, key, pin)?,
    );
    Ok(())
}

pub fn capable(root: &Path) -> bool {
    crate::manual_channel::pairing_data(root, false).is_ok_and(|(value, _)| {
        ["offline_strict_public"].iter().all(|name| {
            value[*name]
                .as_str()
                .is_some_and(|s| hex::decode(s).is_ok_and(|b| b.len() == 32))
        })
    })
}

/// Whether this exact ciphertext is recoverable with the current pairing's root.
pub fn recoverable(file: &VaultFile, strict_public: &str) -> bool {
    #[cfg(feature = "tpm-short")]
    if file.header.version == crate::tpm_short::FILE_VERSION {
        return crate::tpm_short::LabRecord::from_vault(file).is_ok_and(|r| {
            r.header.recovery_policy == "strict_pin" && r.recipient.identity_public == strict_public
        });
    }

    hex::decode(strict_public).is_ok_and(|public| {
        parse(file).is_ok_and(|envelope| {
            file.header.recovery_policy == "strict_pin"
                && envelope.strict_id == digest(&public)
                && envelope.recipient_id == envelope.strict_id
        })
    })
}
