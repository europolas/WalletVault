//! Experimental TPM-backed file format and 12-character approval protocol.
//! The TPM seals a full random K2; the 60-bit value is only TPM object auth.
//! A fresh PC->phone X-Wing encapsulation masks each short response. PC erases
//! its per-request mask; long-term PC channel compromise alone does not recover
//! auth from an old response. Later PHONE-root compromise is NOT forward secure.
//! The Windows adapter, native UI and whole-profile recovery are integrated.
//! This development protocol remains unaudited. No software unseal fallback.
use crate::{crypto::*, format::*, manual_channel, phone::PhoneStore, Error, Result};
use rand::{rngs::OsRng, RngCore};
use serde::{Deserialize, Serialize};
use std::time::{Duration, Instant};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use x_wing::{
    kem::{Decapsulate, Decapsulator, Encapsulate},
    KeyExport,
};
use zeroize::Zeroizing;

const RECORD: &str = "WalletVault/TPMRecord/2";
pub const REQUEST: &str = "WalletVault/TPMRequest/1";
pub const FILE_VERSION: u32 = 4;

pub mod compact;
const MAX_PACKET: usize = 120_000;
const MAX_BLOB: usize = 8192;
const TTL_MS: u64 = 600_000;
const MASK: u64 = (1 << 60) - 1;
const ALPHABET: &[u8; 32] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

