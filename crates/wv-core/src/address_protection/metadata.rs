//! Accepted v1 wire shape. An absent monitor is handled by the profile loader.
//! No field in a restored observation is an issuance capability.
use serde::{de::Error, Deserialize, Deserializer};
use std::collections::BTreeMap;

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "PascalCase")]
pub(super) struct Monitor {
    version: u8,
    #[serde(default, rename = "Enabled")]
    _enabled: bool,
    #[serde(default, rename = "ShowIndicators")]
    _indicators: bool,
    #[serde(default, rename = "AllowChecks")]
    _checks: bool,
    #[serde(default, rename = "NotifyReceipts")]
    _notifications: bool,
    #[serde(deserialize_with = "unique")]
    keys: BTreeMap<String, Key>,
    #[serde(default, deserialize_with = "unique")]
    roles: BTreeMap<String, Roles>,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "PascalCase")]
struct Roles {
    vault: String,
    spending: String,
    #[serde(default, rename = "AfterPayment")]
    _after_payment: AfterPayment,
    #[serde(rename = "Suggest")]
    _suggest: bool,
}
#[derive(Default, Deserialize)]
enum AfterPayment {
    #[default]
    Monitor,
    Ask,
    Prepare,
}
fn unique<'de, D: Deserializer<'de>, T: Deserialize<'de>>(
    de: D,
) -> Result<BTreeMap<String, T>, D::Error> {
    struct Fields<T>(std::marker::PhantomData<T>);
    impl<'de, T: Deserialize<'de>> serde::de::Visitor<'de> for Fields<T> {
        type Value = BTreeMap<String, T>;
        fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
            f.write_str("unique fields")
        }
        fn visit_map<A: serde::de::MapAccess<'de>>(
            self,
            mut map: A,
        ) -> Result<Self::Value, A::Error> {
            let mut out = BTreeMap::new();
            while let Some((id, v)) = map.next_entry()? {
                if out.insert(id, v).is_some() {
                    return Err(A::Error::custom("duplicate identity"));
                }
            }
            Ok(out)
        }
    }
    de.deserialize_map(Fields(std::marker::PhantomData))
}
#[derive(Default, Deserialize)]
#[serde(default, deny_unknown_fields, rename_all = "PascalCase")]
struct Key {
    #[serde(rename = "Generated")]
    _generated: bool,
    #[serde(rename = "Signed")]
    _signed: bool,
    #[serde(rename = "MuteReceipts")]
    _mute_receipts: bool,
    declared: u64,
    first_seen: u64,
    last_seen: u64,
    evidence: Option<Event>,
    #[serde(deserialize_with = "unique")]
    proofs: BTreeMap<String, Event>,
    #[serde(deserialize_with = "unique")]
    checks: BTreeMap<String, Check>,
    events: Vec<Event>,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "PascalCase")]
struct Event {
    kind: String,
    network: String,
    tx: String,
    at: u64,
    state: String,
    #[serde(default, rename = "Block")]
    _block: u64,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "PascalCase")]
struct Check {
    #[serde(default)]
    at: u64,
    #[serde(default)]
    range: String,
    #[serde(rename = "Complete")]
    _complete: bool,
}
fn supported(s: &str) -> bool {
    matches!(s, "bitcoin" | "ethereum" | "base" | "arbitrum" | "tron")
}
const MAX_TIME: u64 = 253402214399;
impl Event {
    fn valid(&self, proof: bool) -> bool {
        let id = self
            .tx
            .strip_prefix("0x")
            .or_else(|| self.tx.strip_prefix("0X"))
            .unwrap_or(&self.tx);
        supported(&self.network)
            && self.at <= MAX_TIME
            && self._block <= i64::MAX as u64
            && id.len() == 64
            && id.bytes().all(|c| c.is_ascii_hexdigit())
            && matches!(
                self.state.as_str(),
                "Unconfirmed" | "Accepted" | "Observed" | "Confirmed" | "Failed" | "Pending"
            )
            && (matches!(self.kind.as_str(), "Submitted" | "Signer verified")
                || !proof
                    && matches!(
                        self.kind.as_str(),
                        "Signed locally"
                            | "Receipt"
                            | "Exported"
                            | "Submission attempted"
                            | "Signed file"
                    ))
    }
}
impl Monitor {
    pub(super) fn validate(&self) -> Option<()> {
        let valid_id = |id: &str| {
            id.len() == 64
                && id
                    .bytes()
                    .all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase())
        };
        if self.version != 1
            || self.keys.len() > 4096
            || self.roles.len() > 512
            || self.roles.iter().any(|(scope, pair)| {
                !valid_id(scope)
                    || !valid_id(&pair.vault)
                    || !valid_id(&pair.spending)
                    || pair.vault == pair.spending
            })
        {
            return None;
        }
        for (id, k) in &self.keys {
            if !valid_id(id)
                || [k.declared, k.first_seen, k.last_seen]
                    .into_iter()
                    .any(|t| t > MAX_TIME)
                || k.events.len() > 24
                || k.events.iter().any(|e| !e.valid(false))
                || k.evidence.as_ref().is_some_and(|e| !e.valid(true))
                || k.evidence.is_none() && !k.proofs.is_empty()
                || k.proofs
                    .iter()
                    .any(|(n, e)| n != &e.network || !e.valid(true))
                || k.checks.iter().any(|(n, c)| {
                    !supported(n)
                        || c.at > MAX_TIME
                        || c.range.encode_utf16().count() > 240
                        || c.range.chars().any(char::is_control)
                })
            {
                return None;
            }
        }
        Some(())
    }
}
#[test]
fn rejects_future_rights_duplicates_bad_history_and_truncated_writes() {
    let key = "f".repeat(64);
    for fields in [
        r#""Reserve":{}"#,
        r#""Proofs":null"#,
        r#""Events":[{}]"#,
        r#""Checks":{"solana":{"Complete":true}}"#,
        r#""Signed":true,"Signed":false"#,
    ] {
        let data = format!(r#"{{"Version":1,"Keys":{{"{key}":{{{fields}}}}}}}"#);
        assert!(super::validate_monitor(data.as_bytes()).is_err());
    }
    let data = format!(r#"{{"Version":1,"Keys":{{"{key}":{{}},"{key}":{{}}}}}}"#);
    assert!(super::restored_monitor(data.as_bytes()).is_err());
    let data = br#"{"Version":1,"Keys":{}}"#;
    for n in 0..data.len() {
        assert!(super::restored_monitor(&data[..n]).is_err());
    }
}
