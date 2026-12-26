#![forbid(unsafe_code)]
use std::sync::{Arc, Mutex};
use wv_core::phone::PhoneStore;
use zeroize::Zeroizing;
uniffi::setup_scaffolding!();

#[derive(Debug, thiserror::Error, uniffi::Error)]
pub enum PhoneError {
    #[error("{reason}")]
    Failed { reason: String },
}
impl From<wv_core::Error> for PhoneError {
    fn from(e: wv_core::Error) -> Self {
        Self::Failed {
            reason: e.to_string(),
        }
    }
}
fn err() -> PhoneError {
    PhoneError::Failed {
        reason: "Invalid phone state or operation".into(),
    }
}
fn parse_store(s: &str) -> Result<PhoneStore, PhoneError> {
    if s.len() > wv_core::format::MAX_DOCUMENT {
        return Err(err());
    }
    serde_json::from_str(s).map_err(|_| err())
}

fn serialize_store(store: &PhoneStore) -> Result<String, PhoneError> {
    let text = Zeroizing::new(serde_json::to_string(store).map_err(|_| err())?);
    if text.len() > wv_core::format::MAX_DOCUMENT {
        return Err(PhoneError::Failed {
            reason: "Phone state exceeds the safe size limit; previous state must be retained"
                .into(),
        });
    }
    Ok(text.to_string())
}

#[uniffi::export]
pub fn new_phone_store(pin: String) -> Result<String, PhoneError> {
    let pin = Zeroizing::new(pin);
    let store = wv_core::phone::initialize(&pin)?;
    serialize_store(&store)
}

#[uniffi::export]
pub fn export_factor_backup(store_json: String, pin: String) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let pin = Zeroizing::new(pin);
    let store = parse_store(&store_json)?;
    let (backup, recovery) = wv_core::phone::backup_factors(&store, &pin)?;
    serde_json::to_string(&serde_json::json!({"backup":backup,"recovery_key":recovery}))
        .map_err(|_| err())
}
#[uniffi::export]
pub fn import_factor_backup(
    store_json: String,
    backup_json: String,
    recovery_key: String,
    old_pin: String,
    current_pin: String,
) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let recovery_key = Zeroizing::new(recovery_key);
    let old_pin = Zeroizing::new(old_pin);
    let current_pin = Zeroizing::new(current_pin);
    let current = parse_store(&store_json)?;
    wv_core::phone::verify_pin(&current, &current_pin)?;
    let store = wv_core::phone::restore_factors_rekey(
        current,
        &backup_json,
        &recovery_key,
        &old_pin,
        &current_pin,
    )?;
    serialize_store(&store)
}

#[uniffi::export]
pub fn collect_optical(frames: Vec<String>) -> Result<String, PhoneError> {
    if frames.len() > 360 {
        return Err(err());
    }
    let mut collector = wv_core::airgap::Collector::default();
    let mut complete = None;
    for frame in frames {
        complete = collector.push(&frame)?;
    }
    let (received, total) = collector.progress();
    serde_json::to_string(&serde_json::json!({"complete":complete.is_some(),"text":complete,"received":received,"total":total})).map_err(|_|err())
}
#[uniffi::export]
pub fn change_phone_pin(
    store_json: String,
    old_pin: String,
    new_pin: String,
) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let old_pin = Zeroizing::new(old_pin);
    let new_pin = Zeroizing::new(new_pin);
    let store = wv_core::phone::change_pin(parse_store(&store_json)?, &old_pin, &new_pin)?;
    serialize_store(&store)
}

