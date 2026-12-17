//! Classic SPL TransferChecked only. Token-2022 extensions, delegates, swaps and blind instructions are refused.
use crate::{
    balances::{client, rpc, Provider},
    format::{Network, PublicRecord},
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use solana_pubkey::Pubkey;
use std::str::FromStr;
const TOKEN: &str = "TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA";
const ATA: &str = "ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL";
fn key(text: &str) -> Result<Pubkey> {
    Pubkey::from_str(text).map_err(|_| Error::Invalid("invalid Solana public key"))
}
pub fn associated(owner: &str, mint: &str) -> Result<String> {
    let owner = key(owner)?;
    let mint = key(mint)?;
    let token = key(TOKEN)?;
    Ok(
        Pubkey::find_program_address(&[owner.as_ref(), token.as_ref(), mint.as_ref()], &key(ATA)?)
            .0
            .to_string(),
    )
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Plan {
    pub from: String,
    pub to: String,
    pub mint: String,
    pub source_ata: String,
    pub destination_ata: String,
    pub amount: u64,
    pub decimals: u8,
    pub create_destination: bool,
    pub blockhash: String,
    pub fee_lamports: u64,
    pub rent_lamports: u64,
}
impl Plan {
    pub fn validate(&self, record: &PublicRecord) -> Result<()> {
        if record.asset.network != Network::Solana
            || record.address != self.from
            || record.asset.contract.as_deref() != Some(&self.mint)
            || record.asset.decimals != self.decimals
            || self.from == self.to
            || self.amount == 0
            || self.fee_lamports == 0
            || self.fee_lamports > 100_000
            || self.rent_lamports > 10_000_000
            || (!self.create_destination && self.rent_lamports != 0)
        {
            return Err(Error::Invalid(
                "invalid SPL transfer context or fee/rent outside bounds",
            ));
        }
        if self.source_ata != associated(&self.from, &self.mint)?
            || self.destination_ata != associated(&self.to, &self.mint)?
        {
            return Err(Error::Invalid("SPL associated-account mismatch"));
        }
        key(&self.blockhash)?;
        Ok(())
    }
    pub fn message(&self) -> Result<Vec<u8>> {
        let mut accounts = vec![
            self.from.clone(),
            self.source_ata.clone(),
            self.destination_ata.clone(),
        ];
        let system = "11111111111111111111111111111111";
        if self.create_destination {
            accounts.extend([
                self.to.clone(),
                self.mint.clone(),
                system.to_string(),
                TOKEN.to_string(),
                ATA.to_string(),
            ]);
        } else {
            accounts.extend([self.mint.clone(), TOKEN.to_string()]);
        }
        // Own the short list before encoding; all instructions below refer only to these canonical keys.
        let bytes = accounts
            .iter()
            .map(|s| key(s).map(|k| k.to_bytes()))
            .collect::<Result<Vec<_>>>()?;
        let mut out = vec![
            1,
            0,
            if self.create_destination { 5 } else { 2 },
            bytes.len() as u8,
        ];
        for k in bytes {
            out.extend(k);
        }
        out.extend(key(&self.blockhash)?.to_bytes());
        out.push(if self.create_destination { 2 } else { 1 });
        if self.create_destination {
            out.extend([7, 6, 0, 2, 3, 4, 5, 6, 1, 1]);
        } // idempotent associated account creation
        out.extend([
            if self.create_destination { 6 } else { 4 },
            4,
            1,
            if self.create_destination { 4 } else { 3 },
            2,
            0,
            10,
            12,
        ]);
        out.extend(self.amount.to_le_bytes());
        out.push(self.decimals);
        Ok(out)
    }
    pub fn summary(&self, record: &PublicRecord) -> Result<Value> {
        self.validate(record)?;
        Ok(
            json!({"recipient":self.to,"amount":crate::balances::format_units(&self.amount.to_string(),self.decimals)?,"symbol":record.asset.symbol,"network":"solana","contract":self.mint,"fee":crate::balances::format_units(&self.fee_lamports.to_string(),9)?,"fee_symbol":"SOL","rent":crate::balances::format_units(&self.rent_lamports.to_string(),9)?,"create_associated_account":self.create_destination,"destination_token_account":self.destination_ata,"rollup_l1_fee_additional":false}),
        )
    }
}
pub fn prepare(
    record: &PublicRecord,
    provider: &Provider,
    to: String,
    amount: &str,
) -> Result<Plan> {
    let (http, url) = client(provider)?;
    let mint = record
        .asset
        .contract
        .as_ref()
        .ok_or(Error::Invalid("missing SPL mint"))?;
    let mint_info = rpc(
        &http,
        &url,
        "getAccountInfo",
        json!([mint,{"encoding":"jsonParsed","commitment":"confirmed"}]),
    )?;
    if mint_info["value"]["owner"] != TOKEN
        || mint_info["value"]["data"]["parsed"]["type"] != "mint"
        || mint_info["value"]["data"]["parsed"]["info"]["decimals"].as_u64()
            != Some(record.asset.decimals as u64)
    {
        return Err(Error::Invalid(
            "only classic SPL mints with matching decimals are supported",
        ));
    }
    let source = associated(&record.address, mint)?;
    let destination = associated(&to, mint)?;
    let source_info = rpc(
        &http,
        &url,
        "getAccountInfo",
        json!([source,{"encoding":"jsonParsed","commitment":"confirmed"}]),
    )?;
    let info = &source_info["value"]["data"]["parsed"]["info"];
    let amount = crate::transactions::parse_units(amount, record.asset.decimals)?
        .parse::<u64>()
        .map_err(|_| Error::Invalid("SPL amount overflow"))?;
    if source_info["value"]["owner"] != TOKEN
        || info["owner"] != record.address
        || info["mint"] != *mint
        || info["tokenAmount"]["amount"]
            .as_str()
            .and_then(|n| n.parse::<u64>().ok())
            .is_none_or(|n| n < amount)
    {
        return Err(Error::Invalid(
            "source associated account unavailable or insufficient token balance",
        ));
    }
    let dest_info = rpc(
        &http,
        &url,
        "getAccountInfo",
        json!([destination,{"encoding":"jsonParsed","commitment":"confirmed"}]),
    )?;
    let create = dest_info["value"].is_null();
    if !create
        && (dest_info["value"]["owner"] != TOKEN
            || dest_info["value"]["data"]["parsed"]["info"]["owner"] != to
            || dest_info["value"]["data"]["parsed"]["info"]["mint"] != *mint)
    {
        return Err(Error::Invalid("destination token account mismatch"));
    }
    let latest = rpc(
        &http,
        &url,
        "getLatestBlockhash",
        json!([{"commitment":"confirmed"}]),
    )?;
    let mut plan = Plan {
        from: record.address.clone(),
        to,
        mint: mint.clone(),
        source_ata: source,
        destination_ata: destination,
        amount,
        decimals: record.asset.decimals,
        create_destination: create,
        blockhash: latest["value"]["blockhash"]
            .as_str()
            .ok_or(Error::Network)?
            .into(),
        fee_lamports: 1,
        rent_lamports: 0,
    };
    plan.fee_lamports = rpc(
        &http,
        &url,
        "getFeeForMessage",
        json!([crate::crypto::encode(&plan.message()?),{"commitment":"confirmed"}]),
    )?["value"]
        .as_u64()
        .ok_or(Error::Network)?;
    if create {
        plan.rent_lamports = rpc(
            &http,
            &url,
            "getMinimumBalanceForRentExemption",
            json!([165,{"commitment":"confirmed"}]),
        )?
        .as_u64()
        .ok_or(Error::Network)?;
    }
    let balance = rpc(
        &http,
        &url,
        "getBalance",
        json!([record.address,{"commitment":"confirmed"}]),
    )?["value"]
        .as_u64()
        .ok_or(Error::Network)?;
    if plan
        .fee_lamports
        .checked_add(plan.rent_lamports)
        .is_none_or(|v| v > balance)
    {
        return Err(Error::Invalid(
            "insufficient SOL for fee and associated-account rent",
        ));
    }
    plan.validate(record)?;
    Ok(plan)
}
