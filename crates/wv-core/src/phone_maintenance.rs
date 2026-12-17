//! Authenticated, nonfinancial PIN-change completion. No unlock grant or
//! reusable factor is returned to the PC. The caller persists the changed phone
//! store before requesting the one-shot completion receipt.
use crate::{
    crypto::{decode, encode, random_key},
    manual_channel as channel,
    phone::PhoneStore,
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    path::Path,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use uuid::Uuid;
use zeroize::Zeroizing;
pub const PROTOCOL: &str = "WalletVault/PhonePinChange/1";
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Packet {
    pub protocol: String,
    pub session_id: Uuid,
    pub desktop_public: String,
    pub counter: u64,
    pub action: String,
    pub nonce: String,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub authentication: String,
}
impl Packet {
    fn unsigned(&self) -> Result<Vec<u8>> {
        let mut value = self.clone();
        value.authentication.clear();
        Ok(serde_json::to_vec(&value)?)
    }
    fn mac(&self, key: &[u8], domain: &[u8]) -> Result<Zeroizing<[u8; 32]>> {
        channel::mac(key, domain, &self.unsigned()?)
    }
    pub fn text(&self) -> Result<String> {
        Ok(serde_json::to_string(self)?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > 8192 {
            return Err(Error::Invalid(
                "Phone maintenance request exceeds the size limit",
            ));
        }
        let packet: Self = serde_json::from_str(text)?;
        if packet.protocol != PROTOCOL
            || packet.action != "change_pin"
            || packet.counter == 0
            || packet.expires_ms.checked_sub(packet.issued_ms) != Some(600000)
            || decode(&packet.nonce)?.len() != 32
            || decode(&packet.authentication)?.len() != 32
            || hex::decode(&packet.desktop_public).map_or(true, |v| v.len() != 32)
        {
            return Err(Error::Authentication);
        }
        Ok(packet)
    }
}
pub struct DesktopSession {
    pub packet: Packet,
    key: Zeroizing<Vec<u8>>,
    started: Instant,
}
impl DesktopSession {
    pub fn start(root: &Path) -> Result<Self> {
        crate::master::Master::require_configured(root)?;
        let (pair, key) = channel::pairing_data(root, false)?;
        let now = channel::now_ms()?;
        let mut packet = Packet {
            protocol: PROTOCOL.into(),
            session_id: Uuid::new_v4(),
            desktop_public: pair["desktop_public"]
                .as_str()
                .ok_or(Error::Authentication)?
                .into(),
            counter: channel::next_counter(root)?,
            action: "change_pin".into(),
            nonce: encode(random_key().as_ref()),
            issued_ms: now,
            expires_ms: now + 600000,
            authentication: String::new(),
        };
        packet.authentication = encode(
            packet
                .mac(&key, b"WalletVault/phone-maintenance/request/v1\0")?
                .as_ref(),
        );
        Ok(Self {
            packet,
            key,
            started: Instant::now(),
        })
    }
    pub fn remaining(&self) -> Result<Duration> {
        channel::TTL
            .checked_sub(self.started.elapsed())
            .filter(|v| !v.is_zero())
            .ok_or(Error::Invalid("PIN change confirmation expired"))
    }
    pub fn finish(self, response: &str) -> Result<Value> {
        self.remaining()?;
        let received = crate::manual_words::decode(response)?;
        let expected = self
            .packet
            .mac(&self.key, b"WalletVault/phone-maintenance/pin-changed/v1\0")?;
        if received.len() != 32 || !bool::from(received.ct_eq(expected.as_ref())) {
            return Err(Error::Authentication);
        }
        Ok(
            json!({"pin_change_complete":true,"phone_receipt_verified":true,"financial_keys_opened":false}),
        )
    }
}
pub struct PhoneSession {
    packet: Packet,
    key: Zeroizing<Vec<u8>>,
    pending: PhoneStore,
    previous_verifier: Zeroizing<String>,
    started: Instant,
    lifetime: Duration,
}
impl PhoneSession {
    pub fn open(text: &str, mut store: PhoneStore, pin: &str) -> Result<Self> {
        let packet = Packet::parse(text)?;
        let now = channel::now_ms()?;
        if now < packet.issued_ms.saturating_sub(60000) || now > packet.expires_ms {
            return Err(Error::Invalid(
                "PIN change request expired or phone clock is incorrect",
            ));
        }
        if store.manual_desktops.get(&packet.desktop_public) != Some(&true)
            || packet.counter
                <= store
                    .manual_counters
                    .get(&packet.desktop_public)
                    .copied()
                    .unwrap_or(0)
        {
            return Err(Error::Authentication);
        }
        let key = Zeroizing::new(decode(
            &store
                .manual_channels
                .get(&packet.desktop_public)
                .ok_or(Error::Authentication)?
                .0,
        )?);
        if !bool::from(
            decode(&packet.authentication)?.ct_eq(
                packet
                    .mac(&key, b"WalletVault/phone-maintenance/request/v1\0")?
                    .as_ref(),
            ),
        ) {
            return Err(Error::Authentication);
        }
        crate::phone::verify_pin(&store, pin)?;
        let previous_verifier = Zeroizing::new(store.pin_verifier.clone());
        store
            .manual_counters
            .insert(packet.desktop_public.clone(), packet.counter);
        let lifetime = Duration::from_millis(packet.expires_ms - now);
        Ok(Self {
            packet,
            key,
            pending: store,
            previous_verifier,
            started: Instant::now(),
            lifetime,
        })
    }
    pub fn pending_store(&self) -> Result<&PhoneStore> {
        self.remaining()?;
        Ok(&self.pending)
    }
    pub fn remaining(&self) -> Result<Duration> {
        self.lifetime
            .checked_sub(self.started.elapsed())
            .filter(|v| !v.is_zero())
            .ok_or(Error::Invalid("PIN change confirmation expired"))
    }
    pub fn complete(self, updated: &PhoneStore) -> Result<String> {
        self.remaining()?;
        if updated.pin_verifier == *self.previous_verifier
            || updated.manual_desktops.get(&self.packet.desktop_public) != Some(&true)
            || updated.manual_counters.get(&self.packet.desktop_public)
                != Some(&self.packet.counter)
        {
            return Err(Error::Authentication);
        }
        let key = Zeroizing::new(decode(
            &updated
                .manual_channels
                .get(&self.packet.desktop_public)
                .ok_or(Error::Authentication)?
                .0,
        )?);
        if !bool::from(key.ct_eq(self.key.as_slice())) {
            return Err(Error::Authentication);
        }
        crate::manual_words::words(
            self.packet
                .mac(&self.key, b"WalletVault/phone-maintenance/pin-changed/v1\0")?
                .as_ref(),
        )
    }
}
