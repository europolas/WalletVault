//! Re-enrol the SAME recovery root on a replacement phone, without changing
//! desktop trust, record encryption, TPM objects or the monotonic PC sequence.
use crate::{crypto::*, manual_channel, phone::PhoneStore, Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::{
    path::Path,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::Zeroizing;
pub const PROTOCOL: &str = "WalletVault/ReplacePhone/1";
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Packet {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub strict_public: String,
    pub counter_floor: u64,
    pub challenge: String,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub authentication: String,
}
impl Packet {
    fn unsigned(&self) -> Result<Vec<u8>> {
        let mut p = self.clone();
        p.authentication.clear();
        Ok(serde_json::to_vec(&p)?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > 4096 {
            return Err(Error::Authentication);
        }
        let p: Self = serde_json::from_str(text)?;
        if p.protocol != PROTOCOL
            || p.expires_ms.checked_sub(p.issued_ms) != Some(600_000)
            || hex::decode(&p.desktop_public)
                .map_err(|_| Error::Authentication)?
                .len()
                != 32
            || hex::decode(&p.strict_public)
                .map_err(|_| Error::Authentication)?
                .len()
                != 32
            || decode(&p.challenge)?.len() != 32
            || decode(&p.authentication)?.len() != 32
        {
            return Err(Error::Authentication);
        }
        Ok(p)
    }
    fn proof(&self, key: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
        manual_channel::mac(
            key,
            b"WalletVault/replace-phone/proof/v1\0",
            &serde_json::to_vec(self)?,
        )
    }
}
pub struct Session {
    pub packet: Packet,
    key: Zeroizing<Vec<u8>>,
    started: Instant,
}
impl Session {
    pub fn start(root: &Path) -> Result<Self> {
        crate::master::Master::require_configured(root)?;
        let (data, key) = manual_channel::pairing_data(root, false)?;
        let issued_ms = manual_channel::now_ms()?;
        let mut packet = Packet {
            protocol: PROTOCOL.into(),
            session_id: Uuid::new_v4(),
            desktop_public: data["desktop_public"]
                .as_str()
                .ok_or(Error::Authentication)?
                .into(),
            strict_public: data["offline_strict_public"]
                .as_str()
                .ok_or(Error::PhoneRequired)?
                .into(),
            counter_floor: manual_channel::next_counter(root)?,
            challenge: encode(random_key().as_ref()),
            issued_ms,
            expires_ms: issued_ms + 600_000,
            authentication: String::new(),
        };
        packet.authentication = encode(
            manual_channel::mac(
                &key,
                b"WalletVault/replace-phone/request/v1\0",
                &packet.unsigned()?,
            )?
            .as_ref(),
        );
        Ok(Self {
            packet,
            key,
            started: Instant::now(),
        })
    }
    pub fn remaining(&self) -> Result<Duration> {
        manual_channel::TTL
            .checked_sub(self.started.elapsed())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("Replacement phone session expired"))
    }
    pub fn finish(self, response: &str) -> Result<serde_json::Value> {
        self.remaining()?;
        let proof = crate::manual_words::decode(response)?;
        if !bool::from(proof.ct_eq(self.packet.proof(&self.key)?.as_ref())) {
            return Err(Error::Authentication);
        }
        Ok(
            json!({"replacement_verified":true,"existing_keys_unchanged":true,"old_phone_revoked":false}),
        )
    }
}
pub fn restore(
    text: &str,
    words: &str,
    pin: &str,
    existing: Option<PhoneStore>,
) -> Result<(PhoneStore, String)> {
    let p = Packet::parse(text)?;
    let public = hex::decode(&p.strict_public).map_err(|_| Error::Authentication)?;
    let root = crate::full_backup::recover_root(words, pin, &public)?;
    let key = manual_channel::mac(
        root.as_ref(),
        b"WalletVault/manual-channel/v3\0",
        p.desktop_public.as_bytes(),
    )?;
    if !bool::from(
        decode(&p.authentication)?.ct_eq(
            manual_channel::mac(
                key.as_ref(),
                b"WalletVault/replace-phone/request/v1\0",
                &p.unsigned()?,
            )?
            .as_ref(),
        ),
    ) {
        return Err(Error::Authentication);
    }
    let mut store = match existing {
        Some(s) => {
            crate::phone::verify_pin(&s, pin)?;
            if let Some(wrapped) = &s.manual_root {
                let old = unwrap_factor(&decode(wrapped)?, pin)?;
                if !bool::from(old.ct_eq(root.as_ref())) {
                    return Err(Error::Invalid(
                        "This phone contains different WalletVault data; it was not overwritten",
                    ));
                }
            }
            s
        }
        None => crate::phone::initialize(pin)?,
    };
    store.manual_root = Some(encode(&wrap_factor(&root, pin)?));
    store.recovery_phrase_shown = true;
    crate::offline_keys::ensure_roots(&mut store, pin)?;
    store.manual_channels.insert(
        p.desktop_public.clone(),
        crate::phone::ChannelSecret(encode(key.as_ref())),
    );
    store.manual_desktops.insert(p.desktop_public.clone(), true);
    let counter = store
        .manual_counters
        .entry(p.desktop_public.clone())
        .or_default();
    *counter = (*counter).max(p.counter_floor);
    let response = crate::manual_words::words(p.proof(key.as_ref())?.as_ref())?;
    Ok((store, response))
}

#[cfg(test)]
mod tests {
    use super::*;
    const PASSWORD: &str = "Synthetic replacement profile password 2026";
    const PIN: &str = "739152";
    fn setup() -> (tempfile::TempDir, PhoneStore, String) {
        let dir = tempfile::TempDir::new().unwrap();
        crate::master::Master::create(dir.path(), PASSWORD).unwrap();
        let pair = manual_channel::PairSession::start_compact(dir.path()).unwrap();
        let (mut phone, reply) = manual_channel::phone_pair(
            &serde_json::to_string(&pair.challenge).unwrap(),
            PIN,
            crate::phone::initialize(PIN).unwrap(),
        )
        .unwrap();
        pair.finish(dir.path(), &reply).unwrap();
        std::fs::rename(
            dir.path().join("pair.pending"),
            dir.path().join("phone.pairing"),
        )
        .unwrap();
        let pc = manual_channel::pairing(dir.path(), false).unwrap().0;
        phone.manual_desktops.insert(pc, true);
        let words = crate::full_backup::phrase(&phone, PIN).unwrap().to_string();
        (dir, phone, words)
    }
    #[test]
    fn replacement_proves_same_root_preserves_pc_trust_and_replay_floor() {
        let (dir, phone, words) = setup();
        let original = std::fs::read(dir.path().join("phone.pairing")).unwrap();
        let session = Session::start(dir.path()).unwrap();
        let packet = serde_json::to_string(&session.packet).unwrap();
        assert!(restore(&packet, &words, "739153", None).is_err());
        let mut substituted = session.packet.clone();
        substituted.counter_floor += 1;
        assert!(restore(
            &serde_json::to_string(&substituted).unwrap(),
            &words,
            PIN,
            None
        )
        .is_err());
        let (restored, proof) = restore(&packet, &words, PIN, None).unwrap();
        assert_eq!(
            restored.manual_counters[&session.packet.desktop_public],
            session.packet.counter_floor
        );
        #[cfg(feature = "tpm-short")]
        assert_eq!(
            crate::tpm_short::provision(&restored, PIN)
                .unwrap()
                .id()
                .unwrap(),
            crate::tpm_short::provision(&phone, PIN)
                .unwrap()
                .id()
                .unwrap()
        );
        assert_eq!(
            restored.manual_channels[&session.packet.desktop_public].0,
            phone.manual_channels[&session.packet.desktop_public].0
        );
        session.finish(&proof).unwrap();
        assert_eq!(
            original,
            std::fs::read(dir.path().join("phone.pairing")).unwrap()
        );
        let different = Session::start(dir.path()).unwrap();
        assert!(different.finish(&proof).is_err());
        let next = Session::start(dir.path()).unwrap();
        let (different_dir, different_phone, _) = setup();
        drop(different_dir);
        assert!(restore(
            &serde_json::to_string(&next.packet).unwrap(),
            &words,
            PIN,
            Some(different_phone)
        )
        .is_err());
    }
    #[test]
    fn replacement_usb_is_authenticated_bound_and_contains_only_encrypted_proof() {
        let (dir, _, words) = setup();
        let session = Session::start(dir.path()).unwrap();
        let (_, key) = manual_channel::pairing(dir.path(), false).unwrap();
        let transport = crate::usb_return::Session::new_authenticated(
            &serde_json::to_string(&session.packet).unwrap(),
            Some(&key),
        )
        .unwrap();
        let request = transport.request().text().unwrap();
        let (restored, proof) = restore(&transport.request().request, &words, PIN, None).unwrap();
        transport.request().verify_channel(&restored).unwrap();
        let sealed = crate::usb_return::seal(&request, &proof).unwrap();
        assert!(!sealed.contains(&words));
        session.finish(&transport.open(&sealed).unwrap()).unwrap();
        assert!(transport.open(&sealed).is_err());
    }
}