#[uniffi::export]
pub fn usb_request_text(packet: String) -> Result<String, PhoneError> {
    let text = wv_core::usb_return::Request::parse(&packet)?.request;
    #[cfg(feature = "tpm-short")]
    {
        let value: serde_json::Value = serde_json::from_str(&text).map_err(|_| err())?;
        if value["protocol"] == "WalletVault/RecoverFull/1" && value.get("reserve_audit").is_some()
        {
            // Validate and canonicalize audit data before a phone can render it.
            let recovery = wv_core::full_backup::RecoveryPacket::parse(&text)?;
            recovery.reserve_audit.as_ref().ok_or_else(err)?;
            return serde_json::to_string(&recovery).map_err(|_| err());
        }
    }
    Ok(text)
}
fn usb_or_plain(packet: &str) -> Result<(String, Option<String>), PhoneError> {
    if serde_json::from_str::<serde_json::Value>(packet).map_err(|_| err())?["protocol"]
        == wv_core::usb_return::REQUEST
    {
        Ok((
            wv_core::usb_return::Request::parse(packet)?.request,
            Some(packet.to_owned()),
        ))
    } else {
        Ok((packet.to_owned(), None))
    }
}
fn response_json(mut value: serde_json::Value, usb: Option<&str>) -> Result<String, PhoneError> {
    if let Some(request) = usb {
        let response = Zeroizing::new(
            value["code"]
                .as_str()
                .filter(|s| !s.is_empty())
                .or_else(|| value["words"].as_str())
                .ok_or_else(err)?
                .to_owned(),
        );
        let file = wv_core::usb_return::seal(request, &response)?;
        value["comparison_code"] = serde_json::json!(wv_core::usb_return::comparison(&file)?);
        value["response_file"] = serde_json::json!(file);
        value.as_object_mut().ok_or_else(err)?.remove("words");
        value.as_object_mut().ok_or_else(err)?.remove("code");
    }
    serde_json::to_string(&value).map_err(|_| err())
}
#[uniffi::export]
pub fn replace_phone(
    packet: String,
    words: String,
    pin: String,
    existing: Option<String>,
) -> Result<String, PhoneError> {
    let words = Zeroizing::new(words);
    let pin = Zeroizing::new(pin);
    let existing = existing.map(Zeroizing::new);
    let (inner, usb) = usb_or_plain(&packet)?;
    let (store, response) = wv_core::replace_phone::restore(
        &inner,
        &words,
        &pin,
        existing.as_ref().map(|s| parse_store(s)).transpose()?,
    )?;
    if let Some(usb) = &usb {
        wv_core::usb_return::Request::parse(usb)?.verify_channel(&store)?;
    }
    let response = Zeroizing::new(response);
    let bytes = wv_core::manual_words::decode(&response)?;
    let code = Zeroizing::new(wv_core::manual_words::code(&bytes)?);
    response_json(
        serde_json::json!({"store":serialize_store(&store)?,"code":*code,"replacement_verified":true}),
        usb.as_deref(),
    )
}

#[uniffi::export]
pub fn pair_manual(
    challenge: String,
    store_json: String,
    pin: String,
) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let pin = Zeroizing::new(pin);
    let (inner, usb) = usb_or_plain(&challenge)?;
    let (store, words, phrase) = if usb.is_some() {
        wv_core::usb_return::pair(&challenge, &pin, parse_store(&store_json)?)?
    } else {
        let (store, words) =
            wv_core::manual_channel::phone_pair(&inner, &pin, parse_store(&store_json)?)?;
        (store, words, None)
    };
    let words = Zeroizing::new(words);
    #[cfg(feature = "tpm-short")]
    if serde_json::from_str::<serde_json::Value>(&inner).map_err(|_| err())?["protocol"]
        == "WalletVault/ManualPair/6"
    {
        let request = usb.as_deref().ok_or_else(err)?;
        let file = wv_core::usb_return::seal(request, &words)?;
        return serde_json::to_string(&serde_json::json!({"store":serialize_store(&store)?,"response_file":file,"comparison_code":wv_core::usb_return::comparison(&file)?,"recovery_phrase":phrase.as_ref().map(|p|p.as_str()),"secret_enrollment":true,"unified_setup":true})).map_err(|_|err());
    }
    let bytes = wv_core::manual_words::decode(&words)?;
    let code = Zeroizing::new(wv_core::manual_words::code(&bytes)?);
    response_json(
        serde_json::json!({"store":serialize_store(&store)?,"words":*words,"code":*code,"recovery_phrase":phrase.as_ref().map(|p|p.as_str()),"secret_enrollment":true}),
        usb.as_deref(),
    )
}

#[uniffi::export]
pub fn recovery_phrase(store_json: String, pin: String) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let pin = Zeroizing::new(pin);
    Ok(wv_core::full_backup::phrase(&parse_store(&store_json)?, &pin)?.to_string())
}

