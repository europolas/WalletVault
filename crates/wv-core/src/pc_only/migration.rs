use super::*;
use crate::{format::digest, full_backup::RecoverySession, storage::MAX_BACKUP};

const JOURNAL: &str = "pc-migration.pending";
const SCHEDULE: &str = "pc-mode-switch.json";
const DELAY: &str = "maximum-delay.dpapi";

const DELAY_CHANGE: &str = "maximum-delay-change.dpapi";

fn read_delay(root: &Path) -> Result<u8> {
    let path = root.join(DELAY);
    if !crate::profile_fs::exists(&path) {
        return Ok(0);
    }
    let bytes = wv_platform::unprotect_local(&bounded_read(&path, 8192)?)?;
    let (credential, days): (Uuid, u8) = serde_json::from_slice(&bytes)?;
    if credential != crate::master::Credential::read(root)?.id || days > 7 {
        return Err(Error::Authentication);
    }
    Ok(days)
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct DelayChange {
    credential: Uuid,
    days: u8,
    clock: clock::Clock,
    ready: u64,
}

fn stored_delay_change(root: &Path, days: u8) -> Result<Option<DelayChange>> {
    let path = root.join(DELAY_CHANGE);
    if !crate::profile_fs::exists(&path) {
        return Ok(None);
    }
    let bytes = wv_platform::unprotect_local(&bounded_read(&path, 8192)?)?;
    let change: DelayChange = serde_json::from_slice(&bytes)?;
    if change.credential != crate::master::Credential::read(root)?.id || change.days > 7 {
        return Err(Error::Authentication);
    }
    Ok((change.days < days).then_some(change))
}

fn pending_delay(root: &Path, days: u8) -> Result<Option<(DelayChange, u64)>> {
    let Some(mut change) = stored_delay_change(root, days)? else {
        return Ok(None);
    };
    let current = change.clock.read()?;
    Ok(Some((change, current)))
}

pub(crate) fn pending_delay_days(root: &Path, days: u8) -> Result<Option<u8>> {
    Ok(stored_delay_change(root, days)?.map(|change| change.days))
}

pub(crate) fn switch_status(root: &Path) -> Result<(Option<u64>, u8, Option<u64>)> {
    let days = read_delay(root)?;
    let path = root.join(SCHEDULE);
    if !crate::profile_fs::exists(&path) {
        return Ok((None, days, None));
    }
    let item: Scheduled = serde_json::from_slice(&bounded_read(&path, 8192)?)?;
    Ok((
        Some(item.ready),
        days,
        Some(item.ready.saturating_sub(now()?)),
    ))
}

fn save_delay(root: &Path, credential: Uuid, days: u8) -> Result<()> {
    let value = wv_platform::protect_local(&serde_json::to_vec(&(credential, days))?)?;
    atomic_replace(&root.join(DELAY), &value)
}

pub(super) fn set_delay(
    root: &Path,
    password: &str,
    master: &Master,
    days: u8,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    if days > 7 || enabled(root) {
        return Err(Error::Invalid(
            "Choose a Maximum protection delay from 1 to 7 days",
        ));
    }
    let current = read_delay(root)?;
    let pending = pending_delay(root, current)?;
    if current == days && pending.is_none() {
        return Ok(json!({"maximum_delay_days":days}));
    }
    let session = RecoverySession::start_rebind_for(root, password, "maximum_delay")?;
    let phone =
        crate::manual_service::read_tpm_recovery_reply(&session, "maximum_delay", event, read)?;
    session.validate_pc_mode(root, &phone)?;
    let path = root.join(DELAY_CHANGE);
    // Decreasing the delay takes effect only after the current protection has elapsed.
    if days < current {
        if let Some((change, time)) = pending {
            if change.days == days && time >= change.ready {
                save_delay(root, master.id, days)?;
                crate::profile_fs::remove_file(&path)?;
                return Ok(json!({"maximum_delay_days":days}));
            }
            if change.days == days {
                let ready = now()?.saturating_add(change.ready.saturating_sub(time));
                return Ok(json!({"maximum_delay_days":current,"change_at":ready}));
            }
        }
        let clock = clock::Clock::start()?;
        let ready = clock.current().saturating_add(u64::from(current) * WAIT);
        let change = DelayChange {
            credential: master.id,
            days,
            clock,
            ready,
        };
        let value = wv_platform::protect_local(&serde_json::to_vec(&change)?)?;
        atomic_replace(&path, &value)?;
        return Ok(json!({"maximum_delay_days":current,"change_at":ready}));
    }
    if crate::profile_fs::exists(&path) {
        crate::profile_fs::remove_file(&path)?;
    }
    save_delay(root, master.id, days)?;
    Ok(json!({"maximum_delay_days":days}))
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Change {
    original: String,
    replacement: VaultFile,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Journal {
    version: u8,
    credential: Uuid,
    changes: Vec<Change>,
    standard: Option<String>,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Scheduled {
    ready: u64,
    request: String,
    proof: String,
    method: String,
    policy: PaymentPolicy,
    #[serde(default)]
    clock: Option<clock::Clock>,
    #[serde(default)]
    clock_proof: String,
}

fn sign_clock(item: &Scheduled, master: &Master) -> Result<String> {
    let context = serde_json::to_vec(&(&item.request, &item.clock))?;
    Ok(hex::encode(
        &domain(master, b"WalletVault/PC/mode-switch-clock/v1\0", &context)?[..],
    ))
}
fn validate_legacy_checkpoint(item: &Scheduled, master: &Master) -> Result<()> {
    if item.clock.is_some() {
        let expected = sign_clock(item, master)?;
        if !bool::from(expected.as_bytes().ct_eq(item.clock_proof.as_bytes())) {
            return Err(Error::Authentication);
        }
    }
    Ok(())
}

fn check_switch_time(phone: Option<u64>, pc: u64, ready: u64) -> Result<u64> {
    let phone = phone.ok_or(Error::Invalid(
        "Update the WalletVault phone app to confirm a timed protection switch.",
    ))?;
    if phone.abs_diff(pc) > 120 || phone < ready {
        return Err(error("PC_CLOCK_CHANGED", "The PC and phone clocks do not agree that the scheduled wait has ended. Check automatic date and time on both devices, keep the same schedule, and try again."));
    }
    Ok(phone)
}

fn context(
    method: &str,
    policy: &PaymentPolicy,
    ready: u64,
    files: &[VaultFile],
) -> Result<Vec<u8>> {
    let identity: Vec<_> = files
        .iter()
        .map(|f| {
            (
                f.header.vault_id,
                f.header.revision,
                f.header.factor_epoch,
                &f.header.metadata,
            )
        })
        .collect();
    Ok(serde_json::to_vec(&(
        PROTOCOL, method, policy, ready, identity,
    ))?)
}

fn apply(root: &Path, journal: &Journal) -> Result<()> {
    if journal.version != 1
        || journal.changes.len() > crate::format::MAX_KEYS
        || journal.credential != crate::master::Credential::read(root)?.id
    {
        return Err(Error::Authentication);
    }
    let store = Store::read_only(root);
    let mut changes = Vec::new();
    let mut ids = std::collections::BTreeSet::new();
    for change in &journal.changes {
        let new = &change.replacement;
        let id = new.header.vault_id;
        if !ids.insert(id)
            || new.header.credential_id != Some(journal.credential)
            || new.header.version
                != if journal.standard.is_some() {
                    FILE_VERSION
                } else {
                    crate::tpm_short::FILE_VERSION
                }
        {
            return Err(Error::Authentication);
        }
        let bytes = serde_json::to_vec(new)?;
        let verified = VaultFile::parse(&bytes)?;
        let before = store.get(id)?;
        let old = serde_json::to_vec(&before)?;
        if old == bytes {
            continue;
        }
        let mut expected = before.header.clone();
        expected.version = verified.header.version;
        expected.nonce = verified.header.nonce;
        expected.factor_epoch = expected
            .factor_epoch
            .checked_add(1)
            .ok_or(Error::Authentication)?;
        if digest(&old) != change.original
            || serde_json::to_vec(&expected)? != serde_json::to_vec(&new.header)?
        {
            return Err(Error::Authentication);
        }
        changes.push((root.join("vaults").join(format!("{id}.wvlt")), bytes));
    }
    for (path, data) in changes {
        atomic_replace(&path, &data)?;
    }
    match &journal.standard {
        Some(state) => atomic_replace(&root.join(FILE), &decode(state)?)?,
        None if enabled(root) => crate::profile_fs::remove_file(root.join(FILE))?,
        None => (),
    }
    if journal.standard.is_some() {
        for setting in [DELAY, DELAY_CHANGE] {
            if crate::profile_fs::exists(root.join(setting)) {
                crate::profile_fs::remove_file(root.join(setting))?;
            }
        }
    }
    if crate::profile_fs::exists(root.join(SCHEDULE)) {
        crate::profile_fs::remove_file(root.join(SCHEDULE))?;
    }
    Ok(())
}
pub(crate) fn reconcile(root: &Path) -> Result<()> {
    let path = root.join(JOURNAL);
    if !crate::profile_fs::exists(&path) {
        return Ok(());
    }
    let plaintext = wv_platform::unprotect_local(&bounded_read(&path, MAX_BACKUP)?)?;
    let journal: Journal = serde_json::from_slice(&plaintext)?;
    apply(root, &journal)?;
    crate::profile_fs::remove_file(path)?;
    Ok(())
}
fn commit(
    root: &Path,
    changes: Vec<Change>,
    master: &Master,
    state: Option<Vec<u8>>,
) -> Result<()> {
    let journal = Journal {
        version: 1,
        credential: master.id,
        changes,
        standard: state.map(|value| encode(&value)),
    };
    if crate::profile_fs::is_memory(root) {
        return crate::profile_fs::restore_transaction(|| apply(root, &journal));
    }
    let plaintext = Zeroizing::new(serde_json::to_vec(&journal)?);
    let sealed = wv_platform::protect_local(&plaintext)?;
    if sealed.len() > MAX_BACKUP {
        return Err(Error::Authentication);
    }
    atomic_create(&root.join(JOURNAL), &sealed)?;
    reconcile(root)
}

fn changed(file: &VaultFile, replacement: VaultFile) -> Result<Change> {
    Ok(Change {
        original: digest(&serde_json::to_vec(file)?),
        replacement,
    })
}
fn update_header(file: &VaultFile) -> Result<OuterHeader> {
    let mut header = file.header.clone();
    header.factor_epoch = header
        .factor_epoch
        .checked_add(1)
        .ok_or(Error::Authentication)?;
    Ok(header)
}

pub(super) fn to_maximum(root: &Path, authorized: Approval, deadline: Instant) -> Result<Value> {
    let (pair, psk) = crate::manual_channel::pairing_data(root, false)?;
    let issuer = pair["desktop_public"]
        .as_str()
        .ok_or(Error::PhoneRequired)?;
    let recipient = crate::tpm_profile::recipient(root)?;
    let store = Store::new(root)?;
    let mut gate = NativeGate::bundled(authorized.master.id)?.with_master(&authorized.master)?;
    let mut changes = Vec::new();
    for file in store.list()? {
        limit(deadline)?;
        let inner = open_record(&file, &authorized.key)?;
        crate::crypto::with_inner_records_until(
            &file,
            &inner,
            authorized.master.token(),
            Some(deadline),
            |_| Ok(()),
        )?;
        let mut header = update_header(&file)?;
        header.version = crate::tpm_short::FILE_VERSION;
        let replacement = crate::tpm_short::LabRecord::create(
            &mut gate,
            header,
            &inner,
            issuer,
            &psk,
            recipient.clone(),
        )?
        .as_vault()?;
        changes.push(changed(&file, replacement)?);
    }
    limit(deadline)?;
    let count = changes.len();
    commit(root, changes, &authorized.master, None)?;
    Ok(json!({"mode":"maximum","converted":count}))
}

pub(super) fn to_standard(
    root: &Path,
    password: &str,
    master: Master,
    ProtectionChange {
        action,
        method,
        rules,
        ..
    }: ProtectionChange<'_>,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    deadline: Instant,
) -> Result<Value> {
    if enabled(root) {
        return Err(Error::Invalid("This profile is already in Standard mode"));
    }
    let files = Store::new(root)?.list()?;
    if files
        .iter()
        .any(|file| file.header.version != crate::tpm_short::FILE_VERSION)
    {
        return Err(Error::Invalid(
            "Mode conversion requires native TPM records.",
        ));
    }
    let path = root.join(SCHEDULE);
    if action == "scheduled_standard_status" {
        if !crate::profile_fs::exists(&path) {
            return Ok(json!({"scheduled":false}));
        }
        let item: Scheduled = serde_json::from_slice(&bounded_read(&path, 8192)?)?;
        let expected = domain(
            &master,
            b"WalletVault/PC/mode-switch/v1\0",
            item.request.as_bytes(),
        )?;
        if !bool::from(
            hex::encode(&expected[..])
                .as_bytes()
                .ct_eq(item.proof.as_bytes()),
        ) || digest(&context(&item.method, &item.policy, item.ready, &files)?) != item.request
        {
            return Err(Error::Authentication);
        }
        return Ok(
            json!({"scheduled":true,"ready_at":item.ready,"policy":item.policy,"method":item.method}),
        );
    }
    let scheduled = if action == "schedule_standard" {
        if crate::profile_fs::exists(&path) {
            return Err(Error::Invalid(
                "Cancel the existing mode switch before scheduling a new one",
            ));
        }
        None
    } else {
        Some(serde_json::from_slice::<Scheduled>(&bounded_read(
            &path, 8192,
        )?)?)
    };
    if action == "cancel_standard" {
        crate::profile_fs::remove_file(&path)?;
        return Ok(json!({"cancelled":true}));
    }
    let (method, policy) = if let Some(item) = &scheduled {
        (item.method.clone(), item.policy.clone())
    } else {
        (
            method.to_string(),
            rules.ok_or(Error::Invalid(
                "Choose daily limits for Standard protection",
            ))?,
        )
    };
    policy.validate()?;
    let days = if scheduled.is_none() {
        read_delay(root)?
    } else {
        0
    };
    let delay = u64::from(days) * WAIT;
    let schedule_proof = |ready| -> Result<_> {
        let request = digest(&context(&method, &policy, ready, &files)?);
        let proof = hex::encode(
            &domain(
                &master,
                b"WalletVault/PC/mode-switch/v1\0",
                request.as_bytes(),
            )?[..],
        );
        Ok((request, proof))
    };
    if let Some(item) = &scheduled {
        let (request, proof) = schedule_proof(item.ready)?;
        if request != item.request || !bool::from(proof.as_bytes().ct_eq(item.proof.as_bytes())) {
            return Err(Error::Invalid(
                "Wallets or Standard setup settings changed. Schedule the change again.",
            ));
        }
        validate_legacy_checkpoint(item, &master)?;
        let left = item.ready.saturating_sub(now()?);
        if left > 0 {
            return Ok(json!({"pending":true,"ready_at":item.ready,"remaining_seconds":left}));
        }
    }
    // Both phases require proof from the existing offline phone. Reuse its
    // existing whole-profile recovery proof for any number of TPM records.
    let session = RecoverySession::start_rebind_for(root, password, "switch_to_standard")?;
    let phone = crate::manual_service::read_tpm_recovery_reply(
        &session,
        "switch_to_standard",
        event,
        read,
    )?;
    session.remaining()?;
    if scheduled.is_none() && delay > 0 {
        let approved_at = check_switch_time(session.validate_pc_mode(root, &phone)?, now()?, 0)?;
        let ready = approved_at.saturating_add(delay);
        let (request, proof) = schedule_proof(ready)?;
        let item = Scheduled {
            ready,
            request,
            proof,
            method: method.clone(),
            policy,
            clock: None,
            clock_proof: String::new(),
        };
        atomic_create(&path, &serde_json::to_vec(&item)?)?;
        return Ok(
            json!({"pending":true,"ready_at":ready,"remaining_seconds":delay,"created":true}),
        );
    }
    if let Some(item) = &scheduled {
        check_switch_time(session.validate_pc_mode(root, &phone)?, now()?, item.ready)?;
    }

    NativeGate::preflight()?;
    let key = random_key();
    let sealed = NativeGate::bundled(master.id)?
        .with_master(&master)?
        .seal(&key, &gate_auth(&master)?)?;
    let mut state = State {
        version: 1,
        gate: encode(&sealed),
        recovery_wrap: None,
        failures: 0,
        next_attempt: 0,
        disable_at: None,
        clock: Some(clock::Clock::start()?),
        factors: Factors::default(),
        payments: payment::Rules::new(policy)?,
    };
    add_factor(&mut state, &master, &method, event, read, deadline)?;
    issue_recovery_codes(&mut state, &master, &key, event, read, deadline)?;
    let changes = session.map_pc_mode(root, &phone, |file, inner| {
        crate::crypto::with_inner_records_until(
            file,
            inner,
            master.token(),
            Some(deadline),
            |_| Ok(()),
        )?;
        changed(file, seal_record(update_header(file)?, inner, &key)?)
    })?;
    let count = changes.len();
    commit(
        root,
        changes,
        &master,
        Some(state.protected_bytes(&master)?),
    )?;
    Ok(json!({"mode":"standard","converted":count}))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        crypto::make_inner_for_header,
        format::{Asset, Metadata, Network, PublicRecord, SecretRecord},
    };
    struct MemoryGate(Zeroizing<[u8; 32]>);
    impl SealedKeyGate for MemoryGate {
        fn seal(&mut self, secret: &[u8; 32], auth: &[u8; 8]) -> Result<Vec<u8>> {
            let nonce: [u8; 24] = random_key()[..24].try_into().unwrap();
            Ok([nonce.to_vec(), encrypt(&self.0, &nonce, secret, auth)?].concat())
        }
        fn unseal(&mut self, _: &[u8], _: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
            Err(Error::Authentication)
        }
    }

    #[test]
    fn scheduled_date_is_independent_of_the_protected_countdown() {
        let dir = tempfile::tempdir().unwrap();
        let ready = now().unwrap() + 1200;
        let item = json!({
            "ready": ready, "request": "", "proof": "", "method": "totp",
            "policy": {"limits": {}, "trusted_only": false, "wait_seconds": 0},
            "clock": {"logical": ready - 600, "wall": 100, "boot": vec![91; 16], "uptime": 20}
        });
        atomic_replace(
            &dir.path().join(SCHEDULE),
            &serde_json::to_vec(&item).unwrap(),
        )
        .unwrap();
        let (deadline, delay, remaining) = switch_status(dir.path()).unwrap();
        assert_eq!((deadline, delay), (Some(ready), 0));
        assert!(remaining.is_some_and(|value| (1195..=1200).contains(&value)));
        let mut expired = item;
        expired["ready"] = json!(now().unwrap() - 1);
        atomic_replace(
            &dir.path().join(SCHEDULE),
            &serde_json::to_vec(&expired).unwrap(),
        )
        .unwrap();
        for _ in 0..4 {
            assert_eq!(switch_status(dir.path()).unwrap().2, Some(0));
        }
        assert_eq!(
            serde_json::from_slice::<Value>(
                &bounded_read(&dir.path().join(SCHEDULE), 8192).unwrap()
            )
            .unwrap(),
            expired
        );
    }

    #[test]
    fn timed_switch_requires_a_fresh_matching_phone_clock() {
        assert_eq!(
            check_switch_time(Some(10_000), 10_005, 10_000).unwrap(),
            10_000
        );
        assert!(check_switch_time(Some(9_999), 10_005, 10_000).is_err());
        assert!(check_switch_time(Some(10_000), 99_999, 10_000).is_err());
        assert!(check_switch_time(None, 10_005, 10_000).is_err());
    }

    #[test]
    fn conversion_keeps_wallet_identity_and_replays_journal_safely() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        let master = Master::create(root, "Public synthetic migration fixture").unwrap();
        let private_key = bs58::encode([19; 32]).into_string();
        let address = crate::addresses::derive_address(&Network::Solana, &private_key).unwrap();
        let record = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "Synthetic record".into(),
            address,
            asset: Asset {
                network: Network::Solana,
                symbol: "SOL".into(),
                contract: None,
                decimals: 9,
            },
            private_key,
        };
        let header = OuterHeader {
            magic: "WalletVault".into(),
            version: crate::tpm_short::FILE_VERSION,
            vault_id: Uuid::new_v4(),
            credential_id: Some(master.id),
            wallet_id: Uuid::new_v4(),
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: encode(&[1; 24]),
            metadata: Metadata {
                name: "Synthetic".into(),
                records: vec![PublicRecord::from(&record)],
            },
            phone_only: false,
        };
        let inner = make_inner_for_header(&header, &[record], master.token()).unwrap();
        let pin = "12345678";
        let mut phone = crate::phone::initialize(pin).unwrap();
        phone.manual_root = Some(encode(&crate::crypto::wrap_factor(&[4; 32], pin).unwrap()));
        let receiver = crate::tpm_short::provision(&phone, pin).unwrap();
        let mut gate = MemoryGate(random_key());
        let old = crate::tpm_short::LabRecord::create(
            &mut gate,
            header,
            &inner,
            &hex::encode([1; 32]),
            &[2; 32],
            receiver.clone(),
        )
        .unwrap()
        .as_vault()
        .unwrap();
        let store = Store::new(root).unwrap();
        store.insert(&old).unwrap();
        let key = random_key();
        let new = seal_record(update_header(&old).unwrap(), &inner, &key).unwrap();
        let id = new.header.vault_id;
        let mut journal = Journal {
            version: 1,
            credential: master.id,
            changes: vec![changed(&old, new.clone()).unwrap()],
            standard: Some(encode(b"mode fixture")),
        };
        journal.changes[0].original = "wrong".into();
        assert!(apply(root, &journal).is_err());
        assert_eq!(store.get(id).unwrap().header.version, 4);
        journal.changes[0].original = digest(&serde_json::to_vec(&old).unwrap());
        apply(root, &journal).unwrap();
        apply(root, &journal).unwrap();
        let reopened = store.get(id).unwrap();
        assert_eq!(old.header.metadata, reopened.header.metadata);
        assert_eq!(*open_record(&reopened, &key).unwrap(), *inner);
        let mut header = update_header(&reopened).unwrap();
        header.version = crate::tpm_short::FILE_VERSION;
        let restored = crate::tpm_short::LabRecord::create(
            &mut gate,
            header,
            &inner,
            &hex::encode([1; 32]),
            &[2; 32],
            receiver,
        )
        .unwrap()
        .as_vault()
        .unwrap();
        let journal = Journal {
            version: 1,
            credential: master.id,
            changes: vec![changed(&reopened, restored).unwrap()],
            standard: None,
        };
        apply(root, &journal).unwrap();
        assert!(!enabled(root));
        assert_eq!(store.get(id).unwrap().header.factor_epoch, 3);
        assert_eq!(store.get(id).unwrap().header.metadata, old.header.metadata);
    }
}
