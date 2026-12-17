//! Locally constructed TRX / TRC20 transfer only. No node-supplied signing bytes.
//! Wire field numbers follow tronprotocol/protocol; see docs/specs/tron-transfer-v1.md.
use crate::{
    balances::{client, format_units, tron_block_header, tron_post, Provider},
    format::{Network, PublicRecord, SecretRecord},
    transactions::{SignedTransfer, TransferPlan},
    Error, Result,
};
use bitcoin::secp256k1::{
    ecdsa::{RecoverableSignature, RecoveryId},
    Message as SecpMessage, Secp256k1, SecretKey,
};
use prost::Message;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use sha3::Keccak256;
use std::time::{SystemTime, UNIX_EPOCH};
use zeroize::Zeroizing;

// This subset can express exactly one default-owner transfer, no memo, auths,
// alternate permission, scripts, TRC10 value or arbitrary contract method.
#[derive(Clone, PartialEq, Message)]
struct Parameter {
    #[prost(string, tag = "1")]
    type_url: String,
    #[prost(bytes = "vec", tag = "2")]
    value: Vec<u8>,
}
#[derive(Clone, PartialEq, Message)]
struct Contract {
    #[prost(int32, tag = "1")]
    kind: i32,
    #[prost(message, optional, tag = "2")]
    parameter: Option<Parameter>,
}
#[derive(Clone, PartialEq, Message)]
struct NativeTransfer {
    #[prost(bytes = "vec", tag = "1")]
    owner: Vec<u8>,
    #[prost(bytes = "vec", tag = "2")]
    recipient: Vec<u8>,
    #[prost(int64, tag = "3")]
    amount: i64,
}
#[derive(Clone, PartialEq, Message)]
struct TokenTransfer {
    #[prost(bytes = "vec", tag = "1")]
    owner: Vec<u8>,
    #[prost(bytes = "vec", tag = "2")]
    contract: Vec<u8>,
    #[prost(bytes = "vec", tag = "4")]
    data: Vec<u8>,
}
#[derive(Clone, PartialEq, Message)]
struct Raw {
    #[prost(bytes = "vec", tag = "1")]
    reference_height: Vec<u8>,
    #[prost(bytes = "vec", tag = "4")]
    reference_hash: Vec<u8>,
    #[prost(int64, tag = "8")]
    expiration: i64,
    #[prost(message, repeated, tag = "11")]
    contracts: Vec<Contract>,
    #[prost(int64, tag = "14")]
    timestamp: i64,
    #[prost(int64, tag = "18")]
    fee_limit: i64,
}
#[derive(Clone, PartialEq, Message)]
struct Transaction {
    #[prost(message, optional, tag = "1")]
    raw: Option<Raw>,
    #[prost(bytes = "vec", repeated, tag = "2")]
    signatures: Vec<Vec<u8>>,
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Plan {
    pub from: String,
    pub to: String,
    pub amount: String,
    pub contract: Option<String>,
    pub reference_height: String,
    pub reference_hash: String,
    pub timestamp: i64,
    pub expiration: i64,
    pub fee_limit_sun: u64,
    // Non-binding chain-price estimates. Only fee_limit is a signed Energy cap.
    pub bandwidth_fee_sun: u64,
    pub activation_fee_sun: u64,
}
fn address(value: &str) -> Result<Vec<u8>> {
    crate::addresses::validate_address(&Network::Tron, value)?;
    bs58::decode(value)
        .with_check(None)
        .into_vec()
        .map_err(|_| Error::Authentication)
}
fn amount(value: &str) -> Result<u128> {
    if value.is_empty() || value.len() > 39 || !value.bytes().all(|b| b.is_ascii_digit()) {
        return Err(Error::Invalid("invalid TRON amount"));
    }
    value
        .parse()
        .map_err(|_| Error::Invalid("TRON amount overflow"))
}
fn fixed_hex(value: &str, length: usize) -> Result<Vec<u8>> {
    let data = hex::decode(value).map_err(|_| Error::Invalid("invalid TRON reference"))?;
    if data.len() != length {
        return Err(Error::Invalid("invalid TRON reference length"));
    }
    Ok(data)
}
fn now_ms() -> Result<i64> {
    i64::try_from(
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|_| Error::Invalid("system clock"))?
            .as_millis(),
    )
    .map_err(|_| Error::Invalid("system clock"))
}
impl Plan {
    pub fn validate(&self, record: &PublicRecord) -> Result<()> {
        crate::format::validate_asset(&record.asset)?;
        if record.asset.network != Network::Tron
            || self.from != record.address
            || self.contract != record.asset.contract
            || self.from == self.to
            || amount(&self.amount)? == 0
            || self.timestamp <= 0
            || !(60_000..=600_000).contains(&self.expiration.saturating_sub(self.timestamp))
            || self.bandwidth_fee_sun > 10_000_000
            || self.activation_fee_sun > 10_000_000
        {
            return Err(Error::Invalid("invalid TRON transfer"));
        }
        address(&self.from)?;
        crate::addresses::validate_recipient(&Network::Tron, &self.to)?;
        fixed_hex(&self.reference_height, 2)?;
        fixed_hex(&self.reference_hash, 8)?;
        if let Some(contract) = &self.contract {
            address(contract)?;
            if self.fee_limit_sun == 0
                || self.fee_limit_sun > 100_000_000
                || self.activation_fee_sun != 0
            {
                return Err(Error::Invalid("invalid TRC20 fee budget"));
            }
        } else if amount(&self.amount)? > i64::MAX as u128 || self.fee_limit_sun != 0 {
            return Err(Error::Invalid("invalid native TRX transfer"));
        }
        Ok(())
    }
    pub(crate) fn ensure_live(&self) -> Result<()> {
        let now = now_ms()?;
        if self.timestamp > now.saturating_add(60_000)
            || self.expiration <= now.saturating_add(10_000)
        {
            return Err(Error::Invalid(
                "TRON transaction expired or clock is incorrect; prepare again",
            ));
        }
        Ok(())
    }
    fn token_data(&self) -> Result<Vec<u8>> {
        let mut data = hex::decode("a9059cbb").expect("fixed method");
        data.extend([0; 12]);
        data.extend(&address(&self.to)?[1..]);
        data.extend([0; 16]);
        data.extend(amount(&self.amount)?.to_be_bytes());
        Ok(data)
    }
    fn raw(&self) -> Result<Raw> {
        let (kind, name, value) = if let Some(contract) = &self.contract {
            (
                31,
                "TriggerSmartContract",
                TokenTransfer {
                    owner: address(&self.from)?,
                    contract: address(contract)?,
                    data: self.token_data()?,
                }
                .encode_to_vec(),
            )
        } else {
            (
                1,
                "TransferContract",
                NativeTransfer {
                    owner: address(&self.from)?,
                    recipient: address(&self.to)?,
                    amount: i64::try_from(amount(&self.amount)?)
                        .map_err(|_| Error::Invalid("TRX amount overflow"))?,
                }
                .encode_to_vec(),
            )
        };
        Ok(Raw {
            reference_height: fixed_hex(&self.reference_height, 2)?,
            reference_hash: fixed_hex(&self.reference_hash, 8)?,
            expiration: self.expiration,
            contracts: vec![Contract {
                kind,
                parameter: Some(Parameter {
                    type_url: format!("type.googleapis.com/protocol.{name}"),
                    value,
                }),
            }],
            timestamp: self.timestamp,
            fee_limit: self.fee_limit_sun as i64,
        })
    }
    pub fn summary(&self, record: &PublicRecord) -> Result<Value> {
        self.validate(record)?;
        let fee = self
            .fee_limit_sun
            .checked_add(self.bandwidth_fee_sun)
            .and_then(|n| n.checked_add(self.activation_fee_sun))
            .ok_or(Error::Invalid("fee overflow"))?;
        Ok(
            json!({"network":Network::Tron,"recipient":self.to,"amount":format_units(&self.amount,record.asset.decimals)?,"symbol":record.asset.symbol,"contract":self.contract,"fee":format_units(&fee.to_string(),6)?,"fee_symbol":"TRX","energy_limit":format_units(&self.fee_limit_sun.to_string(),6)?,"bandwidth_estimate":format_units(&self.bandwidth_fee_sun.to_string(),6)?,"activation_estimate":format_units(&self.activation_fee_sun.to_string(),6)?,"tron_fees_estimated":true,"expires_unix_ms":self.expiration}),
        )
    }
}
fn chain_parameter(params: &Value, key: &str, maximum: u64) -> Result<u64> {
    let mut values = params["chainParameter"]
        .as_array()
        .ok_or(Error::Network)?
        .iter()
        .filter(|v| v["key"] == key);
    let value = values
        .next()
        .and_then(|v| v["value"].as_u64())
        .ok_or(Error::Network)?;
    if value > maximum || values.next().is_some() {
        return Err(Error::Invalid("unsupported TRON resource price"));
    }
    Ok(value)
}
pub fn prepare(
    record: &PublicRecord,
    provider: &Provider,
    to: String,
    input: &str,
) -> Result<Plan> {
    let units = crate::transactions::parse_units(input, record.asset.decimals)?;
    let (http, url) = client(provider)?;
    let block = tron_block_header(&http, &url, true, None)?;
    let height = block["block_header"]["raw_data"]["number"]
        .as_u64()
        .ok_or(Error::Network)?;
    let id = fixed_hex(block["blockID"].as_str().ok_or(Error::Network)?, 32)?;
    if id[..8] != height.to_be_bytes() {
        return Err(Error::Invalid("TRON block id / height mismatch"));
    }
    let timestamp = now_ms()?;
    let block_time = block["block_header"]["raw_data"]["timestamp"]
        .as_i64()
        .ok_or(Error::Network)?;
    if block_time > timestamp.saturating_add(60_000)
        || timestamp.saturating_sub(block_time) > 300_000
    {
        return Err(Error::Invalid("stale TRON block or incorrect clock"));
    }
    let params = tron_post(&http, &url, "wallet/getchainparameters", json!({}))?;
    let price = chain_parameter(&params, "getTransactionFee", 100_000)?;
    if price == 0 {
        return Err(Error::Invalid("invalid TRON bandwidth price"));
    }
    let sender = tron_post(
        &http,
        &url,
        "wallet/getaccount",
        json!({"address":record.address,"visible":true}),
    )?;
    if sender["address"].as_str().is_none_or(|a| {
        a != record.address
            && a.to_lowercase() != hex::encode(address(&record.address).unwrap_or_default())
    }) {
        return Err(Error::Invalid("TRON sender account is not activated"));
    }
    if let Some(permission) = sender.get("owner_permission") {
        let keys = permission["keys"].as_array().ok_or(Error::Network)?;
        let matches = keys.len() == 1
            && keys[0]["address"].as_str().is_some_and(|a| {
                a == record.address
                    || a.to_lowercase() == hex::encode(address(&record.address).unwrap_or_default())
            });
        if !matches
            || permission["threshold"].as_u64() != Some(1)
            || keys[0]["weight"].as_u64() != Some(1)
        {
            return Err(Error::Invalid(
                "TRON multisignature or altered owner permission is unsupported",
            ));
        }
    }
    let recipient = tron_post(
        &http,
        &url,
        "wallet/getaccount",
        json!({"address":to,"visible":true}),
    )?;
    let new_recipient = recipient.get("address").is_none();
    let mut plan = Plan {
        from: record.address.clone(),
        to,
        amount: units,
        contract: record.asset.contract.clone(),
        reference_height: hex::encode(&height.to_be_bytes()[6..]),
        reference_hash: hex::encode(&id[8..16]),
        timestamp,
        expiration: timestamp + 600_000,
        fee_limit_sun: 0,
        bandwidth_fee_sun: 0,
        activation_fee_sun: 0,
    };
    if let Some(contract) = &plan.contract {
        // Verify mint decimals and available token balance, in addition to simulation.
        let balance = crate::balances::fetch(record, provider)?;
        if amount_gt(&plan.amount, &balance.raw)? {
            return Err(Error::Invalid("insufficient TRC20 balance"));
        }
        let simulation = tron_post(
            &http,
            &url,
            "wallet/triggerconstantcontract",
            json!({"owner_address":plan.from,"contract_address":contract,"function_selector":"transfer(address,uint256)","parameter":hex::encode(&plan.token_data()?[4..]),"visible":true}),
        )?;
        if simulation["result"]["result"] != true
            || simulation["transaction"]["ret"]
                .as_array()
                .is_some_and(|r| {
                    r.iter()
                        .any(|v| v["ret"].as_str().is_some_and(|s| s != "SUCCESS"))
                })
        {
            return Err(Error::Invalid("TRC20 transfer simulation failed"));
        }
        // A returned false means no transfer. Empty result is allowed for nonstandard
        // tokens like historical USDT, but every nonempty ABI result must be true.
        if let Some(results) = simulation["constant_result"].as_array() {
            if results.len() != 1 {
                return Err(Error::Invalid("unexpected TRC20 result"));
            }
            let result = results[0].as_str().ok_or(Error::Network)?;
            if !result.is_empty() && result != format!("{:064x}", 1) {
                return Err(Error::Invalid(
                    "TRC20 transfer returned false or unsupported data",
                ));
            }
        } else {
            return Err(Error::Network);
        }
        let energy = simulation["energy_used"]
            .as_u64()
            .filter(|n| *n > 0)
            .ok_or(Error::Network)?;
        let energy_price = chain_parameter(&params, "getEnergyFee", 100_000)?;
        plan.fee_limit_sun = energy
            .checked_mul(energy_price)
            .and_then(|n| n.checked_mul(150))
            .map(|n| n.div_ceil(100))
            .ok_or(Error::Invalid("energy fee overflow"))?;
    }
    let sender_balance = sender["balance"].as_u64().unwrap_or(0);
    // Reserve enough bandwidth for any affordable native amount. Raising the
    // amount to Max can otherwise grow its protobuf varint and invalidate the fee.
    let mut budget_plan = plan.clone();
    if plan.contract.is_none() {
        budget_plan.amount = sender_balance
            .max(
                u64::try_from(amount(&plan.amount)?)
                    .map_err(|_| Error::Invalid("TRX amount overflow"))?,
            )
            .min(i64::MAX as u64)
            .to_string();
    }
    let signed_size = Transaction {
        raw: Some(budget_plan.raw()?),
        signatures: vec![vec![0; 65]],
    }
    .encoded_len() as u64;
    // Budget full burn, even if current quotas would pay for the transaction.
    // Include java-tron's maximum result-size allowance (64 bytes).
    plan.bandwidth_fee_sun = (signed_size + 64)
        .checked_mul(price)
        .ok_or(Error::Invalid("bandwidth fee overflow"))?;
    if new_recipient && plan.contract.is_none() {
        plan.activation_fee_sun = chain_parameter(
            &params,
            "getCreateNewAccountFeeInSystemContract",
            10_000_000,
        )?;
        plan.bandwidth_fee_sun = chain_parameter(&params, "getCreateAccountFee", 10_000_000)?;
    }
    plan.validate(record)?;
    let needed = plan.fee_limit_sun as u128
        + plan.bandwidth_fee_sun as u128
        + plan.activation_fee_sun as u128
        + if plan.contract.is_none() {
            amount(&plan.amount)?
        } else {
            0
        };
    if needed > sender_balance as u128 {
        return Err(Error::Invalid(
            "insufficient TRX including conservative fee budget",
        ));
    }
    Ok(plan)
}
fn amount_gt(a: &str, b: &str) -> Result<bool> {
    Ok(amount(a)? > amount(b)?)
}
/// Recheck public state without changing any byte of the approved transaction.
/// In particular a fresh asset balance alone does not establish that TAPOS,
/// owner permissions, native fees or TRC20 simulation are still usable.
pub fn validate_current(plan: &Plan, record: &PublicRecord, provider: &Provider) -> Result<()> {
    plan.validate(record)?;
    plan.ensure_live()?;
    if !provider.enabled || provider.network != Network::Tron {
        return Err(Error::Invalid("TRON provider/network mismatch"));
    }
    let (http, url) = client(provider)?;
    let latest = tron_block_header(&http, &url, false, None)?;
    let height = latest["block_header"]["raw_data"]["number"]
        .as_u64()
        .ok_or(Error::Network)?;
    let reference = fixed_hex(&plan.reference_height, 2)?;
    let low = u16::from_be_bytes([reference[0], reference[1]]) as u64;
    let candidate = (height & !0xffff) | low;
    let candidate = if candidate > height {
        candidate.checked_sub(65536).ok_or(Error::Invalid(
            "TRON reference is newer than the current chain",
        ))?
    } else {
        candidate
    };
    let block = tron_block_header(&http, &url, false, Some(candidate))?;
    let id = fixed_hex(block["blockID"].as_str().ok_or(Error::Network)?, 32)?;
    if id[..8] != candidate.to_be_bytes()
        || hex::encode(&id[8..16]) != plan.reference_hash.to_lowercase()
    {
        return Err(Error::Invalid(
            "TRON reference block changed or is unavailable; prepare again",
        ));
    }
    // Reuse the narrow prepare path to verify default owner permission, current
    // resource prices, recipient activation, token decimals/balance and a
    // successful Transfer simulation. Its new timestamps/reference are discarded.
    let current = prepare(
        record,
        provider,
        plan.to.clone(),
        &format_units(&plan.amount, record.asset.decimals)?,
    )?;
    if current.fee_limit_sun > plan.fee_limit_sun
        || current.bandwidth_fee_sun > plan.bandwidth_fee_sun
        || current.activation_fee_sun > plan.activation_fee_sun
    {
        return Err(Error::Invalid(
            "TRON fee requirement increased; prepare and approve again",
        ));
    }
    plan.ensure_live()
}
pub fn sign(plan: &Plan, record: &SecretRecord) -> Result<SignedTransfer> {
    plan.validate(&PublicRecord::from(record))?;
    plan.ensure_live()?;
    let bytes = Zeroizing::new(
        hex::decode(
            record
                .private_key
                .strip_prefix("0x")
                .unwrap_or(&record.private_key),
        )
        .map_err(|_| Error::Authentication)?,
    );
    let mut key = SecretKey::from_slice(&bytes).map_err(|_| Error::Authentication)?;
    let secp = Secp256k1::new();
    let public = bitcoin::secp256k1::PublicKey::from_secret_key(&secp, &key);
    let raw = plan.raw()?;
    let txid = Sha256::digest(raw.encode_to_vec());
    let sig = secp.sign_ecdsa_recoverable(&SecpMessage::from_digest(txid.into()), &key);
    key.non_secure_erase();
    let (recovery, compact) = sig.serialize_compact();
    let mut signature = compact.to_vec();
    signature.push(recovery.to_i32() as u8);
    let signed = SignedTransfer {
        plan: TransferPlan::Tron {
            transfer: plan.clone(),
        },
        raw: hex::encode(
            Transaction {
                raw: Some(raw),
                signatures: vec![signature.clone()],
            }
            .encode_to_vec(),
        ),
        txid: hex::encode(txid),
        signature: hex::encode(signature),
        public_key: hex::encode(public.serialize_uncompressed()),
    };
    verify(plan, &signed, &PublicRecord::from(record))?;
    Ok(signed)
}
pub fn verify(plan: &Plan, signed: &SignedTransfer, record: &PublicRecord) -> Result<()> {
    plan.validate(record)?;
    if signed.plan
        != (TransferPlan::Tron {
            transfer: plan.clone(),
        })
    {
        return Err(Error::Authentication);
    }
    let signature = hex::decode(&signed.signature).map_err(|_| Error::Authentication)?;
    if signature.len() != 65 || signature[64] > 1 {
        return Err(Error::Authentication);
    }
    let raw = plan.raw()?;
    let hash = Sha256::digest(raw.encode_to_vec());
    let sig = RecoverableSignature::from_compact(
        &signature[..64],
        RecoveryId::from_i32(signature[64] as i32).map_err(|_| Error::Authentication)?,
    )
    .map_err(|_| Error::Authentication)?;
    let mut normalized = sig.to_standard();
    normalized.normalize_s();
    if normalized != sig.to_standard() {
        return Err(Error::Authentication);
    }
    let public = Secp256k1::new()
        .recover_ecdsa(&SecpMessage::from_digest(hash.into()), &sig)
        .map_err(|_| Error::Authentication)?
        .serialize_uncompressed();
    let mut derived = vec![0x41];
    derived.extend(&Keccak256::digest(&public[1..])[12..]);
    let expected = Transaction {
        raw: Some(raw),
        signatures: vec![signature],
    }
    .encode_to_vec();
    if address(&plan.from)? != derived
        || signed.txid != hex::encode(hash)
        || signed.raw != hex::encode(expected)
        || signed.public_key != hex::encode(public)
    {
        return Err(Error::Authentication);
    }
    Ok(())
}
pub fn broadcast(signed: &SignedTransfer, provider: &Provider) -> Result<Value> {
    let TransferPlan::Tron { transfer } = &signed.plan else {
        return Err(Error::Invalid("not a TRON transfer"));
    };
    transfer.ensure_live()?;
    let (http, url) = client(provider)?;
    let result = tron_post(
        &http,
        &url,
        "wallet/broadcasthex",
        json!({"transaction":signed.raw}),
    )?;
    if result["result"] != true || result["txid"].as_str() != Some(&signed.txid) {
        return Err(Error::Invalid(
            "TRON submission uncertain or rejected; check expected txid before retrying",
        ));
    }
    Ok(json!({"txid":signed.txid,"state":"submitted","confirmed":false}))
}

