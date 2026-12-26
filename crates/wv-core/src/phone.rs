use crate::{crypto::*, format::*};
use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use uuid::Uuid;

#[derive(Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct PhoneStore {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reset_pending: Option<Value>,
    #[serde(default)]
    pub identity_private: String,
    pub pin_verifier: String,
    pub factors: BTreeMap<Uuid, Factor>,
    pub desktops: Vec<String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub airgap_counters: BTreeMap<String, u64>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub delivery_cache: BTreeMap<Uuid, VaultFile>,
    /// PIN-wrapped, phone-generated root for confidential manual channel enrollment.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub manual_root: Option<String>,
    #[serde(default)]
    pub recovery_phrase_shown: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub offline_no_backup_root: Option<String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub offline_recovery_roots: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub manual_desktops: BTreeMap<String, bool>,
    /// Local device-only, immutable purpose commitments. Never restored from PC.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub reserve_confirmations: BTreeMap<Uuid, String>,
    /// Digests of addresses from device-reviewed Bitcoin Change batches only.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub change_members: BTreeMap<String, Uuid>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub manual_channels: BTreeMap<String, ChannelSecret>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub manual_counters: BTreeMap<String, u64>,
}
#[derive(Serialize, Deserialize, zeroize::Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(transparent)]
pub struct ChannelSecret(pub String);
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Factor {
    pub wrapped: String,
    pub epoch: u32,
    pub revision: u64,
    pub file_hash: String,
    pub name: String,
    pub wallet_id: Uuid,
    pub recovery_policy: String,
}

pub fn initialize(pin: &str) -> Result<PhoneStore> {
    let pair = crate::protocol::keypair()?;
    let private = zeroize::Zeroizing::new(pair.private);
    let verifier = random_key();
    Ok(PhoneStore {
        identity_private: hex::encode(private.as_slice()),
        pin_verifier: encode(&wrap_factor(&verifier, pin)?),
        ..Default::default()
    })
}

