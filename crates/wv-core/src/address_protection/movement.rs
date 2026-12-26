//! Conservative, read-only quotes. This module has no signer, broadcaster,
//! network client or default source wallet. Amounts are atomic units.
use super::{ledger::Allocation, Purpose};
use crate::{
    addresses::validate_address,
    format::{digest, Asset, Network},
    Error, Result,
};
use serde::Serialize;

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Role {
    Vault,
    Spending,
}
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Preference {
    Monitor,
    Ask,
    Prepare,
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Suggestion {
    None,
    Ask,
    PrepareForReview,
}
pub fn suggest(
    preference: Preference,
    confirmed: bool,
    internal: bool,
    declined: bool,
    role: Role,
) -> Suggestion {
    if !confirmed || internal || declined || role != Role::Spending {
        return Suggestion::None;
    }
    match preference {
        Preference::Monitor => Suggestion::None,
        Preference::Ask => Suggestion::Ask,
        Preference::Prepare => Suggestion::PrepareForReview,
    }
}
#[derive(Clone, Serialize)]
pub struct Quote {
    pub asset: Asset,
    pub sender: String,
    pub chain_id: Option<u64>,
    pub nonce: u64,
    pub token_balance: u128,
    pub native_balance: u128,
    pub fee_limit: u128,
    pub rollup_overhead: Option<u128>,
    pub confirmed: bool,
    pub pending: bool,
    pub issued: u64,
    pub valid_until: u64,
    pub tron: Option<TronChecks>,
}
#[derive(Clone, Serialize)]
pub struct TronChecks {
    pub mainnet: bool,
    pub active: bool,
    pub owner_only: bool,
    pub resources_checked: bool,
    pub activation_cost: u128,
    pub bandwidth_cost: u128,
    pub energy_cost: u128,
}
#[derive(Debug, PartialEq, Eq)]
pub struct Review {
    pub amount: u128,
    pub total_fee_limit: u128,
    pub keep_native: u128,
    pub destination: String,
    pub commitment: String,
}
fn checked_sum(values: &[u128]) -> Result<u128> {
    values
        .iter()
        .try_fold(0u128, |v, n| v.checked_add(*n).ok_or(Error::Authentication))
}
impl Quote {
    pub fn intent(&self, now: u64) -> Result<String> {
        self.checked_intent(now, None)
    }
    // A TRON activation is a separate, explicitly sized TRX transfer.
    // It may never silently become a sweep of the remaining native funds.
    pub fn activation_intent(&self, now: u64, amount: u64) -> Result<String> {
        self.checked_intent(now, Some(amount))
    }
    fn checked_intent(&self, now: u64, activation: Option<u64>) -> Result<String> {
        if let Some(amount) = activation {
            if self.asset.network != Network::Tron
                || self.asset.contract.is_some()
                || amount == 0
                || amount > i64::MAX as u64
                || self.fee_limit != 0
            {
                return Err(Error::Authentication);
            }
        }
        let a = &self.asset;
        validate_address(&a.network, &self.sender)?;
        if self.issued == 0
            || !(self.issued..self.valid_until).contains(&now)
            || self.valid_until - self.issued > 600
            || self.pending
            || !self.confirmed
            || (self.fee_limit == 0 && self.asset.network != Network::Tron)
            || a.network.chain_id() != self.chain_id
        {
            return Err(Error::Authentication);
        }
        let native = match a.network {
            Network::Ethereum if self.rollup_overhead.is_none() && self.tron.is_none() => {
                ("ETH", 18)
            }
            Network::Base | Network::Arbitrum
                if self.rollup_overhead.is_some() && self.tron.is_none() =>
            {
                ("ETH", 18)
            }
            Network::Tron if self.rollup_overhead.is_none() => {
                let t = self.tron.as_ref().ok_or(Error::Authentication)?;
                if !t.mainnet
                    || !t.owner_only
                    || !t.resources_checked
                    || if activation.is_some() {
                        t.active
                            || t.activation_cost == 0
                            || t.activation_cost > 10_000_000
                            || t.energy_cost != 0
                            || t.bandwidth_cost > 10_000_000
                    } else {
                        !t.active || t.activation_cost != 0
                    }
                {
                    return Err(Error::Authentication);
                }
                ("TRX", 6)
            }
            _ => return Err(Error::Authentication),
        };
        if a.contract.is_some() {
            let allowed: Vec<Asset> =
                serde_json::from_str(include_str!("../../../../apps/windows/TokenAssets.json"))?;
            if !allowed.contains(a) || self.token_balance == 0 {
                return Err(Error::Authentication);
            }
        } else if (a.symbol.as_str(), a.decimals) != native || self.token_balance != 0 {
            return Err(Error::Authentication);
        }
        if let Some(amount) = activation {
            return Ok(digest(&serde_json::to_vec(&(
                "WalletVault/Activate/1",
                self,
                amount,
            ))?));
        }
        Ok(digest(&serde_json::to_vec(&("WalletVault/Move/1", self))?))
    }
    pub fn review(&self, allocation: &Allocation, now: u64) -> Result<Review> {
        self.step_review(allocation, now, None, None)
    }
    pub(super) fn step_review(
        &self,
        allocation: &Allocation,
        now: u64,
        activation: Option<u64>,
        continuation: Option<&str>,
    ) -> Result<Review> {
        let intent = self.checked_intent(now, activation)?;
        let target = allocation.address();
        let assigned = match continuation {
            Some(first) => allocation.continued(&self.asset.network, first),
            None => allocation.matches(&self.asset.network, Purpose::Transfer, &intent),
        };
        if !assigned || target.eq_ignore_ascii_case(&self.sender) {
            return Err(Error::Authentication);
        }
        validate_address(&self.asset.network, target)?;
        let fees = checked_sum(&[
            self.fee_limit,
            self.rollup_overhead.unwrap_or(0),
            self.tron.as_ref().map_or(0, |t| t.activation_cost),
            self.tron.as_ref().map_or(0, |t| t.energy_cost),
            self.tron.as_ref().map_or(0, |t| t.bandwidth_cost),
        ])?;
        let free = self
            .native_balance
            .checked_sub(fees)
            .ok_or(Error::Authentication)?;
        let (amount, keep_native) = if let Some(n) = activation {
            let value = u128::from(n);
            if value >= free {
                return Err(Error::Authentication);
            }
            (value, free - value)
        } else if self.asset.contract.is_some() {
            (self.token_balance, free)
        } else {
            (free, 0)
        };
        if amount == 0 || fees == 0 {
            return Err(Error::Authentication);
        }
        let commitment = digest(&serde_json::to_vec(&(
            "WalletVault/MoveReview/1",
            intent,
            target,
            amount.to_string(),
            fees.to_string(),
        ))?);
        Ok(Review {
            amount,
            total_fee_limit: fees,
            keep_native,
            destination: target.to_owned(),
            commitment,
        })
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn address(network: &Network) -> String {
        let private = crate::phone::generate_private_key(network).unwrap();
        crate::addresses::derive_address(network, &private).unwrap()
    }
    fn quote(n: Network) -> Quote {
        let tron = n == Network::Tron;
        Quote {
            asset: Asset {
                network: n.clone(),
                symbol: if tron { "TRX" } else { "ETH" }.into(),
                contract: None,
                decimals: if tron { 6 } else { 18 },
            },
            sender: address(&n),
            chain_id: n.chain_id(),
            native_balance: 1000,
            token_balance: 0,
            fee_limit: 10,
            rollup_overhead: matches!(n, Network::Base | Network::Arbitrum).then_some(5),
            confirmed: true,
            pending: false,
            nonce: 11,
            issued: 1,
            valid_until: 101,
            tron: tron.then_some(TronChecks {
                mainnet: true,
                active: true,
                owner_only: true,
                resources_checked: true,
                activation_cost: 0,
                bandwidth_cost: 7,
                energy_cost: 5,
            }),
        }
    }
    fn allocate(q: &Quote) -> Allocation {
        Allocation::transfer_fixture(
            address(&q.asset.network),
            q.asset.network.clone(),
            q.intent(2).unwrap(),
        )
    }
    #[test]
    fn exact_chain_fee_nonce_and_deadline() {
        for n in [
            Network::Ethereum,
            Network::Base,
            Network::Arbitrum,
            Network::Tron,
        ] {
            let mut q = quote(n.clone());
            let allocation = allocate(&q);
            let expected = match n {
                Network::Ethereum => 990,
                Network::Tron => 978,
                _ => 985,
            };
            assert_eq!(q.review(&allocation, 2).unwrap().amount, expected);
            assert!(q.review(&allocation, 101).is_err());
            q.nonce += 1;
            assert!(q.review(&allocation, 2).is_err());
            q.nonce -= 1;
            q.native_balance = 9;
            assert!(q.review(&allocate(&q), 2).is_err());
            q.native_balance = 1000;
            q.fee_limit = u128::MAX;
            assert!(q.review(&allocate(&q), 2).is_err());
            q.chain_id = Some(0);
            assert!(q.intent(2).is_err());
        }
    }
    #[test]
    fn only_listed_contracts_can_be_quoted() {
        let assets: Vec<Asset> =
            serde_json::from_str(include_str!("../../../../apps/windows/TokenAssets.json"))
                .unwrap();
        let mut count = 0;
        for a in assets.into_iter().filter(|a| a.network != Network::Solana) {
            let mut q = quote(a.network.clone());
            q.asset = a;
            q.token_balance = 456;
            let r = q.review(&allocate(&q), 2).unwrap();
            assert_eq!(r.amount, 456);
            assert_eq!(r.keep_native + r.total_fee_limit, 1000);
            q.asset.decimals = 18;
            assert!(q.intent(2).is_err());
            q.asset.decimals = 6;
            q.asset.contract = Some(q.sender.clone());
            assert!(q.intent(2).is_err());
            count += 1;
        }
        assert_eq!(count, 5);
    }
    #[test]
    fn never_use_vault_or_retry_an_internal_move() {
        assert_eq!(
            suggest(Preference::Prepare, true, false, false, Role::Spending),
            Suggestion::PrepareForReview
        );
        for (c, i, d, r) in [
            (false, false, false, Role::Spending),
            (true, true, false, Role::Spending),
            (true, false, true, Role::Spending),
            (true, false, false, Role::Vault),
        ] {
            assert_eq!(suggest(Preference::Prepare, c, i, d, r), Suggestion::None);
        }
        let mut q = quote(Network::Tron);
        q.tron.as_mut().unwrap().active = false;
        assert!(q.intent(2).is_err());
        q.tron.as_mut().unwrap().active = true;
        q.tron.as_mut().unwrap().owner_only = false;
        assert!(q.intent(2).is_err());
        let mut q = quote(Network::Base);
        q.rollup_overhead = None;
        assert!(q.intent(2).is_err());
        let mut q = quote(Network::Ethereum);
        q.pending = true;
        assert!(q.intent(2).is_err());
    }
}