#[cfg(test)]
mod vectors {
    use super::*;
    #[test]
    fn official_tron_transfer_wire_vector() {
        // https://developers.tron.network/reference/buildtransaction (TransferContract)
        // Historical vector is encoded only, never eligible for live signing.
        let base58 = |s: &str| {
            bs58::encode(hex::decode(s).unwrap())
                .with_check()
                .into_string()
        };
        let p = Plan {
            from: base58("41c4db2c9dfbcb6aa344793f1dda7bd656598a06d8"),
            to: base58("4195fd23d3d2221cfef64167938de5e62074719e54"),
            amount: "500".into(),
            contract: None,
            reference_height: "957e".into(),
            reference_hash: "3922d8c0d28b5283".into(),
            timestamp: 1684469226841,
            expiration: 1684469286000,
            fee_limit_sun: 0,
            bandwidth_fee_sun: 0,
            activation_fee_sun: 0,
        };
        let raw = p.raw().unwrap().encode_to_vec();
        assert_eq!(hex::encode(&raw),"0a02957e22083922d8c0d28b528340f088c69183315a66080112620a2d747970652e676f6f676c65617069732e636f6d2f70726f746f636f6c2e5472616e73666572436f6e747261637412310a1541c4db2c9dfbcb6aa344793f1dda7bd656598a06d812154195fd23d3d2221cfef64167938de5e62074719e5418f40370d9bac2918331");
        assert_eq!(
            hex::encode(Sha256::digest(raw)),
            "ae02a80abd985a6f05478b9bbf04706f00cdbf71e38c77d21ed77e44c634cef9"
        );
    }
}