/// Only a protected TPM object should implement this for qualification builds.
/// Tests may use explicitly synthetic backends. This trait is not a UI OTP gate:
/// without the real K2, the independent record AEAD will not open.
pub trait SealedKeyGate {
    fn seal(&mut self, key: &[u8; 32], authorization: &[u8; 8]) -> Result<Vec<u8>>;
    fn unseal(&mut self, blob: &[u8], authorization: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>>;
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Recipient {
    pub source_root_id: String,
    pub identity_public: String,
    pub public_key: String,
}
impl Recipient {
    pub fn id(&self) -> Result<String> {
        let public = decode(&self.public_key)?;
        let identity = hex::decode(&self.identity_public).map_err(|_| Error::Authentication)?;
        if identity.len() != 32
            || digest(&identity) != self.source_root_id
            || public.len() != x_wing::ENCAPSULATION_KEY_SIZE
            || hex::decode(&self.source_root_id).map_or(true, |v| v.len() != 32)
        {
            return Err(Error::Authentication);
        }
        x_wing::EncapsulationKey::try_from(public.as_slice()).map_err(|_| Error::Authentication)?;
        Ok(digest(&public))
    }
}
fn private(root: &[u8; 32]) -> Result<x_wing::DecapsulationKey> {
    let seed = manual_channel::mac(
        root,
        b"WalletVault/TPMShort/phone-recipient-seed/v1\0",
        b"X-Wing-draft06",
    )?;
    Ok(x_wing::DecapsulationKey::from(*seed))
}
fn root_for(store: &PhoneStore, pin: &str, id: &str) -> Result<Zeroizing<[u8; 32]>> {
    crate::phone::verify_pin(store, pin)?;
    if let Some(wrapped) = &store.manual_root {
        let root = unwrap_factor(&decode(wrapped)?, pin)?;
        if crate::offline_keys::root_id(&root)? == id {
            return Ok(root);
        }
    }
    let root = unwrap_factor(
        &decode(
            store
                .offline_recovery_roots
                .get(id)
                .ok_or(Error::PhoneRequired)?,
        )?,
        pin,
    )?;
    if crate::offline_keys::root_id(&root)? != id {
        return Err(Error::Authentication);
    }
    Ok(root)
}
/// Intended for the initial encrypted USB provisioning reply, never a short code.
pub fn provision(store: &PhoneStore, pin: &str) -> Result<Recipient> {
    crate::phone::verify_pin(store, pin)?;
    let root = unwrap_factor(
        &decode(store.manual_root.as_ref().ok_or(Error::PhoneRequired)?)?,
        pin,
    )?;
    let key = private(&root)?;
    Ok(Recipient {
        source_root_id: crate::offline_keys::root_id(&root)?,
        identity_public: hex::encode(crate::offline_keys::public(&root)?),
        public_key: encode(key.encapsulation_key().to_bytes().as_slice()),
    })
}
fn bound_channel(
    local_private: &[u8],
    remote_public: &str,
    channel: &[u8],
) -> Result<Zeroizing<[u8; 32]>> {
    use snow::resolvers::CryptoResolver;
    if local_private.len() != 32 || channel.len() != 32 {
        return Err(Error::Authentication);
    }
    let remote = hex::decode(remote_public).map_err(|_| Error::Authentication)?;
    if remote.len() != 32 {
        return Err(Error::Authentication);
    }
    let mut dh = snow::resolvers::DefaultResolver
        .resolve_dh(&snow::params::DHChoice::Curve25519)
        .ok_or(Error::Authentication)?;
    dh.set(local_private);
    let mut shared = Zeroizing::new([0; 32]);
    dh.dh(&remote, shared.as_mut())
        .map_err(|_| Error::Authentication)?;
    if bool::from(shared[..].ct_eq(&[0; 32])) {
        return Err(Error::Authentication);
    }
    manual_channel::mac(
        shared.as_ref(),
        b"WalletVault/TPMShort/static-identity-binding/v1\0",
        channel,
    )
}
fn mix(
    secret: &[u8],
    channel: &[u8],
    domain: &[u8],
    context: &[u8],
) -> Result<Zeroizing<[u8; 32]>> {
    let extracted = manual_channel::mac(channel, b"WalletVault/TPMShort/extract/v1\0", secret)?;
    manual_channel::mac(extracted.as_ref(), domain, context)
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Capsule {
    kem: String,
    nonce: String,
    body: String,
}
impl Capsule {
    fn seal(
        recipient: &Recipient,
        channel: &[u8],
        domain: &[u8],
        context: &[u8],
        plaintext: &[u8],
    ) -> Result<Self> {
        recipient.id()?;
        let public = x_wing::EncapsulationKey::try_from(decode(&recipient.public_key)?.as_slice())
            .map_err(|_| Error::Authentication)?;
        let (ct, ss) = public.encapsulate();
        let ss = Zeroizing::new(ss);
        let key = mix(ss.as_slice(), channel, domain, context)?;
        let nonce: [u8; 24] = random_key()[..24]
            .try_into()
            .map_err(|_| Error::Authentication)?;
        Ok(Self {
            kem: encode(ct.as_slice()),
            nonce: encode(&nonce),
            body: encode(&encrypt(&key, &nonce, plaintext, context)?),
        })
    }
    fn open(
        &self,
        private: &x_wing::DecapsulationKey,
        channel: &[u8],
        domain: &[u8],
        context: &[u8],
    ) -> Result<Zeroizing<Vec<u8>>> {
        let ct: x_wing::Ciphertext = decode(&self.kem)?
            .as_slice()
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let ss = Zeroizing::new(private.decapsulate(&ct));
        let key = mix(ss.as_slice(), channel, domain, context)?;
        let nonce: [u8; 24] = decode(&self.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        decrypt(&key, &nonce, &decode(&self.body)?, context)
    }
}

fn auth_context(
    header_hash: &str,
    issuer: &str,
    recipient_id: &str,
    blob_hash: &str,
) -> Result<Vec<u8>> {
    Ok(serde_json::to_vec(&(
        RECORD,
        header_hash,
        issuer,
        recipient_id,
        blob_hash,
    ))?)
}
fn financial_digest(header: &OuterHeader) -> Result<[u8; 32]> {
    let record = header
        .metadata
        .records
        .first()
        .ok_or(Error::Authentication)?;
    financial_descriptor_digest(header.vault_id, u64::from(header.factor_epoch), record)
}
fn financial_descriptor_digest(
    vault_id: Uuid,
    epoch: u64,
    record: &PublicRecord,
) -> Result<[u8; 32]> {
    let bytes = serde_json::to_vec(&(
        "WalletVault/financial-descriptor/1",
        vault_id,
        epoch,
        &record.id,
        &record.asset,
        &record.address,
    ))?;
    hex::decode(digest(&bytes))
        .map_err(|_| Error::Authentication)?
        .try_into()
        .map_err(|_| Error::Authentication)
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct LabRecord {
    protocol: String,
    pub header: OuterHeader,
    pub issuer: String,
    pub recipient: Recipient,
    tpm_blob: String,
    authorization: Capsule,
    recovery_key: Capsule,
    body: String,
}
pub(crate) fn has_verified_native_seal(blob: &[u8]) -> bool {
    #[derive(Deserialize)]
    struct SealVersion<'a> {
        protocol: &'a str,
    }
    crate::tpm_native::is_wrapped(blob)
        || matches!(
            serde_json::from_slice::<SealVersion>(blob),
            Ok(SealVersion {
                protocol: "WalletVault/TPMSealed/2"
            })
        )
}
impl LabRecord {
    pub(crate) fn check_phone_binding(&self, root: &std::path::Path) -> Result<()> {
        let (pair, _) = manual_channel::pairing_data(root, false)?;
        let recipient = crate::tpm_profile::recipient(root)?;
        if pair["desktop_public"].as_str() != Some(self.issuer.as_str())
            || recipient.identity_public != self.recipient.identity_public
            || recipient.id()? != self.recipient.id()?
        {
            return Err(Error::Tpm {
                code: "PHONE_FACTOR_MISMATCH",
                message: "This record does not match the paired phone. Re-bind the TPM records before continuing.",
            });
        }
        if self.header.factor_epoch > 1 && !has_verified_native_seal(&decode(&self.tpm_blob)?) {
            return Err(Error::Tpm {
                code: "TPM_REBIND_REQUIRED",
                message: "This record was restored before native TPM seal verification was introduced. Re-bind the TPM records before continuing.",
            });
        }
        Ok(())
    }
    pub(crate) fn check_native_binding(&self, namespace: Uuid) -> Result<()> {
        crate::tpm_native::NativeGate::bundled(namespace)?.check_binding(&decode(&self.tpm_blob)?)
    }
    pub(crate) fn recovery_entry(&self) -> Result<RecoveryEntry> {
        self.validate()?;
        Ok(RecoveryEntry {
            header: self.header.clone(),
            issuer: self.issuer.clone(),
            recipient_id: self.recipient.id()?,
            source_root_id: self.recipient.source_root_id.clone(),
            tpm_blob_hash: digest(&decode(&self.tpm_blob)?),
            recovery_key: self.recovery_key.clone(),
        })
    }
    pub fn as_vault(&self) -> Result<VaultFile> {
        if self.header.version != FILE_VERSION {
            return Err(Error::Authentication);
        }
        self.validate()?;
        Ok(VaultFile {
            header: self.header.clone(),
            ciphertext: encode(self.text()?.as_bytes()),
        })
    }
    pub fn from_vault(file: &VaultFile) -> Result<Self> {
        if file.header.version != FILE_VERSION {
            return Err(Error::Authentication);
        }
        let text = decode(&file.ciphertext)?;
        let value = Self::parse(std::str::from_utf8(&text).map_err(|_| Error::Authentication)?)?;
        if serde_json::to_vec(&value.header)? != serde_json::to_vec(&file.header)? {
            return Err(Error::Authentication);
        }
        Ok(value)
    }
    fn context(&self) -> Result<Vec<u8>> {
        self.approval_record()?.context()
    }
    fn approval_record(&self) -> Result<ApprovalRecord> {
        Ok(ApprovalRecord {
            header: self.header.clone(),
            issuer: self.issuer.clone(),
            recipient_id: self.recipient.id()?,
            source_root_id: self.recipient.source_root_id.clone(),
            tpm_blob_hash: digest(&decode(&self.tpm_blob)?),
            authorization: self.authorization.clone(),
        })
    }
    fn body_context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            "WalletVault/TPMShort/body/v1",
            self.context()?,
            &self.authorization,
            &self.recovery_key,
        ))?)
    }
    pub fn hash(&self) -> Result<String> {
        Ok(digest(&serde_json::to_vec(self)?))
    }
    pub fn text(&self) -> Result<String> {
        Ok(serde_json::to_string(self)?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > MAX_PACKET {
            return Err(Error::Invalid("TPM lab record too large"));
        }
        let file: Self = serde_json::from_str(text)?;
        file.validate()?;
        Ok(file)
    }
    fn validate(&self) -> Result<()> {
        self.header.validate()?;
        if self.protocol != RECORD
            || self.header.phone_only
            || self.header.recovery_policy != "strict_pin"
            || decode(&self.header.nonce)?.len() != 24
            || hex::decode(&self.issuer).map_or(true, |v| v.len() != 32)
            || decode(&self.tpm_blob)?.is_empty()
            || decode(&self.tpm_blob)?.len() > MAX_BLOB
            || decode(&self.body)?.len() < 16
        {
            return Err(Error::Authentication);
        }
        self.recipient.id()?;
        for capsule in [&self.authorization, &self.recovery_key] {
            if decode(&capsule.kem)?.len() != x_wing::CIPHERTEXT_SIZE
                || decode(&capsule.nonce)?.len() != 24
                || decode(&capsule.body)?.len() > 64
            {
                return Err(Error::Authentication);
            }
        }
        if decode(&self.authorization.body)?.len() != 56
            || decode(&self.recovery_key.body)?.len() != 48
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    /// Offline creation: requires only the enrolled public recipient and PC gate.
    /// Both capsules are strong, full-size encrypted setup data, never 12-character encryption keys.
    pub fn create(
        gate: &mut impl SealedKeyGate,
        header: OuterHeader,
        inner: &[u8],
        issuer: &str,
        channel: &[u8],
        recipient: Recipient,
    ) -> Result<Self> {
        Self::create_with_readback(
            gate,
            header,
            inner,
            issuer,
            channel,
            recipient,
            |_, _, _| Ok(()),
        )
    }

    fn create_with_readback(
        gate: &mut impl SealedKeyGate,
        mut header: OuterHeader,
        inner: &[u8],
        issuer: &str,
        channel: &[u8],
        recipient: Recipient,
        readback: impl FnOnce(&Self, &[u8; 8], &mut dyn SealedKeyGate) -> Result<()>,
    ) -> Result<Self> {
        if channel.len() != 32 || inner.len() > 65_536 {
            return Err(Error::Authentication);
        }
        header.nonce = encode(&random_key()[..24]);
        header.validate()?;
        let key = random_key();
        let authorization = Zeroizing::new((OsRng.next_u64() & MASK).to_be_bytes());
        let blob = gate.seal(&key, &authorization)?;
        if blob.is_empty() || blob.len() > MAX_BLOB {
            return Err(Error::Authentication);
        }
        let empty = Capsule {
            kem: String::new(),
            nonce: String::new(),
            body: String::new(),
        };
        let mut file = Self {
            protocol: RECORD.into(),
            header,
            issuer: issuer.into(),
            recipient,
            tpm_blob: encode(&blob),
            authorization: empty.clone(),
            recovery_key: empty,
            body: String::new(),
        };
        let context = file.context()?;
        let mut authorization_payload = Zeroizing::new(Vec::with_capacity(40));
        authorization_payload.extend_from_slice(authorization.as_ref());
        authorization_payload.extend_from_slice(&financial_digest(&file.header)?);
        file.authorization = Capsule::seal(
            &file.recipient,
            channel,
            b"WalletVault/TPMShort/object-auth/v1\0",
            &context,
            &authorization_payload,
        )?;
        file.recovery_key = Capsule::seal(
            &file.recipient,
            channel,
            b"WalletVault/TPMShort/recovery-k2/v1\0",
            &context,
            key.as_ref(),
        )?;
        let nonce: [u8; 24] = decode(&file.header.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        file.body = encode(&encrypt(&key, &nonce, inner, &file.body_context()?)?);
        file.validate()?;
        readback(&file, &authorization, gate)?;
        Ok(file)
    }
    pub(crate) fn reseal_native(
        &self,
        gate: &mut impl SealedKeyGate,
        inner: &[u8],
        channel: &[u8],
        readback: impl FnOnce(&Self, &[u8; 8], &mut dyn SealedKeyGate) -> Result<()>,
    ) -> Result<Self> {
        Self::create_with_readback(
            gate,
            self.header.clone(),
            inner,
            &self.issuer,
            channel,
            self.recipient.clone(),
            readback,
        )
    }
    pub(crate) fn verify_native_readback(
        &self,
        gate: &mut dyn SealedKeyGate,
        auth: &[u8; 8],
        master: &crate::master::Master,
        original: &[u8],
    ) -> Result<()> {
        let seed = gate.unseal(&decode(&self.tpm_blob)?, auth)?;
        let read = self.open_after_native_approval(&seed, master)?;
        if !bool::from(read.as_slice().ct_eq(original)) {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    pub(crate) fn legacy_native_seal(&self) -> Result<bool> {
        Ok(crate::tpm_native::is_legacy(&decode(&self.tpm_blob)?))
    }
    pub(crate) fn open_after_native_approval(
        &self,
        factor: &[u8; 32],
        master: &crate::master::Master,
    ) -> Result<Zeroizing<Vec<u8>>> {
        let key = crate::tpm_native::open_record_key(&decode(&self.tpm_blob)?, factor, master)?;
        self.open_with(&key)
    }
    pub(crate) fn open_with(&self, key: &[u8; 32]) -> Result<Zeroizing<Vec<u8>>> {
        self.validate()?;
        let nonce: [u8; 24] = decode(&self.header.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        decrypt(key, &nonce, &decode(&self.body)?, &self.body_context()?)
    }
    /// Recovery SETUP ONLY: yields K2 on phone, to be sent through a full encrypted
    /// recovery file, never returned in a short response or displayed to the user.
    pub fn recovery_factor_on_phone(
        &self,
        store: &PhoneStore,
        pin: &str,
    ) -> Result<Zeroizing<[u8; 32]>> {
        self.validate()?;
        let root = root_for(store, pin, &self.recipient.source_root_id)?;
        let key = private(&root)?;
        if encode(key.encapsulation_key().to_bytes().as_slice()) != self.recipient.public_key {
            return Err(Error::Authentication);
        }
        let channel = manual_channel::mac(
            root.as_ref(),
            b"WalletVault/manual-channel/v3\0",
            self.issuer.as_bytes(),
        )?;
        let value = self.recovery_key.open(
            &key,
            channel.as_ref(),
            b"WalletVault/TPMShort/recovery-k2/v1\0",
            &self.context()?,
        )?;
        let k2 = Zeroizing::new(
            value
                .as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        );
        let _still_password_encrypted = self.open_with(&k2)?;
        Ok(k2)
    }
    /// Setup-only new-PC re-protection after a FULL encrypted recovery transfer.
    /// Does not export the phone root or bypass the still-encrypted password layer.
    pub fn reprotect_after_recovery(
        &self,
        recovered_k2: &[u8; 32],
        new_gate: &mut impl SealedKeyGate,
        new_issuer: &str,
        new_channel: &[u8],
        new_recipient: Recipient,
    ) -> Result<Self> {
        let inner = self.open_with(recovered_k2)?;
        let mut header = self.header.clone();
        header.factor_epoch = header
            .factor_epoch
            .checked_add(1)
            .ok_or(Error::Invalid("factor epoch exhausted"))?;
        Self::create(
            new_gate,
            header,
            &inner,
            new_issuer,
            new_channel,
            new_recipient,
        )
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RecoveryEntry {
    pub header: OuterHeader,
    issuer: String,
    recipient_id: String,
    source_root_id: String,
    tpm_blob_hash: String,
    recovery_key: Capsule,
}
impl RecoveryEntry {
    pub(crate) fn recover(&self, root: &[u8; 32]) -> Result<Zeroizing<[u8; 32]>> {
        self.header.validate()?;
        if self.header.version != FILE_VERSION
            || self.source_root_id != crate::offline_keys::root_id(root)?
        {
            return Err(Error::Authentication);
        }
        let private = private(root)?;
        if digest(private.encapsulation_key().to_bytes().as_slice()) != self.recipient_id {
            return Err(Error::Authentication);
        }
        let channel = manual_channel::mac(
            root,
            b"WalletVault/manual-channel/v3\0",
            self.issuer.as_bytes(),
        )?;
        let context = auth_context(
            &digest(&serde_json::to_vec(&self.header)?),
            &self.issuer,
            &self.recipient_id,
            &self.tpm_blob_hash,
        )?;
        let value = self.recovery_key.open(
            &private,
            channel.as_ref(),
            b"WalletVault/TPMShort/recovery-k2/v1\0",
            &context,
        )?;
        Ok(Zeroizing::new(
            value
                .as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct ArchiveCapsule {
    recipient: Recipient,
    capsule: Capsule,
}
pub(crate) fn validate_archive_capsule(text: &str) -> Result<Recipient> {
    if text.len() > crate::format::MAX_DOCUMENT {
        return Err(Error::Authentication);
    }
    let capsule: ArchiveCapsule = serde_json::from_slice(&decode(text)?)?;
    capsule.recipient.id()?;
    if decode(&capsule.capsule.kem)?.len() != x_wing::CIPHERTEXT_SIZE
        || decode(&capsule.capsule.nonce)?.len() != 24
        || decode(&capsule.capsule.body)?.len() < 16
        || decode(&capsule.capsule.body)?.len() > crate::format::MAX_DOCUMENT
    {
        return Err(Error::Authentication);
    }
    Ok(capsule.recipient)
}
pub(crate) fn seal_archive_capsule(
    recipient: Recipient,
    channel: &[u8],
    context: &[u8],
    payload: &[u8],
) -> Result<String> {
    if payload.len() > crate::format::MAX_DOCUMENT / 2 {
        return Err(Error::Invalid("Recovery manifest exceeds safe size"));
    }
    let bound = serde_json::to_vec(&("WalletVault/TPMArchive/1", context, &recipient))?;
    let capsule = Capsule::seal(
        &recipient,
        channel,
        b"WalletVault/TPMArchive/key/v1\0",
        &bound,
        payload,
    )?;
    Ok(encode(&serde_json::to_vec(&ArchiveCapsule {
        recipient,
        capsule,
    })?))
}
pub(crate) fn open_archive_capsule(
    text: &str,
    root: &[u8; 32],
    issuer: &str,
    context: &[u8],
) -> Result<Zeroizing<Vec<u8>>> {
    let recipient = validate_archive_capsule(text)?;
    if recipient.source_root_id != crate::offline_keys::root_id(root)? {
        return Err(Error::Authentication);
    }
    let key = private(root)?;
    if encode(key.encapsulation_key().to_bytes().as_slice()) != recipient.public_key {
        return Err(Error::Authentication);
    }
    let channel = manual_channel::mac(root, b"WalletVault/manual-channel/v3\0", issuer.as_bytes())?;
    let bound = serde_json::to_vec(&("WalletVault/TPMArchive/1", context, &recipient))?;
    let capsule: ArchiveCapsule = serde_json::from_slice(&decode(text)?)?;
    capsule.capsule.open(
        &key,
        channel.as_ref(),
        b"WalletVault/TPMArchive/key/v1\0",
        &bound,
    )
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(tag = "action", rename_all = "snake_case", deny_unknown_fields)]
pub enum Action {
    Verify,
    Import,
    MoneroView,
    MoneroExchangeImages {
        exchange: crate::monero_transfer::ExchangeApproval,
    },
    ChangePassword,
    ExportPrivateKey,
    Sign {
        plan: crate::transactions::TransferPlan,
    },
    /// Explicitly approve refreshing ONLY the recent Solana blockhash at signing.
    SignSolanaFreshBlockhash {
        plan: crate::transactions::TransferPlan,
    },
}
impl Action {
    fn describe(&self, header: &OuterHeader) -> Result<serde_json::Value> {
        let mut value = serde_json::json!({"operation":match self{Self::Verify=>"verify",Self::Import=>"import_key",Self::MoneroView=>"monero_view",Self::MoneroExchangeImages{..}=>"monero_exchange_images",Self::ChangePassword=>"change_vault_password",Self::ExportPrivateKey=>"export_private_key",Self::Sign{..}|Self::SignSolanaFreshBlockhash{..}=>"sign_transfer"},"metadata":header.metadata});
        if let Self::MoneroExchangeImages { exchange } = self {
            value["exchange"] = exchange.summary(&header.metadata.records[0])?;
        }
        if let Self::Sign { plan } | Self::SignSolanaFreshBlockhash { plan } = self {
            value["transfer"] = plan.summary(&header.metadata.records[0])?;
            value["allow_recent_blockhash_refresh"] =
                serde_json::json!(matches!(self, Self::SignSolanaFreshBlockhash { .. }));
        }
        Ok(value)
    }
    fn validate(&self, file: &LabRecord) -> Result<()> {
        self.validate_record(&file.header.metadata.records[0])
    }
    fn validate_record(&self, record: &PublicRecord) -> Result<()> {
        if let Self::MoneroExchangeImages { exchange } = self {
            exchange.validate(record)?;
        }
        if let Self::Sign { plan } | Self::SignSolanaFreshBlockhash { plan } = self {
            plan.validate(record)?;
            if matches!(self, Self::SignSolanaFreshBlockhash { .. })
                && !plan.supports_recent_blockhash_refresh()
            {
                return Err(Error::Authentication);
            }
        }
        Ok(())
    }
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Request {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub source_root_id: String,
    pub recipient_id: String,
    pub preview: serde_json::Value,
    pub counter: u64,
    pub issued_ms: u64,
    pub expires_ms: u64,
    kem: String,
    nonce: String,
    body: String,
    tag: String,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Payload {
    file: ApprovalRecord,
    action: Action,
}
/// Daily QR needs no financial ciphertext, TPM private blob or recovery capsule.
/// Its auth capsule authenticates the same creation context as the full record.
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct ApprovalRecord {
    header: OuterHeader,
    issuer: String,
    recipient_id: String,
    source_root_id: String,
    tpm_blob_hash: String,
    authorization: Capsule,
}
impl ApprovalRecord {
    fn context(&self) -> Result<Vec<u8>> {
        auth_context(
            &digest(&serde_json::to_vec(&self.header)?),
            &self.issuer,
            &self.recipient_id,
            &self.tpm_blob_hash,
        )
    }
    fn validate(&self) -> Result<()> {
        self.header.validate()?;
        if self.header.phone_only || self.header.recovery_policy != "strict_pin" {
            return Err(Error::Authentication);
        }
        for value in [
            &self.issuer,
            &self.recipient_id,
            &self.source_root_id,
            &self.tpm_blob_hash,
        ] {
            if hex::decode(value).map_or(true, |v| v.len() != 32) {
                return Err(Error::Authentication);
            }
        }
        if decode(&self.authorization.kem)?.len() != x_wing::CIPHERTEXT_SIZE
            || decode(&self.authorization.nonce)?.len() != 24
            || decode(&self.authorization.body)?.len() != 56
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}
impl Request {
    fn context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            REQUEST,
            self.session_id,
            &self.desktop_public,
            &self.source_root_id,
            &self.recipient_id,
            &self.preview,
            self.counter,
            self.issued_ms,
            self.expires_ms,
            &self.kem,
            &self.nonce,
        ))?)
    }
    fn tag_context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(self.context()?, &self.body))?)
    }
    fn response_context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(self.tag_context()?, &self.tag))?)
    }
    pub fn text(&self) -> Result<String> {
        Ok(serde_json::to_string(self)?)
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        crate::airgap::frame(&self.text()?)
    }
    fn parse(text: &str) -> Result<Self> {
        if text.len() > MAX_PACKET {
            return Err(Error::Invalid("TPM lab QR too large"));
        }
        let value: Self = serde_json::from_str(text)?;
        if value.protocol != REQUEST
            || value.counter == 0
            || value.expires_ms.checked_sub(value.issued_ms) != Some(TTL_MS)
            || decode(&value.kem)?.len() != x_wing::CIPHERTEXT_SIZE
            || decode(&value.nonce)?.len() != 24
            || decode(&value.tag)?.len() != 32
            || hex::decode(&value.desktop_public).map_or(true, |v| v.len() != 32)
            || hex::decode(&value.source_root_id).map_or(true, |v| v.len() != 32)
            || hex::decode(&value.recipient_id).map_or(true, |v| v.len() != 32)
        {
            return Err(Error::Authentication);
        }
        Ok(value)
    }
}
fn response_mask(secret: &[u8], channel: &[u8], request: &Request) -> Result<Zeroizing<u64>> {
    let key = mix(
        secret,
        channel,
        b"WalletVault/TPMShort/response-mask/v1\0",
        &request.response_context()?,
    )?;
    Ok(Zeroizing::new(
        u64::from_be_bytes(key[..8].try_into().map_err(|_| Error::Authentication)?) & MASK,
    ))
}
pub struct DesktopSession {
    pub request: Request,
    mask: Zeroizing<u64>,
    file_hash: String,
    started: Instant,
}
impl DesktopSession {
    pub fn start(
        file: &LabRecord,
        action: Action,
        channel: &[u8],
        counter: u64,
        pc_private: &[u8],
    ) -> Result<Self> {
        file.validate()?;
        action.validate(file)?;
        if channel.len() != 32 || counter == 0 {
            return Err(Error::Authentication);
        }
        if manual_channel::public(pc_private)? != file.issuer {
            return Err(Error::Authentication);
        }
        let bound = bound_channel(pc_private, &file.recipient.identity_public, channel)?;
        let public =
            x_wing::EncapsulationKey::try_from(decode(&file.recipient.public_key)?.as_slice())
                .map_err(|_| Error::Authentication)?;
        let (ct, ss) = public.encapsulate();
        let ss = Zeroizing::new(ss);
        let now = manual_channel::now_ms()?;
        let mut request = Request {
            protocol: REQUEST.into(),
            session_id: Uuid::new_v4(),
            desktop_public: file.issuer.clone(),
            source_root_id: file.recipient.source_root_id.clone(),
            recipient_id: file.recipient.id()?,
            preview: action.describe(&file.header)?,
            counter,
            issued_ms: now,
            expires_ms: now + TTL_MS,
            kem: encode(ct.as_slice()),
            nonce: encode(&random_key()[..24]),
            body: String::new(),
            tag: String::new(),
        };
        let context = request.context()?;
        let key = mix(
            ss.as_slice(),
            bound.as_ref(),
            b"WalletVault/TPMShort/request-key/v1\0",
            &context,
        )?;
        let plain = Zeroizing::new(serde_json::to_vec(&Payload {
            file: file.approval_record()?,
            action,
        })?);
        let nonce: [u8; 24] = decode(&request.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        request.body = encode(&encrypt(&key, &nonce, &plain, &context)?);
        request.tag = encode(
            manual_channel::mac(
                channel,
                b"WalletVault/TPMShort/request-auth/v1\0",
                &request.tag_context()?,
            )?
            .as_ref(),
        );
        Request::parse(&request.text()?)?;
        let mask = response_mask(ss.as_slice(), bound.as_ref(), &request)?;
        Ok(Self {
            request,
            mask,
            file_hash: file.hash()?,
            started: Instant::now(),
        })
    }
    /// Consumes the request even on failure. One unseal attempt, no automatic retry.
    pub fn finish(
        self,
        gate: &mut impl SealedKeyGate,
        file: &LabRecord,
        code: &str,
    ) -> Result<Zeroizing<Vec<u8>>> {
        let key = self.finish_factor(gate, file, code)?;
        file.open_with(&key)
    }
    pub(crate) fn finish_factor(
        self,
        gate: &mut impl SealedKeyGate,
        file: &LabRecord,
        code: &str,
    ) -> Result<Zeroizing<[u8; 32]>> {
        if self.started.elapsed() >= Duration::from_millis(TTL_MS) || file.hash()? != self.file_hash
        {
            return Err(Error::Authentication);
        }
        let value = decode_code(code)?;
        let auth = Zeroizing::new((*value ^ *self.mask).to_be_bytes());
        let key = gate.unseal(&decode(&file.tpm_blob)?, &auth)?;
        if self.started.elapsed() >= Duration::from_millis(TTL_MS) {
            return Err(Error::Authentication);
        }
        let _inner = file.open_with(&key)?;
        if self.started.elapsed() >= Duration::from_millis(TTL_MS) {
            return Err(Error::Authentication);
        }
        Ok(key)
    }
}
pub struct PhoneApproval {
    request: Request,
    file: ApprovalRecord,
    mask: Zeroizing<u64>,
    pub action: Action,
    started: Instant,
}
impl PhoneApproval {
    pub fn open_from_store(text: &str, store: &PhoneStore, pin: &str) -> Result<Self> {
        // Verify the paired channel before performing PIN KDF/KEM work.
        let _ = describe_request(text, store)?;
        let request = Request::parse(text)?;
        let root = root_for(store, pin, &request.source_root_id)?;
        let recipient = Recipient {
            source_root_id: request.source_root_id,
            identity_public: hex::encode(crate::offline_keys::public(&root)?),
            public_key: encode(private(&root)?.encapsulation_key().to_bytes().as_slice()),
        };
        if recipient.id()? != request.recipient_id {
            return Err(Error::Authentication);
        }
        Self::open(text, &recipient, store, pin)
    }
    /// Call only after unlocking the existing hardware-protected phone store.
    /// Root decapsulation needs its WalletVault PIN; no new root is created.
    pub fn open(text: &str, recipient: &Recipient, store: &PhoneStore, pin: &str) -> Result<Self> {
        let started = Instant::now();
        let request = Request::parse(text)?;
        if store.manual_desktops.get(&request.desktop_public) != Some(&true)
            || request.counter
                <= store
                    .manual_counters
                    .get(&request.desktop_public)
                    .copied()
                    .unwrap_or(0)
        {
            return Err(Error::Authentication);
        }
        let channel = Zeroizing::new(decode(
            &store
                .manual_channels
                .get(&request.desktop_public)
                .ok_or(Error::PhoneRequired)?
                .0,
        )?);
        if channel.len() != 32 {
            return Err(Error::Authentication);
        }
        let tag = manual_channel::mac(
            &channel,
            b"WalletVault/TPMShort/request-auth/v1\0",
            &request.tag_context()?,
        )?;
        if !bool::from(decode(&request.tag)?.ct_eq(tag.as_ref())) {
            return Err(Error::Authentication);
        }
        let root = root_for(store, pin, &recipient.source_root_id)?;
        let private = private(&root)?;
        if encode(private.encapsulation_key().to_bytes().as_slice()) != recipient.public_key {
            return Err(Error::Authentication);
        }
        let ct: x_wing::Ciphertext = decode(&request.kem)?
            .as_slice()
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let ss = Zeroizing::new(private.decapsulate(&ct));
        let identity_private = crate::offline_keys::private(&root)?;
        let bound = bound_channel(identity_private.as_ref(), &request.desktop_public, &channel)?;
        let key = mix(
            ss.as_slice(),
            bound.as_ref(),
            b"WalletVault/TPMShort/request-key/v1\0",
            &request.context()?,
        )?;
        let nonce: [u8; 24] = decode(&request.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let plain = decrypt(&key, &nonce, &decode(&request.body)?, &request.context()?)?;
        let payload: Payload = serde_json::from_slice(&plain)?;
        payload.file.validate()?;
        if payload.file.recipient_id != recipient.id()?
            || payload.file.source_root_id != recipient.source_root_id
            || payload.file.issuer != request.desktop_public
            || request.recipient_id != recipient.id()?
            || request.source_root_id != recipient.source_root_id
            || request.preview != payload.action.describe(&payload.file.header)?
        {
            return Err(Error::Authentication);
        }
        payload
            .action
            .validate_record(&payload.file.header.metadata.records[0])?;
        let mask = response_mask(ss.as_slice(), bound.as_ref(), &request)?;
        Ok(Self {
            request,
            file: payload.file,
            mask,
            action: payload.action,
            started,
        })
    }
    /// Caller must persist the returned OS-encrypted store BEFORE showing the code.
    pub fn approve(
        self,
        mut store: PhoneStore,
        pin: &str,
    ) -> Result<(PhoneStore, Zeroizing<String>)> {
        if self.started.elapsed() >= Duration::from_millis(TTL_MS)
            || store.manual_desktops.get(&self.request.desktop_public) != Some(&true)
            || self.request.counter
                <= store
                    .manual_counters
                    .get(&self.request.desktop_public)
                    .copied()
                    .unwrap_or(0)
        {
            return Err(Error::Authentication);
        }
        let root = root_for(&store, pin, &self.file.source_root_id)?;
        let channel = Zeroizing::new(decode(
            &store
                .manual_channels
                .get(&self.request.desktop_public)
                .ok_or(Error::PhoneRequired)?
                .0,
        )?);
        let value = self.file.authorization.open(
            &private(&root)?,
            &channel,
            b"WalletVault/TPMShort/object-auth/v1\0",
            &self.file.context()?,
        )?;
        if value.len() != 40 || !bool::from(value[8..].ct_eq(&financial_digest(&self.file.header)?))
        {
            return Err(Error::Authentication);
        }
        let bytes: [u8; 8] = value[..8].try_into().map_err(|_| Error::Authentication)?;
        let auth = Zeroizing::new(u64::from_be_bytes(bytes));
        if *auth > MASK {
            return Err(Error::Authentication);
        }
        if self.started.elapsed() >= Duration::from_millis(TTL_MS) {
            return Err(Error::Authentication);
        }
        let code = encode_code(*auth ^ *self.mask);
        store
            .manual_counters
            .insert(self.request.desktop_public, self.request.counter);
        Ok((store, code))
    }
}
/// Authenticated with the existing paired PSK before PIN entry. Complete
/// DH/KEM, capsule and preview equality checks MUST still pass in prepare.
pub fn describe_request(text: &str, store: &PhoneStore) -> Result<serde_json::Value> {
    let request = Request::parse(text)?;
    if store.manual_desktops.get(&request.desktop_public) != Some(&true)
        || request.counter
            <= store
                .manual_counters
                .get(&request.desktop_public)
                .copied()
                .unwrap_or(0)
    {
        return Err(Error::Authentication);
    }
    let channel = Zeroizing::new(decode(
        &store
            .manual_channels
            .get(&request.desktop_public)
            .ok_or(Error::PhoneRequired)?
            .0,
    )?);
    let tag = manual_channel::mac(
        &channel,
        b"WalletVault/TPMShort/request-auth/v1\0",
        &request.tag_context()?,
    )?;
    if !bool::from(decode(&request.tag)?.ct_eq(tag.as_ref())) {
        return Err(Error::Authentication);
    }
    Ok(request.preview)
}
fn encode_code(value: u64) -> Zeroizing<String> {
    let mut result = Zeroizing::new(String::with_capacity(12));
    for shift in (0..12).rev() {
        result.push(ALPHABET[((value >> (shift * 5)) & 31) as usize] as char);
    }
    result
}
fn decode_code(code: &str) -> Result<Zeroizing<u64>> {
    if code.len() != 12 {
        return Err(Error::Invalid(
            "Enter exactly 12 Base32 characters, without a prefix",
        ));
    }
    let mut value = Zeroizing::new(0_u64);
    for byte in code.bytes() {
        let position = ALPHABET
            .iter()
            .position(|x| *x == byte)
            .ok_or(Error::Invalid("Use A-Z and 2-7"))?;
        *value = (*value << 5) | position as u64;
    }
    Ok(value)
}

#[cfg(test)]
mod tests {
    use super::*;
    pub(super) const PIN: &str = "72645183";
    pub(super) const PASSWORD: &str = "synthetic password for TPM lab";
    pub(super) const PC_PRIVATE: [u8; 32] = [31; 32];

    // Flow test only, NOT a hardware backend and never compiled into applications.
    pub(super) struct SyntheticGate {
        wrapping: Zeroizing<[u8; 32]>,
        pub(super) calls: usize,
        failures: usize,
    }
    impl SyntheticGate {
        fn new() -> Self {
            Self {
                wrapping: random_key(),
                calls: 0,
                failures: 0,
            }
        }
    }
    impl SealedKeyGate for SyntheticGate {
        fn seal(&mut self, key: &[u8; 32], auth: &[u8; 8]) -> Result<Vec<u8>> {
            let nonce: [u8; 24] = random_key()[..24].try_into().unwrap();
            Ok([nonce.to_vec(), encrypt(&self.wrapping, &nonce, key, auth)?].concat())
        }
        fn unseal(&mut self, blob: &[u8], auth: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
            self.calls += 1;
            if self.failures >= 3 || blob.len() != 72 {
                return Err(Error::Authentication);
            }
            let nonce: [u8; 24] = blob[..24].try_into().unwrap();
            let result = decrypt(&self.wrapping, &nonce, &blob[24..], auth);
            match result {
                Ok(value) => Ok(Zeroizing::new(
                    value
                        .as_slice()
                        .try_into()
                        .map_err(|_| Error::Authentication)?,
                )),
                Err(error) => {
                    self.failures += 1;
                    Err(error)
                }
            }
        }
    }
    fn copy(store: &PhoneStore) -> PhoneStore {
        serde_json::from_slice(&serde_json::to_vec(store).unwrap()).unwrap()
    }
    pub(super) fn fixture() -> Result<(SyntheticGate, PhoneStore, Zeroizing<Vec<u8>>, LabRecord)> {
        fixture_with_pc(&PC_PRIVATE)
    }
    fn fixture_with_pc(
        pc_private: &[u8; 32],
    ) -> Result<(SyntheticGate, PhoneStore, Zeroizing<Vec<u8>>, LabRecord)> {
        let mut store = crate::phone::initialize(PIN)?;
        let root = random_key();
        store.manual_root = Some(encode(&wrap_factor(&root, PIN)?));
        let issuer = manual_channel::public(pc_private)?;
        let channel = manual_channel::mac(
            root.as_ref(),
            b"WalletVault/manual-channel/v3\0",
            issuer.as_bytes(),
        )?;
        store.manual_desktops.insert(issuer.clone(), true);
        store.manual_channels.insert(
            issuer.clone(),
            crate::phone::ChannelSecret(encode(channel.as_ref())),
        );
        let private_key = bs58::encode([7; 32]).into_string();
        let record = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "Synthetic SOL".into(),
            address: crate::addresses::derive_address(&Network::Solana, &private_key)?,
            private_key,
            asset: Asset {
                network: Network::Solana,
                symbol: "SOL".into(),
                contract: None,
                decimals: 9,
            },
        };
        let header = OuterHeader {
            magic: "WalletVault".into(),
            version: VERSION,
            vault_id: Uuid::new_v4(),
            credential_id: None,
            wallet_id: Uuid::new_v4(),
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: String::new(),
            metadata: Metadata {
                name: "TPM lab".into(),
                records: vec![PublicRecord::from(&record)],
            },
            phone_only: false,
        };
        let inner = make_inner_for_header(&header, &[record], PASSWORD)?;
        let recipient = provision(&store, PIN)?;
        let mut gate = SyntheticGate::new();
        let file = LabRecord::create(
            &mut gate,
            header,
            &inner,
            &issuer,
            channel.as_ref(),
            recipient,
        )?;
        Ok((gate, store, Zeroizing::new(channel.to_vec()), file))
    }
    fn approve(
        session: &DesktopSession,
        file: &LabRecord,
        store: PhoneStore,
    ) -> Result<(PhoneStore, Zeroizing<String>)> {
        PhoneApproval::open(&session.request.text()?, &file.recipient, &store, PIN)?
            .approve(store, PIN)
    }
    #[test]
    fn twelve_characters_gate_real_double_decryption_and_local_solana_signing() -> Result<()> {
        let (mut gate, store, channel, file) = fixture()?;
        let from = file.header.metadata.records[0].address.clone();
        let to = crate::addresses::derive_address(
            &Network::Solana,
            &bs58::encode([8; 32]).into_string(),
        )?;
        let plan = crate::transactions::TransferPlan::Solana {
            from,
            to,
            lamports: 10,
            fee_lamports: 5000,
            blockhash: bs58::encode([1; 32]).into_string(),
        };
        let session = DesktopSession::start(
            &file,
            Action::SignSolanaFreshBlockhash { plan: plan.clone() },
            &channel,
            1,
            &PC_PRIVATE,
        )?;
        assert_eq!(
            session.request.preview["allow_recent_blockhash_refresh"],
            true
        );
        let mut changed = session.request.clone();
        changed.preview["allow_recent_blockhash_refresh"] = serde_json::json!(false);
        assert!(PhoneApproval::open(&changed.text()?, &file.recipient, &store, PIN).is_err());
        assert_eq!(gate.calls, 0);
        let (_, code) = approve(&session, &file, store)?;
        assert_eq!(code.len(), 12);
        let inner = session.finish(&mut gate, &file, &code)?;
        assert_eq!(gate.calls, 1);
        let wrapper = VaultFile {
            header: file.header.clone(),
            ciphertext: file.body.clone(),
        };
        assert!(open_inner(&wrapper, &inner, "wrong password").is_err());
        let records = open_inner(&wrapper, &inner, PASSWORD)?;
        let signed = crate::transactions::sign(&plan, &records[0])?;
        crate::transactions::verify(&signed, &file.header.metadata.records[0])?;
        Ok(())
    }
    #[test]
    fn compact_single_qr_keeps_full_kems_financial_binding_and_real_double_decryption() -> Result<()>
    {
        let (mut gate, store, channel, file) = fixture()?;
        let plan = crate::transactions::TransferPlan::Solana {
            from: file.header.metadata.records[0].address.clone(),
            to: crate::addresses::derive_address(
                &Network::Solana,
                &bs58::encode([8; 32]).into_string(),
            )?,
            lamports: 10,
            fee_lamports: 5000,
            blockhash: bs58::encode([1; 32]).into_string(),
        };
        let session = compact::DesktopSession::start(
            &file,
            Action::SignSolanaFreshBlockhash { plan: plan.clone() },
            &channel,
            1,
            &PC_PRIVATE,
        )?;
        assert_eq!(session.request.frames()?.len(), 1);
        assert!(session.request.bytes()?.len() <= compact::MAX_QR);
        let text = session.request.text()?;
        assert_eq!(
            compact::describe_request(&text, &store)?["transfer"],
            plan.summary(&file.header.metadata.records[0])?
        );
        assert!(compact::PhoneApproval::open_from_store(&text, &store, "00000000").is_err());
        let approval = compact::PhoneApproval::open_from_store(&text, &store, PIN)?;
        let (updated, code) = approval.approve(store)?;
        assert_eq!(code.len(), 12);
        assert_eq!(gate.calls, 0);
        assert!(compact::PhoneApproval::open_from_store(&text, &updated, PIN).is_err());
        let inner = session.finish(&mut gate, &file, &code)?;
        assert_eq!(gate.calls, 1);
        let wrapper = VaultFile {
            header: file.header.clone(),
            ciphertext: String::new(),
        };
        let records = open_inner(&wrapper, &inner, PASSWORD)?;
        let signed = crate::transactions::sign(&plan, &records[0])?;
        crate::transactions::verify(&signed, &file.header.metadata.records[0])?;
        Ok(())
    }
    #[test]
    fn wrong_pin_cannot_produce_a_reply_or_call_gate() -> Result<()> {
        let (gate, store, channel, file) = fixture()?;
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        assert!(PhoneApproval::open(
            &session.request.text()?,
            &file.recipient,
            &store,
            "87654321"
        )
        .is_err());
        let approval = PhoneApproval::open(&session.request.text()?, &file.recipient, &store, PIN)?;
        assert!(approval.approve(copy(&store), "87654321").is_err());
        assert_eq!(gate.calls, 0);
        assert!(store.manual_counters.is_empty());
        Ok(())
    }
    #[test]
    fn invalid_alphabet_and_prefix_fail_before_hardware_attempt() -> Result<()> {
        let (mut gate, _store, channel, file) = fixture()?;
        for invalid in [
            "",
            "AAAAAAAAAAA",
            "AAAAAAAAAAAAA",
            "000000000000",
            "AAAAAAAAAAA9",
            "WV3C ABCDEFGHIJKL",
        ] {
            let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
            assert!(session.finish(&mut gate, &file, invalid).is_err());
        }
        assert_eq!(gate.calls, 0);
        Ok(())
    }
    #[test]
    fn wrong_valid_shape_code_reaches_gate_once_but_never_unseals_key() -> Result<()> {
        let (mut gate, store, channel, file) = fixture()?;
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let (_, correct) = approve(&session, &file, store)?;
        let wrong = encode_code(*decode_code(&correct)? ^ 1);
        assert!(session.finish(&mut gate, &file, &wrong).is_err());
        assert_eq!(gate.calls, 1);
        assert_eq!(gate.failures, 1);
        Ok(())
    }
    #[test]
    fn accepted_phone_counter_prevents_reopening_the_same_qr() -> Result<()> {
        let (_, store, channel, file) = fixture()?;
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let (store, _) = approve(&session, &file, store)?;
        assert!(
            PhoneApproval::open(&session.request.text()?, &file.recipient, &store, PIN).is_err()
        );
        Ok(())
    }
    #[test]
    fn old_response_does_not_authorize_a_fresh_request() -> Result<()> {
        let (mut gate, store, channel, file) = fixture()?;
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let (_, old) = approve(&session, &file, store)?;
        let another = DesktopSession::start(&file, Action::Verify, &channel, 2, &PC_PRIVATE)?;
        assert!(another.finish(&mut gate, &file, &old).is_err());
        assert_eq!(gate.calls, 1);
        assert_eq!(gate.failures, 1);
        Ok(())
    }
    #[test]
    fn modified_request_and_different_recipient_fail_on_phone() -> Result<()> {
        let (_, store, channel, file) = fixture()?;
        let mut session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        session.request.counter += 1;
        assert!(
            PhoneApproval::open(&session.request.text()?, &file.recipient, &store, PIN).is_err()
        );
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let other = x_wing::DecapsulationKey::from(*random_key());
        let recipient = Recipient {
            source_root_id: file.recipient.source_root_id.clone(),
            identity_public: file.recipient.identity_public.clone(),
            public_key: encode(other.encapsulation_key().to_bytes().as_slice()),
        };
        assert!(PhoneApproval::open(&session.request.text()?, &recipient, &store, PIN).is_err());
        Ok(())
    }
    #[test]
    fn tpm_blob_swap_fails_before_a_short_response_is_created() -> Result<()> {
        let (_, store, channel, mut file) = fixture()?;
        let mut blob = decode(&file.tpm_blob)?;
        blob[0] ^= 1;
        file.tpm_blob = encode(&blob);
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let approval = PhoneApproval::open(&session.request.text()?, &file.recipient, &store, PIN)?;
        assert!(approval.approve(store, PIN).is_err());
        Ok(())
    }
    #[test]
    fn expiry_and_wrong_record_fail_without_hardware_attempt() -> Result<()> {
        let (mut gate, _, channel, file) = fixture()?;
        let mut expired = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        expired.started -= Duration::from_millis(TTL_MS + 1);
        assert!(expired.finish(&mut gate, &file, "AAAAAAAAAAAA").is_err());
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let mut different = file.clone();
        different.header.metadata.name = "changed".into();
        assert!(session
            .finish(&mut gate, &different, "AAAAAAAAAAAA")
            .is_err());
        assert_eq!(gate.calls, 0);
        Ok(())
    }
    #[test]
    fn backup_capsule_recovers_full_k2_on_phone_without_any_tpm() -> Result<()> {
        let (_, store, channel, file) = fixture()?;
        let mut wrong_machine = SyntheticGate::new();
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let (_, code) = approve(&session, &file, copy(&store))?;
        assert!(session.finish(&mut wrong_machine, &file, &code).is_err());
        let key = file.recovery_factor_on_phone(&store, PIN)?;
        let inner = file.open_with(&key)?;
        let wrapper = VaultFile {
            header: file.header.clone(),
            ciphertext: file.body.clone(),
        };
        assert_eq!(open_inner(&wrapper, &inner, PASSWORD)?.len(), 1);
        assert!(file.recovery_factor_on_phone(&store, "87654321").is_err());
        Ok(())
    }
    #[test]
    fn lab_format_cannot_be_read_as_a_legacy_financial_record() -> Result<()> {
        let (_, _, _, file) = fixture()?;
        let text = file.text()?;
        assert!(VaultFile::parse(text.as_bytes()).is_err());
        assert_eq!(LabRecord::parse(&text)?.hash()?, file.hash()?);
        Ok(())
    }
    #[test]
    fn persistent_pc_tokens_without_kem_secret_do_not_recreate_the_request_mask() -> Result<()> {
        let (_, _, channel, file) = fixture()?;
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let bound = bound_channel(&PC_PRIVATE, &file.recipient.identity_public, &channel)?;
        let wrong = response_mask(&[0; 32], bound.as_ref(), &session.request)?;
        assert_ne!(*wrong, *session.mask);
        // This checks separation/plumbing, NOT a proof of KEM security.
        Ok(())
    }
    #[test]
    fn actual_pc_private_token_is_required_to_construct_the_request() -> Result<()> {
        let (_, _, channel, file) = fixture()?;
        assert!(DesktopSession::start(&file, Action::Verify, &channel, 1, &[32; 32]).is_err());
        assert!(DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE).is_ok());
        Ok(())
    }
    #[test]
    fn new_pc_reprotection_keeps_password_layer_and_requires_new_gate() -> Result<()> {
        let (old_gate, old_phone, old_channel, original) = fixture()?;
        let recovered = original.recovery_factor_on_phone(&old_phone, PIN)?;
        // A newly paired synthetic phone/root/PC identity, not the original TPM.
        let new_private = [32; 32];
        let (mut new_gate, new_phone, new_channel, new_template) = fixture_with_pc(&new_private)?;
        let restored = original.reprotect_after_recovery(
            &recovered,
            &mut new_gate,
            &new_template.issuer,
            &new_channel,
            new_template.recipient,
        )?;
        assert_eq!(
            restored.header.factor_epoch,
            original.header.factor_epoch + 1
        );
        assert_ne!(restored.header.nonce, original.header.nonce);
        let session =
            DesktopSession::start(&restored, Action::Verify, &new_channel, 1, &new_private)?;
        let (_, code) = approve(&session, &restored, new_phone)?;
        let inner = session.finish(&mut new_gate, &restored, &code)?;
        let wrapper = VaultFile {
            header: restored.header.clone(),
            ciphertext: String::new(),
        };
        assert!(open_inner(&wrapper, &inner, "wrong PC password").is_err());
        assert_eq!(open_inner(&wrapper, &inner, PASSWORD)?.len(), 1);
        let session =
            DesktopSession::start(&original, Action::Verify, &old_channel, 1, &PC_PRIVATE)?;
        let (_, code) = approve(&session, &original, old_phone)?;
        // Wrong host/device cannot use the original TPM blob with the right code.
        assert!(session.finish(&mut new_gate, &original, &code).is_err());
        assert_eq!(old_gate.calls, 0);
        // The original record remains available; no in-place migration occurred.
        assert!(original.open_with(&recovered).is_ok());
        Ok(())
    }
    #[test]
    fn historical_root_can_open_its_recovery_capsule_without_replacing_current_root() -> Result<()>
    {
        let (_, mut store, _, file) = fixture()?;
        let old = store.manual_root.take().unwrap();
        store
            .offline_recovery_roots
            .insert(file.recipient.source_root_id.clone(), old);
        store.manual_root = Some(encode(&wrap_factor(&random_key(), PIN)?));
        let before = store.manual_root.clone();
        let recovered = file.recovery_factor_on_phone(&store, PIN)?;
        assert!(file.open_with(&recovered).is_ok());
        assert_eq!(store.manual_root, before);
        assert_ne!(provision(&store, PIN)?.id()?, file.recipient.id()?);
        Ok(())
    }
}
