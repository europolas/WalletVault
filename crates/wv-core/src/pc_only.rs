//! Standard-mode records use the existing ECC TPM envelope and a locally
//! verified factor. Maximum-mode records retain their phone-held authorization.
mod backup;
pub(crate) use backup::audit_members;
mod clock;
mod fido;
mod migration;
mod payment;
mod totp;

use self::fido::{Assertion, Credential, Registration};
use crate::{
    crypto::{decode, decrypt, encode, encrypt, open_outer, random_key, seal_outer},
    format::{OuterHeader, VaultFile},
    master::Master,
    storage::{atomic_create, atomic_replace, bounded_read, replace_runtime, Store},
    tpm_native::{self, NativeGate},
    tpm_short::SealedKeyGate,
    Error, Result,
};
use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    path::Path,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

pub(crate) const FILE_VERSION: u32 = 5;
pub(crate) const FILE: &str = "pc-protection.json";
pub(crate) use migration::{pending_delay_days, switch_status};
const PROTOCOL: &str = "WalletVault/PcProtection/1";
const RECORD: &str = "WalletVault/PcRecord/1";
const MAX_SIZE: usize = 1024 * 1024;
const RECOVERY_COUNT: usize = 10;
const RECOVERY_LEN: usize = 26;
const WAIT: u64 = 86400;

pub(crate) fn enabled(root: &Path) -> bool {
    crate::profile_fs::exists(root.join(FILE))
}

fn error(code: &'static str, message: &'static str) -> Error {
    Error::Tpm { code, message }
}
fn now() -> Result<u64> {
    Ok(crate::manual_channel::now_ms()? / 1000)
}
fn limit(deadline: Instant) -> Result<Duration> {
    deadline
        .checked_duration_since(Instant::now())
        .filter(|time| !time.is_zero())
        .ok_or(Error::Invalid("PC factor approval session expired"))
}
fn domain(master: &Master, purpose: &[u8], data: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
    let secret = Zeroizing::new(decode(master.token())?);
    crate::manual_channel::mac(&secret, purpose, data)
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Protected {
    protocol: String,
    credential: Uuid,
    nonce: String,
    ciphertext: String,
}
impl Protected {
    fn aad(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            &self.protocol,
            self.credential,
            &self.nonce,
        ))?)
    }
}

#[derive(Deserialize, Serialize, Zeroize, ZeroizeOnDrop, Default)]
#[serde(deny_unknown_fields)]
struct Factors {
    totp: Option<String>,
    last_totp: Option<u64>,
    recovery: Vec<String>,
    #[zeroize(skip)]
    keys: Vec<Credential>,
}
#[derive(Deserialize, Serialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct State {
    version: u8,
    gate: String,
    recovery_wrap: Option<String>,
    failures: u32,
    next_attempt: u64,
    disable_at: Option<u64>,
    #[serde(default)]
    #[zeroize(skip)]
    clock: Option<clock::Clock>,
    factors: Factors,
    #[zeroize(skip)]
    payments: payment::Rules,
}

