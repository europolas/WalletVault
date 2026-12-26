//! One-operation desktop orchestration. No financial plaintext survives a QR/UI wait.
#[cfg(feature = "tpm-short")]
use crate::pc_only::{ApprovalRequest, ProtectionChange};
use crate::{
    crypto::*,
    format::*,
    manual_channel::{self, Approval, Intent},
    service::Request,
    storage::*,
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    path::Path,
    time::{Duration, Instant},
};
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};
#[cfg(feature = "monero-pc")]
#[path = "monero_cross_pc/manual.rs"]
mod monero_cross_pc;

#[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Reply {
    response: String,
}
#[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Password {
    password: String,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Pending {
    header: OuterHeader,
    inner: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    replaces: Option<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    replaced_hash: Option<String>,
}
fn remaining(deadline: Instant) -> Result<Duration> {
    deadline
        .checked_duration_since(Instant::now())
        .filter(|d| !d.is_zero())
        .ok_or(Error::Invalid("manual session expired"))
}
fn get_reply(
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    deadline: Instant,
) -> Result<Reply> {
    let line = read(remaining(deadline)?)?;
    Ok(serde_json::from_str(&line)?)
}
enum ApprovalSession {
    Legacy(Box<manual_channel::DesktopSession>),
    #[cfg(feature = "tpm-short")]
    Tpm {
        session: Box<crate::tpm_short::compact::DesktopSession>,
        file: Box<crate::tpm_short::LabRecord>,
        namespace: Uuid,
    },
}
impl ApprovalSession {
    fn allows_recent_blockhash_refresh(&self) -> bool {
        #[cfg(feature = "tpm-short")]
        if let Self::Tpm { session, .. } = self {
            return session.request.allows_recent_blockhash_refresh();
        }
        false
    }
    fn start(root: &Path, request: &Approval) -> Result<Self> {
        Self::start_with_display(root, request, None)
    }
    fn start_with_display(
        root: &Path,
        request: &Approval,
        display: Option<&crate::organization::Entry>,
    ) -> Result<Self> {
        #[cfg(not(feature = "tpm-short"))]
        let _ = display;
        #[cfg(feature = "tpm-short")]
        if let Approval::Unlock { file, approval } = request {
            if file.header.version == crate::tpm_short::FILE_VERSION {
                let namespace = file.header.credential_id.ok_or(Error::Authentication)?;
                let file = crate::tpm_short::LabRecord::from_vault(file).map_err(|_| {
                    Error::Invalid("Stored wallet record failed integrity validation")
                })?;
                file.check_phone_binding(root)?;
                if matches!(approval, Intent::Verify) {
                    if crate::master::Credential::read(root)?.id != namespace {
                        return Err(Error::Invalid(
                            "Wallet record credential does not match this profile",
                        ));
                    }
                    file.check_native_binding(namespace)?;
                }
                let action = match approval {
                    Intent::Sign { plan } if plan.supports_recent_blockhash_refresh() => {
                        crate::tpm_short::Action::SignSolanaFreshBlockhash { plan: plan.clone() }
                    }
                    Intent::Sign { plan } => crate::tpm_short::Action::Sign { plan: plan.clone() },
                    Intent::Verify => crate::tpm_short::Action::Verify,
                    Intent::ImportKey => crate::tpm_short::Action::Import,
                    Intent::ExportPrivateKey => crate::tpm_short::Action::ExportPrivateKey,
                    Intent::MoneroView => crate::tpm_short::Action::MoneroView,
                    Intent::MoneroExchangeImages { exchange } => {
                        crate::tpm_short::Action::MoneroExchangeImages {
                            exchange: exchange.clone(),
                        }
                    }
                    Intent::ChangeVaultPassword => crate::tpm_short::Action::ChangePassword,
                    _ => return Err(Error::Invalid("Unsupported TPM record action")),
                };
                let (_, channel) = manual_channel::pairing_data(root, false)?;
                let private = manual_channel::identity(root)?;
                let session = crate::tpm_short::compact::DesktopSession::start_with_display(
                    &file,
                    action,
                    &channel,
                    manual_channel::next_counter(root)?,
                    &private,
                    display,
                )?;
                return Ok(Self::Tpm {
                    session: Box::new(session),
                    file: Box::new(file),
                    namespace,
                });
            }
        }
        Ok(Self::Legacy(Box::new(
            manual_channel::DesktopSession::start(root, request)?,
        )))
    }
    fn deadline(&self) -> Instant {
        match self {
            Self::Legacy(s) => s.deadline(),
            #[cfg(feature = "tpm-short")]
            Self::Tpm { session, .. } => session.deadline(),
        }
    }
    fn event(&self, purpose: &str) -> Result<Value> {
        match self {
            Self::Legacy(session) => Ok(
                json!({"event":"manual_required","purpose":purpose,"frames":session.packet.frames()?,"expires_ms":session.packet.expires_ms,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_words":64}),
            ),
            #[cfg(feature = "tpm-short")]
            Self::Tpm { session, .. } => Ok(
                json!({"event":"manual_required","purpose":purpose,"frames":session.request.frames()?,"expires_ms":session.request.expires_ms,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_characters":12,"response_encoding":"base32_no_prefix","tpm_enforced":true}),
            ),
        }
    }
    fn validate_reply(&self, response: &str) -> Result<()> {
        match self {
            Self::Legacy(_) => {
                if crate::manual_words::decode(response)?.len() != 80 {
                    return Err(Error::Invalid("Invalid unlock response length"));
                }
            }
            #[cfg(feature = "tpm-short")]
            Self::Tpm { .. } => crate::tpm_short::compact::validate_response_code(response)
                .map_err(|_| {
                    Error::Invalid("TPM approval response must contain 12 Base32 characters")
                })?,
        }
        Ok(())
    }
    fn finish(self, response: &str) -> Result<Zeroizing<[u8; 32]>> {
        match self {
            Self::Legacy(session) => session.finish(response),
            #[cfg(feature = "tpm-short")]
            Self::Tpm {
                session,
                file,
                namespace,
            } => session.finish_factor(
                &mut crate::tpm_native::NativeGate::bundled(namespace)?,
                &file,
                response,
            ),
        }
    }
}
// A TPM/phone reply alone cannot decrypt the new envelope. Call only once
// the common PC password has been accepted, while holding the profile lock.
fn open_approved(
    file: &VaultFile,
    factor: &[u8; 32],
    _master: &crate::master::Master,
) -> Result<Zeroizing<Vec<u8>>> {
    #[cfg(feature = "tpm-short")]
    if file.header.version == crate::tpm_short::FILE_VERSION {
        return crate::tpm_short::LabRecord::from_vault(file)?
            .open_after_native_approval(factor, _master);
    }
    #[cfg(feature = "tpm-short")]
    if file.header.version == crate::pc_only::FILE_VERSION {
        return crate::pc_only::open_record(file, factor);
    }
    open_outer(file, factor)
}

// A migration is opportunistic. A TPM without ECC storage support, a failed
// readback of the new seal, or a stale snapshot cannot replace the old record.
fn upgrade_legacy_tpm(
    _root: &Path,
    _file: &VaultFile,
    _inner: &[u8],
    _master: &crate::master::Master,
    _deadline: Instant,
) -> Option<bool> {
    #[cfg(feature = "tpm-short")]
    if _file.header.version == crate::tpm_short::FILE_VERSION {
        let old = crate::tpm_short::LabRecord::from_vault(_file).ok()?;
        if !old.legacy_native_seal().ok()? {
            return None;
        }
        let migrate = || -> Result<()> {
            let (_, channel) = manual_channel::pairing_data(_root, false)?;
            let mut gate =
                crate::tpm_native::NativeGate::bundled(_master.id)?.with_master(_master)?;
            let store = Store::read_only(_root);
            old.reseal_native(&mut gate, _inner, &channel, |replacement, auth, gate| {
                remaining(_deadline)?;
                store.replace_tpm_seal(_file, &replacement.clone().as_vault()?, |persisted| {
                    let stored = crate::tpm_short::LabRecord::from_vault(persisted)?;
                    stored.verify_native_readback(gate, auth, _master, _inner)
                })
            })?;
            Ok(())
        };
        return Some(migrate().is_ok());
    }
    None
}

fn read_master(
    root: &Path,
    file: &VaultFile,
    deadline: Instant,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<crate::master::Master> {
    event(
        json!({"event":"secret_required","field":"password","remaining_ms":remaining(deadline)?.as_millis()}),
    );
    let pass: Password = serde_json::from_str(&read(remaining(deadline)?)?)?;
    crate::master::Master::for_file(root, &pass.password, file)
}

#[cfg(feature = "tpm-short")]
fn standard_approval(
    root: &Path,
    file: &VaultFile,
    request: ApprovalRequest<'_>,
    deadline: Instant,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<crate::pc_only::Approval> {
    let master = read_master(root, file, deadline, event, read)?;
    crate::pc_only::authorize(root, master, request, event, read, deadline)
}

fn open_for_operation(
    root: &Path,
    file: &VaultFile,
    intent: Intent,
    purpose: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<(crate::master::Master, Zeroizing<[u8; 32]>, Instant)> {
    #[cfg(feature = "tpm-short")]
    if file.header.version == crate::pc_only::FILE_VERSION {
        let deadline = Instant::now() + Duration::from_secs(600);
        let factor = standard_approval(
            root,
            file,
            ApprovalRequest {
                operation: purpose,
                summary: json!({"record":file.header.metadata.records[0]}),
                bound: &serde_json::to_vec(&file.header)?,
            },
            deadline,
            event,
            read,
        )?;
        return Ok((factor.master, factor.key, deadline));
    }
    let session = ApprovalSession::start(
        root,
        &Approval::Unlock {
            file: file.clone(),
            approval: intent,
        },
    )?;
    let deadline = session.deadline();
    event(approval_event(&session, purpose)?);
    let response = get_reply(read, deadline)?;
    session.validate_reply(&response.response)?;
    let key = session.finish(&response.response)?;
    let master = read_master(root, file, deadline, event, read)?;
    Ok((master, key, deadline))
}

fn approval_event(session: &ApprovalSession, purpose: &str) -> Result<Value> {
    session.event(purpose)
}

#[cfg(feature = "tpm-short")]
fn recover_tpm_usb(
    session: crate::full_backup::RecoverySession,
    root: &Path,
    purpose: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let answer = read_tpm_recovery_reply(&session, purpose, event, read)?;
    session.finish(root, &answer)
}

#[cfg(feature = "tpm-short")]
pub(crate) fn read_tpm_recovery_reply(
    session: &crate::full_backup::RecoverySession,
    purpose: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Zeroizing<String>> {
    let deadline = Instant::now() + session.remaining()?;
    let transport = crate::usb_return::Session::new(&serde_json::to_string(&session.packet)?)?;
    event(
        json!({"event":"manual_required","purpose":purpose,"file_comparison_required":true,"frames":[],"desktop_public":session.packet.desktop_public,"response_transport":"encrypted_usb_file","request_file":transport.request().text()?,"request_hash":transport.request().hash()?,"remaining_ms":remaining(deadline)?.as_millis(),"response_expected":true}),
    );
    #[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
    #[serde(deny_unknown_fields)]
    struct RestoreFileReply {
        response: String,
        file_compared: bool,
    }
    let incoming: RestoreFileReply = serde_json::from_str(&read(remaining(deadline)?)?)?;
    if !incoming.file_compared {
        return Err(Error::Invalid(
            "Compare the recovery response file code on both devices",
        ));
    }
    transport.open(&incoming.response)
}

#[cfg(feature = "tpm-short")]
fn verify_batch_standard(
    root: &Path,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let files = Store::new(root)?.list()?;
    let selected: Vec<_> = files
        .iter()
        .filter(|file| file.header.version == crate::pc_only::FILE_VERSION)
        .collect();
    let first = selected.first().ok_or(Error::Invalid(
        "This profile has no Standard wallet records",
    ))?;
    let deadline = Instant::now() + Duration::from_secs(600);
    let factor = standard_approval(
        root,
        first,
        ApprovalRequest {
            operation: "verify_batch",
            summary: json!({"count":selected.len()}),
            bound: &serde_json::to_vec(&selected)?,
        },
        deadline,
        event,
        read,
    )?;
    let mut verified = Vec::new();
    for file in selected {
        let inner = crate::pc_only::open_record(file, &factor.key)?;
        with_inner_records_until(file, &inner, factor.master.token(), Some(deadline), |_| {
            Ok(())
        })?;
        verified.push(file.header.vault_id);
    }
    Ok(
        json!({"verified":verified,"total":files.len(),"eligible":verified.len(),"incomplete":verified.len()!=files.len()}),
    )
}

#[cfg(feature = "tpm-short")]
fn verify_batch_usb(
    root: &Path,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    use crate::{tpm_short::FILE_VERSION, verify_batch};
    let credential = crate::master::Credential::read(root)?.id;
    let mut files = Store::new(root)?.list()?;
    let total = files.len();
    files
        .retain(|f| f.header.version == FILE_VERSION && f.header.credential_id == Some(credential));
    if !(1..=verify_batch::MAX_MEMBERS).contains(&files.len()) {
        return Err(Error::Invalid("Batch verification supports up to 32 native TPM records. Use individual verification for other records."));
    }
    files.sort_unstable_by_key(|file| file.header.vault_id);
    let organization = crate::organization::load(root)?;
    let mut sessions = Vec::with_capacity(files.len());
    let mut members = Vec::with_capacity(files.len());
    let mut batch_header = None;
    for file in &files {
        let display = crate::organization::effective(file, &organization);
        let session = ApprovalSession::start_with_display(
            root,
            &Approval::Unlock {
                file: file.clone(),
                approval: Intent::Verify,
            },
            Some(&display),
        )?;
        let ApprovalSession::Tpm {
            session: compact, ..
        } = &session
        else {
            return Err(Error::Authentication);
        };
        let request = &compact.request;
        batch_header.get_or_insert_with(|| {
            (
                request.desktop_public.clone(),
                request.issued_ms,
                request.expires_ms,
            )
        });
        members.push(request.text()?);
        sessions.push(session);
    }
    let (desktop_public, issued_ms, expires_ms) = batch_header.ok_or(Error::Authentication)?;
    let batch = verify_batch::Batch {
        protocol: verify_batch::PROTOCOL.into(),
        desktop_public,
        issued_ms,
        expires_ms,
        members,
    };
    let (_, channel) = manual_channel::pairing(root, false)?;
    let transport = crate::usb_return::Session::new_authenticated(
        &serde_json::to_string(&batch)?,
        Some(&channel),
    )?;
    let deadline = sessions.first().ok_or(Error::Authentication)?.deadline();
    event(json!({
        "event":"manual_required","purpose":"verify_batch","frames":[],
        "remaining_ms":remaining(deadline)?.as_millis(),"response_expected":true,
        "response_transport":"encrypted_usb_file","file_comparison_required":false,
        "request_file":transport.request().text()?,"request_hash":transport.request().hash()?,
        "record_count":files.len()
    }));
    #[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
    #[serde(deny_unknown_fields)]
    struct UsbReply {
        response: String,
        #[serde(rename = "file_compared")]
        _file_compared: bool,
    }
    let reply: UsbReply = serde_json::from_str(&read(remaining(deadline)?)?)?;
    let codes = transport.open(&reply.response)?;
    let codes: Vec<_> = codes.split('\n').collect();
    if codes.len() != sessions.len() {
        return Err(Error::Authentication);
    }
    for (session, code) in sessions.iter().zip(&codes) {
        session.validate_reply(code)?;
    }
    let mut authorized = Vec::new();
    let mut last_failure = Error::Authentication;
    for ((file, session), code) in files.iter().zip(sessions).zip(codes) {
        remaining(deadline)?;
        match session.finish(code) {
            Ok(key) => authorized.push((file, key)),
            Err(error @ Error::Tpm { .. }) => return Err(error),
            Err(error) => last_failure = error,
        }
    }
    if authorized.is_empty() {
        return Err(last_failure);
    }
    // The validated phone reply can only be used for this session and these
    // records. Keep the original deadline and bound PC-password retries.
    let mut rejected = 0;
    let master = loop {
        event(json!({
            "event":"secret_required","field":"password",
            "remaining_ms":remaining(deadline)?.as_millis(),
            "confirmed_count":authorized.len(),"password_rejected":rejected>0
        }));
        let password: Password = serde_json::from_str(&read(remaining(deadline)?)?)?;
        match crate::master::Master::load(root, &password.password) {
            Ok(master) if master.id == credential => break master,
            Ok(_) => return Err(Error::Authentication),
            Err(error) if error.code() == "PASSWORD_NOT_ACCEPTED" && rejected < 2 => rejected += 1,
            Err(error) => return Err(error),
        }
    };
    let mut verified = Vec::with_capacity(authorized.len());
    for (file, key) in authorized {
        remaining(deadline)?;
        let inner = open_approved(file, &key, &master);
        drop(key);
        if let Ok(inner) = inner {
            if with_inner_records_until(file, &inner, master.token(), Some(deadline), |_| Ok(()))
                .is_ok()
            {
                upgrade_legacy_tpm(root, file, &inner, &master, deadline);
                verified.push(file.header.vault_id);
            }
        }
    }
    remaining(deadline)?;
    let incomplete = verified.len() != total;
    Ok(json!({
        "verified":verified,"total":total,"eligible":files.len(),"incomplete":incomplete,
        "error":if incomplete { "Some addresses still require individual verification." } else { "" }
    }))
}

fn read_pending(path: &Path) -> Result<Pending> {
    let protected = bounded_read(path, MAX_DOCUMENT)?;
    let plain = wv_platform::unprotect_local(&protected)?;
    Ok(serde_json::from_slice(&plain)?)
}
pub fn pending(root: &Path) -> Result<Vec<Value>> {
    let dir = root.join("manual/pending");
    if !crate::profile_fs::exists(&dir) {
        return Ok(vec![]);
    }
    let mut result = vec![];
    for entry in crate::profile_fs::read_dir(dir)? {
        let entry = entry?;
        if entry.path().extension().is_none_or(|e| e != "json") {
            continue;
        }
        if !entry.file_type()?.is_file() {
            return Err(Error::Invalid("pending record is not a regular file"));
        }
        let p = read_pending(&entry.path())?;
        p.header.validate()?;
        if entry.file_name().to_string_lossy() != format!("{}.json", p.header.vault_id) {
            return Err(Error::Authentication);
        }
        result.push(json!({"vault_id":p.header.vault_id,"name":p.header.metadata.name,"label":p.header.metadata.records[0].label,"mode":if p.replaces.is_some(){"manual_rotation"}else{"manual_create"}}));
        if result.len() > MAX_KEYS {
            return Err(Error::Invalid("too many pending creations"));
        }
    }
    Ok(result)
}
fn private_input(network: &Network, input: Zeroizing<String>) -> Result<Zeroizing<String>> {
    if input.is_empty() {
        return crate::phone::generate_private_key(network);
    }
    if let Some(words) = input.strip_prefix("monero25:") {
        if *network != Network::Monero {
            return Err(Error::Invalid("Monero words require Monero network"));
        }
        return crate::monero_keys::from_legacy_words(words);
    }
    if *network == Network::Monero {
        #[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
        #[serde(deny_unknown_fields)]
        struct MoneroImport {
            kind: String,
            #[serde(default)]
            words: String,
            restore_height: u64,
        }
        if let Ok(import) = serde_json::from_str::<MoneroImport>(&input) {
            let generated = match import.kind.as_str() {
                "monero_generate" if import.words.is_empty() => crate::monero_keys::generate()?,
                "monero25" => crate::monero_keys::from_legacy_words(&import.words)?,
                _ => return Err(Error::Invalid("unsupported Monero import wrapper")),
            };
            let mut keys: crate::monero_keys::MoneroKeys = serde_json::from_str(&generated)?;
            keys.restore_height = import.restore_height;
            return Ok(Zeroizing::new(serde_json::to_string(&keys)?));
        }
        return Ok(input);
    }
    if input.starts_with('{') {
        #[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
        #[serde(deny_unknown_fields)]
        struct Words {
            kind: String,
            words: String,
            passphrase: String,
        }
        let parsed: Words = serde_json::from_str(&input)?;
        if parsed.kind != "bip39" {
            return Err(Error::Invalid("unsupported private key import"));
        }
        return crate::mnemonic::derive(&parsed.words, &parsed.passphrase, network);
    }
    Ok(input)
}
fn import_error(error: Error, code: &'static str, fallback: &'static str) -> Error {
    match error {
        Error::Invalid(message) => Error::ImportInput { code, message },
        Error::Json(_) => Error::ImportInput {
            code,
            message: fallback,
        },
        other => other,
    }
}

fn prepare_import(
    network: &Network,
    input: Zeroizing<String>,
) -> Result<(Zeroizing<String>, String)> {
    #[derive(Deserialize)]
    struct ImportKind<'a> {
        kind: &'a str,
    }

    let (code, message) = if input.starts_with("monero25:")
        || input.starts_with('{')
            && (network != &Network::Monero
                || serde_json::from_str::<ImportKind>(&input)
                    .ok()
                    .is_some_and(|value| value.kind == "monero25"))
    {
        (
            "IMPORT_RECOVERY_WORDS_INVALID",
            "Enter valid recovery words for the selected key source.",
        )
    } else {
        (
            "IMPORT_PRIVATE_KEY_INVALID",
            "Enter a valid private key in the selected network's format.",
        )
    };
    let private =
        private_input(network, input).map_err(|error| import_error(error, code, message))?;
    let address = crate::addresses::derive_address(network, &private)
        .map_err(|error| import_error(error, code, message))?;
    Ok((private, address))
}
#[allow(clippy::too_many_arguments)]
fn create_common(
    root: &Path,
    wallet_id: Option<Uuid>,
    name: String,
    label: String,
    asset: Asset,
    password: Zeroizing<String>,
    input: Zeroizing<String>,
    policy: &str,
    approve: bool,
    transfer_tokens: bool,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    validate_asset(&asset).map_err(|error| {
        import_error(
            error,
            "IMPORT_ASSET_INVALID",
            "Check the selected asset, contract / mint, and decimal places.",
        )
    })?;
    if policy != "strict_pin" {
        return Err(Error::Invalid(
            "All new WalletVault records use the same recoverable vault protection",
        ));
    }
    #[cfg(feature = "tpm-short")]
    let standard = crate::pc_only::enabled(root);
    #[cfg(not(feature = "tpm-short"))]
    let standard = false;
    if !standard && !crate::offline_keys::capable(root) {
        return Err(Error::Invalid(
            "Pair phone with this version once to provision offline encryption public keys",
        ));
    }
    let store = Store::new(root)?;
    let existing = store.list()?;
    let aliases = if transfer_tokens {
        if !cfg!(feature = "tpm-short")
            || approve
            || !input.is_empty()
            || asset.contract.is_some()
            || !matches!(
                asset.network,
                Network::Ethereum | Network::Base | Network::Arbitrum | Network::Tron
            )
            || !label.starts_with("Reserve Transfer ")
            || label
                .split(' ')
                .nth(2)
                .and_then(|id| Uuid::parse_str(id).ok())
                .is_none()
        {
            return Err(Error::Invalid(
                "token entries require a new Transfer reserve",
            ));
        }
        let catalog: Vec<Asset> =
            serde_json::from_str(include_str!("../../../apps/windows/TokenAssets.json"))?;
        catalog
            .into_iter()
            .filter(|a| a.network == asset.network && a.contract.is_some())
            .collect::<Vec<_>>()
    } else {
        vec![]
    };
    if existing.len() + aliases.len() >= MAX_KEYS {
        return Err(Error::Invalid("Vault limit reached"));
    }
    let wallet_id = wallet_id.unwrap_or_else(Uuid::new_v4);
    for f in &existing {
        if f.header.wallet_id == wallet_id && f.header.metadata.name != name {
            return Err(Error::Invalid("Wallet name mismatch"));
        }
    }
    let master = crate::master::Master::load(root, &password)?;
    drop(password);
    #[cfg(feature = "tpm-short")]
    if !approve {
        crate::address_protection::prepare::preflight(
            root,
            &label,
            wallet_id,
            &name,
            &asset,
            standard,
            1 + aliases.len(),
        )?;
    }
    let new_address = input.is_empty();
    if standard && approve && !new_address {
        // Reject malformed imports before requesting a second factor. Keep no
        // derived plaintext through authorization.
        prepare_import(&asset.network, Zeroizing::new(input.to_string()))?;
    }
    #[cfg(feature = "tpm-short")]
    let (master, pc_key) = if standard {
        let result = crate::pc_only::authorize(
            root,
            master,
            ApprovalRequest {
                operation: "create",
                summary: json!({"asset":asset.symbol}),
                bound: &[],
            },
            event,
            read,
            Instant::now() + Duration::from_secs(600),
        )?;
        (result.master, Some(result.key))
    } else {
        (master, None)
    };
    let id = Uuid::new_v4();
    let factor = random_key();
    let (header, inner, linked) = {
        let (private, address) = if approve && !new_address {
            prepare_import(&asset.network, input)?
        } else {
            let private = private_input(&asset.network, input)?;
            let address = crate::addresses::derive_address(&asset.network, &private)?;
            (private, address)
        };
        let evm = matches!(
            asset.network,
            crate::format::Network::Ethereum
                | crate::format::Network::Base
                | crate::format::Network::Arbitrum
        );
        if let Some(record)=existing.iter().flat_map(|file| &file.header.metadata.records).find(|record| {
            record.asset.network == asset.network &&
                (record.asset.contract == asset.contract || evm && matches!((&record.asset.contract,&asset.contract),(Some(a),Some(b)) if a.eq_ignore_ascii_case(b))) &&
                (if evm {record.address.eq_ignore_ascii_case(&address)} else {record.address==address})
        }) {
            return Err(Error::DuplicateRecord(if record.label.is_empty(){record.asset.symbol.clone()}else{record.label.clone()}));
        }
        let record = SecretRecord {
            id: Uuid::new_v4().to_string(),
            address,
            private_key: private.to_string(),
            asset,
            label,
        };
        drop(private);
        let header = OuterHeader {
            credential_id: Some(master.id),
            magic: "WalletVault".into(),
            version: {
                #[cfg(feature = "tpm-short")]
                {
                    if standard {
                        crate::pc_only::FILE_VERSION
                    } else if crate::tpm_profile::enabled(root) {
                        crate::tpm_short::FILE_VERSION
                    } else {
                        crate::offline_keys::VERSION
                    }
                }
                #[cfg(not(feature = "tpm-short"))]
                {
                    crate::offline_keys::VERSION
                }
            },
            vault_id: id,
            wallet_id,
            recovery_policy: "strict_pin".into(),
            revision: 1,
            factor_epoch: 1,
            nonce: encode(&random_key()[..24]),
            metadata: Metadata {
                name,
                records: vec![PublicRecord::from(&record)],
            },
            phone_only: false,
        };
        header.validate()?;
        let inner = make_inner_for_header(&header, std::slice::from_ref(&record), master.token())?;

        #[cfg(feature = "monero-pc")]
        crate::monero_pc::initialize(root, id, &record, new_address)?;
        #[cfg(not(feature = "monero-pc"))]
        let _ = new_address;
        // A token companion uses the same signing address but its own ID,
        // nonce, encrypted file and backup capsule. No private material crosses IPC.
        let mut linked = Vec::new();
        for token in aliases {
            let mut r = record.clone();
            r.id = Uuid::new_v4().to_string();
            r.label = format!("Transfer asset {id} {}", token.symbol);
            r.asset = token;
            let mut h = header.clone();
            h.vault_id = Uuid::new_v4();
            h.nonce = encode(&random_key()[..24]);
            h.metadata.records = vec![PublicRecord::from(&r)];
            h.validate()?;
            let payload = make_inner_for_header(&h, std::slice::from_ref(&r), master.token())?;
            linked.push((h, payload));
        }
        (header, inner, linked)
    };
    let seal = |header: OuterHeader, inner: &[u8]| -> Result<VaultFile> {
        #[cfg(feature = "tpm-short")]
        {
            if let Some(key) = &pc_key {
                crate::pc_only::seal_record(header, inner, key)
            } else if header.version == crate::tpm_short::FILE_VERSION {
                let (pairing, channel) = manual_channel::pairing_data(root, false)?;
                let issuer = pairing["desktop_public"]
                    .as_str()
                    .ok_or(Error::Authentication)?;
                let mut gate = crate::tpm_native::NativeGate::bundled(
                    header.credential_id.ok_or(Error::Authentication)?,
                )?
                .with_master(&master)?;
                crate::tpm_short::LabRecord::create(
                    &mut gate,
                    header,
                    inner,
                    issuer,
                    &channel,
                    crate::tpm_profile::recipient(root)?,
                )?
                .as_vault()
            } else {
                crate::offline_keys::seal(root, header, inner, &factor)
            }
        }
        #[cfg(not(feature = "tpm-short"))]
        crate::offline_keys::seal(root, header, inner, &factor)
    };
    let file = seal(header, &inner)?;
    let companions = linked
        .into_iter()
        .map(|(h, payload)| seal(h, &payload))
        .collect::<Result<Vec<_>>>()?;
    drop(master);
    drop(inner);
    drop(factor);
    // Every financial plaintext input has been released before a phone/UI wait.
    if approve && !standard {
        let session = ApprovalSession::start(
            root,
            &Approval::Unlock {
                file: file.clone(),
                approval: Intent::ImportKey,
            },
        )?;
        let deadline = session.deadline();
        event(approval_event(&session, "import_key")?);
        let reply = get_reply(read, deadline)?;
        let key = session.finish(&reply.response)?;
        #[cfg(feature = "tpm-short")]
        let enrolled_tpm = file.header.version == crate::tpm_short::FILE_VERSION;
        #[cfg(not(feature = "tpm-short"))]
        let enrolled_tpm = false;
        // The helper checked the fresh TPM seed against the sealed envelope.
        // Ordinary legacy creation still checks the returned outer key.
        if !enrolled_tpm {
            let _still_encrypted = open_outer(&file, &key)?;
        }
        remaining(deadline)?;
    }
    // Publish the native member last. A partial write cannot complete the batch.
    for companion in &companions {
        store.insert(companion)?;
    }
    store.insert(&file)?;
    Ok(
        json!({"vault_id":id,"wallet_id":wallet_id,"metadata":file.header.metadata,"double_encrypted":true,"phone_required_during_creation":approve,"financial_key_on_phone":false,"common_credential":true}),
    )
}
/// `read` must enforce its deadline independently; CLI uses recv_timeout, UI also cancels.
pub fn execute_usb(
    request: Request,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    use std::cell::RefCell;
    let transport_root = request.root().to_owned();
    let qr_enrollment = matches!(request, Request::PairQrHybrid { .. });
    let pending = RefCell::new(None::<Result<crate::usb_return::Session>>);
    let mut optical = |mut message: Value| {
        if message["event"] == "manual_required"
            && message["response_transport"] != "encrypted_usb_file"
        {
            let result = (|| -> Result<crate::usb_return::Session> {
                let frames = message["frames"].as_array().ok_or(Error::Authentication)?;
                #[cfg(feature = "tpm-short")]
                let compact = message["tpm_enforced"] == true;
                #[cfg(not(feature = "tpm-short"))]
                let compact = false;
                let inner = if compact {
                    #[cfg(feature = "tpm-short")]
                    {
                        let [frame] = frames.as_slice() else {
                            return Err(Error::Authentication);
                        };
                        crate::tpm_short::compact::Request::from_frame(
                            frame.as_str().ok_or(Error::Authentication)?,
                        )?
                        .text()?
                    }
                    #[cfg(not(feature = "tpm-short"))]
                    return Err(Error::Authentication);
                } else {
                    let mut collector = crate::airgap::Collector::default();
                    let mut inner = None;
                    for frame in frames {
                        inner = collector.push(frame.as_str().ok_or(Error::Authentication)?)?;
                    }
                    inner.ok_or(Error::Authentication)?
                };
                let raw: Value = serde_json::from_str(&inner)?;
                let channel = if crate::usb_return::is_paired_protocol(
                    raw["protocol"].as_str().unwrap_or(""),
                ) {
                    Some(manual_channel::pairing(&transport_root, false)?.1)
                } else {
                    None
                };
                let session = crate::usb_return::Session::new_authenticated(
                    &inner,
                    channel.as_ref().map(|s| s.as_slice()),
                )?;
                message["frames"] = if compact {
                    json!([])
                } else {
                    json!(session.request().frames()?)
                };
                message["response_transport"] = json!("encrypted_usb_file");
                message["request_file"] = json!(session.request().text()?);
                if qr_enrollment {
                    message["qr_enrollment"] = json!(true);
                }
                message["request_hash"] = json!(session.request().hash()?);
                let inner: Value = serde_json::from_str(&session.request().request)?;
                message["file_comparison_required"] =
                    json!(!crate::usb_return::is_paired_protocol(
                        inner["protocol"].as_str().unwrap_or("")
                    ));
                message["response_expected"] = json!(true);
                message
                    .as_object_mut()
                    .ok_or(Error::Authentication)?
                    .remove("response_words");
                message
                    .as_object_mut()
                    .ok_or(Error::Authentication)?
                    .remove("response_payload_bytes");
                if compact {
                    message
                        .as_object_mut()
                        .ok_or(Error::Authentication)?
                        .remove("response_characters");
                    message
                        .as_object_mut()
                        .ok_or(Error::Authentication)?
                        .remove("response_encoding");
                }
                Ok(session)
            })();
            if result.is_ok() {
                event(message);
            }
            *pending.borrow_mut() = Some(result);
        } else {
            event(message);
        }
    };
    let mut input = |deadline: Duration| -> Result<Zeroizing<String>> {
        let session = pending.borrow_mut().take();
        if let Some(session) = session {
            let session = session?;
            #[derive(Deserialize)]
            #[serde(deny_unknown_fields)]
            struct FileReply {
                response: String,
                file_compared: bool,
            }
            let raw = read(deadline)?;
            let reply: FileReply = serde_json::from_str(&raw)?;
            let inner: Value = serde_json::from_str(&session.request().request)?;
            let first_trust =
                !crate::usb_return::is_paired_protocol(inner["protocol"].as_str().unwrap_or(""));
            if first_trust && !reply.file_compared {
                return Err(Error::Invalid(
                    "Compare the USB file code on both devices before import",
                ));
            }
            let response = session.open(&reply.response)?;
            Ok(Zeroizing::new(serde_json::to_string(
                &json!({"response":*response}),
            )?))
        } else {
            read(deadline)
        }
    };
    execute_inner(request, &mut optical, &mut input, true)
}
pub fn execute(
    request: Request,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    if matches!(request, Request::PairQrHybrid { .. }) {
        execute_usb(request, event, read)
    } else {
        execute_inner(request, event, read, false)
    }
}
fn execute_inner(
    mut request: Request,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    usb_pair: bool,
) -> Result<Value> {
    // Public snapshots never mutate or reconcile profile state. A long Monero
    // scan must not monopolize unrelated balance/history/metadata queries.
    let snapshot_read = match &request {
        Request::ListRecipients { .. }
        | Request::TransferHistory { .. }
        | Request::CheckTpmBinding { .. }
        | Request::AddressHistory { .. }
        | Request::ProbeProvider { .. }
        | Request::ValidateAddress { .. }
        | Request::InspectOfflineTransfer { .. } => true,
        Request::Balance { root, vault_id, .. }
        | Request::PrepareTransfer { root, vault_id, .. }
        | Request::PrepareOfflineTransfer { root, vault_id, .. } => {
            Store::read_only(root)
                .get(*vault_id)?
                .header
                .metadata
                .records[0]
                .asset
                .network
                != crate::format::Network::Monero
        }
        _ => false,
    };
    if snapshot_read {
        return match request {
            Request::ListRecipients { root } => crate::address_book::list(&root),
            // Preserve desktop transfer fields on this read-only path. The
            // standalone service does not support registered transfers.
            req @ Request::PrepareTransfer { .. } => crate::service::prepare_snapshot(req, true),
            other => crate::service::execute(other, event),
        };
    }
    let _profile_lock = match crate::storage::profile_lock(request.root()) {
        Ok(lock) => lock,
        Err(error) => {
            request.clear_secrets();
            return Err(error);
        }
    };
    let unified_setup = matches!(&request, Request::SetupPhone { .. });
    match request {
        #[cfg(feature="monero-pc")]
        Request::MoneroCrossPc {root,vault_id,command}=>monero_cross_pc::execute(&root,vault_id,command,event,read),
        Request::CheckPairingType { root } => {
            let session = crate::phone_maintenance::PairingCheck::start(&root, usb_pair)?;
            let deadline = Instant::now() + session.remaining()?;
            let mut message = json!({"event":"manual_required","purpose":"check_pairing_type",
                "frames":crate::airgap::single_frame(&session.request()?)?,
                "remaining_ms":session.remaining()?.as_millis(),"response_expected":true});
            if !usb_pair {
                message["response_characters"] = json!(12);
                message["response_encoding"] = json!("base32_no_prefix");
            }
            event(message);
            let reply = get_reply(read, deadline)?;
            session.finish(&reply.response)?;
            event(json!({"event":"secret_required","field":"password","remaining_ms":remaining(deadline)?.as_millis()}));
            let password: Password = serde_json::from_str(&read(remaining(deadline)?)?)?;
            crate::master::Master::load(&root, &password.password)?;
            remaining(deadline)?;
            Ok(json!({"pairing_type_verified":true,"financial_keys_opened":false}))
        }
        Request::PhoneMaintenance {root,require_pc_confirmation}=>{
            let session=crate::phone_maintenance::DesktopSession::start(&root)?;let deadline=Instant::now()+session.remaining()?;
            event(json!({"event":"manual_required","purpose":"change_pin","frames":crate::airgap::frame(&session.packet.text()?)?,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_payload_bytes":32}));
            let reply = get_reply(read, deadline)?;
            let receipt = session.finish(&reply.response)?;
            if require_pc_confirmation {
                event(json!({"event":"secret_required","field":"password","remaining_ms":remaining(deadline)?.as_millis()}));
                let password: Password = serde_json::from_str(&read(remaining(deadline)?)?)?;
                crate::master::Master::load(&root, &password.password)?;
            }
            Ok(receipt)
        }
        Request::AppReset {root,password,mode,recovery_phrase,delete_monero,authorize_server_only}=>{
            let password=Zeroizing::new(password);let phrase=Zeroizing::new(recovery_phrase);
            if authorize_server_only && !crate::profile_fs::is_memory(&root) { return Err(Error::Authentication); }
            match mode.as_str(){
                "lost_phone" if authorize_server_only=>crate::app_reset::authorize_server_with_phrase(&root,&password,&phrase,delete_monero),
                "lost_phone"=>crate::app_reset::lost_phone(&root,&password,&phrase,delete_monero),
                "resume"=>crate::app_reset::resume(&root,&password),
                "unpaired" if authorize_server_only=>crate::app_reset::authorize_server_unpaired(&root,&password,delete_monero),
                "unpaired"=>crate::app_reset::unpaired(&root,&password,delete_monero),
                "enroll"|"phone"=>{
                    let mut session=crate::app_reset::Session::start_scoped(&root,&password,mode=="enroll",delete_monero,authorize_server_only)?;drop(password);drop(phrase);
                    let deadline=Instant::now()+session.remaining()?;
                    event(json!({"event":"manual_required","purpose":"app_reset","server_only":authorize_server_only,"frames":crate::airgap::frame(&serde_json::to_string(&session.packet)?)?,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_payload_bytes":96}));
                    let reply=get_reply(read,deadline)?;
                    if authorize_server_only && mode=="phone" { return session.authorize_server(&reply.response); }
                    if session.accept_prepare(&root,&reply.response)? {return Ok(json!({"reset_recovery_enrolled":true,"reset_complete":false}));}
                    event(json!({"event":"manual_required","purpose":"app_reset_commit","frames":crate::airgap::frame(&serde_json::to_string(&session.packet)?)?,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_payload_bytes":32}));
                    let reply=get_reply(read,deadline)?;session.accept_commit(&root,&reply.response)
                },
                _=>Err(Error::Invalid("Unknown reset mode"))
            }
        }
        Request::ReplacePhone { root } => {
            let session=crate::replace_phone::Session::start(&root)?;
            let deadline=Instant::now()+session.remaining()?;
            event(json!({"event":"manual_required","purpose":"replace_phone","frames":crate::airgap::frame(&serde_json::to_string(&session.packet)?)?,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_payload_bytes":32}));
            let reply=get_reply(read,deadline)?;session.finish(&reply.response)
        }
        #[cfg(feature = "tpm-short")]
        Request::RebindTpmRecords { root, password } => {
            let password = Zeroizing::new(password);
            if !usb_pair {
                return Err(Error::Invalid("Re-bind TPM records using encrypted USB recovery"));
            }
            let session = crate::full_backup::RecoverySession::start_rebind(&root, &password)?;
            drop(password);
            recover_tpm_usb(session, &root, "rebind_tpm_records", event, read)
        }
        #[cfg(feature = "tpm-short")]
        Request::ConfigurePcProtection { root, password, operation, method, policy, delay_days } => {
            let password = Zeroizing::new(password);
            let change = ProtectionChange { action: &operation, method: &method, rules: policy, delay_days };
            crate::pc_only::configure(&root, &password, change, event, read)
        }
        Request::SetPcPassword { root, password } => { let password=Zeroizing::new(password);crate::master::Master::create(&root,&password)?;Ok(json!({"master_password_configured":true})) },
        Request::StoragePasswordCheck {root,password} => { let password=Zeroizing::new(password);crate::master::Master::load(&root,&password)?; Ok(json!({"verified":true})) },
        Request::UpdateRecord {root,vault_id,expected_revision,organization_revision,password,label,wallet_id}=>{let password=Zeroizing::new(password);crate::organization::update(&root,vault_id,expected_revision,organization_revision,&password,label,wallet_id)},
        Request::DeleteRecord {root,vault_id,expected_revision,password}=>{let password=Zeroizing::new(password);crate::organization::delete(&root,vault_id,expected_revision,&password)},
        Request::ListRecipients { root } => crate::address_book::list(&root),
        Request::SaveRecipient { root, id, expected_revision, recipient } => crate::address_book::save(&root,id,expected_revision,recipient),
        Request::DeleteRecipient { root, id, expected_revision } => crate::address_book::delete(&root,id,expected_revision),
        #[cfg(feature="tpm-short")]
        Request::EnableTpm{root}=>{
            crate::master::Master::require_configured(&root)?;
            if !usb_pair{return Err(Error::Invalid("Connect USB once to enable short TPM approvals; daily payments use QR"));}
            crate::tpm_native::NativeGate::preflight()?;
            let session=crate::tpm_profile::Session::start(&root)?;
            let deadline=Instant::now()+session.remaining()?;
            event(json!({"event":"manual_required","purpose":"enable_tpm","frames":session.request.frames()?,"expires_ms":session.request.expires_ms,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true}));
            let reply=get_reply(read,deadline)?;
            session.finish(&root,&reply.response)?;
            Ok(json!({"tpm_short_enabled":true,"daily_response_characters":12,"daily_usb_required":false,"financial_keys_opened":false}))
        }

        Request::Pair { root, .. } | Request::PairQrHybrid { root } | Request::SetupPhone { root } => {
            crate::master::Master::require_configured(&root)?;
            if unified_setup {
                if !usb_pair { return Err(Error::Invalid("Connect USB for the one-time complete setup")); }
                #[cfg(not(feature="tpm-short"))]
                return Err(Error::Invalid("TPM setup is not enabled in this build"));
                #[cfg(feature="tpm-short")]
                crate::tpm_native::NativeGate::preflight()?;
            }
            let mut pair = manual_channel::PairSession::start_compact(&root)?;
            if unified_setup { pair.challenge.protocol = "WalletVault/ManualPair/6".into(); }
            let deadline = pair.deadline();
            event(
                json!({"event":"manual_required","purpose":"pair","frames":pair.challenge.frames()?,"expires_ms":pair.challenge.expires_ms,"remaining_ms":pair.remaining()?.as_millis(),"response_expected":true,"response_words":64,"response_payload_bytes":80}),
            );
            let reply = get_reply(read, deadline)?;
            let pending = pair.finish(&root, &reply.response)?;
            if !usb_pair {
            let confirmation = manual_channel::DesktopSession::start(
                &root,
                &Approval::ConfirmPair {
                    comparison_code: pending["comparison_code"]
                        .as_str()
                        .ok_or(Error::Authentication)?
                        .into(),
                },
            )?;
            event(
                json!({"event":"manual_required","purpose":"confirm_pair","frames":confirmation.packet.frames()?,"remaining_ms":remaining(deadline)?.as_millis(),"response_expected":false,"comparison_code":pending["comparison_code"]}),
            );
            #[derive(Deserialize)]
            #[serde(deny_unknown_fields)]
            struct Ack {
                acknowledged: bool,
            }
            let ack: Ack = serde_json::from_str(&read(remaining(deadline)?)?)?;
            remaining(deadline)?;
            if !ack.acknowledged {
                return Err(Error::Invalid("pairing not confirmed"));
            }
            }
            let saved = bounded_read(&root.join("pair.pending"), 4096)?;
            remaining(deadline)?;
            let finish = || {
                atomic_create(&root.join("phone.pairing"), &saved)?;
                crate::profile_fs::remove_file(root.join("pair.pending"))?;
                Ok(())
            };
            if crate::profile_fs::is_memory(&root) { crate::profile_fs::restore_transaction(finish)?; }
            else { finish()?; }
            Ok(
                json!({"paired":true,"transport":if usb_pair { "x_wing_encrypted_response" } else { "manual_noise_kn_psk0" },"comparison_code":pending["comparison_code"]}),
            )
        }
        #[cfg(feature="tpm-short")]
        Request::AuditBackup{root,input,vault_id,password,reserve} => crate::address_protection::audit_current(
            &root,&input,vault_id,reserve,Zeroizing::new(password),event,read),
        Request::BackupFull {
            root,
            output,
            password,
        } => {
            let password = Zeroizing::new(password);
            #[cfg(feature = "tpm-short")]
            if crate::pc_only::enabled(&root) {
                return crate::pc_only::create_backup(&root, &output, &password, event, read);
            }
            crate::full_backup::create(&root, &output, &password)
        }
        Request::RestoreFull {
            root,
            input,
            password,
        } => {
            let password = Zeroizing::new(password);
            #[cfg(feature = "tpm-short")]
            if crate::pc_only::is_backup(&input)? {
                return crate::pc_only::restore_backup(&root, &input, &password, event, read);
            }
            let session = crate::full_backup::RecoverySession::start(&root, &input, &password)?;
            drop(password);
            let deadline = Instant::now() + session.remaining()?;
            #[cfg(feature="tpm-short")]
            if session.requires_usb(){
                if !usb_pair{return Err(Error::Invalid("Restore this TPM WalletVault using USB; daily approvals use QR"));}
                crate::tpm_native::NativeGate::preflight()?;
                return recover_tpm_usb(session, &root, "restore_full", event, read);
            }
            event(
                json!({"event":"manual_required","purpose":"restore_full","frames":session.packet.frames()?,"remaining_ms":session.remaining()?.as_millis(),"response_expected":true,"response_payload_bytes":145,"response_words":111}),
            );
            let reply = get_reply(read, deadline)?;
            session.finish(&root, &reply.response)
        }
        Request::PrepareRecovery { .. } => Err(Error::Invalid("Fresh-start WalletVault uses one common PC password; record migrations are not enabled")),
        Request::Backup { .. } | Request::Restore { .. } => Err(Error::Invalid("Use whole WalletVault backup and authenticated full recovery")),
        Request::ChangeVaultPassword { root, old_password, new_password } => {
            let old=Zeroizing::new(old_password);let new=Zeroizing::new(new_password);
            drop(crate::master::Master::load(&root,&old)?);
            #[cfg(feature = "tpm-short")]
            if crate::pc_only::enabled(&root) {
                let request = ApprovalRequest { operation: "change_password", summary: json!({}), bound: &[] };
                crate::pc_only::authorize(&root, crate::master::Master::load(&root, &old)?, request,
                    event, read, Instant::now()+Duration::from_secs(600))?;
                crate::master::change_password(&root, &old, &new)?;
                return Ok(json!({"password_changed":true,"records_reencrypted":false}));
            }
            if let Some(file)=Store::new(&root)?.list()?.first() {
                let session=ApprovalSession::start(&root,&Approval::Unlock {file:file.clone(),approval:Intent::ChangeVaultPassword})?;
                let deadline=session.deadline();event(approval_event(&session,"change_vault_password")?);
                let reply=get_reply(read,deadline)?;let factor=session.finish(&reply.response)?;
                let master = crate::master::Master::for_file(&root, &old, file)?;
                let inner = open_approved(file, &factor, &master)?;
                with_inner_records_until(file, &inner, master.token(), Some(deadline), |_| Ok(()))?;
                upgrade_legacy_tpm(&root, file, &inner, &master, deadline);
                remaining(deadline)?;
            }
            crate::master::change_password(&root,&old,&new)?;
            Ok(json!({"password_changed":true,"all_records":true,"financial_keys_opened":false}))
        }
        Request::CreateOffline {root,wallet_id,name,label,asset,password,recovery_policy,restore_height,transfer_tokens} => {
            if restore_height>0 && asset.network!=Network::Monero{return Err(Error::Invalid("Restore height is only supported for Monero"));}
            let input=if asset.network==Network::Monero {serde_json::to_string(&json!({"kind":"monero_generate","restore_height":restore_height}))?}else{String::new()};
            create_common(&root,wallet_id,name,label,asset,Zeroizing::new(password),Zeroizing::new(input),&recovery_policy,false,transfer_tokens,event,read)
        },
        Request::Create {root,wallet_id,name,label,asset,password,private_key,recovery_policy,..} =>
            create_common(&root,wallet_id,name,label,asset,Zeroizing::new(password),Zeroizing::new(private_key),&recovery_policy,true,false,event,read),
        #[cfg(feature = "monero-pc")]
        Request::MoneroSubaddress {root,vault_id,account,index} => {
            let file=Store::new(&root)?.get(vault_id)?;
            let record=file.header.metadata.records.first().ok_or(Error::Invalid("empty Monero vault"))?;
            if record.asset.network!=Network::Monero {return Err(Error::Invalid("not a Monero vault"));}
            crate::monero_pc::subaddress(&root,vault_id,record,account,index)
        }
        #[cfg(feature = "monero-pc")]
        Request::MoneroRefresh {
            root,
            vault_id,
            endpoint,
        } => {
            let file = Store::new(&root)?.get(vault_id)?;
            if file.header.metadata.records[0].asset.network != Network::Monero {
                return Err(Error::Invalid("not a Monero vault"));
            }
            let mut work = crate::monero_pc::ImageWork::load(
                &root,
                vault_id,
                &file.header.metadata.records[0],
            )?;
            let (master, key, deadline) = open_for_operation(&root, &file, Intent::MoneroView, "monero_view", event, read)?;
            let inner = open_approved(&file, &key, &master)?;
            drop(key);
            let (_, micros) = with_inner_records_until(
                &file,
                &inner,
                master.token(),
                Some(deadline),
                |records| {
                    if work.is_none() {
                        work = Some(crate::monero_pc::ImageWork::from_record(&records[0])?);
                    }
                    work.as_mut()
                        .ok_or(Error::Authentication)?
                        .compute(&records[0])
                },
            )?;
            upgrade_legacy_tpm(&root, &file, &inner, &master, deadline);
            drop(master);
            remaining(deadline)?;
            work.ok_or(Error::Authentication)?.save(&root, vault_id)?;
            let p = crate::balances::Provider {
                network: Network::Monero,
                endpoint,
                enabled: true,
                tron_api_key: None,
            };
            let mut result =
                crate::monero_pc::scan_with_progress(&root, vault_id, &file.header.metadata.records[0], &p,event)?;
            result["managed_secret_window_micros"] = json!(micros);
            Ok(result)
        }
        Request::Balance {
            root,
            vault_id,
            endpoint,
            tron_api_key,
        } => {
            let file = Store::new(&root)?.get(vault_id)?;
            let r = &file.header.metadata.records[0];
            let p = crate::balances::Provider {
                network: r.asset.network.clone(),
                endpoint,
                enabled: true,
                tron_api_key,
            };
            #[cfg(feature = "monero-pc")]
            if r.asset.network == Network::Monero {
                if !crate::monero_pc::watch_available(&root, vault_id) {
                    return Ok(
                        json!({"needs_view_initialization":true,"balance_complete":false,"symbol":"XMR"}),
                    );
                }
                return crate::monero_pc::scan_with_progress(&root, vault_id, r, &p,event);
            }
            Ok(serde_json::to_value(crate::balances::fetch(r, &p)?)?)
        }
        Request::PrepareTransfer { root,vault_id,endpoint,tron_api_key,recipient,protected_move,maximum_bitcoin,amount } => {
            // Only Monero preparation requires a writable, locked profile.
            if protected_move || maximum_bitcoin {
                return Err(Error::Invalid("unsupported Monero transfer option"));
            }
            #[cfg(feature="monero-pc")]
            {
                let file = Store::new(&root)?.get(vault_id)?;
                let record = &file.header.metadata.records[0];
                if record.asset.network != Network::Monero {return Err(Error::Authentication);}
                let provider=crate::balances::Provider{network: Network::Monero,endpoint,enabled:true,tron_api_key};
                let plan=crate::transactions::TransferPlan::Monero{
                    transfer: crate::monero_pc::prepare(&root,vault_id,record,&provider,recipient,&amount)?,
                };
                Ok(json!({"summary":plan.summary(record)?,"plan":plan}))
            }
            #[cfg(not(feature="monero-pc"))]
            {
                let _=(root,vault_id,endpoint,tron_api_key,recipient,amount);
                Err(Error::Invalid("Monero transfer requires the PC application"))
            }
        }
        #[cfg(feature = "monero-pc")]
        request @ Request::BroadcastTransfer { .. } => {
            let Request::BroadcastTransfer {
                root,
                vault_id,
                endpoint,
                tron_api_key,
                signed,
                validate_current,
                fiat,
            } = request
            else {
                unreachable!()
            };
            let f = Store::new(&root)?.get(vault_id)?;
            let r = &f.header.metadata.records[0];
            let p = crate::balances::Provider {
                network: r.asset.network.clone(),
                endpoint,
                enabled: true,
                tron_api_key,
            };
            if let crate::transactions::TransferPlan::Monero { transfer } = &signed.plan {
                crate::monero_pc::Signing::load(&root, vault_id, r, transfer)?.verify(&signed)?;
            } else {
                crate::transactions::verify(&signed, r)?;
            }
            // Monero owns its local prepared-context and fresh spent checks in
            // its broadcast adapter. The generic public-plan validator cannot
            // authenticate that private context.
            if validate_current && r.asset.network!=Network::Monero {crate::transactions::validate_before_sign(&signed.plan,r,&p)?;}
            let mut entry =
                crate::transfer_journal::before(&root, vault_id, r, &signed, fiat)?;
            let mut result = if r.asset.network == Network::Monero {
                crate::monero_pc::broadcast(&root, vault_id, r, &p, &signed)?
            } else {
                crate::transactions::broadcast(&signed, r, &p)?
            };
            result["history_id"] = json!(entry.id);
            result["history_updated"] =
                json!(crate::transfer_journal::submitted(&root, &mut entry).is_ok());
            Ok(result)
        }
        Request::RotatePc { .. } | Request::MigratePc { .. } => Err(Error::Invalid("Per-record password changes are disabled; use Change WalletVault password")),
        Request::SignTransfer {
            root,
            vault_id,
            mut plan,
            endpoint,
            tron_api_key,
            ..
        } => {
            let file = Store::new(&root)?.get(vault_id)?;
            plan.validate(&file.header.metadata.records[0])?;
            #[cfg(feature = "monero-pc")]
            let mut monero_signing = None;
            #[cfg(not(feature = "monero-pc"))]
            if matches!(&plan, crate::transactions::TransferPlan::Monero { .. }) {
                return Err(Error::Invalid("Monero signing requires the PC adapter"));
            }
            #[cfg(feature = "monero-pc")]
            if endpoint.is_none() {
                if let crate::transactions::TransferPlan::Monero {transfer}=&plan {
                    // The same-PC offline path consumes only authenticated local
                    // prepared inputs + view state. It never creates a daemon or
                    // queries spent status; online broadcast rechecks both.
                    monero_signing=Some(crate::monero_pc::Signing::load(&root,vault_id,&file.header.metadata.records[0],transfer)?);
                }
            }
            #[cfg(feature = "tpm-short")]
            let standard = file.header.version == crate::pc_only::FILE_VERSION;
            #[cfg(not(feature = "tpm-short"))]
            let standard = false;
            #[cfg(feature="tpm-short")]
            let change = crate::bitcoin_transfer::registered::Checked::open(&root, &file, &plan,endpoint.is_some())?;
            if standard && endpoint.is_none() {
                return Err(Error::Invalid("Standard protection requires an online reviewed payment so delayed-payment controls stay active"));
            }
            let deadline = Instant::now() + Duration::from_secs(600);
            #[cfg(feature = "tpm-short")]
            let pc = if standard {
                let summary = plan.summary(&file.header.metadata.records[0])?;
                let bound = serde_json::to_vec(&plan)?;
                let request = ApprovalRequest { operation: "sign", summary: summary.clone(), bound: &bound };
                let approved = standard_approval(&root, &file, request, deadline, event, read)?;
                if let Some(delayed) = crate::pc_only::authorize_payment(&root, &approved.master, &summary, &file.header.metadata.records[0].asset)? {
                    return Ok(delayed);
                }
                if let Some(slot)=&change {slot.check_standard(&approved.key,approved.master.token(),deadline)?;}
                Some(approved)
            } else { None };
            let (phone_key, deadline, refresh_recent_blockhash) = if standard {
                (None, deadline, false)
            } else {
            let request = Approval::Unlock {
                file: file.clone(),
                approval: Intent::Sign { plan: plan.clone() },
            };
            let session = ApprovalSession::start(&root, &request)?;
            let deadline = session.deadline();
            event(approval_event(&session, "sign")?);
            let reply = get_reply(read, deadline)?;
            session.validate_reply(&reply.response)?;
            let refresh_recent_blockhash = session.allows_recent_blockhash_refresh();
            // Consume and authenticate this exact phone response once, through
            // the existing native TPM path, before asking for another secret.
            // Only the zeroizing outer factor crosses the password UI wait;
            // the password layer remains closed until both factors succeed.
                (Some(session.finish(&reply.response)?), deadline, refresh_recent_blockhash)
            };
            let mut refresh_provider = None;
            let mut freshness_checked = if let Some(endpoint) = endpoint {
                let provider = crate::balances::Provider {
                    network: file.header.metadata.records[0].asset.network.clone(),
                    endpoint,
                    enabled: true,
                    tron_api_key,
                };
                if refresh_recent_blockhash {
                    refresh_provider = Some(provider);
                    false
                } else {
                #[cfg(feature = "monero-pc")]
                if let crate::transactions::TransferPlan::Monero { transfer } = &plan {
                    monero_signing = Some(crate::monero_pc::validate_before_sign(
                        &root,
                        vault_id,
                        &file.header.metadata.records[0],
                        &provider,
                        transfer,
                    )?);
                } else {
                    crate::transactions::validate_before_sign(
                        &plan,
                        &file.header.metadata.records[0],
                        &provider,
                    )?;
                }
                #[cfg(not(feature = "monero-pc"))]
                crate::transactions::validate_before_sign(
                    &plan,
                    &file.header.metadata.records[0],
                    &provider,
                )?;
                remaining(deadline)?;
                true
                }
            } else {
                false
            };
            #[cfg(feature = "tpm-short")]
            let (master, key) = if let Some(approval) = pc {
                (approval.master, approval.key)
            } else {
                (read_master(&root, &file, deadline, event, read)?, phone_key.ok_or(Error::Authentication)?)
            };
            #[cfg(not(feature = "tpm-short"))]
            let (master, key) = (read_master(&root, &file, deadline, event, read)?, phone_key.ok_or(Error::Authentication)?);
            remaining(deadline)?;
            let blockhash_refreshed = if let Some(provider) = refresh_provider {
                plan = crate::transactions::refresh_recent_solana_blockhash(&plan, &file.header.metadata.records[0], &provider)?;
                freshness_checked = true;
                remaining(deadline)?;
                true
            } else { false };
            let inner = open_approved(&file, &key, &master)?;
            drop(key);
            let (signed, micros) = with_inner_records_until(
                &file,
                &inner,
                master.token(),
                Some(deadline),
                |records| {
                    remaining(deadline)?;
                    #[cfg(feature = "monero-pc")]
                    if let Some(context) = monero_signing.as_mut() {
                        return context.sign(&records[0]);
                    }
                    #[cfg(feature="tpm-short")]
                    if let Some(slot)=&change {return slot.sign(&plan,&records[0]);}
                    crate::transactions::sign_material(&plan, &records[0])
                },
            )?;
            upgrade_legacy_tpm(&root, &file, &inner, &master, deadline);
            remaining(deadline)?;
            #[cfg(feature = "monero-pc")]
            if let Some(context) = monero_signing.as_ref() {
                context.verify(&signed)?;
            } else {
                crate::transactions::verify(&signed, &file.header.metadata.records[0])?;
            }
            #[cfg(not(feature = "monero-pc"))]
            crate::transactions::verify(&signed, &file.header.metadata.records[0])?;
            #[cfg(feature = "tpm-short")]
            if standard {
                crate::pc_only::reserve_payment(&root, &master, &plan.summary(&file.header.metadata.records[0])?, &file.header.metadata.records[0].asset)?;
            }
            drop(master);
            remaining(deadline)?;
            Ok(
                json!({"signed":signed,"managed_secret_window_micros":micros,"cleanup_scope":"Rust-owned secret buffers; not a guarantee about all OS/library copies","signing_location":"single_operation_pc_process","network_freshness_checked":freshness_checked,"recent_blockhash_refreshed":blockhash_refreshed}),
            )
        }
        Request::Verify {
            root,
            vault_id,
            password,
            ..
        } => {
            drop(Zeroizing::new(password));
            let file = Store::new(&root)?.get(vault_id).map_err(|error|match error {
                Error::Json(_) | Error::Authentication | Error::Invalid(_) => Error::Invalid("Stored wallet record failed integrity validation"),
                other => other,
            })?;
            let (master, key, deadline) = open_for_operation(&root, &file, Intent::Verify, "verify", event, read)?;
            let inner = open_approved(&file, &key, &master).map_err(|_| Error::Invalid("Stored wallet record failed integrity validation"))?;
            drop(key);
            let (_, micros) = with_inner_records_until(
                &file,
                &inner,
                master.token(),
                Some(deadline),
                |_| {
                    remaining(deadline)?;
                    Ok(())
                },
            )?;
            let migrated = upgrade_legacy_tpm(&root, &file, &inner, &master, deadline);
            drop(master);
            remaining(deadline)?;
            Ok(
                json!({"verified":true,"tpm_ecc_migrated":migrated,"managed_secret_window_micros":micros,"metadata":file.header.metadata}),
            )
        }
        #[cfg(feature = "tpm-short")]
        Request::VerifyBatch { root } if crate::pc_only::enabled(&root) => verify_batch_standard(&root, event, read),
        #[cfg(feature = "tpm-short")]
        Request::VerifyBatch { root } if usb_pair => verify_batch_usb(&root, event, read),
        Request::VerifyBatch { .. } => Err(Error::Invalid("Batch verification requires native TPM and paired USB approval")),
        Request::Status { root } => {
            let store = Store::new(&root)?;
            let paired = manual_channel::is_paired(&root);
            #[cfg(feature="tpm-short")]
            let tpm_enabled=crate::tpm_profile::enabled(&root);
            #[cfg(not(feature="tpm-short"))]
            let tpm_enabled=false;
            #[cfg(feature = "tpm-short")]
            let protection_mode = crate::pc_only::status(&root);
            #[cfg(not(feature = "tpm-short"))]
            let protection_mode = "maximum";
            #[cfg(feature = "tpm-short")]
            let (standard_switch_ready, maximum_delay_days, standard_switch_remaining) = crate::pc_only::switch_status(&root)?;
            #[cfg(not(feature = "tpm-short"))]
            let (standard_switch_ready, maximum_delay_days, standard_switch_remaining) = (None::<u64>, 0, None::<u64>);
            #[cfg(feature = "tpm-short")]
            let maximum_delay_pending_days = crate::pc_only::pending_delay_days(&root, maximum_delay_days)?;
            #[cfg(not(feature = "tpm-short"))]
            let maximum_delay_pending_days = None::<u8>;
            Ok(
                json!({"version":env!("CARGO_PKG_VERSION"),"paired":paired,"protection_mode":protection_mode,"standard_switch_scheduled":standard_switch_ready.is_some(),"standard_switch_ready":standard_switch_ready,"standard_switch_remaining":standard_switch_remaining,"maximum_delay_days":maximum_delay_days,"maximum_delay_pending_days":maximum_delay_pending_days,"tpm_short_compiled":cfg!(feature="tpm-short"),"tpm_short_enabled":tpm_enabled,"offline_create_available":crate::offline_keys::capable(&root),"master_password_configured":crate::profile_fs::exists(root.join("vault.credential")),"files":store.list()?,"organization":crate::organization::load(&root)?,"pending":pending(&root)?,"root":root,"transport":"manual_noise_kn_psk0","hardware_enclave":false,"quantum_profile":{"transport":"conditional_256bit_psk_private_enrollment","blockchain_signatures_pq":false,"ml_kem_implemented":cfg!(feature="tpm-short"),"tpm_daily_profile":tpm_enabled,"daily_response_characters":if tpm_enabled{12}else{140},"post_quantum_guarantee":false}}),
            )
        }
        Request::ResetPairing { root } => {
            manual_channel::reset_empty_pairing(&root)
        }
        Request::Export { root, vault_id, password, .. } => {
            drop(Zeroizing::new(password));
            let file = Store::new(&root)?.get(vault_id)?;
            let (master, key, deadline) = open_for_operation(&root, &file, Intent::ExportPrivateKey, "export_private_key", event, read)?;
            let inner = open_approved(&file, &key, &master)?;
            drop(key);
            // This deliberate, separately authorized action transfers plaintext over
            // the private child-process pipe. Never emit it as progress/history.
            let (exported, _) = with_inner_records_until(&file, &inner, master.token(), Some(deadline), |records| {
                remaining(deadline)?;
                crate::private_key_export::document(&file, records)
            })?;
            upgrade_legacy_tpm(&root, &file, &inner, &master, deadline);
            drop(master);
            remaining(deadline)?;
            Ok(exported)
        }
        Request::ConfirmPair { .. } => Err(Error::Invalid(
            "manual pairing must be completed in the original live session",
        )),
        Request::RecoverPending { .. } | Request::CreateOnPhone { .. }
        | Request::VerifyOnPhone { .. }
        | Request::RotateOnPhone { .. } => Err(Error::Invalid(
            "legacy phone-only operation is disabled; use explicit migration",
        )),
        other => crate::service::execute(other, event),
    }
}

#[cfg(test)]
mod import_validation_tests {
    use super::*;

    #[test]
    fn rejects_bad_hex_with_one_field_code_and_no_secret_echo() {
        let cases = [
            "abc".to_owned(),
            "1a".repeat(31),
            format!("0x{}", "ab".repeat(33)),
        ];
        let mut common = None;
        for network in [
            Network::Ethereum,
            Network::Tron,
            Network::Bitcoin,
            Network::Base,
            Network::Arbitrum,
        ] {
            for sample in &cases {
                let error = prepare_import(&network, Zeroizing::new(sample.clone())).unwrap_err();
                assert_eq!(error.code(), "IMPORT_PRIVATE_KEY_INVALID");
                let message = error.to_string();
                assert!(!message.contains(sample));
                assert_eq!(common.get_or_insert_with(|| message.clone()), &message);
            }
            assert!(
                prepare_import(&network, Zeroizing::new(format!("0x{}", "1a".repeat(32)))).is_ok()
            );
        }
    }

    #[test]
    fn classifies_network_and_recovery_formats_without_secret_echo() {
        let recovery = Zeroizing::new(
            r#"{"kind":"monero25","words":"synthetic invalid words","restore_height":0}"#
                .to_owned(),
        );
        let error = prepare_import(&Network::Monero, recovery).unwrap_err();
        assert_eq!(error.code(), "IMPORT_RECOVERY_WORDS_INVALID");
        assert!(!error.to_string().contains("synthetic invalid words"));
        let error = prepare_import(&Network::Solana, Zeroizing::new("0".repeat(44))).unwrap_err();
        assert_eq!(error.code(), "IMPORT_PRIVATE_KEY_INVALID");
        assert!(error.to_string().contains("Solana"));
    }
}
