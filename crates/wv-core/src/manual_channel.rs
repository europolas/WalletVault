//! Standalone, manually returned Noise messages. Enrollment is a CONFIDENTIAL
//! physical channel: the initial words carry a shared channel key, never a K2/root.
//! The 256-bit PSK protects recorded QR traffic even if DH is later broken; it is
//! not a claim that blockchain signatures, leaked PSKs, or compromised PCs are PQ safe.
use crate::{crypto::*, format::*, phone::PhoneStore, storage::*, Error, Result};
use hmac::{Hmac, Mac};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::Sha256;
use std::{
    path::Path,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::Zeroizing;

pub const PROTOCOL: &str = "WalletVault/Manual/3";
const PATTERN: &str = "Noise_KNpsk0_25519_ChaChaPoly_SHA256";
pub const TTL: Duration = Duration::from_secs(600);
#[cfg(test)]
thread_local! { static TEST_WALL_CLOCK: std::cell::Cell<Option<u64>> = const { std::cell::Cell::new(None) }; }
#[cfg(test)]
pub(crate) fn with_test_wall_clock<T>(time: u64, action: impl FnOnce() -> T) -> T {
    struct Restore(Option<u64>);
    impl Drop for Restore {
        fn drop(&mut self) {
            TEST_WALL_CLOCK.set(self.0);
        }
    }
    let _restore = Restore(TEST_WALL_CLOCK.replace(Some(time)));
    action()
}
pub(crate) fn now_ms() -> Result<u64> {
    #[cfg(test)]
    if let Some(time) = TEST_WALL_CLOCK.get() {
        return Ok(time);
    }
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| Error::Authentication)?
        .as_millis()
        .try_into()
        .map_err(|_| Error::Authentication)
}
pub(crate) fn public(private: &[u8]) -> Result<String> {
    use snow::resolvers::CryptoResolver;
    let mut dh = snow::resolvers::DefaultResolver
        .resolve_dh(&snow::params::DHChoice::Curve25519)
        .ok_or(Error::Authentication)?;
    dh.set(private);
    Ok(hex::encode(dh.pubkey()))
}
pub(crate) fn mac(key: &[u8], domain: &[u8], bytes: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    let mut h = <Hmac<Sha256> as Mac>::new_from_slice(key).map_err(|_| Error::Authentication)?;
    h.update(domain);
    h.update(bytes);
    Ok(Zeroizing::new(h.finalize().into_bytes().into()))
}
pub(crate) fn identity(root: &Path) -> Result<Zeroizing<Vec<u8>>> {
    Store::new(root)?;
    let path = root.join("manual.identity");
    if !crate::profile_fs::exists(&path) {
        let key = crate::protocol::keypair()?;
        let private = Zeroizing::new(key.private);
        atomic_create(&path, &wv_platform::protect_local(&private)?)?;
    }
    let value = wv_platform::unprotect_local(&bounded_read(&path, 4096)?)?;
    if value.len() != 32 {
        return Err(Error::Authentication);
    }
    Ok(value)
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct PairChallenge {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub challenge: String,
    pub issued_ms: u64,
    pub expires_ms: u64,
}
impl PairChallenge {
    fn validate(&self) -> Result<()> {
        if ![
            "WalletVault/ManualPair/3",
            "WalletVault/ManualPair/4",
            "WalletVault/ManualPair/5",
            "WalletVault/ManualPair/6",
        ]
        .contains(&self.protocol.as_str())
            || !matches!(
                self.expires_ms.checked_sub(self.issued_ms),
                Some(300_000 | 600_000)
            )
            || hex::decode(&self.desktop_public).map_or(true, |b| b.len() != 32)
            || decode(&self.challenge).map_or(true, |b| b.len() != 32)
            || (self.protocol == "WalletVault/ManualPair/6" && !cfg!(feature = "tpm-short"))
        {
            return Err(Error::Invalid("invalid manual pairing challenge"));
        }
        // The offline phone may have an arbitrary wall clock. Validate the
        // declared lifetime above; PC acceptance uses this session's Instant.
        Ok(())
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        crate::airgap::frame(&serde_json::to_string(self)?)
    }
}
pub struct PairSession {
    pub challenge: PairChallenge,
    started: Instant,
}
impl PairSession {
    pub fn start(root: &Path) -> Result<Self> {
        if crate::profile_fs::exists(root.join("phone.pairing")) {
            return Err(Error::Invalid(
                "phone already paired; explicit reset is required",
            ));
        }
        let private = identity(root)?;
        let issued_ms = now_ms()?;
        Ok(Self {
            challenge: PairChallenge {
                protocol: "WalletVault/ManualPair/4".into(),
                session_id: Uuid::new_v4(),
                desktop_public: public(&private)?,
                challenge: encode(random_key().as_ref()),
                issued_ms,
                expires_ms: issued_ms + 600_000,
            },
            started: Instant::now(),
        })
    }
    /// Current strict-PIN-only profile needs one public recipient, not two.
    pub fn start_compact(root: &Path) -> Result<Self> {
        let mut session = Self::start(root)?;
        session.challenge.protocol = "WalletVault/ManualPair/5".into();
        Ok(session)
    }
    pub fn remaining(&self) -> Result<Duration> {
        TTL.checked_sub(self.started.elapsed())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("manual session expired"))
    }
    pub fn deadline(&self) -> Instant {
        self.started + TTL
    }
    pub fn finish(self, root: &Path, response: &str) -> Result<Value> {
        self.remaining()?;
        let unified = self.challenge.protocol == "WalletVault/ManualPair/6";
        #[cfg(feature = "tpm-short")]
        let bundle = if unified {
            Some(UsbSetupResponse::parse(response)?)
        } else {
            None
        };
        #[cfg(feature = "tpm-short")]
        let response = bundle
            .as_ref()
            .map_or(response, |b| b.pairing_response.as_str());
        let bytes = crate::manual_words::decode(response)?;
        let compact = self.challenge.protocol == "WalletVault/ManualPair/5" || unified;
        let modern = self.challenge.protocol == "WalletVault/ManualPair/4";
        if bytes.len()
            != if compact {
                80
            } else if modern {
                113
            } else {
                48
            }
            || (modern && bytes[0] != 1)
        {
            return Err(Error::Invalid("invalid pairing response length"));
        }
        let (channel, public_keys, received_tag) = if compact {
            (&bytes[..32], &bytes[32..64], &bytes[64..])
        } else if modern {
            (&bytes[1..33], &bytes[33..97], &bytes[97..])
        } else {
            (&bytes[..32], &bytes[0..0], &bytes[32..])
        };
        let mut context = serde_json::to_vec(&self.challenge)?;
        context.extend_from_slice(public_keys);
        #[cfg(feature = "tpm-short")]
        if let Some(bundle) = &bundle {
            if bundle.recipient.identity_public != hex::encode(public_keys)
                || bundle.recipient.source_root_id != digest(public_keys)
            {
                return Err(Error::Authentication);
            }
            context.extend_from_slice(&serde_json::to_vec(&bundle.recipient)?);
        }
        let tag = mac(
            channel,
            if unified {
                b"WalletVault/ManualPair/context/v6\0"
            } else if compact {
                b"WalletVault/ManualPair/context/v5\0"
            } else if modern {
                b"WalletVault/ManualPair/context/v4\0"
            } else {
                b"WalletVault/ManualPair/context/v3\0"
            },
            &context,
        )?;
        if !bool::from(received_tag.ct_eq(&tag[..16])) {
            return Err(Error::Authentication);
        }
        let code = digest(&tag[..])[..20].to_owned();
        let mut pending = json!({"protocol":PROTOCOL,"transport":"manual_noise_kn_psk0","desktop_public":self.challenge.desktop_public,"phone_public":digest(channel),"protected_key":encode(&wv_platform::protect_local(channel)?),"protection":wv_platform::protection_name(),"code":code});
        if compact {
            pending["offline_strict_public"] = json!(hex::encode(public_keys));
        }
        #[cfg(feature = "tpm-short")]
        if let Some(bundle) = bundle {
            pending["tpm_recipient"] = serde_json::to_value(bundle.recipient)?;
        }
        if modern {
            pending["offline_strict_public"] = json!(hex::encode(&public_keys[..32]));
            pending["offline_no_backup_public"] = json!(hex::encode(&public_keys[32..]));
        }
        if crate::profile_fs::exists(root.join("pair.pending")) {
            crate::profile_fs::remove_file(root.join("pair.pending"))?;
        }
        atomic_create(&root.join("pair.pending"), &serde_json::to_vec(&pending)?)?;
        Ok(
            json!({"pending_pair":true,"comparison_code":code,"confirmation":self.challenge.session_id}),
        )
    }
}
#[cfg(feature = "tpm-short")]
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct UsbSetupResponse {
    protocol: String,
    pairing_response: String,
    recipient: crate::tpm_short::Recipient,
}
#[cfg(feature = "tpm-short")]
impl UsbSetupResponse {
    pub(crate) fn parse(text: &str) -> Result<Self> {
        if text.len() > 8192 {
            return Err(Error::Authentication);
        }
        let value: Self = serde_json::from_str(text)?;
        if value.protocol != "WalletVault/USBSetup/1"
            || crate::manual_words::decode(&value.pairing_response)?.len() != 80
        {
            return Err(Error::Authentication);
        }
        value.recipient.id()?;
        Ok(value)
    }
}
/// User must transfer this initial reply privately, never via a public QR or report.
pub fn phone_pair(text: &str, pin: &str, mut store: PhoneStore) -> Result<(PhoneStore, String)> {
    if text.len() > 4096 {
        return Err(Error::Invalid("pairing request too large"));
    }
    let challenge: PairChallenge = serde_json::from_str(text)?;
    challenge.validate()?;
    crate::phone::verify_pin(&store, pin)?;
    if store.manual_desktops.get(&challenge.desktop_public) == Some(&true) {
        return Err(Error::Invalid(
            "this desktop is already paired; do not reset counters",
        ));
    }
    if store.manual_desktops.len() >= 16
        && !store
            .manual_desktops
            .contains_key(&challenge.desktop_public)
    {
        return Err(Error::Invalid("paired desktop limit reached"));
    }
    if store.manual_root.is_none() {
        store.manual_root = Some(encode(&wrap_factor(&random_key(), pin)?));
    }
    let root = unwrap_factor(
        &decode(store.manual_root.as_ref().ok_or(Error::Authentication)?)?,
        pin,
    )?;
    let channel = mac(
        root.as_ref(),
        b"WalletVault/manual-channel/v3\0",
        challenge.desktop_public.as_bytes(),
    )?;
    let unified = challenge.protocol == "WalletVault/ManualPair/6";
    let compact = challenge.protocol == "WalletVault/ManualPair/5" || unified;
    let modern = challenge.protocol == "WalletVault/ManualPair/4";
    let mut public_keys = Vec::new();
    if modern || compact {
        let (strict, no_backup) = crate::offline_keys::ensure_roots(&mut store, pin)?;
        public_keys.extend_from_slice(&strict);
        if modern {
            public_keys.extend_from_slice(&no_backup);
        }
    }
    let mut context = serde_json::to_vec(&challenge)?;
    context.extend_from_slice(&public_keys);
    #[cfg(feature = "tpm-short")]
    let recipient = if unified {
        Some(crate::tpm_short::provision(&store, pin)?)
    } else {
        None
    };
    #[cfg(feature = "tpm-short")]
    if let Some(recipient) = &recipient {
        context.extend_from_slice(&serde_json::to_vec(recipient)?);
    }
    let tag = mac(
        channel.as_ref(),
        if unified {
            b"WalletVault/ManualPair/context/v6\0"
        } else if compact {
            b"WalletVault/ManualPair/context/v5\0"
        } else if modern {
            b"WalletVault/ManualPair/context/v4\0"
        } else {
            b"WalletVault/ManualPair/context/v3\0"
        },
        &context,
    )?;
    let mut reply = Zeroizing::new(Vec::new());
    if modern {
        reply.push(1);
    }
    reply.extend_from_slice(channel.as_ref());
    reply.extend_from_slice(&public_keys);
    reply.extend_from_slice(&tag[..16]);
    store.manual_channels.insert(
        challenge.desktop_public.clone(),
        crate::phone::ChannelSecret(encode(channel.as_ref())),
    );
    store
        .manual_desktops
        .insert(challenge.desktop_public, false);
    // Existing counter is deliberately retained on a retried incomplete enrollment.
    let response = crate::manual_words::words(&reply)?;
    #[cfg(feature = "tpm-short")]
    let response = if let Some(recipient) = recipient {
        serde_json::to_string(&UsbSetupResponse {
            protocol: "WalletVault/USBSetup/1".into(),
            pairing_response: response,
            recipient,
        })?
    } else {
        response
    };
    Ok((store, response))
}
pub(crate) fn pairing_data(root: &Path, pending: bool) -> Result<(Value, Zeroizing<Vec<u8>>)> {
    let v: Value = serde_json::from_slice(&bounded_read(
        &root.join(if pending {
            "pair.pending"
        } else {
            "phone.pairing"
        }),
        4096,
    )?)?;
    if v["protocol"] != PROTOCOL || v["protection"] != wv_platform::protection_name() {
        return Err(Error::Invalid(
            "pair this desktop using the new private manual enrollment",
        ));
    }
    let p = v["desktop_public"]
        .as_str()
        .ok_or(Error::Authentication)?
        .to_owned();
    let key = wv_platform::unprotect_local(&decode(
        v["protected_key"].as_str().ok_or(Error::Authentication)?,
    )?)?;
    if key.len() != 32 || public(&identity(root)?)? != p {
        return Err(Error::Authentication);
    }
    Ok((v, key))
}
pub(crate) fn pairing(root: &Path, pending: bool) -> Result<(String, Zeroizing<Vec<u8>>)> {
    let (value, key) = pairing_data(root, pending)?;
    Ok((
        value["desktop_public"]
            .as_str()
            .ok_or(Error::Authentication)?
            .into(),
        key,
    ))
}
pub fn is_paired(root: &Path) -> bool {
    crate::profile_fs::is_file(root.join("manual.identity")) && pairing(root, false).is_ok()
}
/// Caller holds the profile lock. Replacing trust is allowed only without any
/// wallet records; verified protected originals are retained before removal.
pub(crate) fn reset_empty_pairing(root: &Path) -> Result<Value> {
    if !Store::new(root)?.list()?.is_empty() {
        return Err(Error::Invalid("Wallet records exist. Use full recovery to replace a lost phone; pairing was not changed."));
    }
    let archive = root
        .join("pairing-history")
        .join(Uuid::new_v4().to_string());
    crate::profile_fs::create_dir_all(&archive)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        crate::profile_fs::set_permissions(
            &archive,
            crate::profile_fs::Permissions::from_mode(0o700),
        )?;
    }
    let mut originals = Vec::new();
    for name in ["phone.pairing", "pair.pending", "manual.identity"] {
        let path = root.join(name);
        if crate::profile_fs::exists(&path) {
            let bytes = Zeroizing::new(bounded_read(&path, MAX_DOCUMENT)?);
            let saved = archive.join(name);
            atomic_create(&saved, &bytes)?;
            if bounded_read(&saved, MAX_DOCUMENT)? != *bytes {
                return Err(Error::Authentication);
            }
            originals.push(path);
        }
    }
    for path in originals {
        crate::profile_fs::remove_file(path)?;
    }
    Ok(json!({"paired":false,"vaults_unchanged":true,"previous_pairing_archived":true}))
}
pub(crate) fn next_counter(root: &Path) -> Result<u64> {
    let dir = root.join("manual");
    crate::profile_fs::create_dir_all(&dir)?;
    let lock = crate::profile_fs::open_lock(dir.join("sequence.lock"))?;
    lock.try_lock_exclusive()?;
    let path = dir.join("sequence.json");
    let old = if crate::profile_fs::exists(&path) {
        serde_json::from_slice::<u64>(&bounded_read(&path, 64)?)?
    } else {
        0
    };
    let next = old
        .checked_add(1)
        .ok_or(Error::Invalid("manual counter exhausted"))?;
    atomic_replace(&path, &serde_json::to_vec(&next)?)?;
    Ok(next)
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Packet {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub counter: u64,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub ciphertext: String,
}
impl Packet {
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > 120_000 {
            return Err(Error::Invalid("manual request too large"));
        }
        let p: Self = serde_json::from_str(text)?;
        if p.protocol != PROTOCOL
            || p.counter == 0
            || p.expires_ms
                .checked_sub(p.issued_ms)
                .is_none_or(|d| d == 0 || d > 600_000)
            || hex::decode(&p.desktop_public).map_or(true, |b| b.len() != 32)
        {
            return Err(Error::Invalid("invalid manual packet"));
        }
        Ok(p)
    }
    fn prologue(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            PROTOCOL,
            self.session_id,
            &self.desktop_public,
            self.counter,
            self.issued_ms,
            self.expires_ms,
        ))?)
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        crate::airgap::frame(&serde_json::to_string(self)?)
    }
}
#[derive(Serialize, Deserialize)]
#[serde(tag = "intent", rename_all = "snake_case", deny_unknown_fields)]
pub enum Intent {
    Sign {
        plan: crate::transactions::TransferPlan,
    },
    Verify,
    Rotate,
    Migrate,
    MoneroView,
    MoneroExchangeImages {
        exchange: crate::monero_transfer::ExchangeApproval,
    },
    PrepareRecovery,
    ChangeVaultPassword,
    ImportKey,
    ExportPrivateKey,
}
#[derive(Serialize, Deserialize)]
#[serde(tag = "operation", rename_all = "snake_case", deny_unknown_fields)]
pub enum Approval {
    ConfirmPair { comparison_code: String },
    Seal { header: OuterHeader, inner: String },
    Unlock { file: VaultFile, approval: Intent },
}
pub struct DesktopSession {
    noise: snow::HandshakeState,
    pub packet: Packet,
    started: Instant,
    ttl: Duration,
}
impl DesktopSession {
    pub fn start(root: &Path, request: &Approval) -> Result<Self> {
        Self::start_for(root, request, TTL)
    }
    pub fn start_for(root: &Path, request: &Approval, ttl: Duration) -> Result<Self> {
        if ttl.is_zero() || ttl > TTL {
            return Err(Error::Invalid("invalid session lifetime"));
        }
        let (desktop_public, key) = pairing(root, matches!(request, Approval::ConfirmPair { .. }))?;
        let private = identity(root)?;
        let issued_ms = now_ms()?;
        let mut packet = Packet {
            protocol: PROTOCOL.into(),
            session_id: Uuid::new_v4(),
            desktop_public,
            counter: next_counter(root)?,
            issued_ms,
            expires_ms: issued_ms + ttl.as_millis() as u64,
            ciphertext: String::new(),
        };
        let plain = Zeroizing::new(serde_json::to_vec(request)?);
        if plain.len() > 60_000 {
            return Err(Error::Invalid("manual request payload too large"));
        }
        let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .local_private_key(&private)
            .psk(0, &key)
            .prologue(&packet.prologue()?)
            .build_initiator()
            .map_err(|_| Error::Authentication)?;
        let mut out = vec![0; 65535];
        let n = noise
            .write_message(&plain, &mut out)
            .map_err(|_| Error::Authentication)?;
        packet.ciphertext = encode(&out[..n]);
        Ok(Self {
            noise,
            packet,
            started: Instant::now(),
            ttl,
        })
    }
    pub fn remaining(&self) -> Result<Duration> {
        self.ttl
            .checked_sub(self.started.elapsed())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("manual session expired"))
    }
    pub fn deadline(&self) -> Instant {
        self.started + self.ttl
    }
    pub fn finish(mut self, response: &str) -> Result<Zeroizing<[u8; 32]>> {
        self.remaining()?;
        let encrypted = crate::manual_words::decode(response)?;
        if encrypted.len() != 80 {
            return Err(Error::Invalid("invalid unlock response length"));
        }
        let mut plain = Zeroizing::new(vec![0; 64]);
        let n = self
            .noise
            .read_message(&encrypted, &mut plain)
            .map_err(|_| Error::Authentication)?;
        if n != 32 {
            return Err(Error::Authentication);
        }
        self.remaining()?;
        let mut key = Zeroizing::new([0; 32]);
        key.copy_from_slice(&plain[..32]);
        Ok(key)
    }
}
pub struct PhoneSession {
    noise: snow::HandshakeState,
    pub packet: Packet,
    pub request: Approval,
    store: PhoneStore,
    started: Instant,
}
impl PhoneSession {
    pub fn open(text: &str, store: PhoneStore) -> Result<Self> {
        let packet = Packet::parse(text)?;
        if !store.manual_desktops.contains_key(&packet.desktop_public) {
            return Err(Error::PhoneRequired);
        }
        let key = Zeroizing::new(decode(
            &store
                .manual_channels
                .get(&packet.desktop_public)
                .ok_or(Error::PhoneRequired)?
                .0,
        )?);
        if key.len() != 32 {
            return Err(Error::Authentication);
        }
        let remote = hex::decode(&packet.desktop_public).map_err(|_| Error::Authentication)?;
        let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .remote_public_key(&remote)
            .psk(0, &key)
            .prologue(&packet.prologue()?)
            .build_responder()
            .map_err(|_| Error::Authentication)?;
        let mut plain = Zeroizing::new(vec![0; 65535]);
        let n = noise
            .read_message(&decode(&packet.ciphertext)?, &mut plain)
            .map_err(|_| Error::Authentication)?;
        let request: Approval = serde_json::from_slice(&plain[..n])?;
        if !matches!(request, Approval::ConfirmPair { .. })
            && store.manual_desktops.get(&packet.desktop_public) != Some(&true)
        {
            return Err(Error::Invalid("complete pairing confirmation first"));
        }
        if packet.counter
            <= store
                .manual_counters
                .get(&packet.desktop_public)
                .copied()
                .unwrap_or(0)
        {
            return Err(Error::Invalid("replayed or rolled-back request"));
        }
        let result = Self {
            noise,
            packet,
            request,
            store,
            started: Instant::now(),
        };
        result.describe()?;
        Ok(result)
    }
    pub fn describe(&self) -> Result<Value> {
        match &self.request {
            Approval::ConfirmPair { comparison_code } => {
                Ok(json!({"operation":"confirm_pair","comparison_code":comparison_code}))
            }
            Approval::Seal { header, inner } => {
                header.validate()?;
                if header.phone_only {
                    return Err(Error::Invalid("legacy phone-only creation is disabled"));
                }
                let decoded = Zeroizing::new(decode(inner)?);
                if decoded.len() > MAX_DOCUMENT / 2 {
                    return Err(Error::Invalid("inner envelope too large"));
                }
                let i: InnerFile = serde_json::from_slice(&decoded)?;
                if i.header.phone_only
                    || i.header.vault_id != header.vault_id
                    || i.header.wallet_id != header.wallet_id
                    || i.header.recovery_policy != header.recovery_policy
                    || i.header.revision != header.revision
                    || i.header.metadata_hash != digest(&serde_json::to_vec(&header.metadata)?)
                {
                    return Err(Error::Authentication);
                }
                Ok(
                    json!({"operation":"seal","metadata":header.metadata,"financial_key_on_phone":false}),
                )
            }
            Approval::Unlock { file, approval } => {
                file.header.validate()?;
                if file.header.phone_only != matches!(approval, Intent::Migrate) {
                    return Err(Error::Invalid(
                        "vault role requires the matching explicit authenticated migration",
                    ));
                }
                let transfer = match approval {
                    Intent::Sign { plan } => plan.summary(&file.header.metadata.records[0])?,
                    Intent::Verify => Value::Null,
                    Intent::Rotate
                    | Intent::Migrate
                    | Intent::PrepareRecovery
                    | Intent::ChangeVaultPassword
                    | Intent::ImportKey
                    | Intent::ExportPrivateKey => Value::Null,
                    Intent::MoneroView => {
                        if file.header.metadata.records[0].asset.network != Network::Monero {
                            return Err(Error::Invalid(
                                "Monero view authorization on another network",
                            ));
                        }
                        Value::Null
                    }
                    Intent::MoneroExchangeImages { exchange } => {
                        exchange.validate(&file.header.metadata.records[0])?;
                        Value::Null
                    }
                };
                let mut description = json!({"operation":match approval { Intent::Sign{..}=>"sign_transfer", Intent::Verify=>"verify", Intent::Rotate=>"rotate_pc", Intent::Migrate=>"migrate_pc", Intent::MoneroView=>"monero_view", Intent::MoneroExchangeImages{..}=>"monero_exchange_images", Intent::PrepareRecovery=>"prepare_recovery", Intent::ChangeVaultPassword=>"change_vault_password", Intent::ImportKey=>"import_key", Intent::ExportPrivateKey=>"export_private_key" },"metadata":file.header.metadata,"transfer":transfer,"financial_key_on_phone":false});
                if let Intent::MoneroExchangeImages { exchange } = approval {
                    description["exchange"] = exchange.summary(&file.header.metadata.records[0])?;
                }
                Ok(description)
            }
        }
    }
    pub fn prepare(mut self, pin: &str) -> Result<(PhoneStore, String, String)> {
        let lifetime = self.packet.expires_ms - self.packet.issued_ms;
        if self.started.elapsed() >= Duration::from_millis(lifetime) {
            return Err(Error::Invalid("phone approval expired"));
        }
        crate::phone::verify_pin(&self.store, pin)?;
        if let Approval::ConfirmPair { comparison_code } = self.request {
            self.store
                .manual_desktops
                .insert(self.packet.desktop_public.clone(), true);
            self.store
                .manual_counters
                .insert(self.packet.desktop_public, self.packet.counter);
            return Ok((self.store, comparison_code, String::new()));
        }
        let key = match &self.request {
            Approval::Seal { header, inner } => {
                let inner = Zeroizing::new(decode(inner)?);
                if let Some(cached) = self.store.delivery_cache.get(&header.vault_id) {
                    if serde_json::to_vec(&cached.header)? != serde_json::to_vec(header)? {
                        return Err(Error::Invalid(
                            "pending creation conflicts with saved factor",
                        ));
                    }
                    let key = crate::phone::checked_factor(cached, &self.store, pin)?;
                    if open_outer(cached, &key)?.as_slice() != inner.as_slice() {
                        return Err(Error::Authentication);
                    }
                    key
                } else {
                    if self.store.factors.contains_key(&header.vault_id)
                        || self.store.factors.len() >= MAX_KEYS * 4
                    {
                        return Err(Error::Invalid("factor conflict or limit reached"));
                    }
                    let key = random_key();
                    let file = seal_outer_with_nonce(header.clone(), &inner, &key)?;
                    self.store
                        .factors
                        .insert(header.vault_id, crate::phone::factor_for(&file, &key, pin)?);
                    self.store.delivery_cache.insert(header.vault_id, file);
                    key
                }
            }
            Approval::Unlock { file, .. } => {
                crate::offline_keys::register(file, &mut self.store, pin)?;
                let key = crate::phone::checked_factor(file, &self.store, pin)?;
                let _encrypted_inner = open_outer(file, &key)?;
                key
            }
            Approval::ConfirmPair { .. } => unreachable!(),
        };
        self.store
            .manual_counters
            .insert(self.packet.desktop_public, self.packet.counter);
        let mut output = vec![0; 128];
        let n = self
            .noise
            .write_message(key.as_ref(), &mut output)
            .map_err(|_| Error::Authentication)?;
        if n != 80 {
            return Err(Error::Invalid("unexpected Noise response size"));
        }
        // The caller must durably save the returned OS-encrypted store BEFORE revealing reply.
        Ok((
            self.store,
            crate::manual_words::words(&output[..n])?,
            crate::manual_words::code(&output[..n])?,
        ))
    }
}

