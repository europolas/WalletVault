//! Full recovery in ONE encrypted USB response, including per-record K2s.
//! The encrypted header manifest lets the phone open recovery capsules without
//! knowing the PC password or receiving financial plaintext or its own root back.
use super::*;
use crate::tpm_short::{LabRecord, Recipient, RecoveryEntry, SealedKeyGate, FILE_VERSION};
use std::path::PathBuf;

#[derive(Serialize, Deserialize, zeroize::Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Manifest {
    version: u32,
    archive_key: String,
    #[zeroize(skip)]
    entries: Vec<RecoveryEntry>,
}
#[derive(Serialize, Deserialize, zeroize::Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Factor {
    #[zeroize(skip)]
    vault_id: Uuid,
    key: String,
}
#[derive(Serialize, Deserialize, zeroize::Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub(super) struct Reply {
    version: u32,
    channel: String,
    strict_public: String,
    device_public: String,
    archive_key: String,
    #[zeroize(skip)]
    recipient: Recipient,
    factors: Vec<Factor>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    approved_at: Option<u64>,
    #[zeroize(skip)]
    #[serde(default, skip_serializing_if = "Option::is_none")]
    phone_seal: Option<crate::address_protection::PhoneSeal>,
    proof: String,
}
impl Reply {
    fn context(&self) -> Result<Vec<u8>> {
        let legacy = (
            "WalletVault/TPMRestoreReply/1",
            self.version,
            &self.channel,
            &self.strict_public,
            &self.device_public,
            &self.archive_key,
            &self.recipient,
            &self.factors,
        );
        if let Some(seal) = &self.phone_seal {
            return Ok(serde_json::to_vec(&(
                "WalletVault/ReserveReply/1",
                legacy,
                self.approved_at,
                seal,
            ))?);
        }
        Ok(match self.approved_at {
            Some(time) => serde_json::to_vec(&(legacy, time))?,
            None => serde_json::to_vec(&legacy)?,
        })
    }
    pub(super) fn parse(text: &str) -> Result<Self> {
        if text.len() > MAX_DOCUMENT {
            return Err(Error::Authentication);
        }
        let r: Self = serde_json::from_str(text)?;
        if r.version != 1
            || r.factors.len() > MAX_KEYS
            || [&r.channel, &r.archive_key, &r.proof]
                .iter()
                .any(|s| decode(s).map_or(true, |v| v.len() != 32))
            || [&r.strict_public, &r.device_public]
                .iter()
                .any(|s| hex::decode(s).map_or(true, |v| v.len() != 32))
        {
            return Err(Error::Authentication);
        }
        r.recipient.id()?;
        let mut ids = HashSet::new();
        for f in &r.factors {
            if !ids.insert(f.vault_id) || decode(&f.key)?.len() != 32 {
                return Err(Error::Authentication);
            }
        }
        Ok(r)
    }
}
pub(super) fn create_capsule(
    root: &Path,
    snapshot: &Snapshot,
    key: &[u8; 32],
    psk: &[u8],
    context: &[u8],
) -> Result<String> {
    let entries = snapshot
        .files
        .iter()
        .filter(|f| f.header.version == FILE_VERSION)
        .map(|f| LabRecord::from_vault(f)?.recovery_entry())
        .collect::<Result<Vec<_>>>()?;
    let payload = Manifest {
        version: 1,
        archive_key: encode(key),
        entries,
    };
    let plain = Zeroizing::new(serde_json::to_vec(&payload)?);
    crate::tpm_short::seal_archive_capsule(
        crate::tpm_profile::recipient(root)?,
        psk,
        context,
        &plain,
    )
}
pub(super) fn phone_recover(
    text: &str,
    words: &str,
    pin: &str,
    existing: Option<PhoneStore>,
) -> Result<(PhoneStore, String)> {
    let started = std::time::Instant::now();
    let packet = RecoveryPacket::parse(text)?;
    if packet.header.version != 2 {
        return Err(Error::Authentication);
    }
    let public = hex::decode(&packet.header.strict_public).map_err(|_| Error::Authentication)?;
    let root = recover_root(words, pin, &public)?;
    let audit = packet.reserve_audit.is_some();
    if audit && !(packet.issued_ms..packet.expires_ms).contains(&channel::now_ms()?) {
        return Err(Error::Authentication);
    }
    if audit
        && !existing.as_ref().is_some_and(|s| {
            s.manual_root.is_some()
                && s.manual_channels.contains_key(&packet.header.issuer)
                && s.manual_desktops.get(&packet.header.issuer) == Some(&true)
        })
    {
        return Err(Error::Authentication);
    }
    let mut store = match existing {
        Some(store) => {
            crate::phone::verify_pin(&store, pin)?;
            if let Some(old) = &store.manual_root {
                let old = unwrap_factor(&decode(old)?, pin)?;
                if !bool::from(old.ct_eq(root.as_ref())) {
                    return Err(Error::Invalid(
                        "This phone belongs to another recovery phrase; existing data was retained",
                    ));
                }
            }
            store
        }
        None => crate::phone::initialize(pin)?,
    };
    if packet.registry_challenge.is_some() && store.offline_no_backup_root.is_none() {
        return Err(Error::Authentication);
    }
    let private = crate::offline_keys::private(&root)?;
    let mut challenge = snow::Builder::new(N.parse().map_err(|_| Error::Authentication)?)
        .local_private_key(private.as_ref())
        .prologue(&packet.context()?)
        .build_responder()
        .map_err(|_| Error::Authentication)?;
    let mut nonce = Zeroizing::new([0; 128]);
    let length = challenge
        .read_message(&decode(&packet.challenge)?, nonce.as_mut())
        .map_err(|_| Error::Authentication)?;
    if length != 32 {
        return Err(Error::Authentication);
    }
    let nonce: &[u8; 32] = nonce[..32].try_into().map_err(|_| Error::Authentication)?;
    let plain = crate::tpm_short::open_archive_capsule(
        &packet.header.key_capsule,
        &root,
        &packet.header.issuer,
        &packet.header.context()?,
    )?;
    let manifest: Manifest = serde_json::from_slice(&plain)?;
    if manifest.version != 1
        || manifest.entries.len() > MAX_KEYS
        || decode(&manifest.archive_key)?.len() != 32
    {
        return Err(Error::Authentication);
    }
    if let Some(batch) = &packet.reserve_audit {
        batch.matches_headers(manifest.entries.iter().map(|e| &e.header))?;
    }
    // A recovery rehearsal never enrolls its temporary verifier as a desktop.
    // Return the original store, including the original wrapping and counters.
    let original = if audit {
        Some(Zeroizing::new(serde_json::to_vec(&store)?))
    } else {
        None
    };
    store.manual_root = Some(encode(&wrap_factor(&root, pin)?));
    store.recovery_phrase_shown = true;
    let (strict, device) = crate::offline_keys::ensure_roots(&mut store, pin)?;
    let channel_key = channel::mac(
        root.as_ref(),
        b"WalletVault/manual-channel/v3\0",
        packet.desktop_public.as_bytes(),
    )?;
    if !audit {
        if !store.manual_desktops.contains_key(&packet.desktop_public)
            && store.manual_desktops.len() >= 16
        {
            return Err(Error::Invalid("Paired desktop limit reached"));
        }
        store
            .manual_desktops
            .insert(packet.desktop_public.clone(), true);
        store.manual_channels.insert(
            packet.desktop_public.clone(),
            crate::phone::ChannelSecret(encode(channel_key.as_ref())),
        );
    }
    let mut factors = Vec::new();
    let mut ids = HashSet::new();
    for entry in &manifest.entries {
        if !ids.insert(entry.header.vault_id) {
            return Err(Error::Authentication);
        }
        if packet
            .reserve_audit
            .as_ref()
            .is_some_and(|b| !b.includes_header(&entry.header))
        {
            continue;
        }
        let key = entry.recover(&root)?;
        let mask_label = format!("record/{}", entry.header.vault_id);
        factors.push(Factor {
            vault_id: entry.header.vault_id,
            key: encode(unmask(nonce, mask_label.as_bytes(), key.as_ref())?.as_ref()),
        });
    }
    let archive_key = Zeroizing::new(decode(&manifest.archive_key)?);
    let phone_seal = if let Some(q) = &packet.registry_challenge {
        use ed25519_dalek::{Signer, SigningKey};
        let now = channel::now_ms()? / 1000;
        if !(q.issued..q.issued.saturating_add(600)).contains(&now) {
            return Err(Error::Authentication);
        }
        // This factor is device-only. The backup phrase alone cannot authorize issuance.
        let device_key = unwrap_factor(
            &decode(
                store
                    .offline_no_backup_root
                    .as_ref()
                    .ok_or(Error::Authentication)?,
            )?,
            pin,
        )?;
        let key = SigningKey::from_bytes(&*channel::mac(
            device_key.as_ref(),
            b"WalletVault/ReserveSigningKey/1\0",
            b"device",
        )?);
        Some(crate::address_protection::PhoneSeal {
            key: hex::encode(key.verifying_key().to_bytes()),
            signature: hex::encode(
                key.sign(&crate::address_protection::ledger::phone_confirmation(q)?)
                    .to_bytes(),
            ),
        })
    } else {
        None
    };
    let mut reply = Reply {
        phone_seal,
        version: 1,
        channel: if audit {
            encode(&[0; 32])
        } else {
            encode(unmask(nonce, b"channel", channel_key.as_ref())?.as_ref())
        },
        strict_public: hex::encode(strict),
        device_public: hex::encode(device),
        archive_key: encode(unmask(nonce, b"archive", &archive_key)?.as_ref()),
        recipient: crate::tpm_short::provision(&store, pin)?,
        factors,
        approved_at: if packet.switch_to_standard {
            Some(channel::now_ms()? / 1000)
        } else {
            None
        },
        proof: String::new(),
    };
    let context = serde_json::to_vec(&(packet.context()?, reply.context()?))?;
    reply.proof =
        encode(channel::mac(nonce, b"WalletVault/TPMRestore/proof/v1\0", &context)?.as_ref());
    if started.elapsed() >= std::time::Duration::from_secs(600) {
        return Err(Error::Authentication);
    }
    let result = serde_json::to_string(&reply)?;
    Reply::parse(&result)?;
    if let Some(bytes) = original {
        store = serde_json::from_slice(&bytes)?;
    }
    if let Some(q) = &packet.registry_challenge {
        let id = packet
            .reserve_audit
            .as_ref()
            .ok_or(Error::Authentication)?
            .id;
        if store
            .reserve_confirmations
            .get(&id)
            .is_some_and(|v| v != &q.batch)
        {
            return Err(Error::Authentication);
        }
        if let Some(batch) = packet
            .reserve_audit
            .as_ref()
            .filter(|b| b.purpose == crate::address_protection::Purpose::Change)
        {
            if batch.commitment()? != q.batch {
                return Err(Error::Authentication);
            }
            for member in &batch.members {
                let key = crate::format::digest(member.address.as_bytes());
                if store
                    .change_members
                    .insert(key, id)
                    .is_some_and(|prior| prior != id)
                {
                    return Err(Error::Authentication);
                }
            }
            if store.change_members.len() > MAX_KEYS {
                return Err(Error::Authentication);
            }
        }
        store.reserve_confirmations.insert(id, q.batch.clone());
        if store.reserve_confirmations.len() > MAX_KEYS {
            return Err(Error::Authentication);
        }
    }
    Ok((store, result))
}

