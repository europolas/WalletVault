//! Narrow, typed transfer requests. No blind signing, arbitrary calldata, approvals or swap.
#[path = "move_supplement.rs"]
mod supplement;
use crate::{
    balances::{client, rpc, Provider},
    crypto::{decode, encode},
    format::*,
    Error, Result,
};
use ed25519_dalek::Signer;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha3::{Digest, Keccak256};
pub(crate) use supplement::move_supplement;
use zeroize::Zeroizing;

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(tag = "kind", rename_all = "snake_case", deny_unknown_fields)]
pub enum TransferPlan {
    Monero {
        transfer: crate::monero_transfer::Plan,
    },
    Tron {
        transfer: crate::tron_transfer::Plan,
    },
    SolanaToken {
        transfer: crate::solana_token::Plan,
    },
    SolanaDurable {
        transfer: Box<crate::solana_nonce::Plan>,
    },
    Bitcoin {
        transfer: crate::bitcoin_transfer::Plan,
    },
    Solana {
        from: String,
        to: String,
        lamports: u64,
        blockhash: String,
        fee_lamports: u64,
    },
    Evm {
        network: Network,
        from: String,
        to: String,
        amount: String,
        contract: Option<String>,
        nonce: u64,
        gas_limit: u64,
        gas_price: String,
    },
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SignedTransfer {
    pub plan: TransferPlan,
    pub raw: String,
    pub txid: String,
    pub signature: String,
    pub public_key: String,
}

pub fn parse_units(input: &str, decimals: u8) -> Result<String> {
    if input.is_empty() || input.len() > 80 || decimals > 30 {
        return Err(Error::Invalid("invalid amount"));
    }
    let parts: Vec<_> = input.split('.').collect();
    if parts.len() > 2 || parts[0].is_empty() || !parts[0].bytes().all(|b| b.is_ascii_digit()) {
        return Err(Error::Invalid("use an unsigned decimal amount"));
    }
    let fraction = parts.get(1).copied().unwrap_or("");
    if (parts.len() == 2 && fraction.is_empty())
        || fraction.len() > decimals as usize
        || !fraction.bytes().all(|b| b.is_ascii_digit())
    {
        return Err(Error::Invalid("too many decimal places or invalid amount"));
    }
    let digits = format!(
        "{}{}{}",
        parts[0],
        fraction,
        "0".repeat(decimals as usize - fraction.len())
    );
    let value = digits
        .parse::<u128>()
        .map_err(|_| Error::Invalid("amount exceeds supported range"))?;
    if value == 0 {
        return Err(Error::Invalid("amount must be positive"));
    }
    Ok(value.to_string())
}
fn bytes32(text: &str) -> Result<[u8; 32]> {
    bs58::decode(text)
        .into_vec()
        .map_err(|_| Error::Invalid("invalid Base58"))?
        .try_into()
        .map_err(|_| Error::Invalid("expected 32 bytes"))
}
fn number(text: &str) -> Result<u128> {
    if text.is_empty() || !text.bytes().all(|b| b.is_ascii_digit()) {
        return Err(Error::Invalid("invalid integer amount"));
    }
    text.parse().map_err(|_| Error::Invalid("integer overflow"))
}
fn quantity(v: Value) -> Result<u128> {
    number(&crate::balances::hex_to_decimal(
        v.as_str().ok_or(Error::Network)?,
    )?)
}
fn evm_bytes(text: &str) -> Result<Vec<u8>> {
    crate::addresses::validate_address(&Network::Ethereum, text)?;
    hex::decode(&text[2..]).map_err(|_| Error::Invalid("invalid EVM address"))
}
impl TransferPlan {
    pub fn validate(&self, record: &PublicRecord) -> Result<()> {
        validate_asset(&record.asset)?;
        match self {
            Self::Monero { transfer } => transfer.validate(record)?,
            Self::Tron { transfer } => transfer.validate(record)?,
            Self::SolanaToken { transfer } => transfer.validate(record)?,
            Self::SolanaDurable { transfer } => transfer.validate(record)?,
            Self::Bitcoin { transfer } => transfer.validate(record)?,
            Self::Solana {
                from,
                to,
                lamports,
                blockhash,
                fee_lamports,
            } => {
                if record.asset.network != Network::Solana
                    || record.asset.contract.is_some()
                    || from != &record.address
                    || from == to
                    || *lamports == 0
                    || *fee_lamports == 0
                    || *fee_lamports > 100_000
                {
                    return Err(Error::Invalid("invalid native SOL transfer"));
                }
                bytes32(from)?;
                bytes32(to)?;
                bytes32(blockhash)?;
            }
            Self::Evm {
                network,
                from,
                to,
                amount,
                contract,
                gas_limit,
                gas_price,
                ..
            } => {
                if network.chain_id().is_none()
                    || *network != record.asset.network
                    || !from.eq_ignore_ascii_case(&record.address)
                    || contract != &record.asset.contract
                    || from.eq_ignore_ascii_case(to)
                    || number(amount)? == 0
                    || !(21_000..=2_000_000).contains(gas_limit)
                    || number(gas_price)? == 0
                {
                    return Err(Error::Invalid("invalid EVM transfer"));
                }
                evm_bytes(from)?;
                crate::addresses::validate_recipient(network, to)?;
                if let Some(address) = contract {
                    evm_bytes(address)?;
                }
                number(gas_price)?
                    .checked_mul(*gas_limit as u128)
                    .ok_or(Error::Invalid("fee overflow"))?;
            }
        }
        Ok(())
    }
    pub fn summary(&self, record: &PublicRecord) -> Result<Value> {
        self.validate(record)?;
        if let Self::SolanaDurable { transfer } = self {
            return transfer.summary(record);
        }
        if let Self::Monero { transfer } = self {
            return transfer.summary(record);
        }
        if let Self::Tron { transfer } = self {
            return transfer.summary(record);
        }
        if let Self::SolanaToken { transfer } = self {
            return transfer.summary(record);
        }
        if let Self::Bitcoin { transfer } = self {
            return transfer.summary(record);
        }
        let (to, raw, fee, fee_asset) = match self {
            Self::Monero { .. }
            | Self::Tron { .. }
            | Self::Bitcoin { .. }
            | Self::SolanaToken { .. }
            | Self::SolanaDurable { .. } => unreachable!(),
            Self::Solana {
                to,
                lamports,
                fee_lamports,
                ..
            } => (
                to,
                lamports.to_string(),
                crate::balances::format_units(&fee_lamports.to_string(), 9)?,
                "SOL",
            ),
            Self::Evm {
                to,
                amount,
                gas_limit,
                gas_price,
                ..
            } => (
                to,
                amount.clone(),
                crate::balances::format_units(
                    &(number(gas_price)? * *gas_limit as u128).to_string(),
                    18,
                )?,
                "ETH",
            ),
        };
        Ok(
            json!({"recipient":to,"amount":crate::balances::format_units(&raw,record.asset.decimals)?,"symbol":record.asset.symbol,"network":record.asset.network,"fee":fee,"fee_symbol":fee_asset,"contract":record.asset.contract,"rollup_l1_fee_additional":matches!(record.asset.network,Network::Base)}),
        )
    }
    fn sol_from(&self) -> Result<&str> {
        match self {
            Self::Solana { from, .. } => Ok(from),
            Self::SolanaToken { transfer } => Ok(&transfer.from),
            Self::SolanaDurable { transfer } => transfer.from(),
            _ => Err(Error::Invalid("not a Solana plan")),
        }
    }
    pub(crate) fn sol_message(&self) -> Result<Vec<u8>> {
        if let Self::SolanaDurable { transfer } = self {
            return transfer.message();
        }
        if let Self::SolanaToken { transfer } = self {
            return transfer.message();
        }
        let Self::Solana {
            from,
            to,
            lamports,
            blockhash,
            ..
        } = self
        else {
            return Err(Error::Invalid("not a Solana plan"));
        };
        let mut out = vec![1, 0, 1, 3]; // 1 signer; 0 readonly signed; 1 readonly unsigned; 3 accounts
        out.extend(bytes32(from)?);
        out.extend(bytes32(to)?);
        out.extend([0u8; 32]); // System Program
        out.extend(bytes32(blockhash)?);
        out.extend([1, 2, 2, 0, 1, 12]); // 1 instruction, program index 2, two accounts [0,1], 12 data bytes
        out.extend(2u32.to_le_bytes());
        out.extend(lamports.to_le_bytes());
        Ok(out)
    }
    fn evm_unsigned(&self) -> Result<Vec<u8>> {
        let Self::Evm {
            network,
            nonce,
            gas_limit,
            gas_price,
            ..
        } = self
        else {
            return Err(Error::Invalid("not an EVM plan"));
        };
        let mut list = rlp::RlpStream::new_list(9);
        self.evm_fields(&mut list)?;
        list.append(
            &network
                .chain_id()
                .ok_or(Error::Invalid("unsupported chain"))?,
        );
        list.append(&0u8);
        list.append(&0u8);
        // The RLP library canonicalizes zero and leading zeros for all unsigned fields.
        let _ = (nonce, gas_limit, gas_price);
        Ok(list.out().to_vec())
    }
    fn evm_fields(&self, list: &mut rlp::RlpStream) -> Result<()> {
        let Self::Evm {
            to,
            amount,
            contract,
            nonce,
            gas_limit,
            gas_price,
            ..
        } = self
        else {
            return Err(Error::Invalid("not an EVM plan"));
        };
        list.append(nonce);
        list.append(&number(gas_price)?);
        list.append(gas_limit);
        let mut data = vec![];
        if let Some(contract) = contract {
            list.append(&evm_bytes(contract)?);
            list.append(&0u8);
            data.extend([0xa9, 0x05, 0x9c, 0xbb]);
            data.extend([0u8; 12]);
            data.extend(evm_bytes(to)?);
            data.extend([0u8; 16]);
            data.extend(number(amount)?.to_be_bytes());
        } else {
            list.append(&evm_bytes(to)?);
            list.append(&number(amount)?);
        }
        list.append(&data);
        Ok(())
    }
}

pub fn prepare(
    record: &PublicRecord,
    provider: &Provider,
    recipient: String,
    amount: &str,
) -> Result<TransferPlan> {
    prepare_checked(record, provider, recipient, amount, false)
}
pub(crate) fn prepare_checked(
    record: &PublicRecord,
    provider: &Provider,
    recipient: String,
    amount: &str,
    maximum_bitcoin: bool,
) -> Result<TransferPlan> {
    if maximum_bitcoin && record.asset.network != Network::Bitcoin {
        return Err(Error::Invalid("BTC maximum requires a Bitcoin wallet"));
    }
    if !provider.enabled || record.asset.network != provider.network {
        return Err(Error::Invalid("provider/network mismatch"));
    }
    crate::addresses::validate_recipient(&record.asset.network, &recipient)?;
    crate::balances::probe(provider)?;
    if record.asset.network == Network::Tron {
        return Ok(TransferPlan::Tron {
            transfer: crate::tron_transfer::prepare(record, provider, recipient, amount)?,
        });
    }
    if record.asset.network == Network::Bitcoin {
        return Ok(TransferPlan::Bitcoin {
            transfer: crate::bitcoin_transfer::prepare_checked(
                record,
                provider,
                recipient,
                amount,
                maximum_bitcoin,
            )?,
        });
    }
    if record.asset.network == Network::Solana && record.asset.contract.is_some() {
        return Ok(TransferPlan::SolanaToken {
            transfer: crate::solana_token::prepare(record, provider, recipient, amount)?,
        });
    }
    let amount = parse_units(amount, record.asset.decimals)?;
    let (http, url) = client(provider)?;
    let plan = match record.asset.network {
        Network::Solana if record.asset.contract.is_none() => {
            let latest = rpc(
                &http,
                &url,
                "getLatestBlockhash",
                json!([{"commitment":"confirmed"}]),
            )?;
            let blockhash = latest["value"]["blockhash"]
                .as_str()
                .ok_or(Error::Network)?
                .to_string();
            let mut plan = TransferPlan::Solana {
                from: record.address.clone(),
                to: recipient,
                lamports: amount
                    .parse()
                    .map_err(|_| Error::Invalid("SOL amount overflow"))?,
                blockhash,
                fee_lamports: 1,
            };
            let fee = rpc(
                &http,
                &url,
                "getFeeForMessage",
                json!([encode(&plan.sol_message()?),{"commitment":"confirmed"}]),
            )?["value"]
                .as_u64()
                .ok_or(Error::Invalid("expired blockhash or fee unavailable"))?;
            if let TransferPlan::Solana { fee_lamports, .. } = &mut plan {
                *fee_lamports = fee;
            }
            let balance = rpc(
                &http,
                &url,
                "getBalance",
                json!([record.address,{"commitment":"confirmed"}]),
            )?["value"]
                .as_u64()
                .ok_or(Error::Network)?;
            if let TransferPlan::Solana { lamports, .. } = &plan {
                if lamports.checked_add(fee).is_none_or(|n| n > balance) {
                    return Err(Error::Invalid("insufficient SOL including fee"));
                }
            }
            plan
        }
        Network::Ethereum | Network::Base | Network::Arbitrum => {
            let nonce = u64::try_from(quantity(rpc(
                &http,
                &url,
                "eth_getTransactionCount",
                json!([record.address, "pending"]),
            )?)?)
            .map_err(|_| Error::Network)?;
            let gas_price = quantity(rpc(&http, &url, "eth_gasPrice", json!([]))?)?;
            let mut plan = TransferPlan::Evm {
                network: record.asset.network.clone(),
                from: record.address.clone(),
                to: recipient,
                amount,
                contract: record.asset.contract.clone(),
                nonce,
                gas_limit: 21_000,
                gas_price: gas_price.to_string(),
            };
            let mut fields = rlp::RlpStream::new_list(6);
            plan.evm_fields(&mut fields)?;
            let encoded = fields.out();
            let fields = rlp::Rlp::new(&encoded);
            let to: Vec<u8> = fields
                .val_at(3)
                .map_err(|_| Error::Invalid("invalid RLP"))?;
            let value: Vec<u8> = fields
                .val_at(4)
                .map_err(|_| Error::Invalid("invalid RLP"))?;
            let data: Vec<u8> = fields
                .val_at(5)
                .map_err(|_| Error::Invalid("invalid RLP"))?;
            let gas = quantity(rpc(
                &http,
                &url,
                "eth_estimateGas",
                json!([{"from":record.address,"to":format!("0x{}",hex::encode(to)),"value":format!("0x{}",if value.is_empty(){"0".into()}else{hex::encode(value)}),"data":format!("0x{}",hex::encode(data))}]),
            )?)?;
            let limit = u64::try_from(gas.checked_mul(120).ok_or(Error::Network)? / 100)
                .map_err(|_| Error::Network)?;
            if let TransferPlan::Evm { gas_limit, .. } = &mut plan {
                *gas_limit = limit;
            }
            plan.validate(record)?;
            // Never interpret a token amount using unchecked configured decimals.
            // fetch binds the on-chain decimals to the record and checks the chain.
            let available = number(&crate::balances::fetch(record, provider)?.raw)?;
            let TransferPlan::Evm {
                amount, contract, ..
            } = &plan
            else {
                unreachable!()
            };
            if number(amount)? > available {
                return Err(Error::Invalid("insufficient asset balance"));
            }
            let native = if contract.is_some() {
                quantity(rpc(
                    &http,
                    &url,
                    "eth_getBalance",
                    json!([record.address, "pending"]),
                )?)?
            } else {
                available
            };
            let needed = gas_price
                .checked_mul(limit as u128)
                .and_then(|fee| {
                    fee.checked_add(if contract.is_none() {
                        number(amount).ok()?
                    } else {
                        0
                    })
                })
                .ok_or(Error::Invalid("EVM balance / fee overflow"))?;
            if needed > native {
                return Err(Error::Invalid(
                    "insufficient ETH including execution fee budget",
                ));
            }
            plan
        }
        _ => {
            return Err(Error::Invalid(
                "this network or token transfer adapter is not implemented",
            ))
        }
    };
    plan.validate(record)?;
    Ok(plan)
}

impl TransferPlan {
    pub fn supports_recent_blockhash_refresh(&self) -> bool {
        matches!(self, Self::Solana { .. } | Self::SolanaToken { .. })
    }
}

/// Call ONLY under an explicit authenticated phone approval allowing this field.
/// Every financial field/instruction is preserved; current fee/state is rechecked.
pub fn refresh_recent_solana_blockhash(
    plan: &TransferPlan,
    record: &PublicRecord,
    provider: &Provider,
) -> Result<TransferPlan> {
    plan.validate(record)?;
    if !plan.supports_recent_blockhash_refresh()
        || !provider.enabled
        || provider.network != Network::Solana
        || record.asset.network != Network::Solana
    {
        return Err(Error::Invalid(
            "Blockhash refresh is restricted to Solana transfer intent",
        ));
    }
    crate::balances::probe(provider)?;
    let (http, url) = client(provider)?;
    let latest = rpc(
        &http,
        &url,
        "getLatestBlockhash",
        json!([{"commitment":"confirmed"}]),
    )?;
    let blockhash = latest["value"]["blockhash"]
        .as_str()
        .ok_or(Error::Network)?;
    bytes32(blockhash)?;
    let mut refreshed = plan.clone();
    match &mut refreshed {
        TransferPlan::Solana {
            blockhash: value, ..
        } => *value = blockhash.to_owned(),
        TransferPlan::SolanaToken { transfer } => transfer.blockhash = blockhash.to_owned(),
        _ => return Err(Error::Authentication),
    }
    // Do not accept changed fees, recipient accounts, amounts, rent or instructions.
    validate_before_sign(&refreshed, record, provider)?;
    Ok(refreshed)
}

/// Refresh public chain state before financial plaintext is opened. Never alter the
/// approved plan here: a stale nonce/blockhash/fee requires a new QR authorization.
pub fn validate_before_sign(
    plan: &TransferPlan,
    record: &PublicRecord,
    provider: &Provider,
) -> Result<()> {
    plan.validate(record)?;
    if !provider.enabled || provider.network != record.asset.network {
        return Err(Error::Invalid("provider/network mismatch"));
    }
    crate::balances::probe(provider)?;
    let (http, url) = client(provider)?;
    match plan {
        TransferPlan::SolanaDurable { transfer } => {
            crate::solana_nonce::validate_current(transfer, record, provider)?
        }
        TransferPlan::Monero { .. } => {
            return Err(Error::Invalid(
                "Monero requires authenticated local prepared state",
            ))
        }
        TransferPlan::Solana {
            blockhash,
            lamports,
            fee_lamports,
            ..
        } => {
            if rpc(
                &http,
                &url,
                "isBlockhashValid",
                json!([blockhash,{"commitment":"confirmed"}]),
            )?["value"]
                != true
            {
                return Err(Error::Invalid(
                    "SOL blockhash expired; prepare a new plan and QR",
                ));
            }
            if rpc(
                &http,
                &url,
                "getFeeForMessage",
                json!([encode(&plan.sol_message()?),{"commitment":"confirmed"}]),
            )?["value"]
                .as_u64()
                != Some(*fee_lamports)
            {
                return Err(Error::Invalid(
                    "SOL fee changed or blockhash expired; prepare again",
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
            if lamports
                .checked_add(*fee_lamports)
                .is_none_or(|v| v > balance)
            {
                return Err(Error::Invalid("insufficient SOL including current fee"));
            }
        }
        TransferPlan::SolanaToken { transfer } => {
            if rpc(
                &http,
                &url,
                "isBlockhashValid",
                json!([transfer.blockhash,{"commitment":"confirmed"}]),
            )?["value"]
                != true
            {
                return Err(Error::Invalid(
                    "SPL blockhash expired; prepare a new plan and QR",
                ));
            }
            if rpc(
                &http,
                &url,
                "getFeeForMessage",
                json!([encode(&plan.sol_message()?),{"commitment":"confirmed"}]),
            )?["value"]
                .as_u64()
                != Some(transfer.fee_lamports)
            {
                return Err(Error::Invalid("SPL fee changed; prepare again"));
            }
            let token = rpc(
                &http,
                &url,
                "getTokenAccountBalance",
                json!([transfer.source_ata,{"commitment":"confirmed"}]),
            )?;
            if token["value"]["decimals"].as_u64() != Some(transfer.decimals as u64)
                || token["value"]["amount"]
                    .as_str()
                    .and_then(|v| v.parse::<u64>().ok())
                    .is_none_or(|v| v < transfer.amount)
            {
                return Err(Error::Invalid("SPL source balance or decimals changed"));
            }
            let balance = rpc(
                &http,
                &url,
                "getBalance",
                json!([record.address,{"commitment":"confirmed"}]),
            )?["value"]
                .as_u64()
                .ok_or(Error::Network)?;
            let mut budget = transfer.fee_lamports;
            if transfer.create_destination {
                let rent = rpc(
                    &http,
                    &url,
                    "getMinimumBalanceForRentExemption",
                    json!([165,{"commitment":"confirmed"}]),
                )?
                .as_u64()
                .ok_or(Error::Network)?;
                if rent != transfer.rent_lamports {
                    return Err(Error::Invalid("SPL account rent changed; prepare again"));
                }
                budget = budget
                    .checked_add(rent)
                    .ok_or(Error::Invalid("SPL budget overflow"))?;
            }
            if balance < budget {
                return Err(Error::Invalid("insufficient SOL for SPL fee/rent"));
            }
        }
        TransferPlan::Evm {
            nonce,
            amount,
            contract,
            gas_limit,
            gas_price,
            ..
        } => {
            let current = quantity(rpc(
                &http,
                &url,
                "eth_getTransactionCount",
                json!([record.address, "pending"]),
            )?)?;
            if current != *nonce as u128 {
                return Err(Error::Invalid(
                    "EVM nonce changed; prepare a new plan and QR",
                ));
            }
            let fee = number(gas_price)?
                .checked_mul(*gas_limit as u128)
                .ok_or(Error::Invalid("EVM fee overflow"))?;
            let total = fee
                .checked_add(if contract.is_none() {
                    number(amount)?
                } else {
                    0
                })
                .ok_or(Error::Invalid("EVM budget overflow"))?;
            if quantity(rpc(
                &http,
                &url,
                "eth_getBalance",
                json!([record.address, "pending"]),
            )?)? < total
            {
                return Err(Error::Invalid("insufficient current ETH including fee"));
            }
            if let Some(contract) = contract {
                let data = format!("0x70a08231{:0>64}", record.address.trim_start_matches("0x"));
                let value = rpc(
                    &http,
                    &url,
                    "eth_call",
                    json!([{"to":contract,"data":data},"latest"]),
                )?;
                let balance =
                    crate::balances::hex_to_decimal(value.as_str().ok_or(Error::Network)?)?;
                let needed = number(amount)?.to_string();
                if balance.len() < needed.len() || balance.len() == needed.len() && balance < needed
                {
                    return Err(Error::Invalid("insufficient current ERC20 balance"));
                }
            }
        }
        TransferPlan::Bitcoin { transfer } => {
            for input in &transfer.inputs {
                let target = format!(
                    "{}/tx/{}/outspend/{}",
                    url.as_str().trim_end_matches('/'),
                    input.txid,
                    input.vout
                );
                let state = crate::balances::response_json(
                    http.get(target).send().map_err(|_| Error::Network)?,
                )?;
                if state["spent"] != false {
                    return Err(Error::Invalid(
                        "BTC input already spent or state unavailable; prepare again",
                    ));
                }
            }
        }
        TransferPlan::Tron { transfer } => {
            crate::tron_transfer::validate_current(transfer, record, provider)?;
        }
    }
    Ok(())
}

/// Call only in the authorized signing role after review and both unlock factors.
/// The manual standalone mode uses a one-operation PC child; legacy mode used phone.
pub fn sign(plan: &TransferPlan, record: &crate::format::SecretRecord) -> Result<SignedTransfer> {
    let result = sign_material(plan, record)?;
    verify(&result, &PublicRecord::from(record))?;
    Ok(result)
}
pub(crate) fn sign_material(
    plan: &TransferPlan,
    record: &crate::format::SecretRecord,
) -> Result<SignedTransfer> {
    plan.validate(&PublicRecord::from(record))?;
    let (raw, txid, signature, public_key) = match plan {
        TransferPlan::Monero { .. } => {
            return Err(Error::Invalid(
                "Monero requires authenticated PC prepared state",
            ))
        }
        TransferPlan::Tron { transfer } => return crate::tron_transfer::sign(transfer, record),
        TransferPlan::Bitcoin { transfer } => {
            return crate::bitcoin_transfer::sign(transfer, record)
        }
        TransferPlan::Solana { .. }
        | TransferPlan::SolanaToken { .. }
        | TransferPlan::SolanaDurable { .. } => {
            let bytes = Zeroizing::new(
                bs58::decode(&record.private_key)
                    .into_vec()
                    .map_err(|_| Error::Authentication)?,
            );
            if bytes.len() != 32 && bytes.len() != 64 {
                return Err(Error::Authentication);
            }
            let seed: &[u8; 32] = bytes[..32].try_into().map_err(|_| Error::Authentication)?;
            let key = ed25519_dalek::SigningKey::from_bytes(seed);
            let message = plan.sol_message()?;
            let signature = key.sign(&message);
            let sig = bs58::encode(signature.to_bytes()).into_string();
            let mut raw = vec![1];
            raw.extend(signature.to_bytes());
            raw.extend(message);
            (
                encode(&raw),
                sig.clone(),
                sig,
                hex::encode(key.verifying_key().to_bytes()),
            )
        }
        TransferPlan::Evm { network, .. } => {
            use bitcoin::secp256k1::{Message, Secp256k1, SecretKey};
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
            let hash: [u8; 32] = Keccak256::digest(plan.evm_unsigned()?).into();
            let sig = secp.sign_ecdsa_recoverable(&Message::from_digest(hash), &key);
            key.non_secure_erase();
            let (recovery, compact) = sig.serialize_compact();
            let v = network.chain_id().ok_or(Error::Authentication)? * 2
                + 35
                + recovery.to_i32() as u64;
            let mut list = rlp::RlpStream::new_list(9);
            plan.evm_fields(&mut list)?;
            list.append(&v);
            list.append(&trim_zero(&compact[..32]));
            list.append(&trim_zero(&compact[32..]));
            let raw = list.out().to_vec();
            let signature = format!("{}{:02x}", hex::encode(compact), recovery.to_i32());
            (
                hex::encode(&raw),
                format!("0x{}", hex::encode(Keccak256::digest(&raw))),
                signature,
                hex::encode(public.serialize_uncompressed()),
            )
        }
    };
    let result = SignedTransfer {
        plan: plan.clone(),
        raw,
        txid,
        signature,
        public_key,
    };
    Ok(result)
}
fn trim_zero(bytes: &[u8]) -> &[u8] {
    let first = bytes.iter().position(|b| *b != 0).unwrap_or(bytes.len());
    &bytes[first..]
}

pub fn verify(signed: &SignedTransfer, record: &PublicRecord) -> Result<()> {
    signed.plan.validate(record)?;
    match &signed.plan {
        TransferPlan::Monero { .. } => {
            return Err(Error::Invalid(
                "Monero verification requires authenticated PC prepared state",
            ))
        }
        TransferPlan::Tron { transfer } => crate::tron_transfer::verify(transfer, signed, record)?,
        TransferPlan::Bitcoin { transfer } => {
            crate::bitcoin_transfer::verify(transfer, signed, record)?
        }
        TransferPlan::Solana { .. }
        | TransferPlan::SolanaToken { .. }
        | TransferPlan::SolanaDurable { .. } => {
            let from = signed.plan.sol_from()?;
            let public = ed25519_dalek::VerifyingKey::from_bytes(&bytes32(from)?)
                .map_err(|_| Error::Authentication)?;
            let sig_bytes = bs58::decode(&signed.signature)
                .into_vec()
                .map_err(|_| Error::Authentication)?;
            let signature = ed25519_dalek::Signature::from_slice(&sig_bytes)
                .map_err(|_| Error::Authentication)?;
            let message = signed.plan.sol_message()?;
            public
                .verify_strict(&message, &signature)
                .map_err(|_| Error::Authentication)?;
            let mut expected = vec![1];
            expected.extend(signature.to_bytes());
            expected.extend(message);
            if decode(&signed.raw)? != expected
                || signed.txid != signed.signature
                || signed.public_key != hex::encode(public.to_bytes())
            {
                return Err(Error::Authentication);
            }
        }
        TransferPlan::Evm { network, from, .. } => {
            use bitcoin::secp256k1::{
                ecdsa::{RecoverableSignature, RecoveryId},
                Message, Secp256k1,
            };
            let sig = hex::decode(&signed.signature).map_err(|_| Error::Authentication)?;
            if sig.len() != 65 || sig[64] > 1 {
                return Err(Error::Authentication);
            }
            let signature = RecoverableSignature::from_compact(
                &sig[..64],
                RecoveryId::from_i32(sig[64] as i32).map_err(|_| Error::Authentication)?,
            )
            .map_err(|_| Error::Authentication)?;
            // EIP-2 rejects high-S Ethereum transaction signatures. Recovery
            // alone accepts their malleated counterparts, which must not be
            // reported as a valid signed payment by the offline importer.
            let mut normalized = signature.to_standard();
            normalized.normalize_s();
            if normalized != signature.to_standard() {
                return Err(Error::Authentication);
            }
            let public = Secp256k1::new()
                .recover_ecdsa(
                    &Message::from_digest(Keccak256::digest(signed.plan.evm_unsigned()?).into()),
                    &signature,
                )
                .map_err(|_| Error::Authentication)?;
            let pubbytes = public.serialize_uncompressed();
            let address = format!(
                "0x{}",
                hex::encode(&Keccak256::digest(&pubbytes[1..])[12..])
            );
            let mut list = rlp::RlpStream::new_list(9);
            signed.plan.evm_fields(&mut list)?;
            list.append(
                &(network.chain_id().ok_or(Error::Authentication)? * 2 + 35 + sig[64] as u64),
            );
            list.append(&trim_zero(&sig[..32]));
            list.append(&trim_zero(&sig[32..64]));
            let raw = list.out();
            if !address.eq_ignore_ascii_case(from)
                || signed.public_key != hex::encode(pubbytes)
                || signed.raw != hex::encode(&raw)
                || signed.txid != format!("0x{}", hex::encode(Keccak256::digest(&raw)))
            {
                return Err(Error::Authentication);
            }
        }
    }
    Ok(())
}
pub fn broadcast(
    signed: &SignedTransfer,
    record: &PublicRecord,
    provider: &Provider,
) -> Result<Value> {
    verify(signed, record)?;
    crate::balances::probe(provider)?;
    if provider.network != record.asset.network {
        return Err(Error::Invalid("broadcast network mismatch"));
    }
    let (http, url) = client(provider)?;
    let result = match signed.plan {
        TransferPlan::Monero { .. } => {
            return Err(Error::Invalid(
                "Monero broadcast requires authenticated PC prepared state",
            ))
        }
        TransferPlan::Tron { .. } => return crate::tron_transfer::broadcast(signed, provider),
        TransferPlan::Bitcoin { .. } => {
            return crate::bitcoin_transfer::broadcast(signed, provider)
        }
        TransferPlan::Solana { .. }
        | TransferPlan::SolanaToken { .. }
        | TransferPlan::SolanaDurable { .. } => rpc(
            &http,
            &url,
            "sendTransaction",
            json!([signed.raw,{"encoding":"base64","skipPreflight":false,"preflightCommitment":"confirmed","maxRetries":2}]),
        )?,
        TransferPlan::Evm { .. } => rpc(
            &http,
            &url,
            "eth_sendRawTransaction",
            json!([format!("0x{}", signed.raw)]),
        )?,
    };
    if result.as_str() != Some(&signed.txid) {
        return Err(Error::Invalid(
            "provider returned an unexpected transaction id; query expected id before retrying",
        ));
    }
    Ok(json!({"txid":signed.txid,"state":"submitted","confirmed":false}))
}
