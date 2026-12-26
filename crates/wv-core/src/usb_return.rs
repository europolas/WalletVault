//! USB return files. A fresh, RAM-only X-Wing recipient for each QR request.
//! The comparison code authenticates the file by a separate visual user check;
//! it is not an encryption key, OTP, recovery seed, or shortened factor.
use crate::{crypto::*, format::digest, manual_channel, Error, Result};
use serde::{Deserialize, Serialize};
use std::time::Instant;
use subtle::ConstantTimeEq;
use uuid::Uuid;
use x_wing::{
    kem::{Decapsulate, Encapsulate, Kem},
    KeyExport,
};
use zeroize::Zeroizing;

pub const REQUEST: &str = "WalletVault/USBRequest/1";
pub const RESPONSE: &str = "WalletVault/USBResponse/1";
pub const MAX_FILE: usize = 2 * 1024 * 1024;
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Request {
    pub protocol: String,
    pub session_id: Uuid,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub request: String,
    pub public_key: String,
    pub authentication: String,
}
impl Request {
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > MAX_FILE {
            return Err(Error::Invalid("USB QR request is too large"));
        }
        let r: Self = serde_json::from_str(text)?;
        if r.protocol != REQUEST
            || r.expires_ms.checked_sub(r.issued_ms) != Some(600_000)
            || decode(&r.public_key)?.len() != x_wing::ENCAPSULATION_KEY_SIZE
        {
            return Err(Error::Invalid("Invalid USB return request"));
        }
        let inner: serde_json::Value = serde_json::from_str(&r.request)?;
        let supported = [
            "WalletVault/ManualPair/4",
            "WalletVault/ManualPair/5",
            "WalletVault/ManualPair/6",
            "WalletVault/Manual/3",
            "WalletVault/RecoverFull/1",
            crate::replace_phone::PROTOCOL,
            crate::app_reset::PROTOCOL,
            crate::phone_maintenance::PROTOCOL,
            crate::phone_maintenance::PAIRING_PROTOCOL,
        ]
        .contains(&inner["protocol"].as_str().unwrap_or(""));
        #[cfg(feature = "tpm-short")]
        let supported = supported
            || inner["protocol"] == crate::tpm_profile::REQUEST
            || inner["protocol"] == crate::tpm_short::compact::PROTOCOL
            || inner["protocol"] == crate::verify_batch::PROTOCOL;
        if !supported || request_times(&r.request, &inner)? != (r.issued_ms, r.expires_ms) {
            return Err(Error::Invalid("USB request context mismatch"));
        }
        Ok(r)
    }
    fn auth_context(&self) -> Result<Vec<u8>> {
        let mut unsigned = self.clone();
        unsigned.authentication.clear();
        Ok(serde_json::to_vec(&unsigned)?)
    }
    pub fn verify_channel(&self, store: &crate::phone::PhoneStore) -> Result<()> {
        let inner: serde_json::Value = serde_json::from_str(&self.request)?;
        let audit = inner["protocol"] == "WalletVault/RecoverFull/1"
            && inner.get("reserve_audit").is_some();
        if audit || is_paired_protocol(inner["protocol"].as_str().unwrap_or("")) {
            let pc = if audit {
                inner["header"]["issuer"]
                    .as_str()
                    .ok_or(Error::Authentication)?
                    .to_string()
            } else {
                desktop_identity(&self.request, &inner)?
            };
            let channel = Zeroizing::new(decode(
                &store
                    .manual_channels
                    .get(&pc)
                    .ok_or(Error::PhoneRequired)?
                    .0,
            )?);
            let tag = manual_channel::mac(
                &channel,
                b"WalletVault/USB/request-binding/v1\0",
                &self.auth_context()?,
            )?;
            if !bool::from(decode(&self.authentication)?.ct_eq(tag.as_ref())) {
                return Err(Error::Authentication);
            }
        } else if !self.authentication.is_empty() {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    pub fn text(&self) -> Result<String> {
        Ok(serde_json::to_string(self)?)
    }
    pub fn hash(&self) -> Result<String> {
        Ok(digest(self.text()?.as_bytes()))
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        crate::airgap::frame(&self.text()?)
    }
}

fn request_times(_text: &str, inner: &serde_json::Value) -> Result<(u64, u64)> {
    #[cfg(feature = "tpm-short")]
    if inner["protocol"] == crate::tpm_short::compact::PROTOCOL {
        let request = crate::tpm_short::compact::Request::parse(_text)?;
        return Ok((request.issued_ms, request.expires_ms));
    }
    Ok((
        inner["issued_ms"].as_u64().ok_or(Error::Authentication)?,
        inner["expires_ms"].as_u64().ok_or(Error::Authentication)?,
    ))
}

fn desktop_identity(_text: &str, inner: &serde_json::Value) -> Result<String> {
    #[cfg(feature = "tpm-short")]
    if inner["protocol"] == crate::tpm_short::compact::PROTOCOL {
        return Ok(crate::tpm_short::compact::Request::parse(_text)?.desktop_public);
    }
    Ok(inner["desktop_public"]
        .as_str()
        .ok_or(Error::Authentication)?
        .to_owned())
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Response {
    protocol: String,
    request_hash: String,
    kem_ciphertext: String,
    nonce: String,
    ciphertext: String,
}
impl Response {
    fn context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            &self.protocol,
            &self.request_hash,
            &self.kem_ciphertext,
            &self.nonce,
        ))?)
    }
}
pub struct Session {
    request: Request,
    private: x_wing::DecapsulationKey,
    started: Instant,
    used: std::cell::Cell<bool>,
}
impl Session {
    pub fn new(inner: &str) -> Result<Self> {
        Self::new_authenticated(inner, None)
    }
    pub fn new_authenticated(inner: &str, channel: Option<&[u8]>) -> Result<Self> {
        let value: serde_json::Value = serde_json::from_str(inner)?;
        let (issued_ms, expires_ms) = request_times(inner, &value)?;
        #[cfg(feature = "tpm-short")]
        if (value["protocol"] == crate::tpm_short::compact::PROTOCOL
            || value["protocol"] == crate::verify_batch::PROTOCOL
            || value["protocol"] == "WalletVault/RecoverFull/1"
                && value.get("reserve_audit").is_some())
            && channel.is_none()
        {
            return Err(Error::Authentication);
        }
        let (private, public) = x_wing::XWingKem::generate_keypair();
        let mut request = Request {
            protocol: REQUEST.into(),
            session_id: Uuid::new_v4(),
            issued_ms,
            expires_ms,
            request: inner.into(),
            public_key: encode(public.to_bytes().as_slice()),
            authentication: String::new(),
        };
        if let Some(key) = channel {
            request.authentication = encode(
                manual_channel::mac(
                    key,
                    b"WalletVault/USB/request-binding/v1\0",
                    &request.auth_context()?,
                )?
                .as_ref(),
            );
        }
        Request::parse(&request.text()?)?;
        Ok(Self {
            request,
            private,
            started: Instant::now(),
            used: std::cell::Cell::new(false),
        })
    }
    pub fn request(&self) -> &Request {
        &self.request
    }
    pub fn open(&self, text: &str) -> Result<Zeroizing<String>> {
        if self.used.replace(true) {
            return Err(Error::Invalid("USB response session was already consumed"));
        }
        if self.started.elapsed() >= manual_channel::TTL {
            return Err(Error::Invalid("USB response session expired"));
        }
        if text.len() > MAX_FILE {
            return Err(Error::Invalid("USB response file is too large"));
        }
        let r: Response = serde_json::from_str(text)?;
        if r.protocol != RESPONSE || r.request_hash != self.request.hash()? {
            return Err(Error::Invalid(
                "This response belongs to another QR session",
            ));
        }
        let ct = decode(&r.kem_ciphertext)?;
        let ct = x_wing::Ciphertext::try_from(ct.as_slice()).map_err(|_| Error::Authentication)?;
        let secret = Zeroizing::new(self.private.decapsulate(&ct));
        let key = manual_channel::mac(
            secret.as_slice(),
            b"WalletVault/USB/file-key/v1\0",
            r.request_hash.as_bytes(),
        )?;
        let nonce: [u8; 24] = decode(&r.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let plain = decrypt(&key, &nonce, &decode(&r.ciphertext)?, &r.context()?)?;
        if plain.len() > MAX_FILE {
            return Err(Error::Authentication);
        }
        let result = Zeroizing::new(
            std::str::from_utf8(&plain)
                .map_err(|_| Error::Authentication)?
                .to_owned(),
        );
        // Reject malformed/shortened factors before handing them to the existing protocol.
        validate_response(&self.request, &result)?;
        Ok(result)
    }
}
pub(crate) fn is_paired_protocol(protocol: &str) -> bool {
    if protocol == "WalletVault/Manual/3"
        || protocol == crate::replace_phone::PROTOCOL
        || protocol == crate::app_reset::PROTOCOL
        || protocol == crate::phone_maintenance::PROTOCOL
        || protocol == crate::phone_maintenance::PAIRING_PROTOCOL
    {
        return true;
    }
    #[cfg(feature = "tpm-short")]
    if protocol == crate::tpm_profile::REQUEST
        || protocol == crate::tpm_short::compact::PROTOCOL
        || protocol == crate::verify_batch::PROTOCOL
    {
        return true;
    }
    false
}
fn validate_response(request: &Request, text: &str) -> Result<()> {
    let inner: serde_json::Value = serde_json::from_str(&request.request)?;
    if inner["protocol"] == crate::phone_maintenance::PROTOCOL
        || inner["protocol"] == crate::phone_maintenance::PAIRING_PROTOCOL
    {
        if crate::manual_words::decode(text)?.len() != 32 {
            return Err(Error::Invalid(
                "Phone maintenance requires the full completion receipt",
            ));
        }
        return Ok(());
    }
    #[cfg(feature = "tpm-short")]
    {
        if inner["protocol"] == crate::tpm_short::compact::PROTOCOL {
            return crate::tpm_short::compact::validate_response_code(text);
        }
        if inner["protocol"] == crate::verify_batch::PROTOCOL {
            return crate::verify_batch::Batch::parse(&request.request)?.validate_codes(text);
        }
        if inner["protocol"] == "WalletVault/ManualPair/6" {
            crate::manual_channel::UsbSetupResponse::parse(text)?;
            return Ok(());
        }
        if inner["protocol"] == "WalletVault/RecoverFull/1" && inner["header"]["version"] == 2 {
            return crate::full_backup::validate_tpm_reply(text);
        }
        if inner["protocol"] == crate::tpm_profile::REQUEST {
            let _ = crate::tpm_profile::Response::parse(text)?;
            return Ok(());
        }
    }
    let _ = crate::manual_words::decode(text)?;
    Ok(())
}
pub fn seal(request: &str, response: &str) -> Result<String> {
    let request = Request::parse(request)?;
    validate_response(&request, response)?;
    let public = x_wing::EncapsulationKey::try_from(decode(&request.public_key)?.as_slice())
        .map_err(|_| Error::Authentication)?;
    let (ct, secret) = public.encapsulate();
    let secret = Zeroizing::new(secret);
    let request_hash = request.hash()?;
    let key = manual_channel::mac(
        secret.as_slice(),
        b"WalletVault/USB/file-key/v1\0",
        request_hash.as_bytes(),
    )?;
    let nonce: [u8; 24] = random_key()[..24]
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let mut r = Response {
        protocol: RESPONSE.into(),
        request_hash,
        kem_ciphertext: encode(ct.as_slice()),
        nonce: encode(&nonce),
        ciphertext: String::new(),
    };
    r.ciphertext = encode(&encrypt(&key, &nonce, response.as_bytes(), &r.context()?)?);
    let file = serde_json::to_string(&r)?;
    if file.len() > MAX_FILE {
        return Err(Error::Invalid("USB response file is too large"));
    }
    Ok(file)
}
pub fn comparison(file: &str) -> Result<String> {
    if file.len() > MAX_FILE {
        return Err(Error::Invalid("USB response file is too large"));
    }
    // Eight groups of four hex characters, compared visually, never typed.
    let hash = digest(file.as_bytes()).to_ascii_uppercase();
    Ok(hash.as_bytes()[..32]
        .chunks(4)
        .map(|s| std::str::from_utf8(s).unwrap_or(""))
        .collect::<Vec<_>>()
        .join(" "))
}
/// Phone-only enrollment preparation. Persist this protected state before export.
pub fn pair(
    request: &str,
    pin: &str,
    store: crate::phone::PhoneStore,
) -> Result<(crate::phone::PhoneStore, String, Option<Zeroizing<String>>)> {
    let request = Request::parse(request)?;
    let challenge: crate::manual_channel::PairChallenge = serde_json::from_str(&request.request)?;
    let (mut store, response) = crate::manual_channel::phone_pair(&request.request, pin, store)?;
    store.manual_desktops.insert(challenge.desktop_public, true);
    // A fresh complete-setup request always gates its own response on recording
    // the phrase, including a retry with a renewed PC identity after cancellation.
    let phrase = if !store.recovery_phrase_shown || challenge.protocol == "WalletVault/ManualPair/6"
    {
        let phrase = crate::full_backup::phrase(&store, pin)?;
        store.recovery_phrase_shown = true;
        Some(phrase)
    } else {
        None
    };
    Ok((store, response, phrase))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn expired_and_reused_return_sessions_are_rejected_without_restarting_the_clock() {
        let now = manual_channel::now_ms().unwrap();
        let inner = serde_json::json!({"protocol":"WalletVault/ManualPair/5","issued_ms":now,"expires_ms":now+600000});
        let mut session = Session::new(&inner.to_string()).unwrap();
        session.started = Instant::now() - manual_channel::TTL;
        let reply = crate::manual_words::code(&[3u8; 80]).unwrap();
        let file = seal(&session.request.text().unwrap(), &reply).unwrap();
        assert!(session
            .open(&file)
            .unwrap_err()
            .to_string()
            .contains("expired"));
        assert!(session
            .open(&file)
            .unwrap_err()
            .to_string()
            .contains("consumed"));
    }
}