#[uniffi::export]
pub fn seal_recovery_phrase_file(words: String, password: String) -> Result<Vec<u8>, PhoneError> {
    let words = Zeroizing::new(words);
    let password = Zeroizing::new(password);
    Ok(wv_core::recovery_phrase_file::seal(&words, &password)?)
}

#[uniffi::export]
pub fn open_recovery_phrase_file(file: Vec<u8>, password: String) -> Result<String, PhoneError> {
    let password = Zeroizing::new(password);
    Ok(wv_core::recovery_phrase_file::open(&file, &password)?.to_string())
}

#[cfg(feature = "tpm-short")]
#[uniffi::export]
pub fn describe_verify_batch(packet: String, store_json: String) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let store = parse_store(&store_json)?;
    let envelope = wv_core::usb_return::Request::parse(&packet)?;
    if let Ok(recovery) = wv_core::full_backup::RecoveryPacket::parse(&envelope.request) {
        envelope.verify_channel(&store)?;
        recovery
            .reserve_audit
            .as_ref()
            .ok_or_else(err)?
            .validate()?;
        return serde_json::to_string(&recovery).map_err(|_| err());
    }
    let members = wv_core::verify_batch::describe(&packet, &store)?;
    serde_json::to_string(&members).map_err(|_| err())
}

#[cfg(feature = "tpm-short")]
#[uniffi::export]
pub fn approve_verify_batch(
    packet: String,
    store_json: String,
    pin: String,
) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let pin = Zeroizing::new(pin);
    let (store, file) = wv_core::verify_batch::approve(&packet, parse_store(&store_json)?, &pin)?;
    serde_json::to_string(&serde_json::json!({
        "store":serialize_store(&store)?,
        "response_file":file,
        "comparison_code":wv_core::usb_return::comparison(&file)?
    }))
    .map_err(|_| err())
}

fn pairing_type_request(
    packet: &str,
    store: &PhoneStore,
) -> Result<(String, Option<String>), PhoneError> {
    let (inner, usb) = usb_or_plain(packet)?;
    if let Some(ref request) = usb {
        wv_core::usb_return::Request::parse(request)?.verify_channel(store)?;
    }
    Ok((inner, usb))
}

/// Only show the method after authenticating the paired PC and transport.
#[uniffi::export]
pub fn pairing_type_is_usb(packet: String, store_json: String) -> Result<bool, PhoneError> {
    let store = parse_store(&Zeroizing::new(store_json))?;
    let (inner, usb) = pairing_type_request(&packet, &store)?;
    wv_core::phone_maintenance::check_pairing_request(&inner, &store, usb.is_some())?;
    Ok(usb.is_some())
}

#[uniffi::export]
pub fn approve_pairing_type(
    packet: String,
    store_json: String,
    pin: String,
) -> Result<String, PhoneError> {
    let pin = Zeroizing::new(pin);
    let mut store = parse_store(&Zeroizing::new(store_json))?;
    let (inner, usb) = pairing_type_request(&packet, &store)?;
    let code =
        wv_core::phone_maintenance::approve_pairing_type(&inner, &mut store, usb.is_some(), &pin)?;
    response_json(
        serde_json::json!({"store":serialize_store(&store)?, "code":code.as_str(),
        "short_code":usb.is_none(),"no_prefix":true}),
        usb.as_deref(),
    )
}

