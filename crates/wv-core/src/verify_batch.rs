//! Batch verification over the existing authenticated USB return transport.
//! Every member still uses its own compact verification and TPM unseal.
use crate::phone::PhoneStore;
use crate::tpm_short::compact::{self, PhoneApproval};
use crate::{usb_return, Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use zeroize::Zeroizing;

pub(crate) const PROTOCOL: &str = "WalletVault/VerifyBatch/1";
pub(crate) const MAX_MEMBERS: usize = 32;

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Batch {
    pub protocol: String,
    pub desktop_public: String,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub members: Vec<String>,
}

impl Batch {
    pub fn parse(text: &str) -> Result<Self> {
        if text.len() > 180_000 {
            return Err(Error::Authentication);
        }
        let batch: Self = serde_json::from_str(text)?;
        if batch.protocol != PROTOCOL || !(1..=MAX_MEMBERS).contains(&batch.members.len()) {
            return Err(Error::Authentication);
        }
        let mut previous = None;
        for member in &batch.members {
            let request = compact::Request::parse(member)?;
            if !request.is_verify()
                || request.desktop_public != batch.desktop_public
                || request.issued_ms < batch.issued_ms
                || request.expires_ms < batch.expires_ms
                || request.issued_ms >= batch.expires_ms
                || (previous.is_none()
                    && (request.issued_ms != batch.issued_ms
                        || request.expires_ms != batch.expires_ms))
                || previous.is_some_and(|(id, counter)| {
                    request.vault_id <= id || request.counter <= counter
                })
            {
                return Err(Error::Authentication);
            }
            previous = Some((request.vault_id, request.counter));
        }
        Ok(batch)
    }

    pub fn validate_codes(&self, response: &str) -> Result<()> {
        if response.len() != self.members.len() * 13 - 1 {
            return Err(Error::Authentication);
        }
        for code in response.split('\n') {
            compact::validate_response_code(code)?;
        }
        if response.split('\n').count() != self.members.len() {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}

fn open_batch(packet: &str, store: &PhoneStore) -> Result<Batch> {
    let request = usb_return::Request::parse(packet)?;
    request.verify_channel(store)?;
    Batch::parse(&request.request)
}

pub fn describe(packet: &str, store: &PhoneStore) -> Result<Vec<Value>> {
    open_batch(packet, store)?
        .members
        .iter()
        .map(|member| compact::describe_request(member, store))
        .collect()
}

/// Caller persists the authenticated replay counters before releasing the file.
pub fn approve(packet: &str, mut store: PhoneStore, pin: &str) -> Result<(PhoneStore, String)> {
    let batch = open_batch(packet, &store)?;
    let mut codes = Zeroizing::new(String::with_capacity(batch.members.len() * 13));
    for member in batch.members {
        let approval = PhoneApproval::open_from_store(&member, &store, pin)?;
        let (updated, code) = approval.approve(store)?;
        store = updated;
        if !codes.is_empty() {
            codes.push('\n');
        }
        codes.push_str(&code);
    }
    let response = usb_return::seal(packet, &codes)?;
    Ok((store, response))
}
