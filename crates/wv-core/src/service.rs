use crate::{
    crypto::*,
    format::*,
    protocol,
    storage::{atomic_create, bounded_read, Store},
    Error, Result,
};
use serde::Deserialize;
use serde_json::{json, Value};
use std::path::PathBuf;
use uuid::Uuid;
use zeroize::Zeroizing;

#[derive(Deserialize)]
#[serde(tag = "action", rename_all = "snake_case", deny_unknown_fields)]
pub enum Request {
    #[cfg(feature = "tpm-short")]
    ConfigurePcProtection {
        root: PathBuf,
        password: String,
        operation: String,
        #[serde(default)]
        method: String,
        #[serde(default)]
        policy: Option<crate::pc_only::PaymentPolicy>,
        #[serde(default)]
        delay_days: u8,
    },
    AppReset {
        root: PathBuf,
        password: String,
        mode: String,
        #[serde(default)]
        recovery_phrase: String,
        #[serde(default)]
        delete_monero: bool,
        #[serde(default)]
        authorize_server_only: bool,
    },
    UpdateRecord {
        root: PathBuf,
        vault_id: Uuid,
        expected_revision: u64,
        organization_revision: u64,
        password: String,
        label: String,
        wallet_id: Uuid,
    },
    DeleteRecord {
        root: PathBuf,
        vault_id: Uuid,
        expected_revision: u64,
        password: String,
    },
    SetPcPassword {
        root: PathBuf,
        password: String,
    },
    StoragePasswordCheck {
        root: PathBuf,
        password: String,
    },
    ListRecipients {
        root: PathBuf,
    },
    SaveRecipient {
        root: PathBuf,
        id: Option<Uuid>,
        expected_revision: u64,
        recipient: crate::address_book::Recipient,
    },
    DeleteRecipient {
        root: PathBuf,
        id: Uuid,
        expected_revision: u64,
    },
    ReplacePhone {
        root: PathBuf,
    },
    #[cfg(feature = "tpm-short")]
    RebindTpmRecords {
        root: PathBuf,
        password: String,
    },
    SetupPhone {
        root: PathBuf,
    },
    #[cfg(feature = "tpm-short")]
    EnableTpm {
        root: PathBuf,
    },
    MoneroRefresh {
        root: PathBuf,
        vault_id: Uuid,
        endpoint: String,
    },
    MoneroSubaddress {
        root: PathBuf,
        vault_id: Uuid,
        account: u32,
        index: u32,
    },
    RotatePc {
        root: PathBuf,
        vault_id: Uuid,
    },
    MigratePc {
        root: PathBuf,
        vault_id: Uuid,
    },
    RecoverPending {
        root: PathBuf,
        host: String,
        vault_id: Uuid,
    },
    RotateOnPhone {
        root: PathBuf,
        host: String,
        vault_id: Uuid,
    },
    CreateOnPhone {
        root: PathBuf,
        host: String,
        wallet_id: Option<Uuid>,
        name: String,
        label: String,
        asset: Asset,
        recovery_policy: String,
    },
    VerifyOnPhone {
        root: PathBuf,
        host: String,
        vault_id: Uuid,
    },
    CheckPairingType {
        root: PathBuf,
    },
    PhoneMaintenance {
        root: PathBuf,
        #[serde(default)]
        require_pc_confirmation: bool,
    },
    PrepareTransfer {
        root: PathBuf,
        vault_id: Uuid,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
        recipient: String,
        #[serde(default)]
        protected_move: bool,
        #[serde(default)]
        maximum_bitcoin: bool,
        amount: String,
    },
    PrepareOfflineTransfer {
        root: PathBuf,
        vault_id: Uuid,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
        nonce_account: String,
        recipient: String,
        amount: String,
    },
    InspectOfflineTransfer {
        root: PathBuf,
        vault_id: Uuid,
        package: crate::offline_transfer::Package,
    },
    #[cfg(feature = "monero-pc")]
    MoneroCrossPc {
        root: PathBuf,
        vault_id: Uuid,
        command: crate::monero_pc::cross_pc::Command,
    },
    SignTransfer {
        root: PathBuf,
        host: String,
        vault_id: Uuid,
        plan: crate::transactions::TransferPlan,
        #[serde(default)]
        endpoint: Option<String>,
        #[serde(default)]
        tron_api_key: Option<String>,
    },
    BroadcastTransfer {
        root: PathBuf,
        vault_id: Uuid,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
        signed: crate::transactions::SignedTransfer,
        #[serde(default)]
        validate_current: bool,
        #[serde(default)]
        fiat: Option<crate::transfer_journal::FiatSnapshot>,
    },
    AddressHistory {
        #[serde(default)]
        check_signer: bool,
        root: PathBuf,
        vault_id: Uuid,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
        cursor: Option<String>,
    },
    TransferHistory {
        root: PathBuf,
    },
    RefreshTransfer {
        root: PathBuf,
        id: Uuid,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
        #[serde(default)]
        include_receipt: bool,
    },
    ChangeVaultPassword {
        root: PathBuf,
        old_password: String,
        new_password: String,
    },
    BackupReadiness {
        root: PathBuf,
    },
    PrepareRecovery {
        root: PathBuf,
        vault_id: Uuid,
    },
    BackupFull {
        root: PathBuf,
        output: PathBuf,
        password: String,
    },
    #[cfg(feature = "tpm-short")]
    AuditBackup {
        root: PathBuf,
        #[serde(default)]
        reserve: Option<crate::address_protection::AuditSelection>,
        input: PathBuf,
        vault_id: Uuid,
        password: String,
    },
    RestoreFull {
        root: PathBuf,
        input: PathBuf,
        password: String,
    },
    CheckBackup {
        root: PathBuf,
        input: PathBuf,
    },
    Status {
        root: PathBuf,
    },
    Balance {
        root: PathBuf,
        vault_id: Uuid,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
    },
    ValidateAddress {
        root: PathBuf,
        network: Network,
        address: String,
        #[serde(default)]
        recipient: bool,
    },
    ProbeProvider {
        root: PathBuf,
        network: Network,
        endpoint: String,
        #[serde(default)]
        tron_api_key: Option<String>,
    },
    Pair {
        root: PathBuf,
        host: String,
    },
    PairQrHybrid {
        root: PathBuf,
    },
    ConfirmPair {
        root: PathBuf,
        code: String,
    },
    ResetPairing {
        root: PathBuf,
    },
    CreateOffline {
        #[serde(default)]
        transfer_tokens: bool,
        #[serde(default)]
        restore_height: u64,
        root: PathBuf,
        wallet_id: Option<Uuid>,
        name: String,
        label: String,
        asset: Asset,
        password: String,
        recovery_policy: String,
    },
    Create {
        root: PathBuf,
        host: String,
        wallet_id: Option<Uuid>,
        name: String,
        label: String,
        asset: Asset,
        private_key: String,
        password: String,
        recovery_policy: String,
    },
    Verify {
        root: PathBuf,
        host: String,
        vault_id: Uuid,
        password: String,
    },
    VerifyBatch {
        root: PathBuf,
    },
    CheckTpmBinding {
        root: PathBuf,
        vault_id: Uuid,
    },
    Export {
        root: PathBuf,
        host: String,
        vault_id: Uuid,
        password: String,
    },
    Backup {
        root: PathBuf,
        output: PathBuf,
        wallet_id: Option<Uuid>,
        asset: Option<Asset>,
    },
    Restore {
        root: PathBuf,
        input: PathBuf,
    },
}