/// Nonfinancial maintenance; no completion receipt exists until the caller
/// commits the changed store and explicitly supplies it to complete().
#[derive(uniffi::Object)]
pub struct PhonePinChangeSession {
    state: Mutex<Option<wv_core::phone_maintenance::PhoneSession>>,
    usb: Option<String>,
}
#[uniffi::export]
impl PhonePinChangeSession {
    #[uniffi::constructor]
    pub fn open(
        packet: String,
        store_json: String,
        old_pin: String,
    ) -> Result<Arc<Self>, PhoneError> {
        let store_json = Zeroizing::new(store_json);
        let old_pin = Zeroizing::new(old_pin);
        let (inner, usb) = usb_or_plain(&packet)?;
        let store = parse_store(&store_json)?;
        if let Some(ref request) = usb {
            wv_core::usb_return::Request::parse(request)?.verify_channel(&store)?;
        }
        let session = wv_core::phone_maintenance::PhoneSession::open(&inner, store, &old_pin)?;
        Ok(Arc::new(Self {
            state: Mutex::new(Some(session)),
            usb,
        }))
    }
    pub fn pending_store(&self) -> Result<String, PhoneError> {
        let guard = self.state.lock().map_err(|_| err())?;
        serialize_store(guard.as_ref().ok_or_else(err)?.pending_store()?)
    }
    pub fn complete(&self, updated_store: String) -> Result<String, PhoneError> {
        let updated_store = Zeroizing::new(updated_store);
        let store = parse_store(&updated_store)?;
        let session = self
            .state
            .lock()
            .map_err(|_| err())?
            .take()
            .ok_or_else(err)?;
        let remaining_ms = session.remaining()?.as_millis() as u64;
        let code = Zeroizing::new(session.complete(&store)?);
        response_json(
            serde_json::json!({"code":code.as_str(),"pin_change_complete":true,"remaining_ms":remaining_ms}),
            self.usb.as_deref(),
        )
    }
    pub fn cancel(&self) {
        if let Ok(mut state) = self.state.lock() {
            state.take();
        }
    }
}
#[uniffi::export]
pub fn validate_recovery_phrase(phrase: String) -> Result<(), PhoneError> {
    let phrase = Zeroizing::new(phrase);
    wv_core::full_backup::validate_recovery_phrase(&phrase)?;
    Ok(())
}

#[uniffi::export]
pub fn recover_full(
    packet: String,
    phrase: String,
    pin: String,
    store_json: Option<String>,
) -> Result<String, PhoneError> {
    let phrase = Zeroizing::new(phrase);
    let pin = Zeroizing::new(pin);
    let store_json = store_json.map(Zeroizing::new);
    let existing = store_json.as_ref().map(|s| parse_store(s)).transpose()?;
    let (inner, usb) = usb_or_plain(&packet)?;
    #[cfg(feature = "tpm-short")]
    if serde_json::from_str::<serde_json::Value>(&inner).map_err(|_| err())?["header"]["version"]
        == 2
    {
        let request = usb.as_deref().ok_or_else(|| PhoneError::Failed {
            reason: "TPM WalletVault recovery requires USB files".into(),
        })?;
        let parsed = wv_core::full_backup::RecoveryPacket::parse(&inner)?;
        if parsed.reserve_audit.is_some() {
            wv_core::usb_return::Request::parse(request)?
                .verify_channel(existing.as_ref().ok_or_else(err)?)?;
        }
        let (store, answer) =
            wv_core::full_backup::phone_recover_tpm(&inner, &phrase, &pin, existing)?;
        let file = wv_core::usb_return::seal(request, &answer)?;
        if parsed.registry_challenge.is_some() {
            return serde_json::to_string(
                &serde_json::json!({"reserve_recorded":true,"store":serialize_store(&store)?,
                "response_file":file,"comparison_code":wv_core::usb_return::comparison(&file)?}),
            )
            .map_err(|_| err());
        }
        if parsed.reserve_audit.is_some() {
            return serde_json::to_string(
                &serde_json::json!({"audit_only":true,"response_file":file,
                "comparison_code":wv_core::usb_return::comparison(&file)?}),
            )
            .map_err(|_| err());
        }
        return serde_json::to_string(&serde_json::json!({"store":serialize_store(&store)?,"response_file":file,"comparison_code":wv_core::usb_return::comparison(&file)?})).map_err(|_|err());
    }

    let (store, words, code) =
        wv_core::full_backup::phone_recover(&inner, &phrase, &pin, existing)?;
    let words = Zeroizing::new(words);
    let code = Zeroizing::new(code);
    response_json(
        serde_json::json!({"store":serialize_store(&store)?,"words":*words,"code":*code,"full_recovery":true}),
        usb.as_deref(),
    )
}

