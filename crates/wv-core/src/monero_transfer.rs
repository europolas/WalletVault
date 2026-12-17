//! Public, typed Monero intent. Private scanner/transaction state is never in a QR.
use crate::{format::*, Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use uuid::Uuid;
/// Explicit privacy approval: exporting one-time key images reveals spend
/// linkage. It is not approval to sign or publish a payment.
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct ExchangeApproval {
    pub session_id: Uuid,
    pub request_hash: String,
    pub output_count: u32,
}
impl ExchangeApproval {
    pub fn validate(&self, r: &PublicRecord) -> Result<()> {
        if r.asset.network != Network::Monero
            || self.session_id.is_nil()
            || !(1..=64).contains(&self.output_count)
            || self.request_hash.len() != 64
            || hex::decode(&self.request_hash).map_or(true, |b| b.len() != 32)
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    pub fn summary(&self, r: &PublicRecord) -> Result<Value> {
        self.validate(r)?;
        Ok(
            json!({"exchange_session":self.session_id,"encrypted_request_hash":self.request_hash,"output_count":self.output_count}),
        )
    }
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Plan {
    pub id: Uuid,
    pub from: String,
    pub to: String,
    pub atomic: u64,
    pub fee_atomic: u64,
    pub expires_unix: u64,
    pub inputs_hash: String,
}
impl Plan {
    pub fn validate(&self, r: &PublicRecord) -> Result<()> {
        if r.asset.network != Network::Monero
            || r.asset.contract.is_some()
            || r.address != self.from
            || self.from == self.to
            || self.atomic == 0
            || self.fee_atomic == 0
            || self.fee_atomic > 10_000_000_000
            || self.inputs_hash.len() != 64
            || hex::decode(&self.inputs_hash).map_or(true, |b| b.len() != 32)
        {
            return Err(Error::Invalid("invalid Monero payment intent"));
        }
        crate::monero_keys::validate_address(&self.to)
    }
    pub fn summary(&self, r: &PublicRecord) -> Result<Value> {
        self.validate(r)?;
        Ok(
            json!({"network":"monero","recipient":self.to,"amount":crate::balances::format_units(&self.atomic.to_string(),12)?,"symbol":"XMR","fee":crate::balances::format_units(&self.fee_atomic.to_string(),12)?,"fee_symbol":"XMR","contract":null,"private_scan_state_in_qr":false}),
        )
    }
}
