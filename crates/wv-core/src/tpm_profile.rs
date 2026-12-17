//! One-time authenticated USB provisioning of the phone's PUBLIC PQ recipient.
//! Works with an existing pairing; never resets its root, PIN or replay counter.
use crate::{
    crypto::*, format::*, manual_channel as channel, phone::PhoneStore, storage::*,
    tpm_short::Recipient, Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    path::Path,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::Zeroizing;

pub const REQUEST: &str = "WalletVault/TPMProvision/1";
const RESPONSE: &str = "WalletVault/TPMRecipient/1";
const NOISE: &str = "Noise_Npsk0_25519_ChaChaPoly_SHA256";

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Request {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub source_root_id: String,
    pub counter: u64,
    pub issued_ms: u64,
    pub expires_ms: u64,
    wrapped: String,
    tag: String,
}
impl Request {
    fn context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            REQUEST,
            self.session_id,
            &self.desktop_public,
            &self.source_root_id,
            self.counter,
            self.issued_ms,
            self.expires_ms,
        ))?)
    }
    fn auth_context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(self.context()?, &self.wrapped))?)
    }
    pub fn text(&self) -> Result<String> {
        Ok(serde_json::to_string(self)?)
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        crate::airgap::frame(&self.text()?)
    }
    fn parse(text: &str) -> Result<Self> {
        if text.len() > 4096 {
            return Err(Error::Authentication);
        }
        let r: Self = serde_json::from_str(text)?;
        if r.protocol != REQUEST
            || r.counter == 0
            || r.expires_ms.checked_sub(r.issued_ms) != Some(600000)
            || decode(&r.wrapped)?.len() != 80
            || decode(&r.tag)?.len() != 32
            || [&r.desktop_public, &r.source_root_id]
                .iter()
                .any(|v| hex::decode(v).map_or(true, |v| v.len() != 32))
        {
            return Err(Error::Authentication);
        }
        Ok(r)
    }
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Response {
    protocol: String,
    request_hash: String,
    recipient: Recipient,
    proof: String,
}
impl Response {
    fn proof_context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            RESPONSE,
            &self.request_hash,
            &self.recipient,
        ))?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > 4096 {
            return Err(Error::Authentication);
        }
        let r: Self = serde_json::from_str(text)?;
        if r.protocol != RESPONSE
            || hex::decode(&r.request_hash).map_or(true, |v| v.len() != 32)
            || decode(&r.proof)?.len() != 32
        {
            return Err(Error::Authentication);
        }
        r.recipient.id()?;
        Ok(r)
    }
}
pub struct Session {
    pub request: Request,
    nonce: Zeroizing<[u8; 32]>,
    started: Instant,
    pair_hash: String,
}
impl Session {
    pub fn start(root: &Path) -> Result<Self> {
        let (pairing, psk) = channel::pairing_data(root, false)?;
        let strict = hex::decode(
            pairing["offline_strict_public"]
                .as_str()
                .ok_or(Error::PhoneRequired)?,
        )
        .map_err(|_| Error::Authentication)?;
        if strict.len() != 32 {
            return Err(Error::Authentication);
        }
        let nonce = random_key();
        let now = channel::now_ms()?;
        let mut request = Request {
            protocol: REQUEST.into(),
            session_id: Uuid::new_v4(),
            desktop_public: pairing["desktop_public"]
                .as_str()
                .ok_or(Error::Authentication)?
                .into(),
            source_root_id: digest(&strict),
            counter: channel::next_counter(root)?,
            issued_ms: now,
            expires_ms: now + 600000,
            wrapped: String::new(),
            tag: String::new(),
        };
        let mut noise = snow::Builder::new(NOISE.parse().map_err(|_| Error::Authentication)?)
            .remote_public_key(&strict)
            .psk(0, &psk)
            .prologue(&request.context()?)
            .build_initiator()
            .map_err(|_| Error::Authentication)?;
        let mut bytes = [0; 96];
        let length = noise
            .write_message(nonce.as_ref(), &mut bytes)
            .map_err(|_| Error::Authentication)?;
        request.wrapped = encode(&bytes[..length]);
        request.tag = encode(
            channel::mac(
                &psk,
                b"WalletVault/TPMProvision/request/v1\0",
                &request.auth_context()?,
            )?
            .as_ref(),
        );
        Request::parse(&request.text()?)?;
        Ok(Self {
            request,
            nonce,
            started: Instant::now(),
            pair_hash: digest(&bounded_read(&root.join("phone.pairing"), 4096)?),
        })
    }
    pub fn remaining(&self) -> Result<Duration> {
        Duration::from_secs(600)
            .checked_sub(self.started.elapsed())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("TPM provisioning session expired"))
    }
    pub fn finish(self, root: &Path, text: &str) -> Result<()> {
        self.remaining()?;
        let r = Response::parse(text)?;
        if r.request_hash != digest(self.request.text()?.as_bytes())
            || r.recipient.source_root_id != self.request.source_root_id
        {
            return Err(Error::Authentication);
        }
        let tag = channel::mac(
            self.nonce.as_ref(),
            b"WalletVault/TPMProvision/phone-proof/v1\0",
            &r.proof_context()?,
        )?;
        if !bool::from(decode(&r.proof)?.ct_eq(tag.as_ref())) {
            return Err(Error::Authentication);
        }
        let saved = bounded_read(&root.join("phone.pairing"), 4096)?;
        if digest(&saved) != self.pair_hash {
            return Err(Error::Authentication);
        }
        let mut pairing: Value = serde_json::from_slice(&saved)?;
        if pairing["offline_strict_public"] != r.recipient.identity_public {
            return Err(Error::Authentication);
        }
        pairing["tpm_recipient"] = serde_json::to_value(r.recipient)?;
        let data = serde_json::to_vec(&pairing)?;
        if data.len() > 4096 {
            return Err(Error::Invalid("Pairing metadata exceeds safe size"));
        }
        self.remaining()?;
        atomic_replace(&root.join("phone.pairing"), &data)
    }
}
pub fn recipient(root: &Path) -> Result<Recipient> {
    let (pairing, _) = channel::pairing_data(root, false)?;
    let r: Recipient = serde_json::from_value(pairing["tpm_recipient"].clone())
        .map_err(|_| Error::Invalid("Enable 12-character TPM approvals once using USB"))?;
    r.id()?;
    if pairing["offline_strict_public"] != r.identity_public {
        return Err(Error::Authentication);
    }
    Ok(r)
}
pub fn enabled(root: &Path) -> bool {
    recipient(root).is_ok()
}
pub fn describe_request(text: &str, store: &PhoneStore) -> Result<Value> {
    let r = Request::parse(text)?;
    if store.manual_desktops.get(&r.desktop_public) != Some(&true) {
        return Err(Error::Invalid(
            "WV-T01: This PC is not paired with this phone. Use the PC setup wizard.",
        ));
    }
    let psk = Zeroizing::new(decode(
        &store
            .manual_channels
            .get(&r.desktop_public)
            .ok_or(Error::PhoneRequired)?
            .0,
    )?);
    let tag = channel::mac(
        &psk,
        b"WalletVault/TPMProvision/request/v1\0",
        &r.auth_context()?,
    )?;
    if !bool::from(decode(&r.tag)?.ct_eq(tag.as_ref())) {
        return Err(Error::Invalid("WV-T02: PC setup request verification failed before checking your WalletVault PIN. Create a fresh PC request."));
    }
    // The offline phone has no synchronized wall clock. The authenticated
    // lifetime is bounded by parse(); PC Session::finish owns the deadline.
    // Keep monotonic phone-operation timing and persistent replay protection.
    if r.counter
        <= store
            .manual_counters
            .get(&r.desktop_public)
            .copied()
            .unwrap_or(0)
    {
        return Err(Error::Invalid(
            "WV-T03: This setup request was already approved. Restart the step in Windows.",
        ));
    }
    Ok(serde_json::json!({"operation":"provision_tpm","desktop_public":r.desktop_public}))
}
pub fn phone_provision(
    text: &str,
    mut store: PhoneStore,
    pin: &str,
) -> Result<(PhoneStore, String)> {
    let started = Instant::now();
    let _ = describe_request(text, &store)?;
    crate::phone::verify_pin(&store, pin)?;
    let r = Request::parse(text)?;
    let root = unwrap_factor(
        &decode(store.manual_root.as_ref().ok_or(Error::PhoneRequired)?)?,
        pin,
    )?;
    if crate::offline_keys::root_id(&root)? != r.source_root_id {
        return Err(Error::Authentication);
    }
    let private = crate::offline_keys::private(&root)?;
    let psk = Zeroizing::new(decode(
        &store
            .manual_channels
            .get(&r.desktop_public)
            .ok_or(Error::PhoneRequired)?
            .0,
    )?);
    let mut noise = snow::Builder::new(NOISE.parse().map_err(|_| Error::Authentication)?)
        .local_private_key(private.as_ref())
        .psk(0, &psk)
        .prologue(&r.context()?)
        .build_responder()
        .map_err(|_| Error::Authentication)?;
    let mut nonce = Zeroizing::new([0; 64]);
    let length = noise
        .read_message(&decode(&r.wrapped)?, nonce.as_mut())
        .map_err(|_| Error::Authentication)?;
    if length != 32 {
        return Err(Error::Authentication);
    }
    let mut response = Response {
        protocol: RESPONSE.into(),
        request_hash: digest(text.as_bytes()),
        recipient: crate::tpm_short::provision(&store, pin)?,
        proof: String::new(),
    };
    response.proof = encode(
        channel::mac(
            &nonce[..length],
            b"WalletVault/TPMProvision/phone-proof/v1\0",
            &response.proof_context()?,
        )?
        .as_ref(),
    );
    if started.elapsed() >= Duration::from_secs(600) {
        return Err(Error::Authentication);
    }
    store.manual_counters.insert(r.desktop_public, r.counter);
    Ok((store, serde_json::to_string(&response)?))
}

