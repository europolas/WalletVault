//! Single-authority durable-nonce SOL / classic SPL transfers.
//! The nonce authority and fee payer must be the selected wallet key. No account
//! creation, arbitrary instruction, nonce authority change or extra signer is accepted.
use crate::{
    balances::{client, rpc, Provider},
    crypto::encode,
    format::{Network, PublicRecord},
    transactions::TransferPlan,
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
const SYSTEM: &str = "11111111111111111111111111111111";
const RECENT: &str = "SysvarRecentB1ockHashes11111111111111111111";
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Plan {
    pub nonce_account: String,
    pub payment: Box<TransferPlan>,
}
fn key(value: &str) -> Result<[u8; 32]> {
    bs58::decode(value)
        .into_vec()
        .map_err(|_| Error::Invalid("invalid Solana nonce key"))?
        .try_into()
        .map_err(|_| Error::Invalid("invalid Solana nonce key size"))
}
impl Plan {
    fn fields(&self) -> Result<(&str, &str, u64)> {
        match self.payment.as_ref() {
            TransferPlan::Solana {
                from,
                blockhash,
                fee_lamports,
                ..
            } => Ok((from, blockhash, *fee_lamports)),
            TransferPlan::SolanaToken { transfer } => {
                Ok((&transfer.from, &transfer.blockhash, transfer.fee_lamports))
            }
            _ => Err(Error::Invalid(
                "durable nonce wraps only a plain SOL or classic SPL transfer",
            )),
        }
    }
    pub fn validate(&self, record: &PublicRecord) -> Result<()> {
        self.fields()?;
        self.payment.validate(record)?;
        if record.asset.network != Network::Solana || self.nonce_account == record.address {
            return Err(Error::Invalid(
                "nonce account must be separate from the wallet",
            ));
        }
        key(&self.nonce_account)?;
        self.message()?;
        Ok(())
    }
    pub fn from(&self) -> Result<&str> {
        Ok(self.fields()?.0)
    }
    pub fn summary(&self, record: &PublicRecord) -> Result<Value> {
        self.validate(record)?;
        let mut value = self.payment.summary(record)?;
        value["durable_nonce_account"] = json!(self.nonce_account);
        value["durable_nonce_value"] = json!(self.fields()?.1);
        value["nonce_authority"] = json!(record.address);
        value["valid_until_nonce_changes"] = json!(true);
        Ok(value)
    }
    pub fn message(&self) -> Result<Vec<u8>> {
        self.fields()?;
        let original = self.payment.sol_message()?;
        if original.len() < 4 || original[0] != 1 || original[1] != 0 || original[3] > 32 {
            return Err(Error::Invalid("unsupported Solana message layout"));
        }
        let count = original[3] as usize;
        let end = 4 + count * 32;
        if original.len() < end + 33 {
            return Err(Error::Invalid("incomplete Solana message"));
        }
        let nonce = key(&self.nonce_account)?;
        let recent = key(RECENT)?;
        let system = key(SYSTEM)?;
        let mut accounts = original[4..end].as_chunks::<32>().0.to_vec();
        let mut seen = std::collections::HashSet::new();
        if accounts.iter().any(|a| !seen.insert(*a))
            || accounts.contains(&nonce)
            || accounts.contains(&recent)
        {
            return Err(Error::Invalid(
                "nonce account or readonly account aliases a payment account",
            ));
        }
        accounts.insert(1, nonce);
        let mut readonly = original[2];
        let system_index = if let Some(index) = accounts.iter().position(|a| a == &system) {
            index
        } else {
            accounts.push(system);
            readonly += 1;
            accounts.len() - 1
        };
        // Existing System Program must be readonly, never a recipient or source.
        if system_index < accounts.len() - readonly as usize {
            return Err(Error::Invalid(
                "System Program cannot be a writable payment account",
            ));
        }
        accounts.push(recent);
        readonly += 1;
        let recent_index = accounts.len() - 1;
        let mut result = vec![1, 0, readonly, accounts.len() as u8];
        for account in &accounts {
            result.extend(account);
        }
        result.extend(&original[end..end + 32]);
        let instructions = original[end + 32];
        if !(1..=2).contains(&instructions) {
            return Err(Error::Invalid("unsupported Solana payment instructions"));
        }
        result.push(instructions + 1);
        // AdvanceNonceAccount is mandatory FIRST, authority = fee payer index 0.
        result.extend([system_index as u8, 3, 1, recent_index as u8, 0, 4]);
        result.extend(4u32.to_le_bytes());
        let mut cursor = end + 33;
        fn take<'a>(bytes: &'a [u8], cursor: &mut usize, length: usize) -> Result<&'a [u8]> {
            let value = bytes
                .get(
                    *cursor
                        ..cursor
                            .checked_add(length)
                            .ok_or(Error::Invalid("Solana message overflow"))?,
                )
                .ok_or(Error::Invalid("incomplete Solana instruction"))?;
            *cursor += length;
            Ok(value)
        }
        fn remap(index: u8, count: usize) -> Result<u8> {
            if index as usize >= count {
                return Err(Error::Invalid("Solana instruction account outside bounds"));
            }
            Ok(if index == 0 { 0 } else { index + 1 })
        }
        for _ in 0..instructions {
            let program = take(&original, &mut cursor, 1)?[0];
            result.push(remap(program, count)?);
            let length = take(&original, &mut cursor, 1)?[0];
            if length > 16 {
                return Err(Error::Invalid("unsupported instruction accounts"));
            }
            result.push(length);
            for index in take(&original, &mut cursor, length as usize)? {
                result.push(remap(*index, count)?);
            }
            let length = take(&original, &mut cursor, 1)?[0];
            if length > 127 {
                return Err(Error::Invalid("unsupported instruction data"));
            }
            result.push(length);
            result.extend(take(&original, &mut cursor, length as usize)?);
        }
        if cursor != original.len() || result.len() + 65 > 1232 {
            return Err(Error::Invalid("Solana transaction outside message bounds"));
        }
        Ok(result)
    }
}
fn read_nonce(provider: &Provider, account: &str, authority: &str) -> Result<String> {
    if !provider.enabled || provider.network != Network::Solana {
        return Err(Error::Invalid("Solana nonce provider/network mismatch"));
    }
    key(account)?;
    let (http, url) = client(provider)?;
    let response = rpc(
        &http,
        &url,
        "getAccountInfo",
        json!([account,{"encoding":"jsonParsed","commitment":"confirmed"}]),
    )?;
    let value = &response["value"];
    let parsed = &value["data"]["parsed"];
    if value["owner"] != SYSTEM
        || value["executable"] != false
        || parsed["type"] != "initialized"
        || parsed["info"]["authority"] != authority
    {
        return Err(Error::Invalid(
            "choose an initialized System Program nonce account authorized by this wallet",
        ));
    }
    let blockhash = parsed["info"]["blockhash"].as_str().ok_or(Error::Network)?;
    key(blockhash)?;
    Ok(blockhash.into())
}
pub fn prepare(
    record: &PublicRecord,
    provider: &Provider,
    nonce_account: String,
    to: String,
    amount: &str,
) -> Result<Plan> {
    if record.asset.network != Network::Solana {
        return Err(Error::Invalid("durable nonce is restricted to Solana"));
    }
    let mut payment = crate::transactions::prepare(record, provider, to, amount)?;
    let nonce = read_nonce(provider, &nonce_account, &record.address)?;
    match &mut payment {
        TransferPlan::Solana { blockhash, .. } => *blockhash = nonce,
        TransferPlan::SolanaToken { transfer } => transfer.blockhash = nonce,
        _ => return Err(Error::Authentication),
    }
    let mut plan = Plan {
        nonce_account,
        payment: Box::new(payment),
    };
    let (http, url) = client(provider)?;
    let fee = rpc(
        &http,
        &url,
        "getFeeForMessage",
        json!([encode(&plan.message()?),{"commitment":"confirmed"}]),
    )?["value"]
        .as_u64()
        .filter(|f| *f > 0 && *f <= 100_000)
        .ok_or(Error::Invalid("nonce message fee unavailable"))?;
    match plan.payment.as_mut() {
        TransferPlan::Solana { fee_lamports, .. } => *fee_lamports = fee,
        TransferPlan::SolanaToken { transfer } => transfer.fee_lamports = fee,
        _ => return Err(Error::Authentication),
    }
    plan.validate(record)?;
    validate_current(&plan, record, provider)?;
    Ok(plan)
}
pub fn validate_current(plan: &Plan, record: &PublicRecord, provider: &Provider) -> Result<()> {
    plan.validate(record)?;
    let nonce = read_nonce(provider, &plan.nonce_account, &record.address)?;
    if nonce != plan.fields()?.1 {
        return Err(Error::Invalid(
            "Solana nonce was consumed or changed; prepare and approve a new payment",
        ));
    }
    let (http, url) = client(provider)?;
    let message = plan.message()?;
    if rpc(
        &http,
        &url,
        "getFeeForMessage",
        json!([encode(&message),{"commitment":"confirmed"}]),
    )?["value"]
        .as_u64()
        != Some(plan.fields()?.2)
    {
        return Err(Error::Invalid(
            "Solana nonce message fee changed; prepare again",
        ));
    }
    let balance = rpc(
        &http,
        &url,
        "getBalance",
        json!([record.address,{"commitment":"confirmed"}]),
    )?["value"]
        .as_u64()
        .ok_or(Error::Network)?;
    let needed = match plan.payment.as_ref() {
        TransferPlan::Solana {
            lamports,
            fee_lamports,
            ..
        } => lamports
            .checked_add(*fee_lamports)
            .ok_or(Error::Invalid("SOL nonce budget overflow"))?,
        TransferPlan::SolanaToken { transfer } => {
            let info = rpc(
                &http,
                &url,
                "getTokenAccountBalance",
                json!([transfer.source_ata,{"commitment":"confirmed"}]),
            )?;
            if info["value"]["decimals"].as_u64() != Some(transfer.decimals as u64)
                || info["value"]["amount"]
                    .as_str()
                    .and_then(|s| s.parse::<u64>().ok())
                    .is_none_or(|amount| amount < transfer.amount)
            {
                return Err(Error::Invalid(
                    "SPL nonce payment balance or decimals changed",
                ));
            }
            if transfer.create_destination
                && rpc(
                    &http,
                    &url,
                    "getMinimumBalanceForRentExemption",
                    json!([165,{"commitment":"confirmed"}]),
                )?
                .as_u64()
                    != Some(transfer.rent_lamports)
            {
                return Err(Error::Invalid("SPL nonce destination rent changed"));
            }
            transfer
                .fee_lamports
                .checked_add(transfer.rent_lamports)
                .ok_or(Error::Invalid("SPL nonce budget overflow"))?
        }
        _ => return Err(Error::Authentication),
    };
    if balance < needed {
        return Err(Error::Invalid(
            "insufficient SOL including durable nonce payment fee/rent",
        ));
    }
    // Simulate these exact instructions; do not replace the stored nonce with
    // a recent blockhash. Simulation cannot authorize or publish a transaction.
    let mut transaction = vec![1];
    transaction.extend([0; 64]);
    transaction.extend(message);
    let simulation = rpc(
        &http,
        &url,
        "simulateTransaction",
        json!([encode(&transaction),{"encoding":"base64","sigVerify":false,"replaceRecentBlockhash":false,"commitment":"confirmed"}]),
    )?;
    if simulation["value"].get("err") != Some(&Value::Null) {
        return Err(Error::Invalid(
            "durable nonce payment simulation failed; prepare again",
        ));
    }
    // Account state can change even during these public queries. Bind the last
    // observed nonce to the one approved; no local re-sign or refresh is allowed.
    if read_nonce(provider, &plan.nonce_account, &record.address)? != nonce {
        return Err(Error::Invalid("Solana nonce changed during validation"));
    }
    Ok(())
}