impl Request {
    pub(crate) fn clear_secrets(&mut self) {
        use zeroize::Zeroize;
        match self {
            #[cfg(feature = "tpm-short")]
            Self::AuditBackup { password, .. } => password.zeroize(),
            Self::Create {
                private_key,
                password,
                ..
            } => {
                private_key.zeroize();
                password.zeroize();
            }
            Self::AppReset {
                password,
                recovery_phrase,
                ..
            } => {
                password.zeroize();
                recovery_phrase.zeroize();
            }
            Self::CreateOffline { password, .. }
            | Self::Verify { password, .. }
            | Self::Export { password, .. }
            | Self::BackupFull { password, .. }
            | Self::RestoreFull { password, .. } => password.zeroize(),
            Self::ChangeVaultPassword {
                old_password,
                new_password,
                ..
            } => {
                old_password.zeroize();
                new_password.zeroize();
            }
            Self::UpdateRecord { password, .. }
            | Self::DeleteRecord { password, .. }
            | Self::StoragePasswordCheck { password, .. }
            | Self::SetPcPassword { password, .. } => password.zeroize(),
            #[cfg(feature = "tpm-short")]
            Self::RebindTpmRecords { password, .. }
            | Self::ConfigurePcProtection { password, .. } => password.zeroize(),
            _ => {}
        }
    }
    pub fn root(&self) -> &std::path::Path {
        match self {
            Self::AppReset { root, .. }
            | Self::UpdateRecord { root, .. }
            | Self::DeleteRecord { root, .. }
            | Self::StoragePasswordCheck { root, .. }
            | Self::SetPcPassword { root, .. }
            | Self::ListRecipients { root }
            | Self::SaveRecipient { root, .. }
            | Self::DeleteRecipient { root, .. } => root,
            Self::SetupPhone { root } | Self::ReplacePhone { root } => root,
            #[cfg(feature = "tpm-short")]
            Self::RebindTpmRecords { root, .. } | Self::ConfigurePcProtection { root, .. } => root,
            #[cfg(feature = "tpm-short")]
            Self::EnableTpm { root } => root,
            Self::MoneroRefresh { root, .. } => root,
            Self::MoneroSubaddress { root, .. } => root,
            Self::RotatePc { root, .. } => root,
            Self::MigratePc { root, .. } => root,
            Self::RecoverPending { root, .. } => root,
            Self::RotateOnPhone { root, .. } => root,
            Self::CreateOnPhone { root, .. } => root,
            Self::VerifyOnPhone { root, .. } => root,
            Self::CheckPairingType { root }
            | Self::PhoneMaintenance { root, .. }
            | Self::PrepareTransfer { root, .. }
            | Self::PrepareOfflineTransfer { root, .. } => root,
            Self::SignTransfer { root, .. } | Self::InspectOfflineTransfer { root, .. } => root,
            #[cfg(feature = "monero-pc")]
            Self::MoneroCrossPc { root, .. } => root,
            Self::BroadcastTransfer { root, .. } => root,
            Self::AddressHistory { root, .. } | Self::TransferHistory { root, .. } => root,
            Self::RefreshTransfer { root, .. } => root,
            Self::ChangeVaultPassword { root, .. } => root,
            Self::BackupReadiness { root, .. } => root,
            Self::PrepareRecovery { root, .. } => root,
            Self::BackupFull { root, .. } => root,
            #[cfg(feature = "tpm-short")]
            Self::AuditBackup { root, .. } => root,
            Self::RestoreFull { root, .. } => root,
            Self::CheckBackup { root, .. } => root,
            Self::Status { root, .. } => root,
            Self::Balance { root, .. } => root,
            Self::ProbeProvider { root, .. } | Self::ValidateAddress { root, .. } => root,
            Self::Pair { root, .. } | Self::PairQrHybrid { root } => root,
            Self::ConfirmPair { root, .. } => root,
            Self::ResetPairing { root, .. } => root,
            Self::CreateOffline { root, .. } => root,
            Self::Create { root, .. } => root,
            Self::Verify { root, .. } => root,
            Self::VerifyBatch { root } => root,
            Self::CheckTpmBinding { root, .. } => root,
            Self::Export { root, .. } => root,
            Self::Backup { root, .. } => root,
            Self::Restore { root, .. } => root,
        }
    }
}

