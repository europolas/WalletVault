//! Offline optical transport: pinned Noise IK identities, per-desktop monotonic counters,
//! bounded QR framing. Private keys/passwords are never fields of desktop requests.
use crate::{
    crypto::{decode, encode},
    format::*,
    phone::{LocalSecrets, PhoneStore, Prepared},
    protocol,
    storage::{atomic_create, bounded_read, Store},
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::path::Path;
use uuid::Uuid;
use zeroize::Zeroizing;
const PATTERN: &str = "Noise_IK_25519_ChaChaPoly_SHA256";
const MAGIC: &str = "WalletVault/Airgap/1";
const MAX_PACKET: usize = 60_000;

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Packet {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub phone_public: String,
    pub ciphertext: String,
}
impl Packet {
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > MAX_PACKET * 2 {
            return Err(Error::Invalid("QR packet too large"));
        }
        let p: Self = serde_json::from_str(text)?;
        if p.protocol != MAGIC
            || hex::decode(&p.desktop_public).map_or(true, |b| b.len() != 32)
            || hex::decode(&p.phone_public).map_or(true, |b| b.len() != 32)
        {
            return Err(Error::Invalid("invalid airgap packet"));
        }
        Ok(p)
    }
    fn prologue(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            MAGIC,
            self.session_id,
            &self.desktop_public,
            &self.phone_public,
        ))?)
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        frame(&serde_json::to_string(self)?)
    }
}
fn public(private: &[u8]) -> Result<String> {
    use snow::resolvers::CryptoResolver;
    let mut dh = snow::resolvers::DefaultResolver
        .resolve_dh(&snow::params::DHChoice::Curve25519)
        .ok_or(Error::Authentication)?;
    dh.set(private);
    Ok(hex::encode(dh.pubkey()))
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct PairChallenge {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct PairResponse {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub phone_public: String,
    pub comparison_code: String,
}
fn pair_code(challenge: &PairChallenge, phone: &str) -> Result<String> {
    Ok(digest(&serde_json::to_vec(&(
        "WalletVault/AirgapPair/1",
        challenge,
        phone,
    ))?)[..20]
        .into())
}
pub fn start_pair(root: &Path) -> Result<PairChallenge> {
    Store::new(root)?;
    if crate::profile_fs::exists(root.join("phone.pairing")) {
        return Err(Error::Invalid("phone already paired"));
    }
    Ok(PairChallenge {
        protocol: "WalletVault/AirgapPair/1".into(),
        session_id: Uuid::new_v4(),
        desktop_public: public(&protocol::identity(root)?)?,
    })
}
pub fn phone_pair(
    text: &str,
    pin: &str,
    mut store: PhoneStore,
) -> Result<(PhoneStore, PairResponse)> {
    if text.len() > 4096 {
        return Err(Error::Invalid("pair QR too large"));
    }
    let challenge: PairChallenge = serde_json::from_str(text)?;
    if challenge.protocol != "WalletVault/AirgapPair/1"
        || hex::decode(&challenge.desktop_public).map_or(true, |b| b.len() != 32)
    {
        return Err(Error::Invalid("invalid pair QR"));
    }
    crate::phone::verify_pin(&store, pin)?;
    if store.desktops.contains(&challenge.desktop_public) {
        return Err(Error::Invalid(
            "desktop is already paired; its counter cannot be reset by pairing again",
        ));
    }
    if store.desktops.len() >= 16 {
        return Err(Error::Invalid("paired desktop limit reached"));
    }
    let private =
        Zeroizing::new(hex::decode(&store.identity_private).map_err(|_| Error::Authentication)?);
    let phone_public = public(&private)?;
    let response = PairResponse {
        protocol: challenge.protocol.clone(),
        session_id: challenge.session_id,
        desktop_public: challenge.desktop_public.clone(),
        comparison_code: pair_code(&challenge, &phone_public)?,
        phone_public,
    };
    store.desktops.push(challenge.desktop_public.clone());
    store.airgap_counters.insert(challenge.desktop_public, 0);
    Ok((store, response))
}
pub fn finish_pair(root: &Path, challenge: &PairChallenge, text: &str) -> Result<Value> {
    if text.len() > 4096 {
        return Err(Error::Invalid("pair response too large"));
    }
    let response: PairResponse = serde_json::from_str(text)?;
    if response.protocol != challenge.protocol
        || response.session_id != challenge.session_id
        || response.desktop_public != challenge.desktop_public
        || hex::decode(&response.phone_public).map_or(true, |b| b.len() != 32)
        || response.comparison_code != pair_code(challenge, &response.phone_public)?
    {
        return Err(Error::Authentication);
    }
    let pending = json!({"phone_public":response.phone_public,"desktop_public":challenge.desktop_public,"code":response.comparison_code,"transport":"qr_noise_ik"});
    let path = root.join("pair.pending");
    if crate::profile_fs::exists(&path) {
        crate::profile_fs::remove_file(&path)?;
    }
    atomic_create(&path, &serde_json::to_vec(&pending)?)?;
    Ok(json!({"pending_pair":true,"comparison_code":response.comparison_code}))
}

pub struct DesktopSession {
    noise: snow::HandshakeState,
    pub packet: Packet,
}
impl DesktopSession {
    pub fn start(root: &Path, mut request: Value) -> Result<Self> {
        let pairing: Value = serde_json::from_slice(
            &bounded_read(&root.join("phone.pairing"), 4096).map_err(|_| Error::PhoneRequired)?,
        )?;
        let phone = pairing["phone_public"]
            .as_str()
            .ok_or(Error::PhoneRequired)?;
        let private = protocol::identity(root)?;
        let mut packet = Packet {
            protocol: MAGIC.into(),
            session_id: Uuid::new_v4(),
            desktop_public: public(&private)?,
            phone_public: phone.into(),
            ciphertext: String::new(),
        };
        let counter = next_counter(root)?;
        request["session_id"] = json!(packet.session_id);
        request["airgap_counter"] = json!(counter);
        let plain = Zeroizing::new(serde_json::to_vec(&request)?);
        if plain.len() > MAX_PACKET {
            return Err(Error::Invalid("airgap request exceeds size limit"));
        }
        let remote = hex::decode(phone).map_err(|_| Error::Authentication)?;
        let prologue = packet.prologue()?;
        let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .local_private_key(&private)
            .remote_public_key(&remote)
            .prologue(&prologue)
            .build_initiator()
            .map_err(|_| Error::Authentication)?;
        let mut out = vec![0; 65535];
        let n = noise
            .write_message(&plain, &mut out)
            .map_err(|_| Error::Authentication)?;
        packet.ciphertext = encode(&out[..n]);
        Ok(Self { noise, packet })
    }
    pub fn finish(mut self, text: &str) -> Result<Value> {
        let packet = Packet::parse(text)?;
        if packet.session_id != self.packet.session_id
            || packet.desktop_public != self.packet.desktop_public
            || packet.phone_public != self.packet.phone_public
        {
            return Err(Error::Authentication);
        }
        let mut plain = Zeroizing::new(vec![0u8; 65535]);
        let n = self
            .noise
            .read_message(&decode(&packet.ciphertext)?, &mut plain)
            .map_err(|_| Error::Authentication)?;
        let response: Value = serde_json::from_slice(&plain[..n])?;
        if response["session_id"] != self.packet.session_id.to_string() {
            return Err(Error::Authentication);
        }
        Ok(response)
    }
}
fn next_counter(root: &Path) -> Result<u64> {
    let dir = root.join("airgap");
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
        .ok_or(Error::Invalid("airgap counter exhausted"))?;
    crate::storage::atomic_replace(&path, &serde_json::to_vec(&next)?)?;
    Ok(next)
}

pub struct PhoneSession {
    noise: snow::HandshakeState,
    pub packet: Packet,
    pub request: Value,
    pub store: PhoneStore,
}
impl PhoneSession {
    pub fn open(text: &str, store: PhoneStore) -> Result<Self> {
        let packet = Packet::parse(text)?;
        if !store.desktops.contains(&packet.desktop_public) {
            return Err(Error::Invalid("QR desktop is not paired"));
        }
        let private = Zeroizing::new(
            hex::decode(&store.identity_private).map_err(|_| Error::Authentication)?,
        );
        if public(&private)? != packet.phone_public {
            return Err(Error::Authentication);
        }
        let prologue = packet.prologue()?;
        let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .local_private_key(&private)
            .prologue(&prologue)
            .build_responder()
            .map_err(|_| Error::Authentication)?;
        let mut plain = Zeroizing::new(vec![0u8; 65535]);
        let n = noise
            .read_message(&decode(&packet.ciphertext)?, &mut plain)
            .map_err(|_| Error::Authentication)?;
        if noise.get_remote_static()
            != Some(
                hex::decode(&packet.desktop_public)
                    .map_err(|_| Error::Authentication)?
                    .as_slice(),
            )
        {
            return Err(Error::Authentication);
        }
        let request: Value = serde_json::from_slice(&plain[..n])?;
        if request["session_id"] != packet.session_id.to_string() {
            return Err(Error::Authentication);
        }
        let counter = request["airgap_counter"]
            .as_u64()
            .ok_or(Error::Authentication)?;
        if counter
            <= store
                .airgap_counters
                .get(&packet.desktop_public)
                .copied()
                .unwrap_or(0)
        {
            return Err(Error::Invalid("replayed or rolled-back QR request"));
        }
        // Legacy commands can release an inner envelope; optical transport never accepts them.
        if ![
            "create_on_phone",
            "verify_on_phone",
            "sign_transfer",
            "rotate_on_phone",
            "recover_pending",
        ]
        .contains(&request["operation"].as_str().unwrap_or(""))
        {
            return Err(Error::Invalid("unsupported offline operation"));
        }
        Ok(Self {
            noise,
            packet,
            request,
            store,
        })
    }
    pub fn prepare(mut self, pin: &str, secrets: &LocalSecrets) -> Result<(PhoneStore, Packet)> {
        let Prepared {
            mut store,
            response,
        } = crate::phone::prepare_local(
            &self.request,
            pin,
            self.store,
            &self.packet.desktop_public,
            secrets,
        )?;
        store.airgap_counters.insert(
            self.packet.desktop_public.clone(),
            self.request["airgap_counter"]
                .as_u64()
                .ok_or(Error::Authentication)?,
        );
        let plain = Zeroizing::new(serde_json::to_vec(&response)?);
        if plain.len() > MAX_PACKET {
            return Err(Error::Invalid("airgap response exceeds size limit"));
        }
        let mut out = vec![0u8; 65535];
        let n = self
            .noise
            .write_message(&plain, &mut out)
            .map_err(|_| Error::Authentication)?;
        self.packet.ciphertext = encode(&out[..n]);
        // Caller MUST durably OS-encrypt store BEFORE displaying these response frames.
        Ok((store, self.packet))
    }
}

pub fn frame(text: &str) -> Result<Vec<String>> {
    if text.len() > MAX_PACKET * 2 {
        return Err(Error::Invalid("optical packet too large"));
    }
    let bytes = text.as_bytes();
    // Lower density for screen-to-camera scanning. Retain the existing transport bounds
    // for large packets; the collector already accepts variable-sized parts up to 700.
    let chunk_size = 200.max(bytes.len().div_ceil(180));
    frames_with_size(bytes, chunk_size)
}

/// A single stationary QR for small, bounded requests.
pub(crate) fn single_frame(text: &str) -> Result<Vec<String>> {
    if text.len() > 700 {
        return Err(Error::Invalid("Request exceeds one QR frame"));
    }
    frames_with_size(text.as_bytes(), 700)
}

fn frames_with_size(bytes: &[u8], chunk_size: usize) -> Result<Vec<String>> {
    let count = bytes.len().div_ceil(chunk_size);
    let hash = digest(bytes);
    let id = Uuid::new_v4();
    if count == 0 || count > 180 {
        return Err(Error::Invalid("invalid QR frame count"));
    }
    Ok(bytes
        .chunks(chunk_size)
        .enumerate()
        .map(|(i, b)| format!("WVQR1|{id}|{i}|{count}|{hash}|{}", encode(b)))
        .collect())
}
#[derive(Default)]
pub struct Collector {
    id: Option<String>,
    count: usize,
    hash: String,
    parts: std::collections::BTreeMap<usize, Vec<u8>>,
}
impl Collector {
    pub fn push(&mut self, text: &str) -> Result<Option<String>> {
        if text.len() > 1200 {
            return Err(Error::Invalid("QR frame too large"));
        }
        let p: Vec<_> = text.split('|').collect();
        if p.len() != 6 || p[0] != "WVQR1" || Uuid::parse_str(p[1]).is_err() {
            return Err(Error::Invalid("invalid QR frame"));
        }
        let index = p[2]
            .parse::<usize>()
            .map_err(|_| Error::Invalid("invalid QR index"))?;
        let count = p[3]
            .parse::<usize>()
            .map_err(|_| Error::Invalid("invalid QR count"))?;
        if count == 0
            || count > 180
            || index >= count
            || p[4].len() != 64
            || hex::decode(p[4]).is_err()
        {
            return Err(Error::Invalid("invalid QR bounds"));
        }
        let part = decode(p[5])?;
        if part.is_empty() || part.len() > 700 {
            return Err(Error::Invalid("invalid QR payload length"));
        }
        if self.id.is_none() {
            self.id = Some(p[1].into());
            self.count = count;
            self.hash = p[4].into();
        }
        if self.id.as_deref() != Some(p[1]) || self.count != count || self.hash != p[4] {
            return Err(Error::Invalid("mixed optical sessions"));
        }
        if self.parts.get(&index).is_some_and(|old| old != &part) {
            return Err(Error::Invalid("conflicting QR frame"));
        }
        self.parts.insert(index, part);
        if self.parts.len() != count {
            return Ok(None);
        }
        let bytes: Vec<_> = self.parts.values().flatten().copied().collect();
        if digest(&bytes) != self.hash {
            return Err(Error::Authentication);
        }
        String::from_utf8(bytes)
            .map(Some)
            .map_err(|_| Error::Invalid("invalid QR text"))
    }
    pub fn progress(&self) -> (usize, usize) {
        (self.parts.len(), self.count)
    }
}

/// Same public stdio requests as LAN, but the response arrives through an optical callback.
pub fn execute(
    request: crate::service::Request,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut() -> Result<String>,
) -> Result<Value> {
    use crate::service::Request;
    match request {
        Request::Pair { root, .. } => {
            let challenge = start_pair(&root)?;
            event(
                json!({"event":"airgap_required","frames":frame(&serde_json::to_string(&challenge)?)?}),
            );
            finish_pair(&root, &challenge, &read()?)
        }
        Request::CreateOnPhone {
            root,
            wallet_id,
            name,
            label,
            asset,
            recovery_policy,
            ..
        } => {
            validate_asset(&asset)?;
            let store = Store::new(&root)?;
            let existing = store.list()?;
            if existing.len() >= MAX_KEYS {
                return Err(Error::Invalid("vault limit reached"));
            }
            let wallet_id = wallet_id.unwrap_or_else(Uuid::new_v4);
            let id = Uuid::new_v4();
            let record_id = Uuid::new_v4();
            if let Some(old) = existing.iter().find(|f| f.header.wallet_id == wallet_id) {
                if old.header.metadata.name != name || old.header.recovery_policy != recovery_policy
                {
                    return Err(Error::Invalid("wallet metadata mismatch"));
                }
            }
            atomic_create(
                &root.join("pending-delivery").join(format!("{id}.json")),
                &serde_json::to_vec(
                    &json!({"vault_id":id,"name":name,"label":label,"wallet_id":wallet_id,"replaces":null}),
                )?,
            )?;
            let session = DesktopSession::start(
                &root,
                json!({"operation":"create_on_phone","vault_id":id,"record_id":record_id,"wallet_id":wallet_id,"name":name,"label":label,"asset":asset,"recovery_policy":recovery_policy}),
            )?;
            event(json!({"event":"airgap_required","frames":session.packet.frames()?}));
            let response = session.finish(&read()?)?;
            if response["operation"] != "create_on_phone" {
                return Err(Error::Authentication);
            }
            let file: VaultFile = serde_json::from_value(response["payload"].clone())?;
            file.header.validate()?;
            let record = &file.header.metadata.records[0];
            if !file.header.phone_only
                || file.header.vault_id != id
                || file.header.wallet_id != wallet_id
                || file.header.metadata.name != name
                || file.header.recovery_policy != recovery_policy
                || file.header.revision != 1
                || file.header.factor_epoch != 1
                || record.id != record_id.to_string()
                || record.label != label
                || record.asset != asset
            {
                return Err(Error::Authentication);
            }
            store.insert(&file)?;
            let _ = crate::profile_fs::remove_file(
                root.join("pending-delivery").join(format!("{id}.json")),
            );
            Ok(json!({"created":true,"vault_id":id,"wallet_id":wallet_id,"phone_only":true}))
        }
        Request::RotateOnPhone { root, vault_id, .. } => {
            let store = Store::new(&root)?;
            let old = store.get(vault_id)?;
            let id = Uuid::new_v4();
            let record_id = Uuid::new_v4();
            atomic_create(
                &root.join("pending-delivery").join(format!("{id}.json")),
                &serde_json::to_vec(
                    &json!({"vault_id":id,"name":old.header.metadata.name,"label":old.header.metadata.records[0].label,"wallet_id":old.header.wallet_id,"replaces":vault_id}),
                )?,
            )?;
            let session = DesktopSession::start(
                &root,
                json!({"operation":"rotate_on_phone","file":old,"new_vault_id":id,"new_record_id":record_id}),
            )?;
            event(json!({"event":"airgap_required","frames":session.packet.frames()?}));
            let response = session.finish(&read()?)?;
            if response["operation"] != "rotate_on_phone" {
                return Err(Error::Authentication);
            }
            let file: VaultFile = serde_json::from_value(response["payload"].clone())?;
            file.header.validate()?;
            let before = &old.header.metadata.records[0];
            let after = &file.header.metadata.records[0];
            if !file.header.phone_only
                || file.header.vault_id != id
                || file.header.wallet_id != old.header.wallet_id
                || file.header.recovery_policy != old.header.recovery_policy
                || file.header.metadata.name != old.header.metadata.name
                || file.header.revision != 1
                || file.header.factor_epoch != 1
                || after.id != record_id.to_string()
                || after.label != before.label
                || after.asset != before.asset
                || after.address != before.address
            {
                return Err(Error::Authentication);
            }
            store.commit_rotation(vault_id, &file)?;
            let _ = crate::profile_fs::remove_file(
                root.join("pending-delivery").join(format!("{id}.json")),
            );
            let archived = true;
            Ok(
                json!({"rotated":true,"vault_id":id,"wallet_id":file.header.wallet_id,"previous_archived":archived,"historical_backups_revoked":false,"refresh_factor_backup":true}),
            )
        }
        Request::RecoverPending { root, vault_id, .. } => {
            let store = Store::new(&root)?;
            let marker = root
                .join("pending-delivery")
                .join(format!("{vault_id}.json"));
            let pending: Value = serde_json::from_slice(&bounded_read(&marker, 4096)?)?;
            let session = DesktopSession::start(
                &root,
                json!({"operation":"recover_pending","vault_id":vault_id}),
            )?;
            event(json!({"event":"airgap_required","frames":session.packet.frames()?}));
            let response = session.finish(&read()?)?;
            if response["operation"] != "recover_pending" {
                return Err(Error::Authentication);
            }
            let file: VaultFile = serde_json::from_value(response["payload"].clone())?;
            file.header.validate()?;
            if file.header.vault_id != vault_id
                || pending["wallet_id"] != file.header.wallet_id.to_string()
                || pending["name"] != file.header.metadata.name
                || !file.header.phone_only
            {
                return Err(Error::Authentication);
            }
            if let Ok(existing) = store.get(vault_id) {
                if serde_json::to_vec(&existing)? != serde_json::to_vec(&file)? {
                    return Err(Error::Invalid("recovered file conflicts with current data"));
                }
            } else if let Some(old) = pending["replaces"].as_str() {
                store.commit_rotation(
                    Uuid::parse_str(old)
                        .map_err(|_| Error::Invalid("invalid pending rotation id"))?,
                    &file,
                )?;
            } else {
                store.insert(&file)?;
            }
            crate::profile_fs::remove_file(marker)?;
            Ok(json!({"recovered":true,"vault_id":vault_id,"decryption_verified":false}))
        }
        Request::VerifyOnPhone { root, vault_id, .. } => {
            let file = Store::new(&root)?.get(vault_id)?;
            let session =
                DesktopSession::start(&root, json!({"operation":"verify_on_phone","file":file}))?;
            event(json!({"event":"airgap_required","frames":session.packet.frames()?}));
            let response = session.finish(&read()?)?;
            if response["operation"] != "verify_on_phone"
                || response["payload"]["verified"] != true
                || response["payload"]["vault_id"] != vault_id.to_string()
            {
                return Err(Error::Authentication);
            }
            Ok(json!({"verified":true,"vault_id":vault_id,"decrypted_on":"phone"}))
        }
        Request::SignTransfer {
            root,
            vault_id,
            plan,
            ..
        } => {
            let file = Store::new(&root)?.get(vault_id)?;
            let record = &file.header.metadata.records[0];
            plan.validate(record)?;
            let session = DesktopSession::start(
                &root,
                json!({"operation":"sign_transfer","file":file,"plan":plan}),
            )?;
            event(json!({"event":"airgap_required","frames":session.packet.frames()?}));
            let response = session.finish(&read()?)?;
            if response["operation"] != "sign_transfer" {
                return Err(Error::Authentication);
            }
            let signed: crate::transactions::SignedTransfer =
                serde_json::from_value(response["payload"].clone())?;
            if signed.plan != plan {
                return Err(Error::Authentication);
            }
            crate::transactions::verify(&signed, record)?;
            Ok(json!({"signed":signed,"broadcast":false}))
        }
        Request::Create { .. } | Request::Verify { .. } | Request::Export { .. } => Err(
            Error::Invalid("desktop secret operations are disabled in offline transport"),
        ),
        other => crate::service::execute(other, event),
    }
}

pub fn pending(root: &Path) -> Result<Vec<Value>> {
    let path = root.join("pending-delivery");
    if !crate::profile_fs::exists(&path) {
        return Ok(vec![]);
    }
    let mut result = vec![];
    for entry in crate::profile_fs::read_dir(path)? {
        let entry = entry?;
        if entry.file_type()?.is_file() && entry.path().extension().is_some_and(|x| x == "json") {
            let value: Value = serde_json::from_slice(&bounded_read(&entry.path(), 4096)?)?;
            let id = value["vault_id"]
                .as_str()
                .and_then(|s| Uuid::parse_str(s).ok())
                .ok_or(Error::Invalid("invalid pending delivery id"))?;
            if entry.file_name().to_string_lossy() != format!("{id}.json") {
                return Err(Error::Invalid("invalid pending delivery filename"));
            }
            result.push(value);
            if result.len() > 512 {
                return Err(Error::Invalid("too many pending operations"));
            }
        }
    }
    Ok(result)
}