#[cfg(test)]
mod tests {
    use super::*;
    const PIN: &str = "72645183";
    fn setup() -> (tempfile::TempDir, PhoneStore) {
        let dir = tempfile::tempdir().unwrap();
        let pairing = channel::PairSession::start_compact(dir.path()).unwrap();
        let request =
            crate::usb_return::Session::new(&serde_json::to_string(&pairing.challenge).unwrap())
                .unwrap();
        let (store, response, _) = crate::usb_return::pair(
            &request.request().text().unwrap(),
            PIN,
            crate::phone::initialize(PIN).unwrap(),
        )
        .unwrap();
        pairing.finish(dir.path(), &response).unwrap();
        crate::profile_fs::rename(
            dir.path().join("pair.pending"),
            dir.path().join("phone.pairing"),
        )
        .unwrap();
        (dir, store)
    }
    #[test]
    fn authenticated_usb_provisions_only_public_recipient_without_replacing_root() {
        let (dir, store) = setup();
        let original = store.manual_root.clone();
        let session = Session::start(dir.path()).unwrap();
        let (_, psk) = channel::pairing_data(dir.path(), false).unwrap();
        let usb = crate::usb_return::Session::new_authenticated(
            &session.request.text().unwrap(),
            Some(psk.as_ref()),
        )
        .unwrap();
        usb.request().verify_channel(&store).unwrap();
        let (updated, response) =
            phone_provision(&session.request.text().unwrap(), store, PIN).unwrap();
        assert_eq!(updated.manual_root, original);
        let encrypted = crate::usb_return::seal(&usb.request().text().unwrap(), &response).unwrap();
        let response = usb.open(&encrypted).unwrap();
        session.finish(dir.path(), &response).unwrap();
        let public = recipient(dir.path()).unwrap();
        assert_eq!(
            public.id().unwrap(),
            crate::tpm_short::provision(&updated, PIN)
                .unwrap()
                .id()
                .unwrap()
        );
        assert!(enabled(dir.path()));
        assert!(
            bounded_read(&dir.path().join("phone.pairing"), 4096)
                .unwrap()
                .len()
                < 4096
        );
    }
    #[test]
    fn wrong_pin_tampered_recipient_and_cross_session_response_cannot_enable_profile() {
        let (dir, store) = setup();
        let session = Session::start(dir.path()).unwrap();
        assert!(phone_provision(
            &session.request.text().unwrap(),
            serde_json::from_str(&serde_json::to_string(&store).unwrap()).unwrap(),
            "00000000"
        )
        .is_err());
        let (_store, response) =
            phone_provision(&session.request.text().unwrap(), store, PIN).unwrap();
        let mut tampered: Value = serde_json::from_str(&response).unwrap();
        tampered["recipient"]["public_key"] = serde_json::json!("AAAA");
        assert!(session.finish(dir.path(), &tampered.to_string()).is_err());
        assert!(!enabled(dir.path()));
        let other = Session::start(dir.path()).unwrap();
        assert!(other.finish(dir.path(), &response).is_err());
        assert!(!enabled(dir.path()));
    }
    #[test]
    fn setup_pre_pin_authentication_and_replay_do_not_require_synchronized_clocks() {
        let (dir, mut store) = setup();
        let session = Session::start(dir.path()).unwrap();
        let (_, psk) = channel::pairing_data(dir.path(), false).unwrap();
        let original = store.manual_root.clone();
        let resign = |r: &mut Request| {
            r.tag = encode(
                channel::mac(
                    &psk,
                    b"WalletVault/TPMProvision/request/v1\0",
                    &r.auth_context().unwrap(),
                )
                .unwrap()
                .as_ref(),
            );
        };
        let mut expired = session.request.clone();
        expired.issued_ms = channel::now_ms().unwrap() - 700000;
        expired.expires_ms = expired.issued_ms + 600000;
        resign(&mut expired);
        assert!(
            describe_request(&expired.text().unwrap(), &store).is_ok(),
            "Phone clock cannot establish the age of an authentic PC request"
        );
        expired.tag = encode(&[0u8; 32]);
        assert!(
            describe_request(&expired.text().unwrap(), &store)
                .unwrap_err()
                .to_string()
                .contains("WV-T02"),
            "Clock independence must not bypass authentication"
        );
        let mut future = session.request.clone();
        future.issued_ms = channel::now_ms().unwrap() + 120000;
        future.expires_ms = future.issued_ms + 600000;
        resign(&mut future);
        assert!(describe_request(&future.text().unwrap(), &store).is_ok());
        let mut timed_out = Session::start(dir.path()).unwrap();
        let (_, answer) = phone_provision(
            &timed_out.request.text().unwrap(),
            serde_json::from_slice(&serde_json::to_vec(&store).unwrap()).unwrap(),
            PIN,
        )
        .unwrap();
        timed_out.started = Instant::now() - Duration::from_secs(601);
        assert!(
            timed_out.finish(dir.path(), &answer).is_err(),
            "PC monotonic timeout still rejects the valid reply"
        );
        assert!(!enabled(dir.path()));
        store.manual_counters.insert(
            session.request.desktop_public.clone(),
            session.request.counter,
        );
        assert!(describe_request(&session.request.text().unwrap(), &store)
            .unwrap_err()
            .to_string()
            .contains("WV-T03"));
        assert!(store.manual_root == original);
        assert!(store.manual_counters[&session.request.desktop_public] == session.request.counter);
    }
}