fn paired_phone(store: &Store) -> Result<String> {
    let value: Value = serde_json::from_slice(
        &bounded_read(&store.root().join("phone.pairing"), 4096)
            .map_err(|_| Error::PhoneRequired)?,
    )?;
    value["phone_public"]
        .as_str()
        .map(String::from)
        .ok_or(Error::PhoneRequired)
}

fn exchange(
    store: &Store,
    host: &str,
    op: &str,
    mut payload: Value,
    event: &mut impl FnMut(Value),
    commit: impl FnOnce(Value) -> Result<Value>,
) -> Result<Value> {
    let phone = paired_phone(store)?;
    let listener = protocol::Listener::start(store.root(), host, op)?;
    let session = listener.challenge.session_id.to_string();
    event(json!({"event":"phone_required","challenge":listener.challenge}));
    let (mut channel, _, approval_code) = listener.accept(Some(&phone))?;
    payload["session_id"] = json!(session);
    payload["operation"] = json!(op);
    channel.send(&payload)?;
    let response = channel.receive()?;
    if response["session_id"] != session || response["operation"] != op {
        return Err(Error::Authentication);
    }
    let mut result = commit(response["payload"].clone())?;
    result["approval_code"] = json!(approval_code);
    channel.send(&json!({"committed":true,"session_id":session,"operation":op}))?;
    Ok(result)
}

