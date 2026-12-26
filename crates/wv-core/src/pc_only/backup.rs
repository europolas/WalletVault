use super::*;
use crate::{
    format::digest,
    full_backup::{self, MAX_FULL_ARCHIVE},
};

const MAGIC: &str = "WalletVaultStandardBackup";
const RECOVERY_DOMAIN: &[u8] = b"WalletVault/PC/portable-recovery/v1\0";

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub(super) struct RecoveryKey {
    id: String,
    salt: String,
    nonce: String,
    wrapped: String,
}
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Archive {
    magic: String,
    version: u8,
    id: Uuid,
    credential: crate::master::Credential,
    recovery: Vec<RecoveryKey>,
    nonce: String,
    ciphertext: String,
    integrity: String,
}
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Payload {
    snapshot: full_backup::Snapshot,
    policy: PaymentPolicy,
}

fn recovery_material(master: &Master, code: &str, salt: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    let value = domain(master, RECOVERY_DOMAIN, code.as_bytes())?;
    crate::crypto::derive(&value[..], salt)
}
pub(super) fn wrap_recovery(
    master: &Master,
    code: &str,
    record_key: &[u8; 32],
) -> Result<RecoveryKey> {
    let salt = random_key();
    let nonce = random_key();
    let nonce: [u8; 24] = nonce[..24].try_into().map_err(|_| Error::Authentication)?;
    let key = recovery_material(master, code, &salt[..16])?;
    let id = recovery_digest(master, code)?;
    let aad = serde_json::to_vec(&(MAGIC, master.id, &id))?;
    Ok(RecoveryKey {
        id,
        salt: encode(&salt[..16]),
        nonce: encode(&nonce),
        wrapped: encode(&encrypt(&key, &nonce, record_key, &aad)?),
    })
}
impl RecoveryKey {
    pub(super) fn open(&self, master: &Master, code: &str) -> Result<Zeroizing<[u8; 32]>> {
        let nonce = decode(&self.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let key = recovery_material(master, code, &decode(&self.salt)?)?;
        let aad = serde_json::to_vec(&(MAGIC, master.id, &self.id))?;
        let secret = decrypt(&key, &nonce, &decode(&self.wrapped)?, &aad)?;
        Ok(Zeroizing::new(
            secret
                .as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
}
impl Archive {
    fn aad(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            &self.magic,
            self.version,
            self.id,
            &self.credential,
            &self.recovery,
            &self.nonce,
        ))?)
    }
    fn integrity(&self, master: &Master) -> Result<String> {
        let proof = serde_json::to_vec(&(self.aad()?, digest(self.ciphertext.as_bytes())))?;
        Ok(hex::encode(
            &domain(master, b"WalletVault/PC/archive-integrity/v1\0", &proof)?[..],
        ))
    }
    fn validate(&self) -> Result<()> {
        self.credential.validate()?;
        if self.magic != MAGIC
            || self.version != 1
            || self.recovery.is_empty()
            || self.recovery.len() > RECOVERY_COUNT
            || self.recovery.iter().any(|entry| {
                entry.id.len() != 64
                    || decode(&entry.salt).map_or(true, |v| v.len() != 16)
                    || decode(&entry.nonce).map_or(true, |v| v.len() != 24)
                    || decode(&entry.wrapped).map_or(true, |v| v.len() != 48)
            })
            || decode(&self.nonce)?.len() != 24
            || self.ciphertext.len() > MAX_FULL_ARCHIVE
            || self.integrity.len() != 64
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}
fn read_archive(input: &Path) -> Result<Archive> {
    let bytes = bounded_read(input, MAX_FULL_ARCHIVE)?;
    let archive: Archive = serde_json::from_slice(&bytes)?;
    archive.validate()?;
    Ok(archive)
}
pub(crate) fn is_backup(input: &Path) -> Result<bool> {
    let bytes = bounded_read(input, MAX_FULL_ARCHIVE)?;
    const PREFIX: &[u8] = b"{\"magic\":\"WalletVaultStandardBackup\",";
    Ok(bytes.starts_with(PREFIX))
}
pub(crate) fn check_backup(input: &Path) -> Result<Value> {
    let archive = read_archive(input)?;
    Ok(
        json!({"structurally_valid":true,"full_walletvault":true,"decryption_verified":false,
        "backup_id":archive.id,"tpm_required":true,"usb_restore_required":false,"standard":true}),
    )
}

pub(crate) fn create_backup(
    root: &Path,
    output: &Path,
    password: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let master = Master::load(root, password)?;
    let deadline = Instant::now() + Duration::from_secs(600);
    let factor = authorize(
        root,
        master,
        ApprovalRequest {
            operation: "backup",
            summary: json!({}),
            bound: &[],
        },
        event,
        read,
        deadline,
    )?;
    let state = State::load(root, &factor.master)?;
    let recovery: Vec<RecoveryKey> = serde_json::from_str(
        state
            .recovery_wrap
            .as_deref()
            .ok_or(Error::Authentication)?,
    )?;
    if recovery.is_empty() {
        return Err(Error::Invalid(
            "Generate new recovery codes before creating a portable Standard backup",
        ));
    }
    let (snapshot, skipped) = full_backup::snapshot(root, "standard")?;
    snapshot.validate("standard")?;
    let count = snapshot.files.len();
    let bytes = encode_archive(
        snapshot,
        recovery,
        state.payments.policy().clone(),
        &factor.master,
        &factor.key,
    )?;
    limit(deadline)?;
    atomic_create(output, &bytes)?;
    if bounded_read(output, MAX_FULL_ARCHIVE)? != bytes {
        return Err(Error::Authentication);
    }
    Ok(
        json!({"backed_up":count,"full_walletvault":true,"double_encrypted":true,
        "standard":true,"skipped_audit_line":skipped}),
    )
}
fn encode_archive(
    snapshot: full_backup::Snapshot,
    recovery: Vec<RecoveryKey>,
    policy: PaymentPolicy,
    master: &Master,
    record_key: &[u8; 32],
) -> Result<Vec<u8>> {
    let mut archive = Archive {
        magic: MAGIC.into(),
        version: 1,
        id: Uuid::new_v4(),
        credential: snapshot.credential.clone(),
        recovery,
        nonce: encode(&random_key()[..24]),
        ciphertext: String::new(),
        integrity: String::new(),
    };
    let payload = Payload { snapshot, policy };
    let plain = Zeroizing::new(serde_json::to_vec(&payload)?);
    let nonce = decode(&archive.nonce)?
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let key = archive_key(master, record_key, archive.id)?;
    archive.ciphertext = encode(&encrypt(&key, &nonce, &plain, &archive.aad()?)?);
    archive.integrity = archive.integrity(master)?;
    archive.validate()?;
    let bytes = serde_json::to_vec(&archive)?;
    if bytes.len() > MAX_FULL_ARCHIVE {
        return Err(Error::Invalid("Full backup size limit exceeded"));
    }
    Ok(bytes)
}
fn archive_key(master: &Master, record_key: &[u8; 32], id: Uuid) -> Result<Zeroizing<[u8; 32]>> {
    crate::manual_channel::mac(
        record_key,
        b"WalletVault/PC/archive-key/v1\0",
        &domain(master, b"WalletVault/PC/archive-secret/v1\0", id.as_bytes())?[..],
    )
}
fn open_payload(
    archive: &Archive,
    master: &Master,
    code: &str,
) -> Result<(Payload, Zeroizing<[u8; 32]>)> {
    let verifier = recovery_digest(master, code)?;
    let recovery = archive
        .recovery
        .iter()
        .find(|value| bool::from(value.id.as_bytes().ct_eq(verifier.as_bytes())))
        .ok_or_else(|| {
            error(
                "PC_FACTOR_REJECTED",
                "That recovery code does not match this backup",
            )
        })?;
    let old_key = recovery.open(master, code)?;
    let key = archive_key(master, &old_key, archive.id)?;
    let nonce = decode(&archive.nonce)?
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let ciphertext = base64::engine::general_purpose::STANDARD
        .decode(&archive.ciphertext)
        .map_err(|_| Error::Authentication)?;
    let plain = decrypt(&key, &nonce, &ciphertext, &archive.aad()?)?;
    let payload: Payload = serde_json::from_slice(&plain)?;
    payload.snapshot.validate("standard")?;
    if serde_json::to_vec(&payload.snapshot.credential)? != serde_json::to_vec(&archive.credential)?
    {
        return Err(Error::Authentication);
    }
    Ok((payload, old_key))
}

// Independent, read-only archive verification. An archive cannot grant itself
// a reserve role, and auditing never rotates or consumes a recovery factor.
pub(crate) fn audit_members(
    input: &Path,
    password: &str,
    code: &str,
    batch: &crate::address_protection::Batch,
) -> Result<String> {
    if batch.mode != crate::address_protection::Mode::Standard {
        return Err(Error::Authentication);
    }
    let deadline = Instant::now() + Duration::from_secs(600);
    let bytes = bounded_read(input, MAX_FULL_ARCHIVE)?;
    let archive: Archive = serde_json::from_slice(&bytes)?;
    archive.validate()?;
    let master = archive.credential.unlock(password)?;
    if !bool::from(
        archive
            .integrity(&master)?
            .as_bytes()
            .ct_eq(archive.integrity.as_bytes()),
    ) {
        return Err(Error::Authentication);
    }
    let (payload, old_key) = open_payload(&archive, &master, code)?;
    payload.policy.validate()?;
    batch.check_snapshot(&payload.snapshot, &master, deadline, |file| {
        open_record(file, &old_key)
    })?;
    Ok(digest(&bytes))
}

pub(crate) fn restore_backup(
    root: &Path,
    input: &Path,
    password: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    if enabled(root)
        || crate::profile_fs::exists(root.join("vault.credential"))
        || crate::manual_channel::is_paired(root)
        || !Store::new(root)?.list()?.is_empty()
    {
        return Err(Error::Invalid("Restore requires an empty, unpaired WalletVault profile. Existing wallet data will not be overwritten."));
    }
    let archive = read_archive(input)?;
    let master = archive.credential.unlock(password)?;
    if !bool::from(
        archive
            .integrity(&master)?
            .as_bytes()
            .ct_eq(archive.integrity.as_bytes()),
    ) {
        return Err(Error::Invalid("Backup file is damaged"));
    }
    NativeGate::preflight()?;
    let deadline = Instant::now() + Duration::from_secs(600);
    event(
        json!({"event":"secret_required","field":"pc_backup_recovery","remaining_ms":limit(deadline)?.as_millis()}),
    );
    let reply: OtpReply = serde_json::from_str(&read(limit(deadline)?)?)?;
    let code = Zeroizing::new(
        reply
            .code
            .chars()
            .filter(|c| *c != '-' && *c != ' ')
            .collect::<String>()
            .to_ascii_uppercase(),
    );
    let (mut payload, old_key) = open_payload(&archive, &master, &code)?;
    let record_key = random_key();
    let blob = NativeGate::bundled(master.id)?
        .with_master(&master)?
        .seal(&record_key, &gate_auth(&master)?)?;
    let mut state = State {
        version: 1,
        gate: encode(&blob),
        recovery_wrap: None,
        failures: 0,
        next_attempt: 0,
        disable_at: None,
        clock: Some(clock::Clock::start()?),
        factors: Factors::default(),
        payments: payment::Rules::new(payload.policy)?,
    };
    // Setup uses the same event forms as a fresh Standard profile.
    event(
        json!({"event":"secret_required","field":"pc_restore_method","remaining_ms":limit(deadline)?.as_millis()}),
    );
    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Method {
        method: String,
    }
    let selected: Method = serde_json::from_str(&read(limit(deadline)?)?)?;
    add_factor(&mut state, &master, &selected.method, event, read, deadline)?;
    issue_recovery_codes(&mut state, &master, &record_key, event, read, deadline)?;
    for file in &mut payload.snapshot.files {
        limit(deadline)?;
        let inner = open_record(file, &old_key)?;
        crate::crypto::with_inner_records_until(
            file,
            &inner,
            master.token(),
            Some(deadline),
            |_| Ok(()),
        )?;
        *file = seal_record(file.header.clone(), &inner, &record_key)?;
    }
    limit(deadline)?;
    let count = payload.snapshot.files.len();
    full_backup::commit(
        root,
        &payload.snapshot,
        &json!({"protection_mode":"standard","state":encode(&state.protected_bytes(&master)?)}),
    )?;
    Ok(json!({"restored":count,"full_walletvault":true,"standard":true,"paired":false}))
}

#[test]
fn reserve_audit_standard_checks_bytes_keys_and_original_code_without_consumption() {
    use crate::{address_protection::Purpose, format::Network};
    reserve_roundtrip(Network::Bitcoin, Purpose::Receive);
}
#[test]
fn transfer_and_change_batches_require_matching_keys_and_recovery() {
    use crate::{address_protection::Purpose, format::Network};
    reserve_roundtrip(Network::Bitcoin, Purpose::Change);
    for network in [
        Network::Bitcoin,
        Network::Ethereum,
        Network::Base,
        Network::Arbitrum,
        Network::Tron,
    ] {
        reserve_roundtrip(network, Purpose::Transfer);
    }
}
#[cfg(test)]
fn reserve_roundtrip(network: crate::format::Network, purpose: crate::address_protection::Purpose) {
    use crate::{
        address_protection::{Challenge, CheckedBatch, Member, Mode, Purpose},
        format::{Metadata, Network, PublicRecord, SecretRecord},
    };
    let dir = tempfile::tempdir().unwrap();
    let root = dir.path();
    let password = "Synthetic portable archive test";
    let master = Master::create(root, password).unwrap();
    let record_key = random_key();
    let wallet = Uuid::new_v4();
    let mut members = vec![];
    let prepared = crate::address_protection::prepare::Preparation {
        id: Uuid::new_v4(),
        profile: master.id,
        wallet,
        generation: Uuid::new_v4(),
        name: "Synthetic".into(),
        network: network.clone(),
        purpose,
        count: 2,
        mode: Mode::Standard,
        phone: None,
    };
    let marker = root.join(crate::pc_only::FILE);
    std::fs::write(&marker, b"synthetic Standard fixture").unwrap();
    Store::new(root).unwrap();
    let mut legacy = serde_json::to_value(&prepared).unwrap();
    legacy.as_object_mut().unwrap().remove("network");
    let old: crate::address_protection::prepare::Preparation =
        serde_json::from_value(legacy).unwrap();
    assert_eq!(old.network, Network::Bitcoin);
    let mut invalid = prepared.clone();
    invalid.network = Network::Tron;
    invalid.purpose = Purpose::Receive;
    assert!(invalid.progress(root).is_err());
    for i in 0..2 {
        assert_eq!(prepared.progress(root).unwrap().len(), i);
        assert!(prepared.completed(root).is_err());
        assert!(prepared
            .next(root, usize::MAX, 0, Zeroizing::new(password.into()))
            .is_err());
        let crate::service::Request::CreateOffline { label, asset, .. } = prepared
            .next(root, 0, 0, Zeroizing::new(password.into()))
            .unwrap()
        else {
            panic!()
        };
        let check_label = |text: &str| {
            crate::address_protection::prepare::preflight(
                root,
                text,
                wallet,
                "Synthetic",
                &asset,
                true,
                1,
            )
        };
        check_label(&label).unwrap();
        assert!(check_label(&label.replace("/2", "/11")).is_err());
        assert!(
            check_label(&label.replace(&format!("#{}", i + 1), &format!("#{}", 2 - i))).is_err()
        );
        assert_eq!(asset.network, network);
        let private = crate::phone::generate_private_key(&network).unwrap();
        let record = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label,
            address: crate::addresses::derive_address(&network, &private).unwrap(),
            private_key: private.to_string(),
            asset,
        };
        let header = OuterHeader {
            magic: "WalletVault".into(),
            version: FILE_VERSION,
            vault_id: Uuid::new_v4(),
            credential_id: Some(master.id),
            wallet_id: wallet,
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: encode(&random_key()[..24]),
            phone_only: false,
            metadata: Metadata {
                name: "Synthetic".into(),
                records: vec![PublicRecord::from(&record)],
            },
        };
        if purpose == Purpose::Transfer && network != Network::Bitcoin {
            let catalog: Vec<crate::format::Asset> =
                serde_json::from_str(include_str!("../../../../apps/windows/TokenAssets.json"))
                    .unwrap();
            for asset in catalog
                .into_iter()
                .filter(|a| a.network == network && a.contract.is_some())
            {
                let mut other = record.clone();
                other.id = Uuid::new_v4().to_string();
                other.label = format!("Transfer asset {} {}", header.vault_id, asset.symbol);
                other.asset = asset;
                let mut h = header.clone();
                h.vault_id = Uuid::new_v4();
                h.nonce = encode(&random_key()[..24]);
                h.metadata.records = vec![PublicRecord::from(&other)];
                let inner =
                    crate::crypto::make_inner_for_header(&h, &[other], master.token()).unwrap();
                Store::new(root)
                    .unwrap()
                    .insert(&seal_record(h, &inner, &record_key).unwrap())
                    .unwrap();
            }
        }
        let inner =
            crate::crypto::make_inner_for_header(&header, &[record], master.token()).unwrap();
        members.push(Member::from_header(&header, &network).unwrap());
        Store::new(root)
            .unwrap()
            .insert(&seal_record(header, &inner, &record_key).unwrap())
            .unwrap();
    }
    let batch = prepared.completed(root).unwrap();
    assert!(batch.members == members);
    if network != Network::Bitcoin {
        let mut files = Store::read_only(root).list().unwrap();
        let other = files
            .iter_mut()
            .find(|f| f.header.metadata.records[0].asset.contract.is_some())
            .unwrap();
        other.header.metadata.records[0].label = "unrelated duplicate".into();
        assert!(batch
            .matches_headers(files.iter().map(|f| &f.header))
            .is_err());
    }
    assert!(prepared
        .next(root, 0, 0, Zeroizing::new(password.into()))
        .is_err());
    std::fs::remove_file(marker).unwrap();
    let code = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    let (snap, _) = full_backup::snapshot(root, "standard").unwrap();
    snap.validate("standard").unwrap();
    let policy = PaymentPolicy {
        limits: Default::default(),
        trusted_only: true,
        wait_seconds: 0,
    };
    let bytes = encode_archive(
        snap,
        vec![wrap_recovery(&master, code, &record_key).unwrap()],
        policy,
        &master,
        &record_key,
    )
    .unwrap();
    let path = root.join("synthetic.wvbackup");
    atomic_create(&path, &bytes).unwrap();

    let check = CheckedBatch::standard(&path, password, code, batch.clone()).unwrap();
    // A mode marker selects Standard. No system gate is created or opened in this rehearsal.
    let marker = root.join(crate::pc_only::FILE);
    std::fs::write(&marker, b"synthetic Standard fixture").unwrap();
    {
        let action = crate::service::Request::AuditBackup {
            reserve: None,
            root: root.into(),
            input: path.clone(),
            vault_id: batch.members[0].vault,
            password: password.into(),
        };
        let report = crate::manual_service::execute_usb(
            action,
            &mut |event| {
                assert_eq!(event["field"], "pc_backup_recovery");
                assert_eq!(event["purpose"], "audit_backup");
            },
            &mut |_| Ok(Zeroizing::new(serde_json::json!({"code":code}).to_string())),
        )
        .unwrap();
        assert_eq!(
            report,
            serde_json::json!({"verified":1,"profile_changed":false,"allocation_authorized":false})
        );
        assert_eq!(
            std::fs::read(&marker).unwrap(),
            b"synthetic Standard fixture"
        );
    }
    {
        let members = batch.members.iter().map(|m| m.vault).collect::<Vec<_>>();
        let run = |ids: Vec<Uuid>, use_for: Purpose| {
            crate::manual_service::execute_usb(
                crate::service::Request::AuditBackup {
                    root: root.into(),
                    input: path.clone(),
                    vault_id: members[0],
                    password: password.into(),
                    reserve: Some(crate::address_protection::AuditSelection {
                        qr: false,
                        id: batch.id,
                        purpose: use_for,
                        generation: batch.generation,
                        members: ids,
                    }),
                },
                &mut |_| {},
                &mut |_| Ok(Zeroizing::new(serde_json::json!({"code":code}).to_string())),
            )
        };
        let report = run(members.clone(), purpose).unwrap();
        assert_eq!(report["verified"], 2);
        assert_eq!(report["profile_changed"], false);
        assert_eq!(report["allocation_authorized"], false);
        assert_eq!(report["commitment"], batch.commitment().unwrap());
        assert_eq!(report["archive"], crate::format::digest(&bytes));
        assert_eq!(report["batch"], serde_json::to_value(&batch).unwrap());
        for invalid in [
            vec![],
            vec![members[0]],
            vec![members[1], members[0]],
            vec![members[0]; 2],
            vec![members[0], Uuid::new_v4()],
        ] {
            assert!(run(invalid, purpose).is_err());
        }
        assert!(run(members.clone(), Purpose::Audit).is_err());
    }
    if network != Network::Bitcoin {
        assert!(old.completed(root).is_err());
    }
    let verifier = ed25519_dalek::SigningKey::from_bytes(&random_key());
    #[cfg(all(unix, not(target_os = "android")))]
    crate::address_protection::registry::exercise(&batch, &bytes, &verifier, None, |q| {
        let job = serde_json::json!({"batch":batch,"challenge":q,"file":path,"expected_commitment":batch.commitment().unwrap(),"phone_key":null,"recovery_key":hex::encode(verifier.verifying_key().to_bytes())});
        let receipt =
            crate::address_protection::verifier::exchange(job, &verifier, password, code, None);
        receipt
            .verify(&verifier.verifying_key(), q, q.issued)
            .unwrap();
        CheckedBatch::standard(&path, password, code, batch.clone()).unwrap()
    });
    let q = Challenge::new(&batch, &bytes, 10).unwrap();
    check
        .attest(&q, &verifier)
        .unwrap()
        .verify(&verifier.verifying_key(), &q, 12)
        .unwrap();
    assert!(CheckedBatch::standard(&path, password, "WRONG", batch.clone()).is_err());
    assert!(
        CheckedBatch::standard(&path, "Other synthetic password", code, batch.clone()).is_err()
    );
    let mut wrong = batch.clone();
    wrong.members[1].epoch += 1;
    assert!(CheckedBatch::standard(&path, password, code, wrong).is_err());
    assert!(CheckedBatch::standard(&path, password, code, batch.clone()).is_ok());
    assert!(std::fs::read(&path).unwrap() == bytes);
    assert_eq!(
        std::fs::read(&marker).unwrap(),
        b"synthetic Standard fixture"
    );
    let mut damaged = read_archive(&path).unwrap();
    damaged.integrity = "0".repeat(64);
    atomic_replace(&path, &serde_json::to_vec(&damaged).unwrap()).unwrap();
    assert!(CheckedBatch::standard(&path, password, code, batch).is_err());
}