struct VerifiedRecovery {
    reply: Reply,
    psk: Zeroizing<[u8; 32]>,
    expected: Zeroizing<[u8; 32]>,
    snapshot: Snapshot,
    master: crate::master::Master,
}
fn verify_recovery(session: &RecoverySession, root: &Path, text: &str) -> Result<VerifiedRecovery> {
    session.remaining()?;
    let reply = Reply::parse(text)?;
    let recipient =
        crate::tpm_short::validate_archive_capsule(&session.archive.header.key_capsule)?;
    if reply.phone_seal.is_some() != session.packet.registry_challenge.is_some()
        || reply.strict_public != session.packet.header.strict_public
        || reply.recipient.id()? != recipient.id()?
        || reply.recipient.identity_public != reply.strict_public
    {
        return Err(Error::Authentication);
    }
    let proof_context = serde_json::to_vec(&(session.packet.context()?, reply.context()?))?;
    let expected = channel::mac(
        session.nonce.as_ref(),
        b"WalletVault/TPMRestore/proof/v1\0",
        &proof_context,
    )?;
    if !bool::from(decode(&reply.proof)?.ct_eq(expected.as_ref())) {
        return Err(Error::Authentication);
    }
    let psk = unmask(&session.nonce, b"channel", &decode(&reply.channel)?)?;
    let archive_key = unmask(&session.nonce, b"archive", &decode(&reply.archive_key)?)?;
    let aad = serde_json::to_vec(&session.archive.header)?;
    let encrypted = session.archive.encrypted()?;
    let inner = decrypt(
        &archive_key,
        &fixed::<24>(&session.archive.header.outer_nonce)?,
        &encrypted,
        &aad,
    )?;
    let password_key = archive_password_key(&session.key)?;
    let plain = decrypt(
        &password_key,
        &fixed::<24>(&session.archive.header.inner_nonce)?,
        &inner,
        &aad,
    )?;
    let snapshot: Snapshot = serde_json::from_slice(&plain)?;
    snapshot.validate(&session.packet.header.strict_public)?;
    if snapshot.credential.encoded_salt() != session.archive.header.salt {
        return Err(Error::Authentication);
    }
    let master = snapshot.credential.unlock_derived(&session.key)?;
    let expected_ids = snapshot
        .files
        .iter()
        .filter(|f| f.header.version == FILE_VERSION)
        .filter(|f| {
            session
                .packet
                .reserve_audit
                .as_ref()
                .is_none_or(|b| b.includes_header(&f.header))
        })
        .map(|f| f.header.vault_id)
        .collect::<HashSet<_>>();
    if expected_ids
        != reply
            .factors
            .iter()
            .map(|f| f.vault_id)
            .collect::<HashSet<_>>()
    {
        return Err(Error::Authentication);
    }
    let rebinding = session.packet.rebind_records;
    if rebinding {
        let (active, active_psk) = channel::pairing_data(root, false)?;
        if (expected_ids.is_empty()
            && !session.packet.switch_to_standard
            && !session.packet.maximum_delay)
            || crate::master::Credential::read(root)?.id != snapshot.credential.id
            || active["desktop_public"] != session.packet.desktop_public
            || active["offline_strict_public"] != reply.strict_public
            || !bool::from(active_psk.ct_eq(psk.as_ref()))
            || crate::tpm_profile::recipient(root)?.id()? != reply.recipient.id()?
        {
            return Err(Error::Authentication);
        }
    }
    Ok(VerifiedRecovery {
        reply,
        psk,
        expected,
        snapshot,
        master,
    })
}
pub(super) fn validate_for_pc_mode(
    session: &RecoverySession,
    root: &Path,
    text: &str,
) -> Result<Option<u64>> {
    if !session.packet.rebind_records
        || (!session.packet.switch_to_standard && !session.packet.maximum_delay)
    {
        return Err(Error::Authentication);
    }
    Ok(verify_recovery(session, root, text)?.reply.approved_at)
}
pub(super) fn map_for_pc_mode<T>(
    session: RecoverySession,
    root: &Path,
    text: &str,
    mut map: impl FnMut(&VaultFile, &[u8]) -> Result<T>,
) -> Result<Vec<T>> {
    if !session.packet.switch_to_standard {
        return Err(Error::Authentication);
    }
    let proof = verify_recovery(&session, root, text)?;
    let mut output = Vec::new();
    for file in &proof.snapshot.files {
        session.remaining()?;
        let label = format!("record/{}", file.header.vault_id);
        let factor = proof
            .reply
            .factors
            .iter()
            .find(|f| f.vault_id == file.header.vault_id)
            .ok_or(Error::Authentication)?;
        let key = unmask(&session.nonce, label.as_bytes(), &decode(&factor.key)?)?;
        let inner = LabRecord::from_vault(file)?.open_with(&key)?;
        output.push(map(file, &inner)?);
    }
    Ok(output)
}