pub fn verify_pin(store: &PhoneStore, pin: &str) -> Result<()> {
    let _verifier = unwrap_factor(&decode(&store.pin_verifier)?, pin)?;
    Ok(())
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct FactorBackup {
    magic: String,
    version: u32,
    nonce: String,
    ciphertext: String,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct BackupContents {
    factors: BTreeMap<Uuid, Factor>,
    roots: BTreeMap<String, String>,
}

pub fn backup_factors(store: &PhoneStore, pin: &str) -> Result<(String, String)> {
    verify_pin(store, pin)?;
    use rand::RngCore;
    let mut factors = BTreeMap::new();
    for (id, factor) in &store.factors {
        if factor.recovery_policy == "strict_pin" {
            let _key = unwrap_factor(&decode(&factor.wrapped)?, pin)?;
            factors.insert(
                *id,
                serde_json::from_value::<Factor>(serde_json::to_value(factor)?)?,
            );
        }
    }
    let mut roots = store.offline_recovery_roots.clone();
    if let Some(wrapped) = &store.manual_root {
        let root = unwrap_factor(&decode(wrapped)?, pin)?;
        roots.insert(crate::offline_keys::root_id(&root)?, wrapped.clone());
    }
    for (id, wrapped) in &roots {
        let root = unwrap_factor(&decode(wrapped)?, pin)?;
        if crate::offline_keys::root_id(&root)? != *id {
            return Err(Error::Authentication);
        }
    }
    if factors.is_empty() && roots.is_empty() {
        return Err(Error::Invalid(
            "no recoverable factors; no-factor-backup wallets are excluded",
        ));
    }
    // The device-only offline_no_backup_root is deliberately never exported.
    if roots.len() > 32 {
        return Err(Error::Invalid("too many recovery roots"));
    }
    let contents = BackupContents { factors, roots };
    let key = random_key();
    let mut nonce = [0_u8; 24];
    rand::rngs::OsRng.fill_bytes(&mut nonce);
    let plain = zeroize::Zeroizing::new(serde_json::to_vec(&contents)?);
    let encrypted = encrypt(
        &key,
        &nonce,
        &plain,
        b"WalletVault/factor-backup/strict-pin/v2",
    )?;
    let backup = FactorBackup {
        magic: "WalletVaultFactorBackup".into(),
        version: 2,
        nonce: encode(&nonce),
        ciphertext: encode(&encrypted),
    };
    let keyhex = hex::encode(&key[..]);
    let recovery = format!("WV-R1-{}-{}", keyhex, &digest(key.as_ref())[..8]);
    Ok((serde_json::to_string(&backup)?, recovery))
}

pub fn restore_factors(
    store: PhoneStore,
    backup: &str,
    recovery: &str,
    pin: &str,
) -> Result<PhoneStore> {
    restore_factors_rekey(store, backup, recovery, pin, pin)
}
pub fn restore_factors_rekey(
    mut store: PhoneStore,
    backup: &str,
    recovery: &str,
    pin: &str,
    target_pin: &str,
) -> Result<PhoneStore> {
    if backup.len() > MAX_DOCUMENT {
        return Err(Error::Invalid("factor backup too large"));
    }
    let parts: Vec<_> = recovery.split('-').collect();
    if parts.len() != 4 || parts[0] != "WV" || parts[1] != "R1" || parts[2].len() != 64 {
        return Err(Error::Authentication);
    }
    let decoded =
        zeroize::Zeroizing::new(hex::decode(parts[2]).map_err(|_| Error::Authentication)?);
    let key: &[u8; 32] = decoded
        .as_slice()
        .try_into()
        .map_err(|_| Error::Authentication)?;
    if &digest(key)[..8] != parts[3] {
        return Err(Error::Authentication);
    }
    let packet: FactorBackup = serde_json::from_str(backup)?;
    if packet.magic != "WalletVaultFactorBackup" || ![1, 2].contains(&packet.version) {
        return Err(Error::Invalid("factor backup version"));
    }
    let iv = decode(&packet.nonce)?;
    let iv: &[u8; 24] = iv
        .as_slice()
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let plain = decrypt(
        key,
        iv,
        &decode(&packet.ciphertext)?,
        if packet.version == 1 {
            b"WalletVault/factor-backup/strict-pin/v1"
        } else {
            b"WalletVault/factor-backup/strict-pin/v2"
        },
    )?;
    let contents: BackupContents = if packet.version == 1 {
        BackupContents {
            factors: serde_json::from_slice(&plain)?,
            roots: BTreeMap::new(),
        }
    } else {
        serde_json::from_slice(&plain)?
    };
    let mut factors = contents.factors;
    let roots = contents.roots;
    if (factors.is_empty() && roots.is_empty()) || factors.len() > MAX_KEYS * 4 || roots.len() > 32
    {
        return Err(Error::Invalid("factor count"));
    }
    if store
        .factors
        .keys()
        .chain(factors.keys())
        .collect::<std::collections::HashSet<_>>()
        .len()
        > MAX_KEYS * 4
    {
        return Err(Error::Invalid("merged factor count exceeds limit"));
    }
    for (id, factor) in &mut factors {
        if factor.recovery_policy != "strict_pin" {
            return Err(Error::Authentication);
        }
        let key = unwrap_factor(&decode(&factor.wrapped)?, pin)?;
        factor.wrapped = encode(&wrap_factor(&key, target_pin)?);
        if let Some(existing) = store.factors.get(id) {
            if existing.file_hash != factor.file_hash
                || existing.epoch != factor.epoch
                || existing.revision != factor.revision
            {
                return Err(Error::Invalid("factor conflicts with current phone state"));
            }
        }
    }
    if store
        .offline_recovery_roots
        .keys()
        .chain(roots.keys())
        .collect::<std::collections::HashSet<_>>()
        .len()
        > 32
    {
        return Err(Error::Invalid("too many recovery roots"));
    }
    for (id, wrapped) in roots {
        let root = unwrap_factor(&decode(&wrapped)?, pin)?;
        if crate::offline_keys::root_id(&root)? != id {
            return Err(Error::Authentication);
        }
        store
            .offline_recovery_roots
            .insert(id, encode(&wrap_factor(&root, target_pin)?));
    }
    store.factors.extend(factors);
    Ok(store)
}

pub struct Prepared {
    pub store: PhoneStore,
    pub response: Value,
}

/// OS authenticated, device-wrapped persistence must happen before sending `response`.
pub fn prepare(request: &Value, pin: &str, store: PhoneStore, desktop: &str) -> Result<Prepared> {
    prepare_local(request, pin, store, desktop, &LocalSecrets::default())
}

#[derive(Default, zeroize::Zeroize, zeroize::ZeroizeOnDrop)]
pub struct LocalSecrets {
    pub new_password: String,
    pub password: String,
    pub private_key: String,
}

pub fn prepare_local(
    request: &Value,
    pin: &str,
    mut store: PhoneStore,
    desktop: &str,
    local: &LocalSecrets,
) -> Result<Prepared> {
    verify_pin(&store, pin)?;
    let op = request["operation"]
        .as_str()
        .ok_or(Error::Invalid("missing operation"))?;
    let session = request["session_id"]
        .as_str()
        .ok_or(Error::Invalid("missing session id"))?;
    Uuid::parse_str(session).map_err(|_| Error::Invalid("invalid session id"))?;
    if op == "pair" {
        if !store.desktops.iter().any(|d| d == desktop) {
            store.desktops.push(desktop.into());
        }
        return Ok(Prepared {
            store,
            response: json!({"session_id":session,"operation":op,"approved":true}),
        });
    }
    if !store.desktops.iter().any(|d| d == desktop) {
        return Err(Error::Invalid("desktop is not paired"));
    }
    let payload = match op {
        "create_on_phone" => {
            if store.factors.len() >= MAX_KEYS * 4 {
                return Err(Error::Invalid("phone factor limit reached"));
            }
            let id: Uuid = serde_json::from_value(request["vault_id"].clone())?;
            if store.factors.contains_key(&id) {
                return Err(Error::Invalid("vault factor already exists"));
            }
            let asset: Asset = serde_json::from_value(request["asset"].clone())?;
            validate_asset(&asset)?;
            let private_key = if local.private_key.is_empty() {
                generate_private_key(&asset.network)?
            } else {
                crate::mnemonic::import(&asset.network, &local.private_key)?
            };
            let record = SecretRecord {
                id: serde_json::from_value::<Uuid>(request["record_id"].clone())?.to_string(),
                label: required_text(request, "label")?,
                address: crate::addresses::derive_address(&asset.network, &private_key)?,
                asset,
                private_key: private_key.to_string(),
            };
            let header = OuterHeader {
                credential_id: None,
                magic: "WalletVault".into(),
                version: VERSION,
                vault_id: id,
                wallet_id: serde_json::from_value(request["wallet_id"].clone())?,
                recovery_policy: required_text(request, "recovery_policy")?,
                revision: 1,
                factor_epoch: 1,
                nonce: String::new(),
                metadata: Metadata {
                    name: required_text(request, "name")?,
                    records: vec![PublicRecord::from(&record)],
                },
                phone_only: true,
            };
            header.validate()?;
            let inner = make_inner_for_header(&header, &[record], &local.password)?;
            let key = random_key();
            let file = seal_outer(header, &inner, &key)?;
            store.factors.insert(id, factor_for(&file, &key, pin)?);
            store.delivery_cache.insert(id, file.clone());
            serde_json::to_value(file)?
        }
        "recover_pending" => {
            let id: Uuid = serde_json::from_value(request["vault_id"].clone())?;
            let file = store.delivery_cache.get(&id).ok_or(Error::Invalid(
                "phone has no cached encrypted file for this id",
            ))?;
            file.header.validate()?;
            serde_json::to_value(file)?
        }
        "rotate_on_phone" => {
            if store.factors.len() >= MAX_KEYS * 4 {
                return Err(Error::Invalid("phone historical factor limit reached"));
            }
            let old: VaultFile = serde_json::from_value(request["file"].clone())?;
            let key = checked_factor(&old, &store, pin)?;
            let inner = open_outer(&old, &key)?;
            let mut records = open_inner(&old, &inner, &local.password)?;
            let id: Uuid = serde_json::from_value(request["new_vault_id"].clone())?;
            if id == old.header.vault_id || store.factors.contains_key(&id) {
                return Err(Error::Invalid("invalid replacement vault id"));
            }
            records[0].id =
                serde_json::from_value::<Uuid>(request["new_record_id"].clone())?.to_string();
            let mut header = old.header.clone();
            header.vault_id = id;
            header.revision = 1;
            header.factor_epoch = 1;
            header.phone_only = true;
            header.metadata.records = records.iter().map(PublicRecord::from).collect();
            let inner = make_inner_for_header(&header, &records, &local.new_password)?;
            let key = random_key();
            let file = seal_outer(header, &inner, &key)?;
            // Read back cryptographically BEFORE either role retires its previous file.
            let checked_inner = open_outer(&file, &key)?;
            let checked = open_inner(&file, &checked_inner, &local.new_password)?;
            if checked[0].private_key != records[0].private_key {
                return Err(Error::Authentication);
            }
            store.factors.insert(id, factor_for(&file, &key, pin)?);
            store.delivery_cache.insert(id, file.clone());
            serde_json::to_value(file)?
        }
        "verify_on_phone" | "sign_transfer" => {
            let file: VaultFile = serde_json::from_value(request["file"].clone())?;
            let key = checked_factor(&file, &store, pin)?;
            let inner = open_outer(&file, &key)?;
            let records = open_inner(&file, &inner, &local.password)?;
            if op == "verify_on_phone" {
                json!({"verified":true,"vault_id":file.header.vault_id})
            } else {
                let plan: crate::transactions::TransferPlan =
                    serde_json::from_value(request["plan"].clone())?;
                serde_json::to_value(crate::transactions::sign(&plan, &records[0])?)?
            }
        }

        "seal" => {
            if store.factors.len() >= MAX_KEYS * 4 {
                return Err(Error::Invalid("phone factor limit reached"));
            }
            let header: OuterHeader = serde_json::from_value(request["header"].clone())?;
            if store.factors.contains_key(&header.vault_id) {
                return Err(Error::Invalid("vault factor already exists"));
            }
            let key = random_key();
            let wrapped = wrap_factor(&key, pin)?;
            let inner = zeroize::Zeroizing::new(decode(
                request["inner"]
                    .as_str()
                    .ok_or(Error::Invalid("missing inner packet"))?,
            )?);
            let file = seal_outer(header, &inner, &key)?;
            let hash = digest(&serde_json::to_vec(&file)?);
            store.factors.insert(
                file.header.vault_id,
                Factor {
                    wrapped: encode(&wrapped),
                    epoch: file.header.factor_epoch,
                    revision: file.header.revision,
                    file_hash: hash,
                    name: file.header.metadata.name.clone(),
                    wallet_id: file.header.wallet_id,
                    recovery_policy: file.header.recovery_policy.clone(),
                },
            );
            serde_json::to_value(file)?
        }
        "verify" | "export" => {
            let file: VaultFile = serde_json::from_value(request["file"].clone())?;
            file.header.validate()?;
            if file.header.phone_only {
                return Err(Error::Invalid(
                    "phone-only record forbids desktop decryption and export",
                ));
            }
            let factor = store
                .factors
                .get(&file.header.vault_id)
                .ok_or(Error::Invalid("phone has no factor for this vault"))?;
            if factor.epoch != file.header.factor_epoch
                || factor.revision != file.header.revision
                || factor.file_hash != digest(&serde_json::to_vec(&file)?)
            {
                return Err(Error::Invalid(
                    "vault revision or fingerprint does not match phone state",
                ));
            }
            let key = unwrap_factor(&decode(&factor.wrapped)?, pin)?;
            json!({"inner":encode(&open_outer(&file,&key)?)})
        }
        _ => return Err(Error::Invalid("unsupported phone operation")),
    };
    Ok(Prepared {
        store,
        response: json!({"session_id":session,"operation":op,"payload":payload}),
    })
}

fn required_text(request: &Value, key: &str) -> Result<String> {
    request[key]
        .as_str()
        .map(str::to_owned)
        .ok_or(Error::Invalid("missing phone request field"))
}
pub(crate) fn factor_for(file: &VaultFile, key: &[u8; 32], pin: &str) -> Result<Factor> {
    Ok(Factor {
        wrapped: encode(&wrap_factor(key, pin)?),
        epoch: file.header.factor_epoch,
        revision: file.header.revision,
        file_hash: digest(&serde_json::to_vec(file)?),
        name: file.header.metadata.name.clone(),
        wallet_id: file.header.wallet_id,
        recovery_policy: file.header.recovery_policy.clone(),
    })
}
pub(crate) fn checked_factor(
    file: &VaultFile,
    store: &PhoneStore,
    pin: &str,
) -> Result<zeroize::Zeroizing<[u8; 32]>> {
    file.header.validate()?;
    let factor = store
        .factors
        .get(&file.header.vault_id)
        .ok_or(Error::Invalid("phone has no factor for this vault"))?;
    if factor.epoch != file.header.factor_epoch
        || factor.revision != file.header.revision
        || factor.file_hash != digest(&serde_json::to_vec(file)?)
    {
        return Err(Error::Authentication);
    }
    unwrap_factor(&decode(&factor.wrapped)?, pin)
}
pub fn generate_private_key(network: &Network) -> Result<zeroize::Zeroizing<String>> {
    match network {
        Network::Monero => crate::monero_keys::generate(),
        Network::Solana => Ok(zeroize::Zeroizing::new(
            bs58::encode(&random_key()[..]).into_string(),
        )),
        _ => loop {
            let candidate = zeroize::Zeroizing::new(hex::encode(&random_key()[..]));
            if crate::addresses::derive_address(network, &candidate).is_ok() {
                return Ok(candidate);
            }
        },
    }
}
/// Review is derived by the phone from the typed plan used by the signer, not desktop display text.
pub fn review(request: &Value) -> Result<Value> {
    if request["operation"] == "sign_transfer" {
        let file: VaultFile = serde_json::from_value(request["file"].clone())?;
        let plan: crate::transactions::TransferPlan =
            serde_json::from_value(request["plan"].clone())?;
        return plan.summary(&file.header.metadata.records[0]);
    }
    Ok(Value::Null)
}

pub fn change_pin(mut store: PhoneStore, old_pin: &str, new_pin: &str) -> Result<PhoneStore> {
    verify_pin(&store, old_pin)?;
    let verifier = random_key();
    let wrapped = wrap_factor(&verifier, new_pin)?;
    if let Some(root) = &store.manual_root {
        let root = unwrap_factor(&decode(root)?, old_pin)?;
        store.manual_root = Some(encode(&wrap_factor(&root, new_pin)?));
    }
    if let Some(root) = &store.offline_no_backup_root {
        let root = unwrap_factor(&decode(root)?, old_pin)?;
        store.offline_no_backup_root = Some(encode(&wrap_factor(&root, new_pin)?));
    }
    for root in store.offline_recovery_roots.values_mut() {
        let key = unwrap_factor(&decode(root)?, old_pin)?;
        *root = encode(&wrap_factor(&key, new_pin)?);
    }
    for factor in store.factors.values_mut() {
        let key = unwrap_factor(&decode(&factor.wrapped)?, old_pin)?;
        factor.wrapped = encode(&wrap_factor(&key, new_pin)?);
    }
    store.pin_verifier = encode(&wrapped);
    Ok(store)
}
