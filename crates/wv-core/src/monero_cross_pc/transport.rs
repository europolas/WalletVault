use super::*;
const FORMAT: &str = "WalletVault encrypted Monero exchange";
const MAX_SESSIONS: usize = 1024;
const SESSION_TTL_SECONDS: u64 = 24 * 60 * 60;
const SESSION_DOMAIN: &[u8] = b"WalletVault/MoneroCrossPc/session-key/v1\0";
const CHECK_DOMAIN: &[u8] = b"WalletVault/MoneroCrossPc/passphrase-check/v1\0";
const PACKET_DOMAIN: &[u8] = b"WalletVault/MoneroCrossPc/packet/v1\0";
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Descriptor {
    pub format: String,
    pub version: u8,
    pub session_id: Uuid,
    pub address: String,
    pub chain: String,
    pub salt: String,
    pub created_unix: u64,
    pub expires_unix: u64,
    pub key_check: String,
}
impl Descriptor {
    fn validate_shape(&self) -> Result<()> {
        if self.format != FORMAT
            || self.version != 1
            || self.chain != "monero-mainnet"
            || self.session_id.is_nil()
            || self.expires_unix.checked_sub(self.created_unix) != Some(SESSION_TTL_SECONDS)
            || hex::decode(&self.salt).map_or(true, |b| b.len() != 32)
            || hex::decode(&self.key_check).map_or(true, |b| b.len() != 32)
        {
            return Err(Error::Authentication);
        }
        address(&self.address)?;
        Ok(())
    }
    fn context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            &self.format,
            self.version,
            self.session_id,
            &self.address,
            &self.chain,
            &self.salt,
            self.created_unix,
            self.expires_unix,
        ))?)
    }
    fn validate(&self, r: &PublicRecord) -> Result<()> {
        record(r)?;
        self.validate_shape()?;
        if self.address != r.address
            || self.created_unix > now()?.saturating_add(300)
            || now()? > self.expires_unix
        {
            return Err(Error::Invalid(
                "Invalid, expired or wrong-wallet Monero exchange session",
            ));
        }
        Ok(())
    }
    fn derive(&self, password: &str) -> Result<Zeroizing<[u8; 32]>> {
        if !(20..=1024).contains(&password.len()) {
            return Err(Error::Invalid(
                "Use a separate exchange passphrase of 20 to 1024 UTF-8 bytes on both PCs",
            ));
        }
        let salt = hex::decode(&self.salt).map_err(fail)?;
        let base = derive(password.as_bytes(), &salt)?;
        crate::manual_channel::mac(base.as_ref(), SESSION_DOMAIN, &self.context()?)
    }
    fn check(&self, key: &[u8]) -> Result<()> {
        let expected = crate::manual_channel::mac(key, CHECK_DOMAIN, &self.context()?)?;
        let given = hex::decode(&self.key_check).map_err(fail)?;
        if !bool::from(expected.as_slice().ct_eq(&given)) {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    fn hash(&self) -> Result<String> {
        Ok(digest(&serde_json::to_vec(self)?))
    }
}
#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub(super) enum Kind {
    Outputs,
    Images,
    Payment,
    Signed,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Envelope {
    pub format: String,
    pub version: u8,
    pub session_id: Uuid,
    descriptor_hash: String,
    kind: Kind,
    sequence: u8,
    nonce: String,
    pub ciphertext: String,
}
impl Envelope {
    fn aad(&self) -> Result<Vec<u8>> {
        let mut bytes = PACKET_DOMAIN.to_vec();
        bytes.extend(serde_json::to_vec(&(
            &self.format,
            self.version,
            self.session_id,
            &self.descriptor_hash,
            self.kind,
            self.sequence,
            &self.nonce,
        ))?);
        Ok(bytes)
    }
    pub fn hash(&self) -> Result<String> {
        Ok(digest(&serde_json::to_vec(self)?))
    }
    pub fn parse(bytes: &[u8]) -> Result<Self> {
        if bytes.len() > MAX_PACKET {
            return Err(Error::Invalid(
                "Encrypted Monero exchange exceeds the file size limit",
            ));
        }
        let envelope: Self = serde_json::from_slice(bytes)?;
        if envelope.ciphertext.len() > MAX_PACKET
            || envelope.format != FORMAT
            || envelope.version != 1
        {
            return Err(Error::Invalid("Invalid encrypted Monero exchange"));
        }
        Ok(envelope)
    }
}
#[derive(Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub(super) enum Role {
    Online,
    Offline,
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub(super) struct Session {
    #[zeroize(skip)]
    pub descriptor: Descriptor,
    #[zeroize(skip)]
    role: Role,
    pub vault_id: String,
    pub key: String,
    pub stage: u8,
    revision: u64,
    aborted: bool,
    pub outputs: Vec<Claim>,
    pub images: Vec<ImageProof>,
    pub request_hash: String,
    pub images_hash: String,
    #[zeroize(skip)]
    pub plan: Option<Plan>,
    #[zeroize(skip)]
    pub last_packet: Option<Envelope>,
}
fn path(root: &Path, id: Uuid) -> PathBuf {
    root.join("monero/cross-pc").join(format!("{id}.dpapi"))
}
impl Session {
    pub(super) fn ensure_live(&self) -> Result<()> {
        if now()? > self.descriptor.expires_unix {
            return Err(Error::Invalid(
                "Monero exchange session expired; start a new session",
            ));
        }
        Ok(())
    }
    fn new(descriptor: Descriptor, role: Role, id: Uuid, key: &[u8]) -> Self {
        Self {
            descriptor,
            role,
            vault_id: id.to_string(),
            key: hex::encode(key),
            stage: 0,
            revision: 0,
            aborted: false,
            outputs: vec![],
            images: vec![],
            request_hash: String::new(),
            images_hash: String::new(),
            plan: None,
            last_packet: None,
        }
    }
    pub fn load(root: &Path, id: Uuid, r: &PublicRecord, session_id: Uuid) -> Result<Self> {
        let s: Self = read_protected(&path(root, session_id))?;
        s.descriptor.validate(r)?;
        if s.aborted {
            return Err(Error::Invalid(
                "This Monero exchange session was aborted; start a new session",
            ));
        }
        if s.descriptor.session_id != session_id
            || s.vault_id != id.to_string()
            || s.outputs.len() > MAX_OUTPUTS
            || s.images.len() > MAX_OUTPUTS
        {
            return Err(Error::Authentication);
        }
        let key = Zeroizing::new(hex::decode(&s.key).map_err(fail)?);
        s.descriptor.check(&key)?;
        Ok(s)
    }
    pub fn expect(&self, role: Role, stage: u8) -> Result<()> {
        if self.role != role || self.stage != stage {
            return Err(Error::Invalid(
                "This Monero exchange packet is replayed, out of order, or for the other PC role",
            ));
        }
        Ok(())
    }
    pub fn save(&mut self, root: &Path) -> Result<()> {
        if !self.aborted {
            self.ensure_live()?;
        }
        // CLI holds the profile lock across approval; this additional CAS makes
        // direct library callers unable to emit two replies from stale work.
        let state_path = path(root, self.descriptor.session_id);
        let lock = crate::profile_fs::open_lock(state_path.with_extension("lock"))?;
        lock.try_lock_exclusive()?;
        let old: Self = read_protected(&state_path)?;
        if old.aborted
            || old.revision != self.revision
            || old.vault_id != self.vault_id
            || old.descriptor != self.descriptor
            || old.role != self.role
        {
            return Err(Error::Invalid(
                "Monero exchange state changed while approval was pending; reload the session",
            ));
        }
        self.revision = self.revision.checked_add(1).ok_or(Error::Authentication)?;
        write_protected(&state_path, self)
    }
    pub fn finish(&mut self, root: &Path, packet: &Envelope) -> Result<()> {
        self.ensure_live()?;
        self.last_packet = Some(packet.clone());
        self.save(root)?;
        self.ensure_live()
    }
    pub fn seal(&self, kind: Kind, sequence: u8, plain: &impl Serialize) -> Result<Envelope> {
        self.ensure_live()?;
        let plain = Zeroizing::new(serde_json::to_vec(plain)?);
        if plain.len() > MAX_PLAIN {
            return Err(Error::Invalid(
                "Monero block witnesses exceed one exchange batch; choose fewer outputs",
            ));
        }
        let key = Zeroizing::new(hex::decode(&self.key).map_err(fail)?);
        let key: &[u8; 32] = key.as_slice().try_into().map_err(fail)?;
        let mut iv = [0u8; 24];
        rand::RngCore::fill_bytes(&mut OsRng, &mut iv);
        let mut packet = Envelope {
            format: FORMAT.into(),
            version: 1,
            session_id: self.descriptor.session_id,
            descriptor_hash: self.descriptor.hash()?,
            kind,
            sequence,
            nonce: hex::encode(iv),
            ciphertext: String::new(),
        };
        packet.ciphertext = encode(&encrypt(key, &iv, &plain, &packet.aad()?)?);
        Envelope::parse(&serde_json::to_vec(&packet)?)?;
        Ok(packet)
    }
    pub fn open<T: for<'de> Deserialize<'de>>(
        &self,
        packet: &Envelope,
        kind: Kind,
        sequence: u8,
    ) -> Result<T> {
        if packet.format != FORMAT
            || packet.version != 1
            || packet.session_id != self.descriptor.session_id
            || packet.descriptor_hash != self.descriptor.hash()?
            || packet.kind != kind
            || packet.sequence != sequence
            || packet.ciphertext.len() > MAX_PACKET
        {
            return Err(Error::Authentication);
        }
        let key = Zeroizing::new(hex::decode(&self.key).map_err(fail)?);
        let key: &[u8; 32] = key.as_slice().try_into().map_err(fail)?;
        let iv: [u8; 24] = hex::decode(&packet.nonce)
            .map_err(fail)?
            .try_into()
            .map_err(fail)?;
        let encrypted = decode(&packet.ciphertext)?;
        if encrypted.len() > MAX_PLAIN + 16 {
            return Err(Error::Invalid(
                "Encrypted Monero exchange exceeds the file size limit",
            ));
        }
        let plain = decrypt(key, &iv, &encrypted, &packet.aad()?)?;
        Ok(serde_json::from_slice(&plain)?)
    }
}
/// Caller holds the whole-operation profile lock. Read-only list never prunes.
fn prepare_registry(root: &Path) -> Result<()> {
    prepare_registry_at(root, now()?)
}
fn prepare_registry_at(root: &Path, time: u64) -> Result<()> {
    let dir = root.join("monero/cross-pc");
    if !crate::profile_fs::exists(&dir) {
        return Ok(());
    }
    let mut retained = 0usize;
    let mut expired = vec![];
    for entry in crate::profile_fs::read_dir(&dir)? {
        let entry = entry?;
        if entry.path().extension().is_none_or(|v| v != "dpapi") {
            continue;
        }
        // Unknown or unreadable entries reserve capacity; never discard them.
        let owned = if entry.file_type()?.is_file() {
            read_protected::<Session>(&entry.path())
                .ok()
                .is_some_and(|s| s.expired_owned(&entry.path(), time))
        } else {
            false
        };
        if owned {
            expired.push(entry.path());
        } else {
            retained = retained.saturating_add(1);
        }
    }
    // Memory profiles commit this batch with one acknowledged checkpoint.
    crate::profile_fs::remove_files(&expired)?;
    if retained >= MAX_SESSIONS {
        return Err(Error::Invalid("Monero exchange session registry is full; no new session was created. Retry after valid expired sessions can be cleared, or repair retained unknown session data"));
    }
    Ok(())
}
impl Session {
    fn expired_owned(&self, file: &Path, time: u64) -> bool {
        if time <= self.descriptor.expires_unix
            || self.descriptor.validate_shape().is_err()
            || file.file_name().and_then(|n| n.to_str())
                != Some(&format!("{}.dpapi", self.descriptor.session_id))
            || Uuid::parse_str(&self.vault_id).map_or(true, |id| id.is_nil())
            || !matches!(
                (self.role, self.stage),
                (Role::Online, 0..=4) | (Role::Offline, 0..=2)
            )
            || self.outputs.len() > MAX_OUTPUTS
            || self.images.len() > MAX_OUTPUTS
        {
            return false;
        }
        let hash = |s: &str| s.is_empty() || (s.len() == 64 && hex::decode(s).is_ok());
        if !hash(&self.request_hash) || !hash(&self.images_hash) {
            return false;
        }
        if self.aborted {
            return self.key.is_empty()
                && self.outputs.is_empty()
                && self.images.is_empty()
                && self.plan.is_none()
                && self.last_packet.is_none();
        }
        let Ok(key) = hex::decode(&self.key).map(Zeroizing::new) else {
            return false;
        };
        if key.len() != 32 || self.descriptor.check(&key).is_err() {
            return false;
        }
        let r = PublicRecord {
            id: self.vault_id.clone(),
            label: String::new(),
            asset: Asset {
                network: Network::Monero,
                symbol: "XMR".into(),
                contract: None,
                decimals: 12,
            },
            address: self.descriptor.address.clone(),
        };
        if record(&r).is_err() || self.plan.as_ref().is_some_and(|p| p.validate(&r).is_err()) {
            return false;
        }
        let mut ids = std::collections::HashSet::new();
        if self.outputs.iter().any(|o| {
            !ids.insert(&o.id)
                || o.watched().is_err()
                || o.block_hash.len() != 64
                || hex::decode(&o.block_hash).is_err()
        }) {
            return false;
        }
        if self.images.iter().any(|i| {
            !ids.contains(&i.output_id)
                || hex::decode(&i.key_image).map_or(true, |b| b.len() != 32)
                || hex::decode(&i.signature).map_or(true, |b| b.len() != 64)
        }) {
            return false;
        }
        let expected = match (self.role, self.stage) {
            (Role::Online, 0) | (Role::Offline, 0) => {
                return self.outputs.is_empty()
                    && self.images.is_empty()
                    && self.plan.is_none()
                    && self.last_packet.is_none()
                    && self.request_hash.is_empty()
                    && self.images_hash.is_empty()
            }
            (Role::Online, 1) | (Role::Online, 2) => (Kind::Outputs, 0),
            (Role::Online, 3) => (Kind::Payment, 1),
            (Role::Online, 4) | (Role::Offline, 2) => (Kind::Signed, 1),
            (Role::Offline, 1) => (Kind::Images, 0),
            _ => return false,
        };
        if self.outputs.is_empty() || self.request_hash.is_empty() {
            return false;
        }
        let needs_images = !matches!((self.role, self.stage), (Role::Online, 1));
        let needs_plan = matches!(
            (self.role, self.stage),
            (Role::Online, 3..=4) | (Role::Offline, 2)
        );
        if (needs_images
            && (self.images.len() != self.outputs.len() || self.images_hash.is_empty()))
            || (!needs_images && !self.images.is_empty())
            || self.plan.is_some() != needs_plan
        {
            return false;
        }
        let Some(p) = &self.last_packet else {
            return false;
        };
        p.format == FORMAT
            && p.version == 1
            && p.session_id == self.descriptor.session_id
            && p.descriptor_hash == self.descriptor.hash().unwrap_or_default()
            && (p.kind, p.sequence) == expected
            && hex::decode(&p.nonce).is_ok_and(|b| b.len() == 24)
            && p.ciphertext.len() <= MAX_PACKET
            && decode(&p.ciphertext).is_ok_and(|b| (16..=MAX_PLAIN + 16).contains(&b.len()))
    }
}
pub(super) fn begin(root: &Path, id: Uuid, r: &PublicRecord, password: &str) -> Result<Descriptor> {
    let created = now()?;
    let mut descriptor = Descriptor {
        format: FORMAT.into(),
        version: 1,
        session_id: Uuid::new_v4(),
        address: r.address.clone(),
        chain: "monero-mainnet".into(),
        salt: hex::encode(&random_key()[..]),
        created_unix: created,
        expires_unix: created + SESSION_TTL_SECONDS,
        key_check: hex::encode([0u8; 32]),
    };
    let key = descriptor.derive(password)?;
    descriptor.key_check = hex::encode(
        crate::manual_channel::mac(key.as_ref(), CHECK_DOMAIN, &descriptor.context()?)?.as_slice(),
    );
    let state = Session::new(descriptor.clone(), Role::Online, id, key.as_ref());
    let bytes = Zeroizing::new(serde_json::to_vec(&state)?);
    prepare_registry(root)?;
    state.ensure_live()?;
    atomic_create(
        &path(root, descriptor.session_id),
        &wv_platform::protect_local(&bytes)?,
    )?;
    Ok(descriptor)
}
pub(super) fn join(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    descriptor: &Descriptor,
    password: &str,
) -> Result<()> {
    descriptor.validate(r)?;
    let key = descriptor.derive(password)?;
    descriptor.check(key.as_ref())?;
    let state = Session::new(descriptor.clone(), Role::Offline, id, key.as_ref());
    let bytes = Zeroizing::new(serde_json::to_vec(&state)?);
    prepare_registry(root)?;
    descriptor.validate(r)?;
    // Existing sessions cannot be reset by re-importing a descriptor. Successful
    // and abandoned IDs remain replay tombstones while the descriptor is valid.
    // Only authenticated expired state may be pruned, assuming the documented
    // correct wall clock and no OS/profile rollback contract.
    atomic_create(
        &path(root, descriptor.session_id),
        &wv_platform::protect_local(&bytes)?,
    )
}
pub(super) fn list(root: &Path, id: Uuid, r: &PublicRecord) -> Result<(Vec<Value>, bool)> {
    let dir = root.join("monero/cross-pc");
    if !crate::profile_fs::exists(&dir) {
        return Ok((vec![], false));
    }
    let mut out = vec![];
    let mut count = 0;
    let mut partial = false;
    for entry in crate::profile_fs::read_dir(&dir)? {
        let entry = entry?;
        if entry.path().extension().is_none_or(|v| v != "dpapi") {
            continue;
        }
        count += 1;
        if count > MAX_SESSIONS {
            return Err(Error::Invalid(
                "Monero exchange session registry exceeds its bounded limit",
            ));
        }
        let Ok(s) = read_protected::<Session>(&entry.path()) else {
            partial = true;
            continue;
        };
        if s.descriptor.validate_shape().is_err()
            || entry.file_name().to_str() != Some(&format!("{}.dpapi", s.descriptor.session_id))
        {
            partial = true;
            continue;
        }
        if s.vault_id != id.to_string() || s.descriptor.address != r.address {
            continue;
        }
        let expired = now()? > s.descriptor.expires_unix;
        let state = if s.aborted {
            "aborted"
        } else if expired {
            "expired"
        } else {
            match (s.role, s.stage) {
                (Role::Online, 0) => "online_export_outputs",
                (Role::Online, 1) => "online_import_images",
                (Role::Online, 2) => "online_prepare",
                (Role::Online, 3) => "online_import_signed",
                (Role::Online, 4) => "online_ready_to_broadcast",
                (Role::Offline, 0) => "offline_import_outputs",
                (Role::Offline, 1) => "offline_import_payment",
                (Role::Offline, 2) => "offline_signature_exported",
                _ => {
                    partial = true;
                    continue;
                }
            }
        };
        let Ok(summary) = s.plan.as_ref().map(|p| payment_summary(p, r)).transpose() else {
            partial = true;
            continue;
        };
        out.push(json!({"descriptor":s.descriptor,"role":s.role,"state":state,"aborted":s.aborted,"expired":expired,"output_count":s.outputs.len(),"has_packet":s.last_packet.is_some(),"plan":s.plan,"summary":summary}));
    }
    out.sort_by_key(|v| v["descriptor"]["created_unix"].as_u64().unwrap_or(0));
    Ok((out, partial))
}

#[cfg(test)]
#[path = "capacity_tests.rs"]
mod capacity_tests;
pub(super) fn abort(root: &Path, id: Uuid, r: &PublicRecord, session_id: Uuid) -> Result<()> {
    // Expired sessions may also be explicitly cleared. Keep the session-ID
    // tombstone; deleting it would let a copied descriptor reset replay state.
    let mut s: Session = read_protected(&path(root, session_id))?;
    if s.vault_id != id.to_string()
        || s.descriptor.address != r.address
        || s.descriptor.session_id != session_id
        || s.aborted
    {
        return Err(Error::Authentication);
    }
    s.key.zeroize();
    s.outputs.clear();
    s.images.clear();
    s.last_packet = None;
    s.plan = None;
    s.aborted = true;
    s.save(root)
}