// Consumes the one-time recovery challenge. Does not install a phone, reseal
// a TPM key, change the working profile or return any financial material.
pub(super) fn audit_members(
    session: RecoverySession,
    root: &Path,
    text: &str,
    batch: &crate::address_protection::Batch,
) -> Result<Option<crate::address_protection::PhoneSeal>> {
    if session.packet.reserve_audit.as_ref() != Some(batch)
        || session.packet.rebind_records
        || session.packet.switch_to_standard
        || session.packet.maximum_delay
        || batch.mode != crate::address_protection::Mode::Maximum
        || batch.phone.as_deref() != Some(&session.packet.header.strict_public)
    {
        return Err(Error::Authentication);
    }
    let proof = verify_recovery(&session, root, text)?;
    batch.check_snapshot(
        &proof.snapshot,
        &proof.master,
        session.started + channel::TTL,
        |file| {
            let factor = proof
                .reply
                .factors
                .iter()
                .find(|f| f.vault_id == file.header.vault_id)
                .ok_or(Error::Authentication)?;
            let key = unmask(
                &session.nonce,
                format!("record/{}", file.header.vault_id).as_bytes(),
                &decode(&factor.key)?,
            )?;
            LabRecord::from_vault(file)?.open_with(&key)
        },
    )?;
    Ok(proof.reply.phone_seal.clone())
}

pub(super) fn finish<G: SealedKeyGate>(
    session: RecoverySession,
    root: &Path,
    text: &str,
    make_gate: impl FnOnce(&crate::master::Master) -> Result<G>,
) -> Result<Value> {
    if session.packet.reserve_audit.is_some() {
        return Err(Error::Authentication);
    }
    let VerifiedRecovery {
        reply,
        psk,
        expected,
        mut snapshot,
        master,
    } = verify_recovery(&session, root, text)?;
    let rebinding = session.packet.rebind_records;
    session.remaining()?;
    let mut gate = make_gate(&master)?;
    drop(master);
    let mut updates = Vec::new();
    for file in &mut snapshot.files {
        if file.header.version != FILE_VERSION {
            continue;
        }
        let factor = reply
            .factors
            .iter()
            .find(|f| f.vault_id == file.header.vault_id)
            .ok_or(Error::Authentication)?;
        let label = format!("record/{}", file.header.vault_id);
        let key = unmask(&session.nonce, label.as_bytes(), &decode(&factor.key)?)?;
        let old_hash = if rebinding {
            Some(file_hash(file)?)
        } else {
            None
        };
        *file = LabRecord::from_vault(file)?
            .reprotect_after_recovery(
                &key,
                &mut gate,
                &session.packet.desktop_public,
                psk.as_ref(),
                reply.recipient.clone(),
            )?
            .as_vault()?;
        if let Some(old_hash) = old_hash {
            updates.push(RebindRecord {
                old_hash,
                file: file.clone(),
            });
        }
        session.remaining()?;
    }
    snapshot.validate(&session.packet.header.strict_public)?;
    if rebinding {
        session.remaining()?;
        commit_rebind(root, &updates)?;
        return Ok(
            json!({"records_rebound":updates.len(),"financial_keys_opened":false,"existing_keys_unchanged":true}),
        );
    }
    if !Store::new(root)?.list()?.is_empty()
        || crate::profile_fs::exists(root.join("phone.pairing"))
        || crate::profile_fs::exists(root.join("vault.credential"))
    {
        return Err(Error::Invalid("Destination changed during restore"));
    }
    let pair = json!({"protocol":channel::PROTOCOL,"transport":"manual_noise_kn_psk0","desktop_public":session.packet.desktop_public,"phone_public":digest(psk.as_ref()),"protected_key":encode(&wv_platform::protect_local(psk.as_ref())?),"protection":wv_platform::protection_name(),"code":digest(&expected[..])[..20],"offline_strict_public":reply.strict_public,"offline_no_backup_public":reply.device_public,"tpm_recipient":reply.recipient});
    session.remaining()?;
    commit(root, &snapshot, &pair)?;
    Ok(
        json!({"restored":snapshot.files.len(),"full_walletvault":true,"paired":true,"tpm_short_enabled":true,"new_tpm_protection":true,"ui_state_restored":!snapshot.protected_state.is_empty()}),
    )
}

const REBIND_JOURNAL: &str = "tpm-rebind.pending";

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct RebindRecord {
    old_hash: String,
    file: VaultFile,
}

fn file_hash(file: &VaultFile) -> Result<String> {
    Ok(digest(&serde_json::to_vec(file)?))
}

fn rebind_changes(root: &Path, updates: &[RebindRecord]) -> Result<Vec<(PathBuf, Vec<u8>)>> {
    if updates.is_empty() || updates.len() > MAX_KEYS {
        return Err(Error::Authentication);
    }
    let store = Store::read_only(root);
    let credential = crate::master::Credential::read(root)?;
    let mut ids = HashSet::new();
    let mut changes = Vec::new();
    for update in updates {
        let id = update.file.header.vault_id;
        if !ids.insert(id) || update.file.header.credential_id != Some(credential.id) {
            return Err(Error::Authentication);
        }
        let old = store.get(id)?;
        let current_hash = file_hash(&old)?;
        let new_bytes = serde_json::to_vec(&update.file)?;
        if current_hash == digest(&new_bytes) {
            continue; // An earlier attempt committed this journal member.
        }
        let mut expected = old.header.clone();
        expected.nonce = update.file.header.nonce.clone();
        expected.factor_epoch = expected
            .factor_epoch
            .checked_add(1)
            .ok_or(Error::Authentication)?;
        if current_hash != update.old_hash
            || serde_json::to_vec(&expected)? != serde_json::to_vec(&update.file.header)?
        {
            return Err(Error::Authentication);
        }
        LabRecord::from_vault(&update.file)?;
        changes.push((root.join("vaults").join(format!("{id}.wvlt")), new_bytes));
    }
    Ok(changes)
}

fn commit_rebind(root: &Path, updates: &[RebindRecord]) -> Result<()> {
    let changes = rebind_changes(root, updates)?;
    if crate::profile_fs::is_memory(root) {
        return crate::profile_fs::restore_transaction(|| {
            for (file, bytes) in changes {
                atomic_replace(&file, &bytes)?;
            }
            Ok(())
        });
    }
    let payload = Zeroizing::new(serde_json::to_vec(updates)?);
    let protected = wv_platform::protect_local(&payload)?;
    if protected.len() > MAX_BACKUP {
        return Err(Error::Authentication);
    }
    atomic_create(&root.join(REBIND_JOURNAL), &protected)?;
    reconcile_rebind(root)
}