pub(crate) fn prepare_snapshot(request: Request, desktop: bool) -> Result<Value> {
    let Request::PrepareTransfer {
        root,
        vault_id,
        endpoint,
        tron_api_key,
        recipient,
        protected_move,
        maximum_bitcoin,
        amount,
    } = request
    else {
        return Err(Error::Invalid("expected a transfer request"));
    };
    if protected_move && !desktop {
        return Err(Error::Invalid(
            "protected transfer requires the desktop channel",
        ));
    }
    let file = Store::read_only(&root).get(vault_id)?;
    let record = &file.header.metadata.records[0];
    let provider = crate::balances::Provider {
        network: record.asset.network.clone(),
        endpoint,
        enabled: true,
        tron_api_key,
    };
    let plan = crate::transactions::prepare_checked(
        record,
        &provider,
        recipient,
        &amount,
        maximum_bitcoin,
    )?;
    let mut answer = json!({"summary":plan.summary(record)?,"plan":plan});
    if protected_move {
        answer["supplement"] = crate::transactions::move_supplement(&plan, record, &provider)?;
    }
    #[cfg(feature = "tpm-short")]
    if desktop {
        if let crate::transactions::TransferPlan::Bitcoin { transfer } = &plan {
            if transfer.change_satoshis != 0 {
                answer["change_intent"] = json!(crate::bitcoin_transfer::ChangeReview::intent(
                    transfer, record
                )?);
            }
        }
    }
    Ok(answer)
}