#[derive(uniffi::Object)]
pub struct ManualSession {
    session: Mutex<Option<wv_core::manual_channel::PhoneSession>>,
    response: Mutex<Option<Zeroizing<String>>>,
    usb: Option<String>,
}
#[uniffi::export]
impl ManualSession {
    #[uniffi::constructor]
    pub fn open(packet: String, store_json: String) -> Result<Arc<Self>, PhoneError> {
        let store_json = Zeroizing::new(store_json);
        let (inner, usb) = usb_or_plain(&packet)?;
        let store = parse_store(&store_json)?;
        if let Some(ref request) = usb {
            wv_core::usb_return::Request::parse(request)?.verify_channel(&store)?;
        }
        let session = wv_core::manual_channel::PhoneSession::open(&inner, store)?;
        Ok(Arc::new(Self {
            session: Mutex::new(Some(session)),
            response: Mutex::new(None),
            usb,
        }))
    }
    pub fn describe(&self) -> Result<String, PhoneError> {
        let guard = self.session.lock().map_err(|_| err())?;
        serde_json::to_string(&guard.as_ref().ok_or_else(err)?.describe()?).map_err(|_| err())
    }
    /// Save this OS-encrypted store durably before calling response_text.
    pub fn prepare(&self, pin: String) -> Result<String, PhoneError> {
        let pin = Zeroizing::new(pin);
        let session = self
            .session
            .lock()
            .map_err(|_| err())?
            .take()
            .ok_or_else(err)?;
        let confirmation = session.describe()?["operation"] == "confirm_pair";
        let (mut store, words, code) = session.prepare(&pin)?;
        let phrase = if confirmation && !store.recovery_phrase_shown {
            let phrase = wv_core::full_backup::phrase(&store, &pin)?;
            store.recovery_phrase_shown = true;
            Some(phrase)
        } else {
            None
        };
        let words = Zeroizing::new(words);
        let code = Zeroizing::new(code);
        let state = serialize_store(&store)?;
        let reply = Zeroizing::new(response_json(
            serde_json::json!({"words":*words,"code":*code,"recovery_phrase":phrase.as_ref().map(|p|p.as_str())}),
            self.usb.as_deref(),
        )?);
        *self.response.lock().map_err(|_| err())? = Some(reply);
        Ok(state)
    }
    /// One-shot; caller must have completed AtomicFile/Keystore persistence.
    pub fn response_text(&self) -> Result<String, PhoneError> {
        let reply = self
            .response
            .lock()
            .map_err(|_| err())?
            .take()
            .ok_or_else(err)?;
        Ok(reply.to_string())
    }
}

#[cfg(feature = "tpm-short")]
#[uniffi::export]
pub fn describe_tpm_provision(packet: String, store_json: String) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let store = parse_store(&store_json)?;
    let request = wv_core::usb_return::Request::parse(&packet)?;
    request.verify_channel(&store).map_err(|_| PhoneError::Failed { reason: "WV-T06: The PC setup file failed verification before checking your WalletVault PIN. Start a fresh setup request in Windows. Existing phone data is unchanged.".into() })?;
    serde_json::to_string(&wv_core::tpm_profile::describe_request(
        &request.request,
        &store,
    )?)
    .map_err(|_| err())
}
#[cfg(feature = "tpm-short")]
#[uniffi::export]
pub fn provision_tpm(
    packet: String,
    store_json: String,
    pin: String,
) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let pin = Zeroizing::new(pin);
    let store = parse_store(&store_json)?;
    let request = wv_core::usb_return::Request::parse(&packet)?;
    request.verify_channel(&store)?;
    let (store, answer) = wv_core::tpm_profile::phone_provision(&request.request, store, &pin)?;
    let response = wv_core::usb_return::seal(&packet, &answer)?;
    serde_json::to_string(&serde_json::json!({"store":serialize_store(&store)?,"response_file":response,"comparison_code":wv_core::usb_return::comparison(&response)?})).map_err(|_|err())
}