impl State {
    fn load(root: &Path, master: &Master) -> Result<Self> {
        let header: Protected = serde_json::from_slice(&bounded_read(&root.join(FILE), MAX_SIZE)?)?;
        if header.protocol != PROTOCOL || header.credential != master.id {
            return Err(Error::Authentication);
        }
        let key = domain(
            master,
            b"WalletVault/PC/protected-state/v1\0",
            master.id.as_bytes(),
        )?;
        let nonce = decode(&header.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let plain = decrypt(&key, &nonce, &decode(&header.ciphertext)?, &header.aad()?)?;
        let state: Self = serde_json::from_slice(&plain)?;
        if state.version != 1
            || state.factors.keys.len() > 2
            || state.factors.recovery.len() > RECOVERY_COUNT
            || state
                .factors
                .recovery
                .iter()
                .any(|digest| digest.len() != 64)
            || state
                .factors
                .totp
                .as_ref()
                .is_some_and(|key| decode(key).map_or(true, |v| !tpm_native::is_wrapped(&v)))
            || state.factors.keys.iter().any(|key| key.validate().is_err())
            || !tpm_native::is_wrapped(&decode(&state.gate)?)
            || (state.factors.totp.is_none() && state.factors.keys.is_empty())
        {
            return Err(Error::Authentication);
        }
        state.payments.validate()?;
        Ok(state)
    }
    fn policy_time(&mut self) -> Result<u64> {
        if let Some(clock) = self.clock.as_mut() {
            return clock.read();
        }
        let clock = clock::Clock::start()?;
        let time = clock.current();
        self.payments.rebase_legacy(time);
        if self.disable_at.is_some() {
            self.disable_at = Some(time.saturating_add(WAIT));
        }
        if self.next_attempt != 0 {
            self.next_attempt = backoff_time(self.failures, time);
        }
        self.clock = Some(clock);
        Ok(time)
    }

    fn protected_bytes(&self, master: &Master) -> Result<Vec<u8>> {
        let mut header = Protected {
            protocol: PROTOCOL.into(),
            credential: master.id,
            nonce: encode(&random_key()[..24]),
            ciphertext: String::new(),
        };
        let key = domain(
            master,
            b"WalletVault/PC/protected-state/v1\0",
            master.id.as_bytes(),
        )?;
        let nonce = decode(&header.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let plain = Zeroizing::new(serde_json::to_vec(self)?);
        if plain.len() > MAX_SIZE / 2 {
            return Err(Error::Invalid("Standard protection settings are too large"));
        }
        header.ciphertext = encode(&encrypt(&key, &nonce, &plain, &header.aad()?)?);
        Ok(serde_json::to_vec(&header)?)
    }
    fn save(&self, root: &Path, master: &Master, create: bool, runtime: bool) -> Result<()> {
        let path = root.join(FILE);
        let bytes = self.protected_bytes(master)?;
        if create {
            atomic_create(&path, &bytes)
        } else if runtime {
            replace_runtime(&path, &bytes)
        } else {
            atomic_replace(&path, &bytes)
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Record {
    protocol: String,
    ciphertext: String,
}
pub(crate) fn validate_record(file: &VaultFile) -> Result<()> {
    let record: Record = serde_json::from_slice(&decode(&file.ciphertext)?)?;
    if record.protocol != RECORD || decode(&record.ciphertext)?.len() < 16 {
        return Err(Error::Authentication);
    }
    Ok(())
}
pub(crate) fn seal_record(
    mut header: OuterHeader,
    inner: &[u8],
    key: &[u8; 32],
) -> Result<VaultFile> {
    header.version = FILE_VERSION;
    let mut file = seal_outer(header, inner, key)?;
    let wire = Record {
        protocol: RECORD.into(),
        ciphertext: file.ciphertext,
    };
    file.ciphertext = encode(&serde_json::to_vec(&wire)?);
    Ok(file)
}

pub(crate) fn open_record(file: &VaultFile, key: &[u8; 32]) -> Result<Zeroizing<Vec<u8>>> {
    if file.header.version != FILE_VERSION {
        return Err(Error::Authentication);
    }
    validate_record(file)?;
    let record: Record = serde_json::from_slice(&decode(&file.ciphertext)?)?;
    open_outer(
        &VaultFile {
            header: file.header.clone(),
            ciphertext: record.ciphertext,
        },
        key,
    )
}

#[derive(Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct OtpReply {
    code: String,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct WordlessAck {
    saved: bool,
}
#[derive(Deserialize)]
#[serde(tag = "factor", rename_all = "snake_case", deny_unknown_fields)]
enum Reply {
    Totp { code: String },
    Recovery { code: String },
    SecurityKey { assertion: Assertion },
}
fn backoff(failures: u32) -> u64 {
    2u64.pow(failures.clamp(1, 9))
}
fn recovery_digest(master: &Master, code: &str) -> Result<String> {
    Ok(hex::encode(
        &domain(
            master,
            b"WalletVault/PC/recovery-code/v1\0",
            code.as_bytes(),
        )?[..],
    ))
}
fn backoff_time(failures: u32, at: u64) -> u64 {
    at.saturating_add(backoff(failures))
}

fn accept_totp(factors: &mut Factors, secret: &[u8], code: &str, time: u64) -> Result<()> {
    let step =
        totp::accepted_step(secret, code, time, factors.last_totp).ok_or(Error::Authentication)?;
    factors.last_totp = Some(step);
    Ok(())
}

fn accept_factor(
    state: &mut State,
    master: &Master,
    reply: Reply,
    challenge: &str,
    time: u64,
) -> Result<()> {
    match reply {
        Reply::Totp { code } => {
            let code = Zeroizing::new(code);
            let blob = decode(state.factors.totp.as_deref().ok_or(Error::Authentication)?)?;
            let seed = NativeGate::bundled(master.id)?.unseal(&blob, &totp_auth(master)?)?;
            let key = tpm_native::open_record_key(&blob, &seed, master)?;
            accept_totp(&mut state.factors, &key[..20], &code, time)?;
        }
        Reply::Recovery { code } => {
            let code = Zeroizing::new(code);
            let normalized = Zeroizing::new(
                code.chars()
                    .filter(|c| *c != '-' && *c != ' ')
                    .collect::<String>()
                    .to_ascii_uppercase(),
            );
            if normalized.len() != RECOVERY_LEN
                || !normalized
                    .bytes()
                    .all(|b| b.is_ascii_uppercase() || (b'2'..=b'7').contains(&b))
            {
                return Err(Error::Authentication);
            }
            let candidate = recovery_digest(master, &normalized)?;
            let index = state
                .factors
                .recovery
                .iter()
                .position(|saved| bool::from(saved.as_bytes().ct_eq(candidate.as_bytes())))
                .ok_or(Error::Authentication)?;
            state.factors.recovery.remove(index);
            if let Some(recovery) = state.recovery_wrap.as_mut() {
                let mut copies: Vec<backup::RecoveryKey> = serde_json::from_str(recovery)?;
                if index >= copies.len() {
                    return Err(Error::Authentication);
                }
                copies.remove(index);
                *recovery = serde_json::to_string(&copies)?;
            }
        }
        Reply::SecurityKey { assertion } => {
            let credential = state
                .factors
                .keys
                .iter_mut()
                .find(|key| key.id == assertion.id)
                .ok_or(Error::Authentication)?;
            credential.verify(&assertion, challenge)?;
        }
    }
    Ok(())
}

pub(crate) struct Approval {
    pub master: Master,
    pub key: Zeroizing<[u8; 32]>,
}

pub(crate) struct ApprovalRequest<'a> {
    pub operation: &'a str,
    pub summary: Value,
    pub bound: &'a [u8],
}

pub(crate) fn authorize(
    root: &Path,
    master: Master,
    ApprovalRequest {
        operation,
        summary,
        bound,
    }: ApprovalRequest<'_>,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    deadline: Instant,
) -> Result<Approval> {
    let mut state = State::load(root, &master)?;
    let upgrading_clock = state.clock.is_none();
    let time = state.policy_time()?;
    if upgrading_clock {
        state.save(root, &master, false, true)?;
        if state.payments.has_waiting_deadlines(time) || state.disable_at.is_some() {
            event(json!({"event":"standard_deadlines_recalculated"}));
        }
    }
    if time < state.next_attempt {
        if !upgrading_clock {
            state.save(root, &master, false, true)?;
        }
        return Err(error(
            "PC_FACTOR_WAIT",
            "Too many rejected approvals. Wait before trying again.",
        ));
    }
    for attempt in 0..3 {
        let challenge = digest_challenge(&master, operation, &summary, bound)?;
        event(
            json!({"event":"secret_required","field":"pc_factor","purpose":operation,"summary":summary,
            "totp":state.factors.totp.is_some(),"recovery":!state.factors.recovery.is_empty(),
            "credential_ids":state.factors.keys.iter().map(|key| &key.id).collect::<Vec<_>>(),
            "challenge":challenge,"rp":fido::RP_ID,"retry":attempt != 0,
            "remaining_ms":limit(deadline)?.as_millis()}),
        );
        let raw = read(limit(deadline)?)?;
        limit(deadline)?;
        let time = state.policy_time()?;
        let result = serde_json::from_str::<Reply>(&raw)
            .map_err(Error::from)
            .and_then(|reply| accept_factor(&mut state, &master, reply, &challenge, now()?));
        drop(raw);
        match result {
            Ok(()) => break,
            Err(failure @ (Error::Tpm { .. } | Error::Io(_))) => return Err(failure),
            Err(_) => {
                state.failures = state.failures.saturating_add(1);
                state.next_attempt = backoff_time(state.failures, time);
                state.save(root, &master, false, true)?;
                let wait = Duration::from_secs(state.next_attempt.saturating_sub(time));
                if !matches!(operation, "verify_batch" | "manage_factors")
                    || attempt == 2
                    || wait > Duration::from_secs(8)
                    || wait >= limit(deadline)?
                {
                    return Err(error(
                        "PC_FACTOR_REJECTED",
                        "The code or security key was not accepted. Use a fresh code or your registered key.",
                    ));
                }
                std::thread::sleep(wait);
                if state.policy_time()? < state.next_attempt {
                    return Err(error(
                        "PC_FACTOR_WAIT",
                        "Wait before trying another approval.",
                    ));
                }
            }
        }
    }
    state.failures = 0;
    state.next_attempt = 0;
    // Persist replay protection before touching the wallet key, including on SFTP.
    state.save(root, &master, false, true)?;
    let native = decode(&state.gate)?;
    let seed = NativeGate::bundled(master.id)?.unseal(&native, &gate_auth(&master)?)?;
    let key = tpm_native::open_record_key(&native, &seed, &master)?;
    limit(deadline)?;
    Ok(Approval { master, key })
}

fn digest_challenge(
    master: &Master,
    operation: &str,
    summary: &Value,
    bound: &[u8],
) -> Result<String> {
    use ring::digest::{digest, SHA256};
    let text = serde_json::to_vec(&(
        PROTOCOL,
        master.id,
        operation,
        summary,
        encode(&random_key()[..16]),
        digest(&SHA256, bound).as_ref(),
    ))?;
    Ok(URL_SAFE_NO_PAD.encode(digest(&SHA256, &text)))
}
fn gate_auth(master: &Master) -> Result<[u8; 8]> {
    native_auth(master, b"WalletVault/PC/TPM-authorization/v1\0")
}
fn totp_auth(master: &Master) -> Result<[u8; 8]> {
    native_auth(master, b"WalletVault/PC/TOTP-verifier-authorization/v1\0")
}
fn native_auth(master: &Master, label: &[u8]) -> Result<[u8; 8]> {
    let mac = domain(master, label, master.id.as_bytes())?;
    let mut auth: [u8; 8] = mac[..8].try_into().map_err(|_| Error::Authentication)?;
    auth[0] &= 15;
    Ok(auth)
}

fn add_factor(
    state: &mut State,
    master: &Master,
    method: &str,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    deadline: Instant,
) -> Result<()> {
    match method {
        "totp" => {
            if state.factors.totp.is_some() {
                return Err(Error::Invalid("An authenticator app is already enrolled"));
            }
            let secret = random_key();
            let manual = Zeroizing::new(totp::base32(&secret[..20]));
            let uri = Zeroizing::new(format!("otpauth://totp/WalletVault%3A{}?secret={}&issuer=WalletVault&algorithm=SHA1&digits=6&period=30", &master.id.to_string()[..8], manual.as_str()));
            let mut step = None;
            for attempt in 0..5 {
                event(
                    json!({"event":"secret_required","field":"pc_totp_enrollment","uri":uri.as_str(),
                    "manual":manual.as_str(),"retry":attempt != 0,"remaining_ms":limit(deadline)?.as_millis()}),
                );
                let reply: OtpReply = serde_json::from_str(&read(limit(deadline)?)?)?;
                step = totp::accepted_step(&secret[..20], &reply.code, now()?, None);
                if step.is_some() {
                    break;
                }
            }
            let step = step.ok_or_else(|| {
                error(
                    "PC_FACTOR_REJECTED",
                    "The authenticator code did not match. Check the code and try again.",
                )
            })?;
            let blob = NativeGate::bundled(master.id)?
                .with_master(master)?
                .seal(&secret, &totp_auth(master)?)?;
            state.factors.totp = Some(encode(&blob));
            state.factors.last_totp = Some(step);
        }
        "fido2" => {
            if state.factors.keys.len() >= 2 {
                return Err(Error::Invalid("Two security keys are already enrolled"));
            }
            let challenge =
                digest_challenge(master, "register", &json!(state.factors.keys.len()), &[])?;
            let ids = state
                .factors
                .keys
                .iter()
                .map(|key| &key.id)
                .collect::<Vec<_>>();
            event(
                json!({"event":"secret_required","field":"pc_fido_registration","challenge":challenge,
                "rp":fido::RP_ID,"user_id":encode(master.id.as_bytes()),"credential_ids":ids,
                "remaining_ms":limit(deadline)?.as_millis()}),
            );
            let registration = serde_json::from_str::<Registration>(&read(limit(deadline)?)?)?;
            let mut credential = Credential::register(registration)?;
            if ids.contains(&&credential.id) {
                return Err(Error::Authentication);
            }
            let challenge =
                digest_challenge(master, "confirm registration", &json!(&credential.id), &[])?;
            event(
                json!({"event":"secret_required","field":"pc_factor","purpose":"confirm_registration",
                "rp":fido::RP_ID,"challenge":challenge,"credential_ids":[&credential.id],
                "totp":false,"recovery":false,"remaining_ms":limit(deadline)?.as_millis()}),
            );
            let Reply::SecurityKey { assertion } = serde_json::from_str(&read(limit(deadline)?)?)?
            else {
                return Err(Error::Authentication);
            };
            credential.verify(&assertion, &challenge)?;
            state.factors.keys.push(credential);
        }
        _ => {
            return Err(Error::Invalid(
                "Choose an authenticator app or security key",
            ))
        }
    }
    limit(deadline)?;
    Ok(())
}

fn issue_recovery_codes(
    state: &mut State,
    master: &Master,
    record_key: &[u8; 32],
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    deadline: Instant,
) -> Result<()> {
    let mut shown = Zeroizing::new(Vec::new());
    let mut hashes = Vec::new();
    let mut copies = Vec::new();
    for _ in 0..RECOVERY_COUNT {
        let secret = random_key();
        let code = Zeroizing::new(totp::base32(&secret[..16]));
        hashes.push(recovery_digest(master, &code)?);
        copies.push(backup::wrap_recovery(master, &code, record_key)?);
        let groups: Vec<_> = code
            .as_bytes()
            .chunks(4)
            .map(|p| std::str::from_utf8(p).expect("Base32 ASCII"))
            .collect();
        shown.push(groups.join("-"));
    }
    event(
        json!({"event":"secret_required","field":"pc_recovery_codes","codes":shown.as_slice(),
        "remaining_ms":limit(deadline)?.as_millis()}),
    );
    let reply: WordlessAck = serde_json::from_str(&read(limit(deadline)?)?)?;
    if !reply.saved {
        return Err(Error::Invalid(
            "Save the recovery codes before completing setup",
        ));
    }
    limit(deadline)?;
    state.factors.recovery = hashes;
    state.recovery_wrap = Some(serde_json::to_string(&copies)?);
    Ok(())
}

pub(crate) struct ProtectionChange<'a> {
    pub action: &'a str,
    pub method: &'a str,
    pub rules: Option<PaymentPolicy>,
    pub delay_days: u8,
}

pub(crate) fn configure(
    root: &Path,
    password: &str,
    change: ProtectionChange<'_>,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let master = Master::load(root, password)?;
    let deadline = Instant::now() + Duration::from_secs(600);
    let ProtectionChange {
        action,
        method,
        delay_days,
        ..
    } = change;
    if action == "setup" {
        if enabled(root)
            || crate::manual_channel::is_paired(root)
            || !Store::new(root)?.list()?.is_empty()
        {
            return Err(Error::Invalid("Standard setup requires an empty, unpaired profile. Use protection mode migration for existing wallets."));
        }
        let payments = payment::Rules::new(
            change
                .rules
                .ok_or(Error::Invalid("Set daily limits during Standard setup"))?,
        )?;
        let clock = clock::Clock::start()?;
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
            clock: Some(clock),
            factors: Factors::default(),
            payments,
        };
        add_factor(&mut state, &master, method, event, read, deadline)?;
        issue_recovery_codes(&mut state, &master, &key, event, read, deadline)?;
        state.save(root, &master, true, false)?;
        return Ok(json!({"mode":"standard","configured":true}));
    }
    if action == "set_maximum_delay" {
        return migration::set_delay(root, password, &master, delay_days, event, read);
    }
    if matches!(
        action,
        "schedule_standard" | "enable_standard" | "cancel_standard" | "scheduled_standard_status"
    ) {
        return migration::to_standard(root, password, master, change, event, read, deadline);
    }
    let approval = authorize(
        root,
        master,
        ApprovalRequest {
            operation: "manage_factors",
            summary: json!({ "action": action }),
            bound: method.as_bytes(),
        },
        event,
        read,
        deadline,
    )?;
    if action == "authorize_server_reset" {
        if !crate::profile_fs::is_memory(root) {
            return Err(Error::Authentication);
        }
        return Ok(crate::app_reset::server_reset_authorized(
            method == "delete_monero",
        ));
    }
    if action == "reset_standard" {
        return crate::app_reset::reset_standard(
            root,
            approval.master.id,
            method == "delete_monero",
        );
    }
    let mut state = State::load(root, &approval.master)?;
    let time = state.policy_time()?;
    match action {
        "add_factor" => add_factor(&mut state, &approval.master, method, event, read, deadline)?,
        "recovery_codes" => issue_recovery_codes(
            &mut state,
            &approval.master,
            &approval.key,
            event,
            read,
            deadline,
        )?,
        "status" | "inspect_factors" => {
            return Ok(
                json!({"has_totp":state.factors.totp.is_some(),"security_keys":state.factors.keys.len(),
            "remaining_recovery_codes":state.factors.recovery.len(),"disable_totp_at":state.disable_at,"payments":state.payments.status(time)}),
            )
        }
        "payment_policy" => {
            state.payments.schedule_policy(
                change
                    .rules
                    .ok_or(Error::Invalid("Choose a payment policy"))?,
                time,
            )?;
            state.save(root, &approval.master, false, false)?;
            return Ok(json!({"pending":true,"ready_at":time.saturating_add(WAIT),"created":true}));
        }
        "schedule_remove_totp" => {
            if state.factors.totp.is_none() || state.factors.keys.is_empty() {
                return Err(Error::Invalid(
                    "Register a security key before removing the authenticator app",
                ));
            }
            let ready = time.saturating_add(WAIT);
            state.disable_at = Some(ready);
            state.save(root, &approval.master, false, false)?;
            return Ok(json!({"pending":true,"ready_at":ready,"created":true}));
        }
        "remove_totp" => {
            if state.factors.keys.is_empty() || state.disable_at.is_none_or(|ready| time < ready) {
                return Err(Error::Invalid(
                    "The authenticator removal waiting period is still active",
                ));
            }
            state.factors.totp = None;
            state.factors.last_totp = None;
            state.disable_at = None;
        }
        "cancel_remove_totp" => state.disable_at = None,
        "cancel_payment" => state.payments.cancel(method)?,
        "trust_recipient" => {
            let (network, address) = method.split_once(':').ok_or(Error::Invalid(
                "Choose a network and enter the full recipient address",
            ))?;
            let ready = state.payments.activate_recipient(network, address, time)?;
            state.save(root, &approval.master, false, false)?;
            return Ok(json!({"pending":true,"ready_at":ready,"created":true}));
        }
        "enable_maximum" => {
            return migration::to_maximum(root, approval, deadline);
        }
        _ => return Err(Error::Invalid("Unknown Standard protection action")),
    }
    state.save(root, &approval.master, false, false)?;
    Ok(json!({"mode":"standard","configured":true}))
}

pub(crate) fn authorize_payment(
    root: &Path,
    master: &Master,
    summary: &Value,
    asset: &crate::format::Asset,
) -> Result<Option<Value>> {
    let mut state = State::load(root, master)?;
    let time = state.policy_time()?;
    let decision = state.payments.check(summary, asset, time)?;
    state.save(root, master, false, true)?;
    Ok(decision)
}

pub(crate) fn reserve_payment(
    root: &Path,
    master: &Master,
    summary: &Value,
    asset: &crate::format::Asset,
) -> Result<()> {
    let mut state = State::load(root, master)?;
    let time = state.policy_time()?;
    state.payments.reserve(summary, asset, time)?;
    state.save(root, master, false, true)
}

pub(crate) fn status(root: &Path) -> &'static str {
    if enabled(root) {
        "standard"
    } else {
        "maximum"
    }
}

pub use payment::Policy as PaymentPolicy;

pub(crate) use backup::{check_backup, create_backup, is_backup, restore_backup};
pub(crate) use migration::reconcile;

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn backoff_grows_and_stays_bounded() {
        assert_eq!((backoff(1), backoff(2), backoff(3)), (2, 4, 8));
        assert_eq!(backoff(100), 512);
    }
    #[test]
    fn recovery_code_is_consumed_and_portable_envelope_requires_the_correct_code() {
        let directory = tempfile::tempdir().unwrap();
        let master = Master::create(directory.path(), "Public synthetic recovery fixture").unwrap();
        let raw = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        let key = random_key();
        let copy = backup::wrap_recovery(&master, raw, &key).unwrap();
        assert_eq!(*copy.open(&master, raw).unwrap(), *key);
        assert!(copy.open(&master, "BCDEFGHIJKLMNOPQRSTUVWXYZA").is_err());
        let mut state = State {
            version: 1,
            gate: String::new(),
            recovery_wrap: Some(serde_json::to_string(&[copy]).unwrap()),
            failures: 0,
            next_attempt: 0,
            disable_at: None,
            clock: None,
            factors: Factors {
                recovery: vec![recovery_digest(&master, raw).unwrap()],
                totp: None,
                last_totp: None,
                keys: vec![],
            },
            payments: payment::Rules::new(PaymentPolicy {
                limits: Default::default(),
                trusted_only: true,
                wait_seconds: WAIT,
            })
            .unwrap(),
        };
        accept_factor(
            &mut state,
            &master,
            Reply::Recovery { code: raw.into() },
            "fixture",
            0,
        )
        .unwrap();
        assert_eq!(state.recovery_wrap.as_deref(), Some("[]"));
        assert!(accept_factor(
            &mut state,
            &master,
            Reply::Recovery { code: raw.into() },
            "fixture",
            0
        )
        .is_err());
    }
}
