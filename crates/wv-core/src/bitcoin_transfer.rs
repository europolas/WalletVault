//! P2WPKH-only Bitcoin transfer. The offline signer verifies complete previous transactions,
//! actual input values/scripts, every output, change and SIGHASH_ALL before signing.
use crate::{
    balances::{client, Provider},
    format::{Network, PublicRecord, SecretRecord},
    transactions::{SignedTransfer, TransferPlan},
    Error, Result,
};
use bitcoin::{
    absolute,
    consensus::{deserialize, serialize},
    hashes::Hash,
    secp256k1::{Message, Secp256k1},
    sighash::SighashCache,
    Address, Amount, EcdsaSighashType, OutPoint, ScriptBuf, Sequence, Transaction, TxIn, TxOut,
    Txid, Witness,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{io::Read, str::FromStr};
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Input {
    pub txid: String,
    pub vout: u32,
    pub previous_transaction: String,
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Plan {
    pub from: String,
    pub to: String,
    pub satoshis: u64,
    pub fee_satoshis: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub registered_change: Option<Box<RegisteredChange>>,
    pub change_satoshis: u64,
    pub inputs: Vec<Input>,
}
/// Identifiers of an independently issued change slot. The application cannot
/// enable this path just by providing an alternative output address.
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct RegisteredChange {
    pub batch: uuid::Uuid,
    pub generation: uuid::Uuid,
    pub request: uuid::Uuid,
    pub member: uuid::Uuid,
    pub commitment: String,
    pub intent: String,
    pub count: usize,
    pub address: String,
}
fn address(text: &str) -> Result<Address> {
    Address::from_str(text)
        .map_err(|_| Error::Invalid("invalid BTC address"))?
        .require_network(bitcoin::Network::Bitcoin)
        .map_err(|_| Error::Invalid("BTC network mismatch"))
}
impl Plan {
    fn previous(&self) -> Result<Vec<TxOut>> {
        if self.inputs.is_empty() || self.inputs.len() > 16 {
            return Err(Error::Invalid("BTC input count must be 1 to 16"));
        }
        let own = address(&self.from)?.script_pubkey();
        if !own.is_p2wpkh() {
            return Err(Error::Invalid("only P2WPKH source supported"));
        }
        let mut seen = std::collections::HashSet::new();
        let mut outs = vec![];
        for input in &self.inputs {
            if input.previous_transaction.len() > 40_000 {
                return Err(Error::Invalid(
                    "previous transaction too large for optical transport",
                ));
            }
            let bytes = hex::decode(&input.previous_transaction)
                .map_err(|_| Error::Invalid("invalid previous transaction hex"))?;
            let previous: Transaction =
                deserialize(&bytes).map_err(|_| Error::Invalid("invalid previous transaction"))?;
            let id = Txid::from_str(&input.txid).map_err(|_| Error::Invalid("invalid outpoint"))?;
            if previous.compute_txid() != id || !seen.insert((id, input.vout)) {
                return Err(Error::Invalid(
                    "previous transaction hash mismatch or duplicate input",
                ));
            }
            let output = previous
                .output
                .get(input.vout as usize)
                .ok_or(Error::Invalid("previous output index"))?;
            if output.script_pubkey != own {
                return Err(Error::Invalid("BTC input does not belong to this key"));
            }
            outs.push(output.clone());
        }
        Ok(outs)
    }
    pub fn validate(&self, record: &PublicRecord) -> Result<()> {
        if record.asset.network != Network::Bitcoin
            || record.asset.contract.is_some()
            || self.from != record.address
            || self.from == self.to
        {
            return Err(Error::Invalid("BTC transfer context mismatch"));
        }
        let recipient = address(&self.to)?.script_pubkey();
        let own = address(&self.from)?.script_pubkey();
        if let Some(slot) = &self.registered_change {
            #[cfg(not(feature = "tpm-short"))]
            {
                let _ = slot;
                return Err(Error::Authentication);
            }
            #[cfg(feature = "tpm-short")]
            {
                let script = address(&slot.address)?.script_pubkey();
                if self.change_satoshis == 0
                    || !script.is_p2wpkh()
                    || script == own
                    || script == recipient
                    || slot.address != slot.address.to_ascii_lowercase()
                    || !(1..=10).contains(&slot.count)
                    || [slot.batch, slot.generation, slot.request, slot.member]
                        .iter()
                        .any(uuid::Uuid::is_nil)
                    || slot.commitment.len() != 64
                    || !slot
                        .commitment
                        .bytes()
                        .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
                {
                    return Err(Error::Authentication);
                }
                let mut original = self.clone();
                original.registered_change = None;
                if ChangeReview::intent(&original, record)? != slot.intent {
                    return Err(Error::Authentication);
                }
            }
        }
        if recipient == own
            || self.satoshis < recipient.minimal_non_dust().to_sat()
            || self.fee_satoshis == 0
            || self.fee_satoshis > 5_000_000
            || self.change_satoshis != 0 && self.change_satoshis < own.minimal_non_dust().to_sat()
        {
            return Err(Error::Invalid("BTC dust or fee outside safety bounds"));
        }
        let total = self.previous()?.iter().try_fold(0u64, |sum, o| {
            sum.checked_add(o.value.to_sat())
                .ok_or(Error::Invalid("BTC value overflow"))
        })?;
        let expected = self
            .satoshis
            .checked_add(self.fee_satoshis)
            .and_then(|v| v.checked_add(self.change_satoshis))
            .ok_or(Error::Invalid("BTC value overflow"))?;
        if total != expected {
            return Err(Error::Invalid("BTC input/output/fee mismatch"));
        }
        Ok(())
    }
    fn unsigned(&self, change_address: &str) -> Result<Transaction> {
        let mut outputs = vec![TxOut {
            value: Amount::from_sat(self.satoshis),
            script_pubkey: address(&self.to)?.script_pubkey(),
        }];
        if self.change_satoshis > 0 {
            outputs.push(TxOut {
                value: Amount::from_sat(self.change_satoshis),
                script_pubkey: address(change_address)?.script_pubkey(),
            });
        }
        Ok(Transaction {
            version: bitcoin::transaction::Version::TWO,
            lock_time: absolute::LockTime::ZERO,
            input: self
                .inputs
                .iter()
                .map(|i| {
                    Ok(TxIn {
                        previous_output: OutPoint {
                            txid: Txid::from_str(&i.txid)
                                .map_err(|_| Error::Invalid("invalid BTC txid"))?,
                            vout: i.vout,
                        },
                        script_sig: ScriptBuf::new(),
                        sequence: Sequence::ENABLE_RBF_NO_LOCKTIME,
                        witness: Witness::new(),
                    })
                })
                .collect::<Result<Vec<_>>>()?,
            output: outputs,
        })
    }
    fn change_output(&self) -> &str {
        self.registered_change
            .as_ref()
            .map_or(&self.from, |s| &s.address)
    }
    pub fn summary(&self, record: &PublicRecord) -> Result<Value> {
        self.validate(record)?;
        Ok(
            json!({"recipient":self.to,"amount":crate::balances::format_units(&self.satoshis.to_string(),8)?,"symbol":"BTC","network":"bitcoin","fee":crate::balances::format_units(&self.fee_satoshis.to_string(),8)?,"fee_symbol":"BTC","change":crate::balances::format_units(&self.change_satoshis.to_string(),8)?,"change_address":self.change_output(),"rbf":true,"contract":null,"rollup_l1_fee_additional":false}),
        )
    }
}
fn url(base: &reqwest::Url, path: &str) -> reqwest::Url {
    let mut u = base.clone();
    u.set_path(&format!("{}/{}", base.path().trim_end_matches('/'), path));
    u
}
pub(crate) fn json_get(
    http: &reqwest::blocking::Client,
    base: &reqwest::Url,
    path: &str,
) -> Result<Value> {
    crate::balances::response_json(
        http.get(url(base, path))
            .send()
            .map_err(|_| Error::Network)?,
    )
}
fn text_response(response: reqwest::blocking::Response, max: usize) -> Result<String> {
    let response = response.error_for_status().map_err(|_| Error::Network)?;
    let mut bytes = vec![];
    response
        .take((max + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(|_| Error::Network)?;
    if bytes.len() > max {
        return Err(Error::Invalid("Esplora response too large"));
    }
    String::from_utf8(bytes).map_err(|_| Error::Network)
}
pub fn prepare(
    record: &PublicRecord,
    provider: &Provider,
    to: String,
    amount: &str,
) -> Result<Plan> {
    prepare_checked(record, provider, to, amount, false)
}

pub(crate) fn prepare_checked(
    record: &PublicRecord,
    provider: &Provider,
    to: String,
    amount: &str,
    maximum: bool,
) -> Result<Plan> {
    let satoshis = crate::transactions::parse_units(amount, 8)?
        .parse::<u64>()
        .map_err(|_| Error::Invalid("BTC amount overflow"))?;
    let (http, base) = client(provider)?;
    let fee = json_get(&http, &base, "fee-estimates")?;
    let rate = fee["6"].as_f64().ok_or(Error::Network)?.ceil();
    if !rate.is_finite() || !(1.0..=500.0).contains(&rate) {
        return Err(Error::Invalid("fee estimate outside safety bounds"));
    }
    let rate = rate as u64;
    let utxos = json_get(&http, &base, &format!("address/{}/utxo", record.address))?;
    let mut candidates = utxos
        .as_array()
        .ok_or(Error::Network)?
        .iter()
        .filter(|i| i["status"]["confirmed"] == true)
        .collect::<Vec<_>>();
    candidates.sort_by_key(|i| std::cmp::Reverse(i["value"].as_u64().unwrap_or(0)));
    let count = candidates.len();
    if maximum && count > 16 {
        return Err(Error::Invalid(
            "BTC Max supports up to 16 confirmed inputs. Enter a smaller amount.",
        ));
    }
    let mut plan = Plan {
        from: record.address.clone(),
        to,
        satoshis,
        fee_satoshis: 0,
        registered_change: None,
        change_satoshis: 0,
        inputs: vec![],
    };
    let mut total = 0u64;
    let dest = address(&plan.to)?.script_pubkey();
    let own = address(&plan.from)?.script_pubkey();
    for utxo in candidates.into_iter().take(16) {
        let txid = utxo["txid"].as_str().ok_or(Error::Network)?.to_string();
        Txid::from_str(&txid).map_err(|_| Error::Network)?;
        let previous_transaction = text_response(
            http.get(url(&base, &format!("tx/{txid}/hex")))
                .send()
                .map_err(|_| Error::Network)?,
            40_000,
        )?;
        let vout = u32::try_from(utxo["vout"].as_u64().ok_or(Error::Network)?)
            .map_err(|_| Error::Network)?;
        plan.inputs.push(Input {
            txid,
            vout,
            previous_transaction,
        });
        // Input values come from hash-verified previous transactions, not the UTXO JSON value.
        let outputs = plan.previous()?;
        total = outputs.iter().try_fold(0u64, |sum, o| {
            sum.checked_add(o.value.to_sat()).ok_or(Error::Network)
        })?;
        if maximum && plan.inputs.len() != count {
            continue;
        }
        if plan.fund(total, rate, maximum, dest.len(), &own)? {
            break;
        }
    }
    if plan.fee_satoshis == 0 || total < satoshis {
        return Err(Error::Invalid(
            "insufficient confirmed BTC; maximum 16 inputs per optical transfer",
        ));
    }
    plan.validate(record)?;
    Ok(plan)
}
impl Plan {
    /// A Max draft binds the displayed balance to all verified confirmed outputs.
    /// Keep the same conservative size estimate as the subsequent exact draft.
    fn fund(
        &mut self,
        total: u64,
        rate: u64,
        maximum: bool,
        dest_len: usize,
        own: &bitcoin::Script,
    ) -> Result<bool> {
        let worst_vbytes =
            11 + 69 * self.inputs.len() as u64 + 9 + dest_len as u64 + 9 + own.len() as u64;
        let fee = worst_vbytes.checked_mul(rate).ok_or(Error::Network)?;
        if maximum {
            if total != self.satoshis {
                return Err(Error::Invalid(
                    "BTC balance changed. Refresh the balance before using Max.",
                ));
            }
            self.satoshis = total
                .checked_sub(fee)
                .ok_or(Error::Invalid("insufficient confirmed BTC for fees"))?;
        }
        let cost = self
            .satoshis
            .checked_add(fee)
            .ok_or(Error::Invalid("BTC amount overflow"))?;
        if total < cost {
            return Ok(false);
        }
        let change = total - cost;
        self.change_satoshis = if change >= own.minimal_non_dust().to_sat() {
            change
        } else {
            0
        };
        self.fee_satoshis = total - self.satoshis - self.change_satoshis;
        Ok(true)
    }
}
pub fn sign(plan: &Plan, record: &SecretRecord) -> Result<SignedTransfer> {
    if plan.registered_change.is_some() {
        return Err(Error::Authentication);
    }
    sign_outputs(plan, record, &plan.from)
}
fn sign_outputs(plan: &Plan, record: &SecretRecord, change: &str) -> Result<SignedTransfer> {
    plan.validate(&PublicRecord::from(record))?;
    let mut private = if let Ok(key) = bitcoin::PrivateKey::from_wif(&record.private_key) {
        key
    } else {
        let bytes = zeroize::Zeroizing::new(
            hex::decode(
                record
                    .private_key
                    .strip_prefix("0x")
                    .unwrap_or(&record.private_key),
            )
            .map_err(|_| Error::Authentication)?,
        );
        bitcoin::PrivateKey::new(
            bitcoin::secp256k1::SecretKey::from_slice(&bytes).map_err(|_| Error::Authentication)?,
            bitcoin::Network::Bitcoin,
        )
    };
    if !private.compressed || private.network != bitcoin::NetworkKind::Main {
        return Err(Error::Invalid("compressed mainnet BTC key required"));
    }
    let secp = Secp256k1::new();
    let public = private.public_key(&secp);
    let previous = plan.previous()?;
    let mut tx = plan.unsigned(change)?;
    for (i, out) in previous.iter().enumerate() {
        let sighash = SighashCache::new(&tx)
            .p2wpkh_signature_hash(i, &out.script_pubkey, out.value, EcdsaSighashType::All)
            .map_err(|_| Error::Authentication)?;
        let sig = secp.sign_ecdsa(
            &Message::from_digest(sighash.to_byte_array()),
            &private.inner,
        );
        let mut bytes = sig.serialize_der().to_vec();
        bytes.push(EcdsaSighashType::All as u8);
        tx.input[i].witness = Witness::from_slice(&[bytes, public.to_bytes()]);
    }
    private.inner.non_secure_erase();
    let result = SignedTransfer {
        plan: TransferPlan::Bitcoin {
            transfer: plan.clone(),
        },
        raw: hex::encode(serialize(&tx)),
        txid: tx.compute_txid().to_string(),
        signature: String::new(),
        public_key: hex::encode(public.to_bytes()),
    };
    verify_outputs(plan, &result, &PublicRecord::from(record), change)?;
    Ok(result)
}
pub fn verify(plan: &Plan, signed: &SignedTransfer, record: &PublicRecord) -> Result<()> {
    verify_outputs(plan, signed, record, plan.change_output())
}
fn verify_outputs(
    plan: &Plan,
    signed: &SignedTransfer,
    record: &PublicRecord,
    change: &str,
) -> Result<()> {
    if !matches!(&signed.plan,TransferPlan::Bitcoin{transfer} if transfer==plan) {
        return Err(Error::Authentication);
    }
    plan.validate(record)?;
    if signed.raw.len() > 100_000 || !signed.signature.is_empty() {
        return Err(Error::Authentication);
    }
    let tx: Transaction =
        deserialize(&hex::decode(&signed.raw).map_err(|_| Error::Authentication)?)
            .map_err(|_| Error::Authentication)?;
    let mut unsigned = tx.clone();
    for i in &mut unsigned.input {
        i.witness.clear();
    }
    if unsigned != plan.unsigned(change)? || tx.compute_txid().to_string() != signed.txid {
        return Err(Error::Authentication);
    }
    let previous = plan.previous()?;
    let secp = Secp256k1::new();
    for (i, out) in previous.iter().enumerate() {
        let parts = tx.input[i].witness.to_vec();
        if parts.len() != 2
            || parts[0].last() != Some(&(EcdsaSighashType::All as u8))
            || hex::encode(&parts[1]) != signed.public_key
        {
            return Err(Error::Authentication);
        }
        let public = bitcoin::CompressedPublicKey::from_slice(&parts[1])
            .map_err(|_| Error::Authentication)?;
        if Address::p2wpkh(&public, bitcoin::KnownHrp::Mainnet).to_string() != plan.from {
            return Err(Error::Authentication);
        }
        let sig = bitcoin::secp256k1::ecdsa::Signature::from_der(&parts[0][..parts[0].len() - 1])
            .map_err(|_| Error::Authentication)?;
        let hash = SighashCache::new(&tx)
            .p2wpkh_signature_hash(i, &out.script_pubkey, out.value, EcdsaSighashType::All)
            .map_err(|_| Error::Authentication)?;
        secp.verify_ecdsa(&Message::from_digest(hash.to_byte_array()), &sig, &public.0)
            .map_err(|_| Error::Authentication)?;
    }
    Ok(())
}
pub fn broadcast(signed: &SignedTransfer, provider: &Provider) -> Result<Value> {
    let (http, base) = client(provider)?;
    let result = text_response(
        http.post(url(&base, "tx"))
            .body(signed.raw.clone())
            .send()
            .map_err(|_| Error::Network)?,
        128,
    )?;
    if result.trim() != signed.txid {
        return Err(Error::Invalid(
            "unexpected BTC transaction id; inspect expected id before retrying",
        ));
    }
    Ok(json!({"txid":signed.txid,"state":"submitted","confirmed":false}))
}

#[cfg(feature = "tpm-short")]
mod protected;
#[cfg(feature = "tpm-short")]
pub(crate) mod registered;
#[cfg(feature = "tpm-short")]
pub use protected::ChangeReview;
