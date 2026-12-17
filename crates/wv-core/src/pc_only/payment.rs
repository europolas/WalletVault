use super::{error, WAIT};
use crate::{format::Asset, transactions::parse_units, Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::BTreeMap;

const MAX_RECIPIENTS: usize = 1024;
const MAX_PENDING: usize = 64;
const DAY: u64 = 86400;

#[derive(Clone, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub struct Policy {
    pub limits: BTreeMap<String, String>,
    pub trusted_only: bool,
    pub wait_seconds: u64,
}
impl Policy {
    pub(super) fn validate(&self) -> Result<()> {
        if self.limits.len() > 128
            || self.wait_seconds > 7 * DAY
            || self.limits.iter().any(|(symbol, amount)| {
                symbol.is_empty()
                    || symbol.len() > 20
                    || !symbol
                        .bytes()
                        .all(|c| c.is_ascii_alphanumeric() || c == b'-')
                    || amount.len() > 48
                    || parse_units(amount, 18).is_err()
            })
        {
            return Err(Error::Invalid(
                "Enter valid daily currency limits and a waiting period of up to seven days",
            ));
        }
        Ok(())
    }
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Delayed {
    id: String,
    network: String,
    recipient: String,
    amount: String,
    symbol: String,
    ready: u64,
    #[serde(default)]
    reasons: Vec<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Rules {
    active: Policy,
    pending_policy: Option<(Policy, u64)>,
    trusted: BTreeMap<String, u64>,
    day: u64,
    spent: BTreeMap<String, String>,
    delayed: Vec<Delayed>,
}

impl Rules {
    pub fn new(active: Policy) -> Result<Self> {
        active.validate()?;
        Ok(Self {
            active,
            pending_policy: None,
            trusted: BTreeMap::new(),
            day: 0,
            spent: BTreeMap::new(),
            delayed: Vec::new(),
        })
    }

    pub fn validate(&self) -> Result<()> {
        self.active.validate()?;
        if let Some((policy, _)) = &self.pending_policy {
            policy.validate()?;
        }
        if self.trusted.len() > MAX_RECIPIENTS
            || self.spent.len() > 128
            || self.delayed.len() > MAX_PENDING
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }

    pub fn has_waiting_deadlines(&self, time: u64) -> bool {
        self.pending_policy.is_some()
            || !self.delayed.is_empty()
            || self.trusted.values().any(|ready| *ready > time)
    }

    pub fn rebase_legacy(&mut self, time: u64) {
        self.day = time / DAY;
        let ready = time.saturating_add(WAIT.max(self.active.wait_seconds));
        for pending in &mut self.delayed {
            pending.ready = ready;
        }
        for trust in self.trusted.values_mut() {
            *trust = ready;
        }
        if let Some((_, scheduled)) = &mut self.pending_policy {
            *scheduled = ready;
        }
    }

    pub fn schedule_policy(&mut self, policy: Policy, now: u64) -> Result<()> {
        policy.validate()?;
        self.pending_policy = Some((policy, now.saturating_add(WAIT)));
        Ok(())
    }

    pub fn cancel(&mut self, id: &str) -> Result<()> {
        if id == "policy" {
            self.pending_policy = None;
            return Ok(());
        }
        let index = self
            .delayed
            .iter()
            .position(|payment| payment.id == id)
            .ok_or(Error::Invalid("The delayed payment was already removed"))?;
        self.delayed.remove(index);
        Ok(())
    }

    fn clock(&mut self, now: u64) -> Result<()> {
        if now / DAY < self.day {
            return Err(error(
                "PC_CLOCK_CHANGED",
                "The PC date moved backwards. Correct the clock before approving another payment.",
            ));
        }
        if now / DAY > self.day {
            self.day = now / DAY;
            self.spent.clear();
        }
        if self
            .pending_policy
            .as_ref()
            .is_some_and(|(_, ready)| now >= *ready)
        {
            if let Some((policy, _)) = self.pending_policy.take() {
                self.active = policy;
            }
        }
        Ok(())
    }

    fn terms(summary: &Value, asset: &Asset) -> Result<(String, String, String, u128)> {
        let field = |key| summary[key].as_str().ok_or(Error::Authentication);
        let network = field("network")?.to_owned();
        let recipient = field("recipient")?;
        crate::addresses::validate_recipient(&asset.network, recipient)?;
        let canonical = if asset.network.chain_id().is_some() {
            recipient.to_ascii_lowercase()
        } else {
            recipient.into()
        };
        let amount = field("amount")?;
        let raw = parse_units(amount, asset.decimals)?
            .parse::<u128>()
            .map_err(|_| Error::Authentication)?;
        Ok((network, canonical, amount.to_owned(), raw))
    }

    fn match_payment(
        &self,
        network: &str,
        recipient: &str,
        amount: &str,
        asset: &Asset,
    ) -> Result<String> {
        let amount = parse_units(amount, asset.decimals)?;
        let contract = asset.contract.as_deref().map(|value| {
            if asset.network.chain_id().is_some() {
                value.to_ascii_lowercase()
            } else {
                value.to_owned()
            }
        });
        Ok(crate::format::digest(&serde_json::to_vec(&(
            network,
            recipient,
            amount,
            contract,
            asset.decimals,
        ))?))
    }

    fn spending(&self, asset: &Asset, raw: u128) -> Result<(String, u128, bool)> {
        let canonical_contract = asset.contract.as_deref().map(|contract| {
            if asset.network.chain_id().is_some() {
                contract.to_ascii_lowercase()
            } else {
                contract.to_owned()
            }
        });
        let slug = crate::format::digest(&serde_json::to_vec(&(
            &asset.network,
            canonical_contract,
            asset.decimals,
        ))?);
        let prior = self.spent.get(&slug).map_or(Ok(0u128), |total| {
            total.parse().map_err(|_| Error::Authentication)
        })?;
        let sum = prior.checked_add(raw).ok_or(Error::Authentication)?;
        let allowed = self
            .active
            .limits
            .get(&asset.symbol)
            .map(|amount| {
                let value = parse_units(amount, 18)?
                    .parse::<u128>()
                    .map_err(|_| Error::Authentication)?;
                if asset.decimals > 18 {
                    value
                        .checked_mul(10u128.pow(u32::from(asset.decimals - 18)))
                        .ok_or(Error::Authentication)
                } else {
                    Ok(value / 10u128.pow(u32::from(18 - asset.decimals)))
                }
            })
            .transpose()?;
        Ok((slug, sum, sum > allowed.unwrap_or(0)))
    }

    pub fn check(&mut self, summary: &Value, asset: &Asset, now: u64) -> Result<Option<Value>> {
        self.clock(now)?;
        let (network, recipient, amount, raw) = Self::terms(summary, asset)?;
        let id = self.match_payment(&network, &recipient, &amount, asset)?;
        let (_, _, over) = self.spending(asset, raw)?;
        let trusted_key = format!("{network}:{recipient}");
        let mut reasons = Vec::new();
        if self.active.trusted_only
            && self
                .trusted
                .get(&trusted_key)
                .is_none_or(|ready| *ready > now)
        {
            reasons.push("new_recipient".to_string());
        }
        if over {
            reasons.push("daily_limit".to_string());
        }
        let previous_id = crate::format::digest(&serde_json::to_vec(&(
            network.as_str(),
            recipient.as_str(),
            raw.to_string(),
            asset,
        ))?);
        if let Some(pending) = self
            .delayed
            .iter_mut()
            .find(|row| row.id == id || row.id == previous_id)
        {
            pending.id = id.clone();
            if pending.reasons.is_empty() {
                pending.reasons = reasons.clone();
            }
            return Ok((pending.ready > now).then(
                || json!({"pending":true,"payment_id":id,"ready_at":pending.ready,"created":false,"reasons":pending.reasons}),
            ));
        }
        let mut ready = now;
        if self.active.trusted_only {
            if self.trusted.len() >= MAX_RECIPIENTS && !self.trusted.contains_key(&trusted_key) {
                return Err(Error::Invalid("The trusted recipient list is full"));
            }
            ready = ready.max(
                *self
                    .trusted
                    .entry(trusted_key)
                    .or_insert_with(|| now.saturating_add(self.active.wait_seconds)),
            );
        }
        if over {
            ready = ready.max(now.saturating_add(self.active.wait_seconds));
        }
        if ready <= now {
            return Ok(None);
        }
        if self.delayed.len() >= MAX_PENDING {
            return Err(Error::Invalid(
                "Cancel an existing delayed payment before queuing another",
            ));
        }
        self.delayed.push(Delayed {
            id: id.clone(),
            network,
            recipient,
            amount,
            symbol: asset.symbol.clone(),
            ready,
            reasons: reasons.clone(),
        });
        Ok(Some(
            json!({"pending":true,"payment_id":id,"ready_at":ready,"created":true,"reasons":reasons}),
        ))
    }

    pub fn reserve(&mut self, summary: &Value, asset: &Asset, now: u64) -> Result<()> {
        if self.check(summary, asset, now)?.is_some() {
            return Err(Error::Authentication);
        }
        let (network, recipient, amount, raw) = Self::terms(summary, asset)?;
        let id = self.match_payment(&network, &recipient, &amount, asset)?;
        let (slug, amount, _) = self.spending(asset, raw)?;
        if self.spent.len() >= 128 && !self.spent.contains_key(&slug) {
            return Err(Error::Authentication);
        }
        self.spent.insert(slug, amount.to_string());
        self.delayed.retain(|pending| pending.id != id);
        Ok(())
    }

    pub fn policy(&self) -> &Policy {
        &self.active
    }

    pub fn activate_recipient(&mut self, network: &str, address: &str, now: u64) -> Result<u64> {
        self.clock(now)?;
        let chain: crate::format::Network = serde_json::from_value(json!(network))?;
        crate::addresses::validate_recipient(&chain, address)?;
        let address = if chain.chain_id().is_some() {
            address.to_ascii_lowercase()
        } else {
            address.into()
        };
        let key = format!("{network}:{address}");
        if self.trusted.len() >= MAX_RECIPIENTS && !self.trusted.contains_key(&key) {
            return Err(Error::Authentication);
        }
        Ok(*self
            .trusted
            .entry(key)
            .or_insert_with(|| now.saturating_add(self.active.wait_seconds)))
    }

    pub fn status(&self, now: u64) -> Value {
        let policy = self
            .pending_policy
            .as_ref()
            .filter(|(_, ready)| *ready <= now)
            .map_or(&self.active, |(policy, _)| policy);
        json!({"policy":policy,"policy_at":self.pending_policy.as_ref().map(|(_, ready)| ready),
            "payments":self.delayed,"trusted_count":self.trusted.len()})
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn protects_legacy_deadlines_until_the_recalculated_time() {
        let policy = |trusted_only| Policy {
            limits: BTreeMap::new(),
            trusted_only,
            wait_seconds: DAY,
        };
        let mut rules = Rules::new(policy(true)).unwrap();
        assert!(!rules.has_waiting_deadlines(DAY));
        rules.schedule_policy(policy(false), DAY).unwrap();
        let upgraded = 3 * DAY;
        rules.rebase_legacy(upgraded);
        assert!(rules.has_waiting_deadlines(upgraded));
        assert_eq!(rules.status(upgraded)["policy_at"], upgraded + DAY);
        assert_eq!(
            rules.status(upgraded + DAY - 1)["policy"]["trusted_only"],
            true
        );
        assert_eq!(
            rules.status(upgraded + DAY)["policy"]["trusted_only"],
            false
        );
    }

    #[test]
    fn new_recipient_and_over_limit_wait_and_cancel() {
        let mut rules = Rules::new(Policy {
            limits: BTreeMap::from([("SOL".into(), "1".into())]),
            trusted_only: true,
            wait_seconds: DAY,
        })
        .unwrap();
        let asset = Asset {
            network: crate::format::Network::Solana,
            symbol: "SOL".into(),
            decimals: 9,
            contract: None,
        };
        let address = bs58::encode([9u8; 32]).into_string();
        let summary = |amount| json!({"network":"solana","recipient":address,"amount":amount});
        let first = summary("0.5");
        let waiting = rules.check(&first, &asset, DAY).unwrap().unwrap();
        assert_eq!(waiting["ready_at"], 2 * DAY);
        assert_eq!(waiting["reasons"], json!(["new_recipient"]));
        let duplicate = rules
            .check(&summary("0.500000000"), &asset, DAY + 1)
            .unwrap()
            .unwrap();
        assert_eq!(duplicate["payment_id"], waiting["payment_id"]);
        assert_eq!(duplicate["created"], false);
        assert_eq!(rules.delayed.len(), 1);
        assert!(rules.check(&first, &asset, 2 * DAY - 1).unwrap().is_some());
        rules.reserve(&first, &asset, 2 * DAY).unwrap();
        let second = summary("0.6");
        let pending = rules.check(&second, &asset, 2 * DAY).unwrap().unwrap();
        assert_eq!(pending["reasons"], json!(["daily_limit"]));
        let id = pending["payment_id"].as_str().unwrap();
        rules.cancel(id).unwrap();
        assert!(rules.check(&second, &asset, 2 * DAY + 1).unwrap().is_some());
        assert!(rules.reserve(&second, &asset, 2 * DAY + 1).is_err());
        assert!(rules.reserve(&second, &asset, 3 * DAY + 1).is_ok());
    }
}