pub(super) fn reconcile_rebind(root: &Path) -> Result<()> {
    let journal = root.join(REBIND_JOURNAL);
    if !crate::profile_fs::exists(&journal) {
        return Ok(());
    }
    let payload = wv_platform::unprotect_local(&bounded_read(&journal, MAX_BACKUP)?)?;
    let updates: Vec<RebindRecord> = serde_json::from_slice(&payload)?;
    for (file, bytes) in rebind_changes(root, &updates)? {
        atomic_replace(&file, &bytes)?;
    }
    crate::profile_fs::remove_file(journal)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    const PIN: &str = "72645183";
    const PASSWORD: &str = "Synthetic shared vault password 2026";
    struct TestGate {
        key: Zeroizing<[u8; 32]>,
    }
    impl TestGate {
        fn new() -> Self {
            Self { key: random_key() }
        }
    }
    impl SealedKeyGate for TestGate {
        fn seal(&mut self, key: &[u8; 32], auth: &[u8; 8]) -> Result<Vec<u8>> {
            let nonce: [u8; 24] = random_key()[..24].try_into().unwrap();
            Ok([nonce.to_vec(), encrypt(&self.key, &nonce, key, auth)?].concat())
        }
        fn unseal(&mut self, blob: &[u8], auth: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
            if blob.len() != 72 {
                return Err(Error::Authentication);
            }
            let nonce: [u8; 24] = blob[..24].try_into().unwrap();
            let plain = decrypt(&self.key, &nonce, &blob[24..], auth)?;
            Ok(Zeroizing::new(
                plain
                    .as_slice()
                    .try_into()
                    .map_err(|_| Error::Authentication)?,
            ))
        }
    }
    fn fixture() -> (
        tempfile::TempDir,
        PhoneStore,
        Zeroizing<String>,
        std::path::PathBuf,
    ) {
        fixture_for(false)
    }
    fn fixture_for(
        btc: bool,
    ) -> (
        tempfile::TempDir,
        PhoneStore,
        Zeroizing<String>,
        std::path::PathBuf,
    ) {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path().join("source");
        let pair = channel::PairSession::start_compact(&root).unwrap();
        let usb = crate::usb_return::Session::new(&serde_json::to_string(&pair.challenge).unwrap())
            .unwrap();
        let (store, reply, _) = crate::usb_return::pair(
            &usb.request().text().unwrap(),
            PIN,
            crate::phone::initialize(PIN).unwrap(),
        )
        .unwrap();
        pair.finish(&root, &reply).unwrap();
        crate::profile_fs::rename(root.join("pair.pending"), root.join("phone.pairing")).unwrap();
        let provision = crate::tpm_profile::Session::start(&root).unwrap();
        let (store, reply) =
            crate::tpm_profile::phone_provision(&provision.request.text().unwrap(), store, PIN)
                .unwrap();
        provision.finish(&root, &reply).unwrap();
        let words = phrase(&store, PIN).unwrap();
        let master = crate::master::Master::create_or_load(&root, PASSWORD).unwrap();
        let (pair, psk) = channel::pairing_data(&root, false).unwrap();
        let issuer = pair["desktop_public"].as_str().unwrap();
        let mut old_gate = TestGate::new();
        let wallet = Uuid::new_v4();
        for index in 0..3 {
            let private = if btc {
                crate::phone::generate_private_key(&Network::Bitcoin)
                    .unwrap()
                    .to_string()
            } else {
                bs58::encode([index + 1; 32]).into_string()
            };
            let record = SecretRecord {
                id: Uuid::new_v4().to_string(),
                label: if btc {
                    format!("Reserve Change {wallet} #{}/3", index + 1)
                } else {
                    format!("Synthetic record {index}")
                },
                address: crate::addresses::derive_address(
                    if btc {
                        &Network::Bitcoin
                    } else {
                        &Network::Solana
                    },
                    &private,
                )
                .unwrap(),
                private_key: private,
                asset: if btc {
                    Asset {
                        network: Network::Bitcoin,
                        symbol: "BTC".into(),
                        contract: None,
                        decimals: 8,
                    }
                } else {
                    Asset {
                        network: Network::Solana,
                        symbol: "SOL".into(),
                        contract: None,
                        decimals: 9,
                    }
                },
            };
            let header = OuterHeader {
                magic: "WalletVault".into(),
                version: FILE_VERSION,
                vault_id: Uuid::new_v4(),
                credential_id: Some(master.id),
                wallet_id: if btc { wallet } else { Uuid::new_v4() },
                recovery_policy: "strict_pin".into(),
                revision: 1,
                factor_epoch: 1,
                nonce: encode(&random_key()[..24]),
                metadata: Metadata {
                    name: "Synthetic full wallet".into(),
                    records: vec![PublicRecord::from(&record)],
                },
                phone_only: false,
            };
            let inner = make_inner_for_header(&header, &[record], master.token()).unwrap();
            let file = LabRecord::create(
                &mut old_gate,
                header,
                &inner,
                issuer,
                &psk,
                crate::tpm_profile::recipient(&root).unwrap(),
            )
            .unwrap()
            .as_vault()
            .unwrap();
            Store::new(&root).unwrap().insert(&file).unwrap();
        }
        crate::address_book::save(
            &root,
            None,
            0,
            crate::address_book::Recipient {
                name: "TPM recovery contact".into(),
                asset: Asset {
                    network: Network::Solana,
                    symbol: "SOL".into(),
                    contract: None,
                    decimals: 9,
                },
                address: bs58::encode([44; 32]).into_string(),
            },
        )
        .unwrap();
        let files = Store::new(&root).unwrap().list().unwrap();
        crate::organization::update(
            &root,
            files[0].header.vault_id,
            files[0].header.revision,
            0,
            PASSWORD,
            "Recovered display name".into(),
            files[1].header.wallet_id,
        )
        .unwrap();
        let preference = json!({"credential": master.id, "enabled": true, "minutes": 30});
        atomic_create(
            &root.join("app-lock.dpapi"),
            &wv_platform::protect_local(&serde_json::to_vec(&preference).unwrap()).unwrap(),
        )
        .unwrap();
        let backup = dir.path().join("full.wvbackup");
        create(&root, &backup, PASSWORD).unwrap();
        (dir, store, words, backup)
    }
    #[test]
    fn reserve_audit_maximum_isolated_usb_preserves_pairing_and_proves_exact_batch() {
        use crate::address_protection::{Batch, Challenge, Member, Mode, Purpose};
        let (dir, store, words, path) = fixture_for(true);
        let source = dir.path().join("source");
        let files = Store::new(&source).unwrap().list().unwrap();
        let pairing = std::fs::read(source.join("phone.pairing")).unwrap();
        let original = Zeroizing::new(serde_json::to_vec(&store).unwrap());
        let header = &files[0].header;
        let batch = Batch {
            version: 1,
            id: Uuid::new_v4(),
            profile: header.credential_id.unwrap(),
            wallet: header.wallet_id,
            mode: Mode::Maximum,
            phone: Some(read(&path).unwrap().header.strict_public),
            generation: Uuid::new_v4(),
            network: Network::Bitcoin,
            purpose: Purpose::Change,
            members: files
                .iter()
                .take(2)
                .map(|f| Member::from_header(&f.header, &Network::Bitcoin).unwrap())
                .collect(),
        };
        let check = RecoverySession::start_audit(&path, PASSWORD, batch.clone()).unwrap();
        let text = serde_json::to_string(check.packet()).unwrap();
        assert!(phone_recover(&text, &words, PIN, None).is_err());
        let mut changed = check.packet().clone();
        changed.reserve_audit.as_mut().unwrap().purpose = Purpose::Receive;
        assert!(phone_recover(
            &serde_json::to_string(&changed).unwrap(),
            &words,
            PIN,
            Some(serde_json::from_slice(&original).unwrap())
        )
        .is_err());
        let mut removed = check.packet().clone();
        removed.reserve_audit = None;
        assert!(phone_recover(
            &serde_json::to_string(&removed).unwrap(),
            &words,
            PIN,
            Some(serde_json::from_slice(&original).unwrap())
        )
        .is_err());
        let (_, psk) = channel::pairing_data(&source, false).unwrap();
        assert!(crate::usb_return::Session::new(&text).is_err());
        let usb = crate::usb_return::Session::new_authenticated(&text, Some(&psk)).unwrap();
        usb.request().verify_channel(&store).unwrap();
        let other = crate::usb_return::Session::new_authenticated(&text, Some(&[1; 32])).unwrap();
        assert!(other.request().verify_channel(&store).is_err());
        let (after, response) = phone_recover(&text, &words, PIN, Some(store)).unwrap();
        assert!(serde_json::to_vec(&after).unwrap() == *original);
        assert!(Reply::parse(&response).unwrap().factors.len() == 2);
        let sealed = crate::usb_return::seal(&usb.request().text().unwrap(), &response).unwrap();
        let answer = usb.open(&sealed).unwrap();
        let checked = check.finish(&answer).unwrap();
        let verifier = ed25519_dalek::SigningKey::from_bytes(&random_key());
        let bytes = std::fs::read(&path).unwrap();
        let challenge = Challenge::new(&batch, &bytes, 10).unwrap();
        #[cfg(all(unix, not(target_os = "android")))]
        {
            use crate::address_protection::registry;
            use ed25519_dalek::SigningKey;
            let source_phone: PhoneStore = serde_json::from_slice(&original).unwrap();
            let device = unwrap_factor(
                &decode(source_phone.offline_no_backup_root.as_ref().unwrap()).unwrap(),
                PIN,
            )
            .unwrap();
            let key = SigningKey::from_bytes(
                &channel::mac(
                    device.as_ref(),
                    b"WalletVault/ReserveSigningKey/1\0",
                    b"device",
                )
                .unwrap(),
            );
            let pin = hex::encode(key.verifying_key().to_bytes());
            registry::exercise(&batch, &bytes, &verifier, Some(pin.clone()), |q| {
                let job = serde_json::json!({"batch":batch,"challenge":q,"file":path,"expected_commitment":batch.commitment().unwrap(),"phone_key":pin,"recovery_key":hex::encode(verifier.verifying_key().to_bytes())});
                let receipt = crate::address_protection::verifier::exchange(
                    job,
                    &verifier,
                    PASSWORD,
                    &hex::encode(psk.as_slice()),
                    Some(&|text| {
                        let request = crate::usb_return::Request::parse(text).unwrap();
                        request.verify_channel(&source_phone).unwrap();
                        let (_, answer) = phone_recover(
                            &request.request,
                            &words,
                            PIN,
                            Some(serde_json::from_slice(&original).unwrap()),
                        )
                        .unwrap();
                        crate::usb_return::seal(text, &answer).unwrap()
                    }),
                );
                receipt
                    .verify(&verifier.verifying_key(), q, q.issued)
                    .unwrap();
                let mut changed = q.clone();
                changed.archive = digest(b"wrong");
                assert!(RecoverySession::start_registry_audit(
                    &path,
                    PASSWORD,
                    batch.clone(),
                    Some(changed)
                )
                .is_err());
                let audit = RecoverySession::start_registry_audit(
                    &path,
                    PASSWORD,
                    batch.clone(),
                    Some(q.clone()),
                )
                .unwrap();
                let text = serde_json::to_string(audit.packet()).unwrap();
                let usb = crate::usb_return::Session::new_authenticated(&text, Some(&psk)).unwrap();
                usb.request().verify_channel(&source_phone).unwrap();
                let (saved, raw) = phone_recover(
                    &text,
                    &words,
                    PIN,
                    Some(serde_json::from_slice(&original).unwrap()),
                )
                .unwrap();
                assert_eq!(
                    saved.reserve_confirmations.get(&batch.id),
                    Some(&batch.commitment().unwrap())
                );
                let sealed = crate::usb_return::seal(&usb.request().text().unwrap(), &raw).unwrap();
                audit.finish(&usb.open(&sealed).unwrap()).unwrap()
            });
        }
        let receipt = checked.attest(&challenge, &verifier).unwrap();
        receipt
            .verify(&verifier.verifying_key(), &challenge, 11)
            .unwrap();
        assert!(receipt
            .verify(&verifier.verifying_key(), &challenge, 610)
            .is_err());
        assert!(receipt
            .verify(&verifier.verifying_key(), &challenge, 9)
            .is_err());
        assert!(receipt
            .verify(
                &ed25519_dalek::SigningKey::from_bytes(&random_key()).verifying_key(),
                &challenge,
                11
            )
            .is_err());
        assert!(checked
            .attest(
                &Challenge::new(&batch, b"different archive", 10).unwrap(),
                &verifier
            )
            .is_err());
        let mut alt = batch.clone();
        alt.members.reverse();
        assert!(checked
            .attest(&Challenge::new(&alt, &bytes, 10).unwrap(), &verifier)
            .is_err());
        let mut reset = batch.clone();
        reset.generation = Uuid::new_v4();
        assert!(checked
            .attest(&Challenge::new(&reset, &bytes, 10).unwrap(), &verifier)
            .is_err());
        assert!(RecoverySession::start_audit(&path, PASSWORD, batch.clone())
            .unwrap()
            .finish(&answer)
            .is_err());
        let reply = std::cell::RefCell::new(None);
        let action = crate::service::Request::AuditBackup {
            reserve: None,
            root: source.clone(),
            input: path.clone(),
            vault_id: header.vault_id,
            password: PASSWORD.into(),
        };
        let report = crate::manual_service::execute_usb(
            action,
            &mut |event| {
                assert_eq!(event["purpose"], "audit_backup");
                assert_eq!(event["frames"], serde_json::json!([]));
                assert_eq!(event["qr_enrollment"], false);
                assert_eq!(event["file_comparison_required"], true);
                let request = event["request_file"].as_str().unwrap();
                let envelope = crate::usb_return::Request::parse(request).unwrap();
                envelope.verify_channel(&after).unwrap();
                let (_, body) = phone_recover(
                    &envelope.request,
                    &words,
                    PIN,
                    Some(serde_json::from_slice(&original).unwrap()),
                )
                .unwrap();
                assert_eq!(Reply::parse(&body).unwrap().factors.len(), 1);
                let encrypted = crate::usb_return::seal(request, &body).unwrap();
                reply.replace(Some(Zeroizing::new(
                    serde_json::json!({"response":encrypted,"file_compared":true}).to_string(),
                )));
            },
            &mut |_| reply.take().ok_or(Error::Authentication),
        )
        .unwrap();
        assert_eq!(
            report,
            serde_json::json!({"verified":1,"profile_changed":false,"allocation_authorized":false})
        );
        let mut ids = files.iter().collect::<Vec<_>>();
        ids.sort_by_key(|file| &file.header.metadata.records[0].label);
        let ids = ids.iter().map(|f| f.header.vault_id).collect::<Vec<_>>();
        let select = crate::address_protection::AuditSelection {
            qr: true,
            id: header.wallet_id,
            purpose: Purpose::Change,
            generation: batch.generation,
            members: ids.clone(),
        };
        let report = crate::manual_service::execute_usb(
            crate::service::Request::AuditBackup {
                root: source.clone(),
                input: path.clone(),
                vault_id: header.vault_id,
                password: PASSWORD.into(),
                reserve: Some(select),
            },
            &mut |event| {
                let request = event["request_file"].as_str().unwrap();
                assert_eq!(event["qr_enrollment"], true);
                assert_eq!(event["file_comparison_required"], true);
                assert_eq!(event["response_transport"], "encrypted_usb_file");
                let frames = event["frames"].as_array().unwrap();
                assert!(frames.len() > 1);
                let mut collector = crate::airgap::Collector::default();
                let mut assembled = None;
                for frame in frames.iter().rev() {
                    assert!(assembled.is_none());
                    assembled = collector.push(frame.as_str().unwrap()).unwrap();
                }
                assert_eq!(assembled.as_deref(), Some(request));
                let envelope = crate::usb_return::Request::parse(request).unwrap();
                envelope.verify_channel(&after).unwrap();
                let packet = RecoveryPacket::parse(&envelope.request).unwrap();
                assert!(packet.registry_challenge.is_none());
                let review = packet.reserve_audit.unwrap();
                assert_eq!(review.purpose, Purpose::Change);
                assert!(review
                    .members
                    .iter()
                    .map(|m| m.vault)
                    .eq(ids.iter().copied()));
                let (_, body) = phone_recover(
                    &envelope.request,
                    &words,
                    PIN,
                    Some(serde_json::from_slice(&original).unwrap()),
                )
                .unwrap();
                assert_eq!(Reply::parse(&body).unwrap().factors.len(), 3);
                let encrypted = crate::usb_return::seal(request, &body).unwrap();
                reply.replace(Some(Zeroizing::new(
                    serde_json::json!({"response":encrypted,"file_compared":true}).to_string(),
                )));
            },
            &mut |_| reply.take().ok_or(Error::Authentication),
        )
        .unwrap();
        assert_eq!(report["verified"], 3);
        assert_eq!(report["allocation_authorized"], false);
        assert_eq!(report["profile_changed"], false);
        assert_eq!(report["archive"], crate::format::digest(&bytes));
        let mut wrong = batch;
        wrong.members[0].revision += 1;
        let wrong = RecoverySession::start_audit(&path, PASSWORD, wrong).unwrap();
        assert!(phone_recover(
            &serde_json::to_string(wrong.packet()).unwrap(),
            &words,
            PIN,
            Some(after)
        )
        .is_err());
        assert!(pairing == std::fs::read(source.join("phone.pairing")).unwrap());
        assert_eq!(
            files.len(),
            Store::new(&source).unwrap().list().unwrap().len()
        );
    }

    #[cfg(feature = "monero-pc")]
    #[test]
    fn large_monero_and_provider_state_round_trip_from_memory_profile() {
        let (dir, _store, words, _) = fixture();
        let source = dir.path().join("source");
        let files = Store::new(&source).unwrap().list().unwrap();
        let watch = format!("monero/watch/{}.dpapi", files[0].header.vault_id);
        let mut profile = crate::profile_fs::Snapshot::default();
        for path in ["phone.pairing", "vault.credential", "manual.identity"] {
            if source.join(path).exists() {
                profile.files.insert(
                    path.into(),
                    encode(&std::fs::read(source.join(path)).unwrap()),
                );
            }
        }
        for f in files {
            let path = format!("vaults/{}.wvlt", f.header.vault_id);
            profile.files.insert(
                path.clone(),
                encode(&std::fs::read(source.join(path)).unwrap()),
            );
        }
        let providers = "desktop/providers.dpapi";
        let observations = "desktop/address-protection.dpapi";
        let metadata = br#"{"Version":1,"Enabled":true,"Keys":{}}"#;
        profile.files.insert(
            observations.into(),
            encode(&wv_platform::protect_local(metadata).unwrap()),
        );
        for (path, len) in [(watch.as_str(), 25 * 1024 * 1024), (providers, 75 * 1024)] {
            let bytes = serde_json::to_vec(&"a".repeat(len)).unwrap();
            profile.files.insert(
                path.into(),
                encode(&wv_platform::protect_local(&bytes).unwrap()),
            );
        }
        let ram = dir.path().join("ram");
        crate::profile_fs::activate(&ram, profile).unwrap();
        let backup = dir.path().join("large-profile.wvbackup");
        let result = create(&ram, &backup, PASSWORD);
        crate::profile_fs::clear();
        result.unwrap();
        assert!(backup.metadata().unwrap().len() > 32 * 1024 * 1024);
        inspect(&backup).unwrap();
        let target = dir.path().join("restored");
        let session = RecoverySession::start(&target, &backup, PASSWORD).unwrap();
        let (_, answer) = phone_recover(
            &serde_json::to_string(&session.packet).unwrap(),
            &words,
            PIN,
            None,
        )
        .unwrap();
        finish(session, &target, &answer, |_| Ok(TestGate::new())).unwrap();
        let restored = std::fs::read(target.join(observations)).unwrap();
        assert_eq!(
            serde_json::from_slice::<Value>(&wv_platform::unprotect_local(&restored).unwrap())
                .unwrap(),
            serde_json::from_slice::<Value>(metadata).unwrap()
        );
        for (path, len) in [(watch.as_str(), 25 * 1024 * 1024), (providers, 75 * 1024)] {
            let plain =
                wv_platform::unprotect_local(&std::fs::read(target.join(path)).unwrap()).unwrap();
            assert_eq!(
                serde_json::from_slice::<String>(&plain).unwrap(),
                "a".repeat(len)
            );
        }
        assert!(!target.join("full-restore.pending").exists());
    }
    #[test]
    fn tpm_full_archive_larger_than_encoded_field_limit_restores() {
        let (dir, _store, words, _backup) = fixture();
        let source = dir.path().join("source");
        let desktop = source.join("desktop/logs");
        std::fs::create_dir_all(&desktop).unwrap();
        std::fs::write(
            desktop.join("operations.jsonl"),
            serde_json::to_vec(&json!({"message":"x".repeat(900000)})).unwrap(),
        )
        .unwrap();
        let files = Store::new(&source).unwrap().list().unwrap();
        std::fs::create_dir_all(source.join("transactions")).unwrap();
        for _ in 0..1000 {
            let entry = crate::transfer_journal::Entry {
                id: Uuid::new_v4(),
                vault_id: files[0].header.vault_id,
                network: Network::Solana,
                txid: "a".repeat(512),
                state: "submitted".into(),
                created_unix: 1,
                amount: "0.01".into(),
                symbol: "SOL".into(),
                fiat: None,
                solana_receipt: None,
            };
            std::fs::write(
                source
                    .join("transactions")
                    .join(format!("{}.json", entry.id)),
                serde_json::to_vec(&entry).unwrap(),
            )
            .unwrap();
        }
        let backup = dir.path().join("large-full.wvbackup");
        create(&source, &backup, PASSWORD).unwrap();
        let archive = read(&backup).unwrap();
        assert!(archive.ciphertext.len() > MAX_DOCUMENT);
        assert!(inspect(&backup).is_ok());
        let target = dir.path().join("large-target");
        let session = RecoverySession::start(&target, &backup, PASSWORD).unwrap();
        let (_, answer) = phone_recover(
            &serde_json::to_string(&session.packet).unwrap(),
            &words,
            PIN,
            None,
        )
        .unwrap();
        let result = finish(session, &target, &answer, |_| Ok(TestGate::new())).unwrap();
        assert_eq!(result["restored"], 3);
        assert_eq!(crate::transfer_journal::list(&target).unwrap().len(), 1000);
        assert!(
            target
                .join("desktop/logs/operations.jsonl")
                .metadata()
                .unwrap()
                .len()
                > 900000
        );
    }
    #[test]
    fn one_usb_reply_restores_every_key_common_password_and_new_phone_pairing() {
        let (dir, _store, words, backup) = fixture();
        let target = dir.path().join("target");
        let session = RecoverySession::start(&target, &backup, PASSWORD).unwrap();
        assert!(session.requires_usb());
        let packet = serde_json::to_string(&session.packet).unwrap();
        assert!(packet.len() > 8192);
        let transport = crate::usb_return::Session::new(&packet).unwrap();
        let (mut phone, answer) = phone_recover(&packet, &words, PIN, None).unwrap();
        let file = crate::usb_return::seal(&transport.request().text().unwrap(), &answer).unwrap();
        let answer = transport.open(&file).unwrap();
        let mut fresh_gate = TestGate::new();
        // The wrapper is test-only; the application always supplies NativeGate.
        struct Borrowed<'a>(&'a mut TestGate);
        impl SealedKeyGate for Borrowed<'_> {
            fn seal(&mut self, k: &[u8; 32], a: &[u8; 8]) -> Result<Vec<u8>> {
                self.0.seal(k, a)
            }
            fn unseal(&mut self, b: &[u8], a: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
                self.0.unseal(b, a)
            }
        }
        let restored =
            finish(session, &target, &answer, |_| Ok(Borrowed(&mut fresh_gate))).unwrap();
        let book = crate::address_book::load(&target).unwrap();
        assert_eq!(book.entries.len(), 1);
        assert_eq!(book.entries[0].recipient.name, "TPM recovery contact");
        assert_eq!(restored["restored"], 3);
        let org = crate::organization::load(&target).unwrap();
        assert_eq!(org.entries.len(), 1);
        assert_eq!(
            org.entries.values().next().unwrap().label,
            "Recovered display name"
        );
        let lock =
            wv_platform::unprotect_local(&std::fs::read(target.join("app-lock.dpapi")).unwrap())
                .unwrap();
        assert_eq!(
            serde_json::from_slice::<Value>(&lock).unwrap()["minutes"],
            30
        );
        assert!(crate::tpm_profile::enabled(&target));
        assert!(!crate::profile_fs::exists(
            target.join("full-restore.pending")
        ));
        let original = Store::new(&dir.path().join("source"))
            .unwrap()
            .list()
            .unwrap();
        let master = crate::master::Master::load(&target, PASSWORD).unwrap();
        let (_, psk) = channel::pairing_data(&target, false).unwrap();
        let private = channel::identity(&target).unwrap();
        for f in Store::new(&target).unwrap().list().unwrap() {
            let old = original
                .iter()
                .find(|o| o.header.vault_id == f.header.vault_id)
                .unwrap();
            assert_eq!(f.header.factor_epoch, old.header.factor_epoch + 1);
            assert_ne!(f.ciphertext, old.ciphertext);
            let record = LabRecord::from_vault(&f).unwrap();
            assert_eq!(
                record.check_phone_binding(&target).unwrap_err().code(),
                "TPM_REBIND_REQUIRED"
            );
            let approval = crate::tpm_short::compact::DesktopSession::start(
                &record,
                crate::tpm_short::Action::Verify,
                &psk,
                channel::next_counter(&target).unwrap(),
                &private,
            )
            .unwrap();
            let accepted = crate::tpm_short::compact::PhoneApproval::open_from_store(
                &approval.request.text().unwrap(),
                &phone,
                PIN,
            )
            .unwrap();
            let (updated, code) = accepted.approve(phone).unwrap();
            phone = updated;
            assert_eq!(code.len(), 12);
            let inner = approval.finish(&mut fresh_gate, &record, &code).unwrap();
            let records = open_inner(&f, &inner, master.token()).unwrap();
            assert_eq!(records[0].address, old.header.metadata.records[0].address);
        }
        assert!(crate::master::Master::load(&target, "Wrong common password").is_err());
    }

    #[test]
    fn rebind_preserves_profile_identity_records_and_requires_the_recovery_proof() {
        let (dir, original_phone, words, _) = fixture();
        let root = dir.path().join("source");
        let store = Store::new(&root).unwrap();
        let original = store.list().unwrap();
        let pairing = std::fs::read(root.join("phone.pairing")).unwrap();
        assert!(RecoverySession::start_rebind(&root, "Wrong common password").is_err());
        let session = RecoverySession::start_rebind(&root, PASSWORD).unwrap();
        assert!(session.packet.rebind_records);
        let mut substituted = session.packet.clone();
        substituted.rebind_records = false;
        assert!(phone_recover(
            &serde_json::to_string(&substituted).unwrap(),
            &words,
            PIN,
            None
        )
        .is_err());
        let (mut phone, reply) = phone_recover(
            &serde_json::to_string(&session.packet).unwrap(),
            &words,
            PIN,
            None,
        )
        .unwrap();
        let mut gate = TestGate::new();
        struct TestGateRef<'a>(&'a mut TestGate);
        impl SealedKeyGate for TestGateRef<'_> {
            fn seal(&mut self, key: &[u8; 32], auth: &[u8; 8]) -> Result<Vec<u8>> {
                self.0.seal(key, auth)
            }
            fn unseal(&mut self, blob: &[u8], auth: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
                self.0.unseal(blob, auth)
            }
        }
        assert_eq!(
            finish(session, &root, &reply, |_| Ok(TestGateRef(&mut gate))).unwrap()
                ["records_rebound"],
            original.len()
        );
        assert_eq!(pairing, std::fs::read(root.join("phone.pairing")).unwrap());
        assert!(!root.join(REBIND_JOURNAL).exists());
        assert_eq!(
            original_phone.manual_desktops.len(),
            phone.manual_desktops.len()
        );
        let master = crate::master::Master::load(&root, PASSWORD).unwrap();
        let (_, psk) = channel::pairing_data(&root, false).unwrap();
        let identity = channel::identity(&root).unwrap();
        for before in original {
            let after = store.get(before.header.vault_id).unwrap();
            assert_eq!(after.header.vault_id, before.header.vault_id);
            assert_eq!(after.header.factor_epoch, before.header.factor_epoch + 1);
            let record = LabRecord::from_vault(&after).unwrap();
            let session = crate::tpm_short::compact::DesktopSession::start(
                &record,
                crate::tpm_short::Action::Verify,
                &psk,
                channel::next_counter(&root).unwrap(),
                &identity,
            )
            .unwrap();
            let approved = crate::tpm_short::compact::PhoneApproval::open_from_store(
                &session.request.text().unwrap(),
                &phone,
                PIN,
            )
            .unwrap();
            let (updated, code) = approved.approve(phone).unwrap();
            phone = updated;
            let inner = session.finish(&mut gate, &record, &code).unwrap();
            assert_eq!(
                open_inner(&after, &inner, master.token()).unwrap()[0].address,
                before.header.metadata.records[0].address
            );
        }
    }
    #[test]
    #[ignore = "developer-driven, synthetic SFTP recovery audit exchange"]
    fn recovery_audit_fixture_exchange() {
        let output = std::path::PathBuf::from(
            std::env::var("WV_RECOVERY_AUDIT_DIRECTORY").expect("owned audit directory"),
        );
        let step = std::env::var("WV_RECOVERY_AUDIT_STEP").expect("prepare or restore");
        std::fs::create_dir_all(&output).unwrap();
        if step == "prepare" {
            let (dir, _phone, words, backup) = fixture();
            let source = dir.path().join("source");
            let mut files = serde_json::Map::new();
            let mut pending = vec![source.clone()];
            while let Some(folder) = pending.pop() {
                for entry in std::fs::read_dir(folder).unwrap() {
                    let entry = entry.unwrap();
                    let path = entry.path();
                    if entry.file_type().unwrap().is_dir() {
                        pending.push(path);
                        continue;
                    }
                    if path.extension().is_some_and(|s| s == "lock") {
                        continue;
                    }
                    files.insert(
                        path.strip_prefix(&source)
                            .unwrap()
                            .to_string_lossy()
                            .replace('\\', "/"),
                        serde_json::Value::String(encode(&std::fs::read(path).unwrap())),
                    );
                }
            }
            let expected: Vec<_> = Store::new(&source)
                .unwrap()
                .list()
                .unwrap()
                .iter()
                .map(|file| file.header.metadata.records[0].address.clone())
                .collect();
            atomic_create(
                &output.join("source-profile.test.json"),
                &serde_json::to_vec(&serde_json::json!({"files":files})).unwrap(),
            )
            .unwrap();
            atomic_create(&output.join("recovery-input.test.json"), &serde_json::to_vec(&serde_json::json!({"synthetic_only":true,"password":PASSWORD,"pin":PIN,"phrase":words.as_str(),"addresses":expected})).unwrap()).unwrap();
            atomic_create(
                &output.join("reference-full.wvbackup"),
                &std::fs::read(backup).unwrap(),
            )
            .unwrap();
        } else if step == "restore" {
            let private =
                Zeroizing::new(std::fs::read(output.join("recovery-input.test.json")).unwrap());
            let input: serde_json::Value = serde_json::from_slice(&private).unwrap();
            assert_eq!(input["synthetic_only"], true);
            let target = tempfile::tempdir().unwrap();
            let root = target.path().join("replacement-pc");
            let session = RecoverySession::start(
                &root,
                &output.join("downloaded-full.wvbackup"),
                input["password"].as_str().unwrap(),
            )
            .unwrap();
            assert!(session.requires_usb());
            let packet = serde_json::to_string(&session.packet).unwrap();
            let (mut phone, reply) = phone_recover(
                &packet,
                input["phrase"].as_str().unwrap(),
                input["pin"].as_str().unwrap(),
                None,
            )
            .unwrap();
            let mut gate = TestGate::new();
            struct Gate<'a>(&'a mut TestGate);
            impl SealedKeyGate for Gate<'_> {
                fn seal(&mut self, k: &[u8; 32], a: &[u8; 8]) -> Result<Vec<u8>> {
                    self.0.seal(k, a)
                }
                fn unseal(&mut self, b: &[u8], a: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
                    self.0.unseal(b, a)
                }
            }
            let result = finish(session, &root, &reply, |_| Ok(Gate(&mut gate))).unwrap();
            let master =
                crate::master::Master::load(&root, input["password"].as_str().unwrap()).unwrap();
            let (_, channel) = channel::pairing_data(&root, false).unwrap();
            let pc = channel::identity(&root).unwrap();
            let mut actual = vec![];
            for file in Store::new(&root).unwrap().list().unwrap() {
                let record = LabRecord::from_vault(&file).unwrap();
                let request = crate::tpm_short::DesktopSession::start(
                    &record,
                    crate::tpm_short::Action::Verify,
                    &channel,
                    channel::next_counter(&root).unwrap(),
                    &pc,
                )
                .unwrap();
                let approved = crate::tpm_short::PhoneApproval::open_from_store(
                    &request.request.text().unwrap(),
                    &phone,
                    input["pin"].as_str().unwrap(),
                )
                .unwrap();
                let (updated, code) = approved
                    .approve(phone, input["pin"].as_str().unwrap())
                    .unwrap();
                phone = updated;
                let inner = request.finish(&mut gate, &record, &code).unwrap();
                let records = open_inner(&file, &inner, master.token()).unwrap();
                actual.push(records[0].address.clone());
            }
            actual.sort();
            let mut expected: Vec<String> =
                serde_json::from_value(input["addresses"].clone()).unwrap();
            expected.sort();
            assert_eq!(actual, expected);
            // Exercise the password-change approval on a restored TPM record as well
            // as the actual common credential rotation. No production gate is replaced.
            let file = Store::new(&root).unwrap().list().unwrap().remove(0);
            let record = LabRecord::from_vault(&file).unwrap();
            let request = crate::tpm_short::DesktopSession::start(
                &record,
                crate::tpm_short::Action::ChangePassword,
                &channel,
                channel::next_counter(&root).unwrap(),
                &pc,
            )
            .unwrap();
            let approval = crate::tpm_short::PhoneApproval::open_from_store(
                &request.request.text().unwrap(),
                &phone,
                input["pin"].as_str().unwrap(),
            )
            .unwrap();
            let (_updated, code) = approval
                .approve(phone, input["pin"].as_str().unwrap())
                .unwrap();
            let inner = request.finish(&mut gate, &record, &code).unwrap();
            assert!(open_inner(&file, &inner, master.token()).is_ok());
            let changed = "Synthetic restored profile changed PC password!";
            assert!(
                crate::master::change_password(&root, "Wrong original password", changed).is_err()
            );
            crate::master::change_password(&root, input["password"].as_str().unwrap(), changed)
                .unwrap();
            assert!(
                crate::master::Master::load(&root, input["password"].as_str().unwrap()).is_err()
            );
            let rotated = crate::master::Master::load(&root, changed).unwrap();
            assert_eq!(master.token(), rotated.token());
            assert!(open_inner(&file, &inner, rotated.token()).is_ok());
            let next_archive = output.join("after-password-change.wvbackup");
            create(&root, &next_archive, changed).unwrap();
            let target_after_change = tempfile::tempdir().unwrap();
            assert!(RecoverySession::start(
                target_after_change.path(),
                &next_archive,
                input["password"].as_str().unwrap()
            )
            .is_err());
            RecoverySession::start(target_after_change.path(), &next_archive, changed).unwrap();
            let old_target = tempfile::tempdir().unwrap();
            RecoverySession::start(
                old_target.path(),
                &output.join("downloaded-full.wvbackup"),
                input["password"].as_str().unwrap(),
            )
            .unwrap();
            std::fs::write(output.join("restored-result.json"),serde_json::to_vec_pretty(&serde_json::json!({"records_restored":result["restored"],"all_private_keys_opened_with_replacement_gate_and_phone":true,"address_book_restored":crate::address_book::load(&root).unwrap().entries.len()==1,"restored_tpm_password_change_phone_approval":true,"changed_password_opens_same_financial_data":true,"new_archive_requires_new_password_old_archive_keeps_old_password":true,"gate_model":"test-only SealedKeyGate, not physical Windows TPM","physical_phone":false,"funds_broadcast":false})).unwrap()).unwrap();
        } else {
            panic!("unknown audit step");
        }
    }
    #[test]
    fn wrong_phrase_pin_password_or_reply_never_commits_a_partial_profile() {
        let (dir, _store, words, backup) = fixture();
        let target = dir.path().join("target");
        assert!(RecoverySession::start(&target, &backup, "Wrong common password").is_err());
        let session = RecoverySession::start(&target, &backup, PASSWORD).unwrap();
        let packet = serde_json::to_string(&session.packet).unwrap();
        assert!(phone_recover(&packet, &words, "00000000", None).is_err());
        let wrong = bip39::Mnemonic::from_entropy(&[8; 32]).unwrap().to_string();
        assert!(phone_recover(&packet, &wrong, PIN, None).is_err());
        let (_, answer) = phone_recover(&packet, &words, PIN, None).unwrap();
        let mut changed: Value = serde_json::from_str(&answer).unwrap();
        changed["factors"].as_array_mut().unwrap().pop();
        assert!(finish(session, &target, &changed.to_string(), |_| Ok(
            TestGate::new()
        ))
        .is_err());
        assert!(Store::new(&target).unwrap().list().unwrap().is_empty());
        assert!(!crate::profile_fs::exists(target.join("phone.pairing")));
        assert!(!crate::profile_fs::exists(target.join("vault.credential")));
        let other = RecoverySession::start(&target, &backup, PASSWORD).unwrap();
        assert!(finish(other, &target, &answer, |_| Ok(TestGate::new())).is_err());
        let session = RecoverySession::start(&target, &backup, PASSWORD).unwrap();
        let packet = serde_json::to_string(&session.packet).unwrap();
        let (_, answer) = phone_recover(&packet, &words, PIN, None).unwrap();
        struct InterruptedGate {
            sealed: usize,
        }
        impl SealedKeyGate for InterruptedGate {
            fn seal(&mut self, _: &[u8; 32], _: &[u8; 8]) -> Result<Vec<u8>> {
                self.sealed += 1;
                if self.sealed == 2 {
                    Err(Error::Invalid("Synthetic TPM interrupted"))
                } else {
                    Ok(vec![1; 64])
                }
            }
            fn unseal(&mut self, _: &[u8], _: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
                unreachable!("Recovery re-seals; it never opens old TPM blobs")
            }
        }
        assert!(finish(session, &target, &answer, |_| Ok(InterruptedGate {
            sealed: 0
        }))
        .is_err());
        assert!(Store::new(&target).unwrap().list().unwrap().is_empty());
        assert!(!crate::profile_fs::exists(target.join("phone.pairing")));
        assert!(!crate::profile_fs::exists(target.join("vault.credential")));
    }
}
