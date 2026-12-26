//! Public transfer packages. Never contain endpoints, file paths, approvals or keys.
//! A package is untrusted input: economic details are derived from the typed plan
//! against the signer's own record, never from an imported display summary.
use crate::{
    format::PublicRecord,
    transactions::{SignedTransfer, TransferPlan},
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Package {
    pub format: String,
    pub version: u8,
    pub payment: Payment,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "snake_case", deny_unknown_fields)]
pub enum Payment {
    Unsigned { plan: TransferPlan },
    Signed { signed: SignedTransfer },
}
impl Package {
    pub fn unsigned(plan: TransferPlan) -> Self {
        Self {
            format: "WalletVault payment".into(),
            version: 1,
            payment: Payment::Unsigned { plan },
        }
    }
    pub fn inspect(&self, record: &PublicRecord) -> Result<Value> {
        if self.format != "WalletVault payment" || self.version != 1 {
            return Err(Error::Invalid("unsupported offline payment package"));
        }
        let (plan, signed) = match &self.payment {
            Payment::Unsigned { plan } => (plan, None),
            Payment::Signed { signed } => (&signed.plan, Some(signed)),
        };
        if matches!(plan,TransferPlan::Bitcoin{transfer} if transfer.registered_change.is_some()) {
            return Err(Error::Invalid(
                "Registered change requires an online registry connection",
            ));
        }
        // XMR requires authenticated outputs/key-images exchange. Do not accept
        // a serialized prepared plan as a substitute for that protocol.
        if !matches!(
            plan,
            TransferPlan::Bitcoin { .. }
                | TransferPlan::Evm { .. }
                | TransferPlan::Tron { .. }
                | TransferPlan::SolanaDurable { .. }
        ) {
            return Err(Error::Invalid(
                "offline payment files require Bitcoin, EVM, TRON or durable-nonce Solana",
            ));
        }
        plan.validate(record)?;
        // TAPOS/expiration are part of the approved TRON bytes. Never extend
        // their lifetime when moving a file between PCs.
        if let TransferPlan::Tron { transfer } = plan {
            transfer.ensure_live()?;
        }
        if let Some(signed) = signed {
            crate::transactions::verify(signed, record)?;
        }
        Ok(
            json!({"plan":plan,"summary":plan.summary(record)?,"signed":signed,"state":if signed.is_some(){"signed"}else{"unsigned"}}),
        )
    }
}
