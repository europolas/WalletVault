//! Live checks specific to optional registered transfers. Never estimate an
//! unavailable rollup component as zero. Arbitrum includes posting in gas.
use super::*;

fn oracle_word(value: Value) -> Result<u128> {
    let word = value
        .as_str()
        .and_then(|s| s.strip_prefix("0x"))
        .ok_or(Error::Network)?;
    if word.len() != 64 || !word.bytes().all(|c| c.is_ascii_hexdigit()) {
        return Err(Error::Network);
    }
    u128::from_str_radix(word, 16).map_err(|_| Error::Network)
}

fn budget(
    gas: u128,
    limit: u64,
    posting: u128,
    operator: u128,
    send: u128,
    balance: u128,
) -> Result<u128> {
    let extra = posting.checked_add(operator).ok_or(Error::Network)?;
    if gas
        .checked_mul(limit.into())
        .and_then(|fee| fee.checked_add(extra))
        .and_then(|fee| fee.checked_add(send))
        .is_none_or(|total| total > balance)
    {
        return Err(Error::Invalid(
            "insufficient ETH for the transfer including additional fees",
        ));
    }
    Ok(extra)
}

pub(crate) fn move_supplement(
    plan: &TransferPlan,
    record: &PublicRecord,
    provider: &Provider,
) -> Result<Value> {
    plan.validate(record)?;
    match plan {
        TransferPlan::Evm {
            network: Network::Base,
            gas_price,
            gas_limit,
            amount,
            contract,
            ..
        } => {
            let (http, url) = client(provider)?;
            let call = |signature: &str, units: u64| -> Result<u128> {
                let selector = hex::encode(&Keccak256::digest(signature.as_bytes())[..4]);
                let data = format!("0x{selector}{units:064x}");
                oracle_word(rpc(
                    &http,
                    &url,
                    "eth_call",
                    json!([{"to":"0x420000000000000000000000000000000000000f","data":data},"latest"]),
                )?)
            };
            let size = u64::try_from(plan.evm_unsigned()?.len()).map_err(|_| Error::Network)?;
            let posting = call("getL1FeeUpperBound(uint256)", size)?;
            let operator = call("getOperatorFee(uint256)", *gas_limit)?;
            let balance = quantity(rpc(
                &http,
                &url,
                "eth_getBalance",
                json!([record.address, "pending"]),
            )?)?;
            let send = if contract.is_none() {
                number(amount)?
            } else {
                0
            };
            let extra = budget(
                number(gas_price)?,
                *gas_limit,
                posting,
                operator,
                send,
                balance,
            )?;
            let eth = |wei: u128| crate::balances::format_units(&wei.to_string(), 18);
            Ok(json!({"extra_fee":eth(extra)?,"l1":eth(posting)?,"operator":eth(operator)?}))
        }
        TransferPlan::Tron { transfer } => {
            let (http, url) = client(provider)?;
            let get = |address: &str| {
                crate::balances::tron_post(
                    &http,
                    &url,
                    "wallet/getaccount",
                    json!({"address":address,"visible":true}),
                )
            };
            let owner = get(&record.address)?;
            check_owner(&owner, &record.address)?;
            let destination = get(&transfer.to)?;
            let active = destination["address"].as_str() == Some(transfer.to.as_str());
            if !active
                && (destination != json!({})
                    || transfer.contract.is_some()
                    || transfer.activation_fee_sun == 0)
                || active && transfer.activation_fee_sun != 0
            {
                return Err(Error::Invalid("check TRON activation before moving tokens"));
            }
            Ok(json!({"active":active,"extra_fee":"0"}))
        }
        TransferPlan::Bitcoin { .. }
        | TransferPlan::Evm {
            network: Network::Ethereum | Network::Arbitrum,
            ..
        } => Ok(json!({"extra_fee":"0"})),
        _ => Err(Error::Invalid("unsupported registered transfer network")),
    }
}
fn check_owner(a: &Value, owner: &str) -> Result<()> {
    let restricted = || {
        Error::Invalid("TRON delegated, locked or custom permission account requires manual review")
    };
    if a["address"].as_str() != Some(owner)
        || a.get("witness_permission").is_some()
        || [
            "delegated_frozen_balance_for_bandwidth",
            "acquired_delegated_frozen_balance_for_bandwidth",
            "delegated_frozenV2_balance_for_bandwidth",
            "acquired_delegated_frozenV2_balance_for_bandwidth",
            "delegated_frozen_balance_for_energy",
            "acquired_delegated_frozen_balance_for_energy",
            "delegated_frozenV2_balance_for_energy",
            "acquired_delegated_frozenV2_balance_for_energy",
        ]
        .iter()
        .any(|k| {
            [a, &a["account_resource"]]
                .iter()
                .any(|obj| obj.get(*k).is_some_and(|v| v.as_u64() != Some(0)))
        })
        || ["frozen", "frozenV2", "unfrozenV2"].iter().any(|k| {
            a.get(*k).is_some_and(|v| {
                v.as_array().is_none_or(|items| {
                    items.iter().any(|f| {
                        f.get("amount")
                            .or_else(|| f.get("frozen_balance"))
                            .is_some_and(|n| n.as_u64() != Some(0))
                    })
                })
            })
        })
        || a["account_resource"]
            .get("frozen_balance_for_energy")
            .is_some()
    {
        return Err(restricted());
    }
    let simple = |p: &Value| {
        p["threshold"] == 1
            && p["keys"].as_array().is_some_and(|keys| {
                keys.len() == 1 && keys[0]["address"] == owner && keys[0]["weight"] == 1
            })
    };
    if !simple(&a["owner_permission"])
        || !a["active_permission"]
            .as_array()
            .is_some_and(|v| v.len() == 1 && simple(&v[0]))
    {
        return Err(restricted());
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_rollup_fees() {
        assert_eq!(oracle_word(json!(format!("0x{:064x}", 123))).unwrap(), 123);
        for bad in [
            json!("0x1"),
            json!(format!(
                "0x{:0>64}",
                "1234567890123456789012345678901234567890"
            )),
            Value::Null,
        ] {
            assert!(oracle_word(bad).is_err());
        }
        assert_eq!(budget(2, 10, 5, 1, 74, 100).unwrap(), 6);
        assert!(budget(2, 10, 5, 1, 75, 100).is_err());
        assert!(budget(1, 1, u128::MAX, 1, 0, 100).is_err());
    }
    #[test]
    fn simple_tron_only() {
        let p = json!({"threshold":1,"keys":[{"address":"owner","weight":1}]});
        let mut a = json!({"address":"owner","owner_permission":p,"active_permission":[p],"frozenV2":[{"type":"ENERGY"}]});
        assert!(check_owner(&a, "owner").is_ok());
        a["account_resource"] = json!({"delegated_frozenV2_balance_for_energy":1});
        assert!(check_owner(&a, "owner").is_err());
        a["account_resource"] = json!({});
        a["active_permission"][0]["keys"][0]["address"] = json!("other");
        assert!(check_owner(&a, "owner").is_err());
    }
}