pub fn execute(request: Request, event: &mut impl FnMut(Value)) -> Result<Value> {
    match request {
        Request::SetPcPassword { root, password } => {
            let password = Zeroizing::new(password);
            let _guard = crate::storage::profile_lock(&root)?;
            crate::master::Master::create(&root, &password)?;
            Ok(json!({"master_password_configured":true}))
        }
        Request::StoragePasswordCheck { root, password } => {
            let password = Zeroizing::new(password);
            crate::master::Master::load(&root, &password)?;
            Ok(json!({"verified":true}))
        }
        Request::AppReset { .. } => Err(Error::Invalid(
            "Use the standalone authenticated reset flow",
        )),
        #[cfg(feature = "tpm-short")]
        Request::ConfigurePcProtection { password, .. } => {
            drop(Zeroizing::new(password));
            Err(Error::Invalid(
                "Use the standalone Standard protection wizard",
            ))
        }
        Request::ReplacePhone { .. } => {
            Err(Error::Invalid("Use the standalone phone replacement flow"))
        }
        #[cfg(feature = "tpm-short")]
        Request::RebindTpmRecords { password, .. } => {
            drop(Zeroizing::new(password));
            Err(Error::Invalid(
                "Re-bind TPM records using encrypted USB recovery",
            ))
        }
        Request::SetupPhone { .. } | Request::PairQrHybrid { .. } => {
            Err(Error::Invalid("Use the standalone phone setup wizard"))
        }
        #[cfg(feature = "tpm-short")]
        Request::EnableTpm { .. } => Err(Error::Invalid(
            "Enable TPM approvals using the offline USB flow",
        )),
        Request::CreateOffline { .. }
        | Request::MoneroRefresh { .. }
        | Request::MoneroSubaddress { .. }
        | Request::RotatePc { .. }
        | Request::MigratePc { .. } => Err(Error::Invalid(
            "PC rotation requires standalone manual transport",
        )),
        Request::RecoverPending { .. } => Err(Error::Invalid(
            "pending recovery requires optical transport",
        )),
        Request::RotateOnPhone { .. } => Err(Error::Invalid(
            "rotation requires offline optical transport",
        )),
        Request::AddressHistory {
            check_signer,
            root,
            vault_id,
            endpoint,
            tron_api_key,
            cursor,
        } => {
            let file = Store::read_only(&root).get(vault_id)?;
            let mut subject = file.header.metadata.records[0].clone();
            if check_signer && subject.asset.contract.is_some() {
                let (symbol, decimals) = match subject.asset.network {
                    Network::Ethereum | Network::Base | Network::Arbitrum => ("ETH", 18),
                    Network::Tron => ("TRX", 6),
                    _ => return Err(Error::Invalid("Unsupported signer check")),
                };
                subject.asset.contract = None;
                subject.asset.symbol = symbol.into();
                subject.asset.decimals = decimals;
            }
            let record = &subject;
            let provider = crate::balances::Provider {
                network: record.asset.network.clone(),
                endpoint,
                enabled: true,
                tron_api_key,
            };
            #[cfg(feature = "monero-pc")]
            let mut history = if record.asset.network == Network::Monero {
                crate::monero_pc::history(&root, vault_id, record, cursor.as_deref())?
            } else {
                crate::public_history::fetch(record, &provider, cursor.as_deref())?
            };
            #[cfg(not(feature = "monero-pc"))]
            let mut history = crate::public_history::fetch(record, &provider, cursor.as_deref())?;
            // Public history has checked network identity; official wallet2 caches
            // belong to the mainnet record. Regtest builds never assert provenance.
            history["mainnet_verified"] = json!(!cfg!(feature = "monero-regtest"));
            history["network"] = serde_json::to_value(&record.asset.network)?;
            history["address"] = json!(record.address);
            history["symbol"] = json!(record.asset.symbol);
            Ok(history)
        }
        Request::TransferHistory { root } => {
            Ok(json!({"entries":crate::transfer_journal::list(&root)?}))
        }
        Request::RefreshTransfer {
            root,
            id,
            endpoint,
            tron_api_key,
            include_receipt,
        } => {
            let entry = crate::transfer_journal::list(&root)?
                .into_iter()
                .find(|e| e.id == id)
                .ok_or(Error::Invalid("transaction history entry not found"))?;
            let provider = crate::balances::Provider {
                network: entry.network,
                endpoint,
                enabled: true,
                tron_api_key,
            };
            crate::transfer_journal::refresh_with_receipt(&root, id, &provider, include_receipt)
        }

        Request::UpdateRecord { .. }
        | Request::DeleteRecord { .. }
        | Request::ListRecipients { .. }
        | Request::SaveRecipient { .. }
        | Request::DeleteRecipient { .. } => Err(Error::Invalid(
            "Address book requires the standalone manual transport",
        )),
        #[cfg(feature = "tpm-short")]
        Request::AuditBackup { .. } => {
            Err(Error::Invalid("Backup audit requires interactive approval"))
        }
        Request::BackupReadiness { root } => crate::full_backup::readiness(&root),
        Request::ChangeVaultPassword { .. }
        | Request::BackupFull { .. }
        | Request::RestoreFull { .. }
        | Request::PrepareRecovery { .. } => Err(Error::Invalid(
            "Whole-profile backup requires the manual transport",
        )),
        Request::CheckBackup { root, input } => {
            let _ = root;
            let report = crate::full_backup::inspect(&input)?;
            Ok(report)
        }
        Request::CreateOnPhone {
            root,
            host,
            wallet_id,
            name,
            label,
            asset,
            recovery_policy,
        } => {
            validate_asset(&asset)?;
            let store = Store::new(&root)?;
            let existing = store.list()?;
            if existing.len() >= MAX_KEYS {
                return Err(Error::Invalid("vault limit reached"));
            }
            let wallet_id = wallet_id.unwrap_or_else(Uuid::new_v4);
            if let Some(old) = existing.iter().find(|f| f.header.wallet_id == wallet_id) {
                if old.header.metadata.name != name || old.header.recovery_policy != recovery_policy
                {
                    return Err(Error::Invalid("wallet name or recovery policy mismatch"));
                }
            }
            if name.trim().is_empty()
                || name.len() > 128
                || label.len() > 128
                || !["strict_pin", "no_factor_backup"].contains(&recovery_policy.as_str())
            {
                return Err(Error::Invalid("invalid wallet settings"));
            }
            let id = Uuid::new_v4();
            let record_id = Uuid::new_v4();
            exchange(
                &store,
                &host,
                "create_on_phone",
                json!({"vault_id":id,"record_id":record_id,"wallet_id":wallet_id,"name":name,"label":label,"asset":asset,"recovery_policy":recovery_policy}),
                event,
                |response| {
                    let file: VaultFile = serde_json::from_value(response)?;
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
                    Ok(
                        json!({"created":true,"phone_only":true,"vault_id":id,"wallet_id":wallet_id,"metadata":file.header.metadata}),
                    )
                },
            )
        }
        Request::VerifyOnPhone {
            root,
            host,
            vault_id,
        } => {
            let store = Store::new(&root)?;
            let file = store.get(vault_id)?;
            exchange(
                &store,
                &host,
                "verify_on_phone",
                json!({"file":file}),
                event,
                |response| {
                    if response["verified"] != true || response["vault_id"] != vault_id.to_string()
                    {
                        return Err(Error::Authentication);
                    }
                    Ok(json!({"verified":true,"vault_id":vault_id,"decrypted_on":"phone"}))
                },
            )
        }
        Request::CheckPairingType { .. } => Err(Error::Invalid(
            "Pairing type requires the paired manual or USB channel",
        )),
        Request::PhoneMaintenance { .. } => Err(Error::Invalid(
            "PIN change confirmation requires the paired manual or USB channel",
        )),
        req @ Request::PrepareTransfer { .. } => prepare_snapshot(req, false),
        Request::PrepareOfflineTransfer {
            root,
            vault_id,
            endpoint,
            tron_api_key,
            nonce_account,
            recipient,
            amount,
        } => {
            let file = Store::read_only(&root).get(vault_id)?;
            let record = &file.header.metadata.records[0];
            let provider = crate::balances::Provider {
                network: record.asset.network.clone(),
                endpoint,
                enabled: true,
                tron_api_key,
            };
            let transfer =
                crate::solana_nonce::prepare(record, &provider, nonce_account, recipient, &amount)?;
            let plan = crate::transactions::TransferPlan::SolanaDurable {
                transfer: Box::new(transfer),
            };
            Ok(json!({"summary":plan.summary(record)?,"plan":plan}))
        }
        Request::InspectOfflineTransfer {
            root,
            vault_id,
            package,
        } => {
            let file = Store::read_only(&root).get(vault_id)?;
            package.inspect(&file.header.metadata.records[0])
        }
        #[cfg(feature = "monero-pc")]
        Request::MoneroCrossPc { .. } => Err(Error::Invalid(
            "Encrypted Monero exchange requires the isolated manual approval service",
        )),
        Request::SignTransfer {
            root,
            host,
            vault_id,
            plan,
            ..
        } => {
            let store = Store::new(&root)?;
            let file = store.get(vault_id)?;
            let record = file.header.metadata.records[0].clone();
            plan.validate(&record)?;
            exchange(
                &store,
                &host,
                "sign_transfer",
                json!({"file":file,"plan":plan}),
                event,
                |response| {
                    let signed: crate::transactions::SignedTransfer =
                        serde_json::from_value(response)?;
                    if signed.plan != plan {
                        return Err(Error::Authentication);
                    }
                    crate::transactions::verify(&signed, &record)?;
                    Ok(json!({"signed":signed,"broadcast":false}))
                },
            )
        }
        Request::BroadcastTransfer {
            root,
            vault_id,
            endpoint,
            tron_api_key,
            signed,
            validate_current,
            fiat,
        } => {
            let file = Store::new(&root)?.get(vault_id)?;
            let record = &file.header.metadata.records[0];
            let provider = crate::balances::Provider {
                network: record.asset.network.clone(),
                endpoint,
                enabled: true,
                tron_api_key,
            };
            crate::transactions::verify(&signed, record)?;
            if validate_current {
                crate::transactions::validate_before_sign(&signed.plan, record, &provider)?;
            }
            let mut entry =
                crate::transfer_journal::before(&root, vault_id, record, &signed, fiat)?;
            let mut result = crate::transactions::broadcast(&signed, record, &provider)?;
            let recorded = crate::transfer_journal::submitted(&root, &mut entry).is_ok();
            result["history_id"] = json!(entry.id);
            result["history_updated"] = json!(recorded);
            Ok(result)
        }
        Request::ResetPairing { root } => {
            Store::new(&root)?;
            for name in ["phone.pairing", "pair.pending"] {
                let path = root.join(name);
                if crate::profile_fs::exists(&path) {
                    crate::profile_fs::remove_file(path)?;
                }
            }
            Ok(json!({"paired":false,"vaults_unchanged":true}))
        }
        Request::Status { root } => {
            let store = Store::new(&root)?;
            Ok(
                json!({"version":env!("CARGO_PKG_VERSION"),"paired":paired_phone(&store).is_ok(),"files":store.list()?,"pending":crate::airgap::pending(&root)?,"root":root}),
            )
        }
        Request::Pair { root, host } => {
            crate::master::Master::require_configured(&root)?;
            Store::new(&root)?;
            if crate::profile_fs::exists(root.join("phone.pairing")) {
                return Err(Error::Invalid(
                    "phone already paired; use recovery on a new desktop profile",
                ));
            }
            if crate::profile_fs::exists(root.join("pair.pending")) {
                crate::profile_fs::remove_file(root.join("pair.pending"))?;
            }
            let listener = protocol::Listener::start(&root, &host, "pair")?;
            let session = listener.challenge.session_id.to_string();
            event(json!({"event":"phone_required","challenge":listener.challenge}));
            let (mut channel, phone, code) = listener.accept(None)?;
            channel.send(&json!({"operation":"pair","session_id":session}))?;
            let response = channel.receive()?;
            if response["session_id"] != session
                || response["operation"] != "pair"
                || response["approved"] != true
            {
                return Err(Error::Authentication);
            }
            let pending = json!({"phone_public":phone,"code":code,"desktop_public":listener.challenge.desktop_public});
            atomic_create(&root.join("pair.pending"), &serde_json::to_vec(&pending)?)?;
            channel.send(
                &json!({"committed":true,"session_id":session,"operation":"pair","code":code}),
            )?;
            Ok(json!({"pending_pair":true,"comparison_code":code}))
        }
        Request::ConfirmPair { root, code } => {
            let store = Store::new(&root)?;
            let pending: Value =
                serde_json::from_slice(&bounded_read(&root.join("pair.pending"), 4096)?)?;
            if code != pending["code"].as_str().ok_or(Error::Authentication)? {
                return Err(Error::Authentication);
            }
            atomic_create(&root.join("phone.pairing"), &serde_json::to_vec(&pending)?)?;
            crate::profile_fs::remove_file(root.join("pair.pending"))?;
            Ok(json!({"paired":paired_phone(&store).is_ok()}))
        }
        Request::Create {
            root,
            host,
            wallet_id,
            name,
            label,
            asset,
            private_key,
            password,
            recovery_policy,
        } => {
            let password = Zeroizing::new(password);
            let private_key = Zeroizing::new(private_key);
            validate_asset(&asset)?;
            let address = crate::addresses::derive_address(&asset.network, &private_key)?;
            let wallet_id = wallet_id.unwrap_or_else(Uuid::new_v4);
            let store = Store::new(&root)?;
            let existing = store.list()?;
            if existing.len() >= MAX_KEYS {
                return Err(Error::Invalid("vault limit reached"));
            }
            if let Some(old) = existing.iter().find(|f| f.header.wallet_id == wallet_id) {
                if old.header.metadata.name != name || old.header.recovery_policy != recovery_policy
                {
                    return Err(Error::Invalid("wallet name or recovery policy mismatch"));
                }
            }
            let record = SecretRecord {
                id: Uuid::new_v4().to_string(),
                label,
                private_key: private_key.to_string(),
                asset,
                address,
            };
            let metadata = Metadata {
                name,
                records: vec![PublicRecord::from(&record)],
            };
            let id = Uuid::new_v4();
            let inner = make_inner(
                id,
                1,
                &metadata,
                &[record],
                &password,
                wallet_id,
                &recovery_policy,
            )?;
            let header = OuterHeader {
                credential_id: None,
                phone_only: false,
                magic: "WalletVault".into(),
                version: VERSION,
                vault_id: id,
                wallet_id,
                recovery_policy,
                revision: 1,
                factor_epoch: 1,
                nonce: String::new(),
                metadata,
            };
            header.validate()?;
            let expected_metadata = header.metadata.clone();
            let expected_policy = header.recovery_policy.clone();
            exchange(
                &store,
                &host,
                "seal",
                json!({"header":header,"inner":encode(&inner)}),
                event,
                |response| {
                    let file: VaultFile = serde_json::from_value(response)?;
                    file.header.validate()?;
                    if file.header.vault_id != id
                        || file.header.wallet_id != wallet_id
                        || file.header.metadata != expected_metadata
                        || file.header.recovery_policy != expected_policy
                        || file.header.revision != 1
                        || file.header.factor_epoch != 1
                    {
                        return Err(Error::Authentication);
                    }
                    store.insert(&file)?;
                    Ok(
                        json!({"created":true,"vault_id":id,"wallet_id":wallet_id,"metadata":file.header.metadata}),
                    )
                },
            )
        }
        Request::Verify {
            root,
            host,
            vault_id,
            password,
        } => open(root, host, vault_id, password, false, event),
        Request::VerifyBatch { .. } => Err(Error::Invalid(
            "Batch verification requires paired USB approval",
        )),
        Request::CheckTpmBinding { root, vault_id } => {
            #[cfg(feature = "tpm-short")]
            {
                let file = Store::read_only(&root)
                    .get(vault_id)
                    .map_err(|error| match error {
                        Error::Json(_) | Error::Authentication | Error::Invalid(_) => {
                            Error::Invalid("Stored wallet record failed integrity validation")
                        }
                        other => other,
                    })?;
                if file.header.version == crate::pc_only::FILE_VERSION {
                    return Err(Error::Invalid(
                        "Verify unlock checks Standard TPM protection after the second factor",
                    ));
                }
                let credential = file.header.credential_id.ok_or(Error::Authentication)?;
                let record = crate::tpm_short::LabRecord::from_vault(&file).map_err(|_| {
                    Error::Invalid("Stored wallet record failed integrity validation")
                })?;
                if crate::master::Credential::read(&root)?.id != credential {
                    return Err(Error::Invalid(
                        "Wallet record credential does not match this profile",
                    ));
                }
                record.check_phone_binding(&root)?;
                record.check_native_binding(credential)?;
                Ok(json!({"binding_checked":true,"unseal_attempted":false}))
            }
            #[cfg(not(feature = "tpm-short"))]
            {
                let _ = (root, vault_id);
                Err(Error::Invalid("Native TPM mode requires Windows"))
            }
        }
        Request::Export {
            root,
            host,
            vault_id,
            password,
        } => open(root, host, vault_id, password, true, event),
        Request::Backup {
            root,
            output,
            wallet_id,
            asset,
        } => Ok(
            json!({"backed_up":Store::new(&root)?.backup(&output,wallet_id,asset.as_ref())?,"output":output}),
        ),
        Request::Restore { root, input } => {
            Ok(json!({"restored":Store::new(&root)?.restore(&input)?}))
        }
        Request::Balance {
            root,
            vault_id,
            endpoint,
            tron_api_key,
        } => {
            let file = Store::read_only(&root).get(vault_id)?;
            let record = &file.header.metadata.records[0];
            let provider = crate::balances::Provider {
                network: record.asset.network.clone(),
                endpoint,
                enabled: true,
                tron_api_key,
            };
            Ok(serde_json::to_value(crate::balances::fetch(
                record, &provider,
            )?)?)
        }
        Request::ValidateAddress {
            root: _,
            network,
            address,
            recipient,
        } => {
            let result = if address.len() > 200 {
                Err(Error::Invalid("Address is too long"))
            } else if recipient {
                crate::addresses::validate_recipient(&network, &address)
            } else {
                crate::addresses::validate_address(&network, &address)
            };
            Ok(json!({"valid":result.is_ok(),"code":result.err().map(|error| error.code())}))
        }
        Request::ProbeProvider {
            root: _,
            network,
            endpoint,
            tron_api_key,
        } => crate::balances::probe(&crate::balances::Provider {
            network,
            endpoint,
            enabled: true,
            tron_api_key,
        }),
    }
}

fn open(
    root: PathBuf,
    host: String,
    id: Uuid,
    password: String,
    export: bool,
    event: &mut impl FnMut(Value),
) -> Result<Value> {
    let password = Zeroizing::new(password);
    let store = Store::new(&root)?;
    let file = store.get(id)?;
    if file.header.phone_only {
        return Err(Error::Invalid(
            "phone-only record cannot be decrypted or exported on desktop",
        ));
    }
    exchange(
        &store,
        &host,
        if export { "export" } else { "verify" },
        json!({"file":file}),
        event,
        |response| {
            let inner = Zeroizing::new(decode(
                response["inner"].as_str().ok_or(Error::Authentication)?,
            )?);
            let records = open_inner(&file, &inner, &password)?;
            if export {
                Ok(json!({"exported":records}))
            } else {
                Ok(json!({"verified":true,"records":records.len(),"vault_id":id}))
            }
        },
    )
}