#[cfg(feature = "tpm-short")]
fn describe_tpm_packet(packet: &str, store: &PhoneStore) -> Result<serde_json::Value, PhoneError> {
    let protocol: serde_json::Value = serde_json::from_str(packet).map_err(|_| err())?;
    if protocol["protocol"] == wv_core::tpm_short::compact::PROTOCOL {
        Ok(wv_core::tpm_short::compact::describe_request(
            packet, store,
        )?)
    } else {
        Ok(wv_core::tpm_short::describe_request(packet, store)?)
    }
}
/// New short approval uses the same hardware-protected store and app PIN.
/// Its response is not available until prepare returns the updated store.
#[cfg(feature = "tpm-short")]
#[derive(uniffi::Object)]
pub struct TpmSession {
    state: Mutex<Option<(String, PhoneStore)>>,
    response: Mutex<Option<Zeroizing<String>>>,
    started: std::time::Instant,
    usb: Option<String>,
}
#[cfg(feature = "tpm-short")]
#[uniffi::export]
impl TpmSession {
    #[uniffi::constructor]
    pub fn open(packet: String, store_json: String) -> Result<Arc<Self>, PhoneError> {
        let store_json = Zeroizing::new(store_json);
        let store = parse_store(&store_json)?;
        let (inner, usb) = usb_or_plain(&packet)?;
        if let Some(request) = &usb {
            wv_core::usb_return::Request::parse(request)?.verify_channel(&store)?;
        }
        let _ = describe_tpm_packet(&inner, &store)?;
        Ok(Arc::new(Self {
            state: Mutex::new(Some((inner, store))),
            response: Mutex::new(None),
            started: std::time::Instant::now(),
            usb,
        }))
    }
    pub fn describe(&self) -> Result<String, PhoneError> {
        let guard = self.state.lock().map_err(|_| err())?;
        let (packet, store) = guard.as_ref().ok_or_else(err)?;
        serde_json::to_string(&describe_tpm_packet(packet, store)?).map_err(|_| err())
    }
    pub fn prepare(&self, pin: String) -> Result<String, PhoneError> {
        let pin = Zeroizing::new(pin);
        if self.started.elapsed() >= std::time::Duration::from_secs(600) {
            return Err(err());
        }
        let (packet, store) = self
            .state
            .lock()
            .map_err(|_| err())?
            .take()
            .ok_or_else(err)?;
        let protocol: serde_json::Value = serde_json::from_str(&packet).map_err(|_| err())?;
        let (store, code) = if protocol["protocol"] == wv_core::tpm_short::compact::PROTOCOL {
            wv_core::tpm_short::compact::PhoneApproval::open_from_store(&packet, &store, &pin)?
                .approve(store)?
        } else {
            wv_core::tpm_short::PhoneApproval::open_from_store(&packet, &store, &pin)?
                .approve(store, &pin)?
        };
        let updated = serialize_store(&store)?;
        let reply = if let Some(request) = &self.usb {
            response_json(serde_json::json!({"code":code.as_str()}), Some(request))?
        } else {
            response_json(
                serde_json::json!({"code":code.as_str(),"short_code":true,"no_prefix":true}),
                None,
            )?
        };
        *self.response.lock().map_err(|_| err())? = Some(Zeroizing::new(reply));
        Ok(updated)
    }
    /// Caller must complete its AtomicFile/Keystore commit before this one shot.
    pub fn response_text(&self) -> Result<String, PhoneError> {
        if self.started.elapsed() >= std::time::Duration::from_secs(600) {
            return Err(err());
        }
        let reply = self
            .response
            .lock()
            .map_err(|_| err())?
            .take()
            .ok_or_else(err)?;
        Ok(reply.to_string())
    }
}

#[cfg(test)]
mod size_tests {
    use super::*;
    #[test]
    fn oversized_state_cannot_be_saved_and_then_become_unreadable() {
        let store = PhoneStore {
            identity_private: "x".repeat(wv_core::format::MAX_DOCUMENT + 1),
            ..Default::default()
        };
        assert!(serialize_store(&store).is_err());
    }
}