#[cfg(test)]
mod reset_tests {
    use super::*;
    #[test]
    fn empty_pairing_reset_archives_protected_originals_and_preserves_other_data() -> Result<()> {
        let directory = tempfile::tempdir()?;
        let root = directory.path();
        Store::new(root)?;
        for name in [
            "phone.pairing",
            "pair.pending",
            "manual.identity",
            "vault.credential",
        ] {
            atomic_create(
                &root.join(name),
                format!("synthetic protected {name}").as_bytes(),
            )?;
        }
        crate::profile_fs::create_dir(root.join("manual"))?;
        atomic_create(&root.join("manual/sequence.json"), b"123")?;
        reset_empty_pairing(root)?;
        let archive = crate::profile_fs::read_dir(root.join("pairing-history"))?
            .next()
            .unwrap()?
            .path();
        for name in ["phone.pairing", "pair.pending", "manual.identity"] {
            assert!(!crate::profile_fs::exists(root.join(name)));
            assert_eq!(
                bounded_read(&archive.join(name), 4096)?,
                format!("synthetic protected {name}").as_bytes()
            );
        }
        assert_eq!(
            bounded_read(&root.join("vault.credential"), 4096)?,
            b"synthetic protected vault.credential"
        );
        assert_eq!(
            bounded_read(&root.join("manual/sequence.json"), 4096)?,
            b"123"
        );
        Ok(())
    }
    #[test]
    fn existing_wallet_prevents_pairing_reset_without_modification() -> Result<()> {
        let directory = tempfile::tempdir()?;
        let root = directory.path();
        let store = Store::new(root)?;
        let fixtures: Vec<serde_json::Value> =
            serde_json::from_str(include_str!("../../../apps/windows/UiFixture.json"))?;
        let bytes = serde_json::to_vec(&fixtures[0])?;
        let file = VaultFile::parse(&bytes)?;
        atomic_create(
            &root
                .join("vaults")
                .join(format!("{}.wvlt", file.header.vault_id)),
            &bytes,
        )?;
        atomic_create(&root.join("phone.pairing"), b"original protected pairing")?;
        assert_eq!(store.list()?.len(), 1);
        assert!(reset_empty_pairing(root).is_err());
        assert_eq!(
            bounded_read(&root.join("phone.pairing"), 4096)?,
            b"original protected pairing"
        );
        assert!(!crate::profile_fs::exists(root.join("pairing-history")));
        assert_eq!(store.list()?.len(), 1);
        Ok(())
    }
    #[test]
    fn even_an_unreadable_wallet_prevents_pairing_reset_without_modification() -> Result<()> {
        let directory = tempfile::tempdir()?;
        let root = directory.path();
        Store::new(root)?;
        atomic_create(&root.join("phone.pairing"), b"original protected pairing")?;
        atomic_create(
            &root.join("manual.identity"),
            b"original protected identity",
        )?;
        atomic_create(
            &root.join("vaults/unreadable.wvlt"),
            b"not valid wallet data",
        )?;
        assert!(reset_empty_pairing(root).is_err());
        assert_eq!(
            bounded_read(&root.join("phone.pairing"), 4096)?,
            b"original protected pairing"
        );
        assert_eq!(
            bounded_read(&root.join("manual.identity"), 4096)?,
            b"original protected identity"
        );
        assert!(!crate::profile_fs::exists(root.join("pairing-history")));
        Ok(())
    }
}
