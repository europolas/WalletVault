//! Monitor snapshots are advisory. A restored device must never inherit either
//! a current negative check or allocation rights from an older profile.
use crate::{Error, Result};
use serde_json::Value;

#[cfg(feature = "tpm-short")]
mod reserve;
#[cfg(feature = "tpm-short")]
pub use reserve::*;

pub(crate) fn validate_monitor(plain: &[u8]) -> Result<Value> {
    let bad = || Error::Invalid("Unsupported Address Protection metadata");
    if plain.len() > 1024 * 1024 {
        return Err(bad());
    }
    // Typed decoding also rejects duplicate struct fields. A newer writer must
    // never have its mandatory data silently dropped by an older reader.
    let monitor: metadata::Monitor = serde_json::from_slice(plain)?;
    monitor.validate().ok_or_else(bad)?;
    let data: Value = serde_json::from_slice(plain)?;
    Ok(data)
}
pub(crate) fn restored_monitor(plain: &[u8]) -> Result<Vec<u8>> {
    let mut data = validate_monitor(plain)?;
    for key in data["Keys"]
        .as_object_mut()
        .ok_or(Error::Authentication)?
        .values_mut()
    {
        if let Some(checks) = key["Checks"].as_object_mut() {
            for c in checks.values_mut() {
                if !c.is_object() {
                    return Err(Error::Authentication);
                }
                if c["Complete"] == true {
                    c["Complete"] = Value::Bool(false);
                }
            }
        }
    }
    // After recovery both roles require a fresh selection and verification.
    data.as_object_mut()
        .ok_or(Error::Authentication)?
        .remove("Roles");
    if data.get("AllowChecks").is_some() {
        data["AllowChecks"] = Value::Bool(false);
    }
    let bytes = serde_json::to_vec(&data)?;
    validate_monitor(&bytes)?;
    Ok(bytes)
}

#[test]
fn restored_history_never_grants_new_permissions() {
    let id = "f".repeat(64);
    let monitor = serde_json::json!({"Version":1,"AllowChecks":true,"Keys":{&id:{"Checks":{"bitcoin":{"Complete":true}},"Signed":true}}});
    let mut monitor = monitor;
    monitor["Roles"] =
        serde_json::json!({&id:{"Vault":"b".repeat(64),"Spending":"c".repeat(64),"Suggest":true}});
    monitor["Roles"][&id]["AfterPayment"] = serde_json::json!("Send");
    assert!(validate_monitor(&serde_json::to_vec(&monitor).unwrap()).is_err());
    monitor["Roles"][&id]["AfterPayment"] = serde_json::json!("Prepare");
    let snapshot = serde_json::to_vec(&monitor).unwrap();
    monitor["Roles"][&id]["Spending"] = Value::String("b".repeat(64));
    assert!(validate_monitor(&serde_json::to_vec(&monitor).unwrap()).is_err());
    let result = validate_monitor(&restored_monitor(&snapshot).unwrap()).unwrap();
    assert_eq!(result["Keys"][&id]["Checks"]["bitcoin"]["Complete"], false);
    assert_eq!(result["Keys"][&id]["Signed"], true);
    assert_eq!(result["AllowChecks"], false);
    assert!(result.get("Roles").is_none());
    assert!(restored_monitor(br#"{"Version":2,"Keys":{}}"#).is_err());
    assert!(restored_monitor(br#"{"Version":1,"Keys":{"malformed":{}}}"#).is_err());
    assert!(restored_monitor(br#"{"Version":1,"Keys":{}}"#).is_ok());
}

#[cfg(feature = "tpm-short")]
mod current;
#[cfg(feature = "tpm-short")]
pub(crate) use current::audit_current;
#[cfg(feature = "tpm-short")]
pub use current::AuditSelection;

#[cfg(feature = "tpm-short")]
pub mod ledger;
#[cfg(feature = "tpm-short")]
pub mod remote;

#[cfg(feature = "tpm-short")]
pub mod movement;

mod metadata;

#[cfg(all(unix, feature = "tpm-short", not(target_os = "android")))]
pub mod registry;

#[cfg(feature = "tpm-short")]
pub mod prepare;

#[cfg(feature = "tpm-short")]
pub mod steps;

#[cfg(all(feature = "tpm-short", not(target_os = "android")))]
pub mod verifier;