#[cfg(all(test, feature = "tpm-short"))]
mod setup_tests {
    use super::*;
    use serde_json::{json, Value};
    #[test]
    fn unified_usb_setup_and_existing_pair_provision_use_the_real_bridge() {
        const PIN: &str = "72645183";
        let directory = tempfile::tempdir().unwrap();
        let mut pairing =
            wv_core::manual_channel::PairSession::start_compact(directory.path()).unwrap();
        pairing.challenge.protocol = "WalletVault/ManualPair/6".into();
        // Deliberately unrelated to the offline phone's wall clock. The
        // originating PC sessions still enforce their monotonic ten minutes.
        pairing.challenge.issued_ms = 946684800000;
        pairing.challenge.expires_ms = pairing.challenge.issued_ms + 600000;
        let challenge = serde_json::to_string(&pairing.challenge).unwrap();
        let usb = wv_core::usb_return::Session::new(&challenge).unwrap();
        let request = usb.request().text().unwrap();
        let initial = new_phone_store(PIN.into()).unwrap();
        let answer: Value =
            serde_json::from_str(&pair_manual(request.clone(), initial, PIN.into()).unwrap())
                .unwrap();
        assert!(answer["unified_setup"] == true);
        assert!(
            answer["recovery_phrase"]
                .as_str()
                .unwrap()
                .split_whitespace()
                .count()
                == 24
        );
        let file = answer["response_file"].as_str().unwrap();
        assert!(
            wv_core::usb_return::comparison(file).unwrap()
                == answer["comparison_code"].as_str().unwrap()
        );
        let bundle = usb.open(file).unwrap();
        let parsed: Value = serde_json::from_str(&bundle).unwrap();
        let recipient = parsed["recipient"].clone();
        assert!(parsed["protocol"] == "WalletVault/USBSetup/1");
        // A validly encoded substitute PQ key must not reach pending/committed pairing.
        let mut altered = parsed.clone();
        let mut public =
            wv_core::crypto::decode(recipient["public_key"].as_str().unwrap()).unwrap();
        public[100] ^= 1;
        altered["recipient"]["public_key"] = json!(wv_core::crypto::encode(&public));
        let mut other =
            wv_core::manual_channel::PairSession::start_compact(directory.path()).unwrap();
        other.challenge.protocol = "WalletVault/ManualPair/6".into();
        other.challenge = pairing.challenge.clone();
        assert!(other
            .finish(directory.path(), &altered.to_string())
            .is_err());
        assert!(!directory.path().join("pair.pending").exists());
        assert!(!directory.path().join("phone.pairing").exists());
        pairing.finish(directory.path(), &bundle).unwrap();
        std::fs::rename(
            directory.path().join("pair.pending"),
            directory.path().join("phone.pairing"),
        )
        .unwrap();
        assert!(wv_core::tpm_profile::enabled(directory.path()));
        let store = answer["store"].as_str().unwrap().to_owned();
        let original: PhoneStore = parse_store(&store).unwrap();
        assert!(
            serde_json::to_value(wv_core::tpm_short::provision(&original, PIN).unwrap()).unwrap()
                == recipient
        );
        // Existing 0.3.10 pairings can finish protection without replacing root or PIN.
        let session = wv_core::tpm_profile::Session::start(directory.path()).unwrap();
        let channel =
            wv_core::crypto::decode(&original.manual_channels[&session.request.desktop_public].0)
                .unwrap();
        let transport = wv_core::usb_return::Session::new_authenticated(
            &session.request.text().unwrap(),
            Some(&channel),
        )
        .unwrap();
        let setup_request = transport.request().text().unwrap();
        describe_tpm_provision(setup_request.clone(), store.clone()).unwrap();
        // A newly paired profile has no wallet. Exercise both transport paths
        // through the actual CLI and phone bridge, including PC confirmation.
        let password = "Synthetic pairing check fixture";
        wv_core::master::Master::create(directory.path(), password).unwrap();
        let mut fixture =
            json!({"pin":PIN,"initial_request":request,"tpm_request":setup_request,"store":store});
        let mut current = store.clone();
        for usb in [false, true] {
            let input = std::cell::RefCell::new(None);
            let mut handle = |msg: Value| {
                let reply = if msg["event"] == "secret_required" {
                    json!({"password":password})
                } else {
                    assert_eq!(msg["purpose"], "check_pairing_type");
                    let packet = if usb {
                        assert_eq!(msg["file_comparison_required"], false);
                        fixture["pairing_usb"] = msg["request_file"].clone();
                        msg["request_file"].as_str().unwrap().to_owned()
                    } else {
                        assert_eq!(msg["response_characters"], 12);
                        assert_eq!(msg["frames"].as_array().unwrap().len(), 1);
                        fixture["pairing_frame"] = msg["frames"][0].clone();
                        let frame = msg["frames"][0].as_str().unwrap();
                        wv_core::airgap::Collector::default()
                            .push(frame)
                            .unwrap()
                            .unwrap()
                    };
                    let (inner, _) = usb_or_plain(&packet).unwrap();
                    let parsed: Value = serde_json::from_str(&inner).unwrap();
                    assert_eq!(parsed["protocol"], "WalletVault/PairingType/1");
                    assert!(parsed.get("metadata").is_none() && parsed.get("vault_id").is_none());
                    assert_eq!(
                        pairing_type_is_usb(packet.clone(), current.clone()).unwrap(),
                        usb
                    );
                    if usb {
                        assert!(pairing_type_is_usb(inner, current.clone()).is_err());
                    }
                    let answer: Value = serde_json::from_str(
                        &approve_pairing_type(packet.clone(), current.clone(), PIN.into()).unwrap(),
                    )
                    .unwrap();
                    current = answer["store"].as_str().unwrap().to_owned();
                    assert!(pairing_type_is_usb(packet, current.clone()).is_err());
                    if usb {
                        assert!(answer.get("code").is_none());
                        json!({"response":answer["response_file"],"file_compared":false})
                    } else {
                        assert_eq!(answer["code"].as_str().unwrap().len(), 12);
                        json!({"response":answer["code"]})
                    }
                };
                *input.borrow_mut() = Some(Zeroizing::new(reply.to_string()));
            };
            let request = wv_core::service::Request::CheckPairingType {
                root: directory.path().into(),
            };
            let mut read = |_| Ok(input.borrow_mut().take().unwrap());
            let result = if usb {
                wv_core::manual_service::execute_usb(request, &mut handle, &mut read)
            } else {
                wv_core::manual_service::execute(request, &mut handle, &mut read)
            }
            .unwrap();
            assert_eq!(
                result,
                json!({"pairing_type_verified":true,"financial_keys_opened":false})
            );
        }
        if let Some(path) = std::env::var_os("WALLETVAULT_USB_SETUP_FIXTURE") {
            let private = Zeroizing::new(fixture.to_string());
            std::fs::write(path, private.as_bytes()).unwrap();
        }
        let mut forged: Value = serde_json::from_str(&setup_request).unwrap();
        forged["authentication"] = json!("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
        let error = describe_tpm_provision(forged.to_string(), store.clone())
            .unwrap_err()
            .to_string();
        assert!(error.contains("WV-T06") && !error.contains("Incorrect WalletVault PIN"));
        let result: Value =
            serde_json::from_str(&provision_tpm(setup_request, store, PIN.into()).unwrap())
                .unwrap();
        let updated: PhoneStore = parse_store(result["store"].as_str().unwrap()).unwrap();
        assert!(updated.manual_root == original.manual_root);
        let response = transport
            .open(result["response_file"].as_str().unwrap())
            .unwrap();
        session.finish(directory.path(), &response).unwrap();
    }
}

#[uniffi::export]
pub fn app_reset(packet: String, store_json: String, pin: String) -> Result<String, PhoneError> {
    let store_json = Zeroizing::new(store_json);
    let pin = Zeroizing::new(pin);
    let (inner, usb) = usb_or_plain(&packet)?;
    let store = parse_store(&store_json)?;
    if let Some(request) = &usb {
        wv_core::usb_return::Request::parse(request)?.verify_channel(&store)?;
    }
    let reset = wv_core::app_reset::Packet::parse(&inner)?;
    let (store, response, erase) = wv_core::app_reset::phone(&inner, store, &pin)?;
    let bytes = Zeroizing::new(wv_core::manual_words::decode(&response)?);
    let code = Zeroizing::new(wv_core::manual_words::code(&bytes)?);
    response_json(
        serde_json::json!({"store":if erase { None } else { Some(serialize_store(&store)?) },
        "code":*code,"erase_phone":erase,"reset_protocol":true,"reset_continue":reset.mode=="prepare"&&!reset.server_only}),
        usb.as_deref(),
    )
}
