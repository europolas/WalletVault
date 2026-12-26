//! An incomplete batch is never a certificate. Reconstruct progress from
//! records that made it to the store, including a lost creation response.
use super::{ledger::capacity, Batch, Member, Mode, Purpose};
use crate::{
    format::{Asset, Network},
    service::Request,
    storage::Store,
    Error, Result,
};
use serde::{Deserialize, Serialize};
use std::path::Path;
use uuid::Uuid;

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Preparation {
    #[serde(default = "legacy_bitcoin")]
    pub network: Network,
    pub id: Uuid,
    pub profile: Uuid,
    pub generation: Uuid,
    pub wallet: Uuid,
    pub name: String,
    pub purpose: Purpose,
    pub count: usize,
    pub mode: Mode,
    pub phone: Option<String>,
}
fn legacy_bitcoin() -> Network {
    Network::Bitcoin
}

// A desktop batch is a series of independent CreateOffline calls. Check the
// *remaining* batch against the current profile on every call under its lease.
// This advisory label never certifies a key or authorizes issuance.
pub(crate) fn preflight(
    root: &Path,
    label: &str,
    wallet: Uuid,
    name: &str,
    asset: &Asset,
    standard: bool,
    slots: usize,
) -> Result<()> {
    let Some(rest) = label.strip_prefix("Reserve ") else {
        return Ok(());
    };
    let mut fields = rest.split(' ');
    let purpose = match fields.next() {
        Some("Receive") => Purpose::Receive,
        Some("Change") => Purpose::Change,
        Some("Transfer") => Purpose::Transfer,
        _ => return Ok(()),
    };
    let Some(id) = fields.next().and_then(|v| Uuid::parse_str(v).ok()) else {
        return Ok(());
    };
    let invalid = || Error::Invalid("Invalid reserve batch or out-of-order key");
    let (position, total) = fields
        .next()
        .and_then(|v| v.strip_prefix('#'))
        .and_then(|s| s.split_once('/'))
        .ok_or_else(invalid)?;
    let position: usize = position.parse().map_err(|_| invalid())?;
    let count: usize = total.parse().map_err(|_| invalid())?;
    if !(1..=10).contains(&count) || !(1..=count).contains(&position) {
        return Err(invalid());
    }
    let public = if standard {
        "standard".to_string()
    } else {
        crate::manual_channel::pairing_data(root, false)?.0["offline_strict_public"]
            .as_str()
            .ok_or(Error::Authentication)?
            .to_owned()
    };
    let (snapshot, _) = crate::full_backup::snapshot(root, &public)?;
    snapshot.validate(&public)?;
    let prepared = Preparation {
        network: asset.network.clone(),
        id,
        profile: snapshot.credential.id,
        // No generation has been certified yet. Never export this descriptor.
        generation: id,
        wallet,
        name: name.to_owned(),
        purpose,
        count,
        mode: if standard {
            Mode::Standard
        } else {
            Mode::Maximum
        },
        phone: (!standard).then_some(public),
    };
    if prepared.label(position - 1) != label
        || prepared.asset()? != *asset
        || prepared.progress(root)?.len() != position - 1
    {
        return Err(invalid());
    }
    // Count the exact serialized payload without keeping a second plaintext copy.
    #[derive(Default)]
    struct Size(usize);
    impl std::io::Write for Size {
        fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
            self.0 = self.0.saturating_add(buf.len());
            Ok(buf.len())
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }
    let mut size = Size::default();
    serde_json::to_writer(&mut size, &snapshot)?;
    let profile = crate::profile_fs::ram_bytes(root).unwrap_or(size.0);
    // Base64 payload plus space for recovery capsules and the envelope.
    let archive = size
        .0
        .div_ceil(3)
        .saturating_mul(4)
        .saturating_add(1024 * 1024);
    if (count - position + 1) * slots
        > capacity(
            snapshot.files.len(),
            profile,
            archive,
            64 * 1024,
            128 * 1024,
        )?
    {
        return Err(Error::Invalid(
            "Insufficient profile or backup space for the remaining reserve keys",
        ));
    }
    Ok(())
}

impl Preparation {
    fn asset(&self) -> Result<Asset> {
        let (symbol, decimals) = match &self.network {
            Network::Bitcoin if self.purpose != Purpose::Audit => ("BTC", 8),
            Network::Ethereum | Network::Base | Network::Arbitrum
                if self.purpose == Purpose::Transfer =>
            {
                ("ETH", 18)
            }
            Network::Tron if self.purpose == Purpose::Transfer => ("TRX", 6),
            _ => return Err(Error::Authentication),
        };
        Ok(Asset {
            network: self.network.clone(),
            symbol: symbol.into(),
            decimals,
            contract: None,
        })
    }

    pub fn suggested(keys: usize, profile_bytes: usize, archive_bytes: usize) -> Result<usize> {
        // Reserve headroom for the encrypted TPM capsule and base64 wrapping.
        Ok(4.min(capacity(
            keys,
            profile_bytes,
            archive_bytes,
            64 * 1024,
            128 * 1024,
        )?))
    }
    fn label(&self, n: usize) -> String {
        format!(
            "Reserve {:?} {} #{}/{}",
            self.purpose,
            self.id,
            n + 1,
            self.count
        )
    }
    pub fn progress(&self, root: &Path) -> Result<Vec<Member>> {
        let asset = self.asset()?;
        if self.count == 0
            || self.count > crate::format::MAX_KEYS
            || self.purpose == Purpose::Audit
            || [self.id, self.profile, self.wallet, self.generation]
                .iter()
                .any(Uuid::is_nil)
        {
            return Err(Error::Authentication);
        }
        let standard = crate::pc_only::enabled(root);
        if standard != (self.mode == Mode::Standard) {
            return Err(Error::Authentication);
        }
        if standard {
            if self.phone.is_some() {
                return Err(Error::Authentication);
            }
        } else if !crate::tpm_profile::enabled(root)
            || self.phone.is_none()
            || crate::manual_channel::pairing_data(root, false)?.0["offline_strict_public"].as_str()
                != self.phone.as_deref()
        {
            return Err(Error::Authentication);
        }
        let files = Store::read_only(root).list()?;
        let prefix = format!("Reserve {:?} {} #", self.purpose, self.id);
        for f in &files {
            for record in &f.header.metadata.records {
                if let Some(suffix) = record.label.strip_prefix(&prefix) {
                    let index = suffix
                        .split_once('/')
                        .and_then(|(i, _)| i.parse::<usize>().ok())
                        .filter(|i| (1..=self.count).contains(i))
                        .ok_or(Error::Authentication)?;
                    if f.header.wallet_id != self.wallet || record.label != self.label(index - 1) {
                        return Err(Error::Authentication);
                    }
                }
            }
        }
        let mut members = vec![];
        for i in 0..self.count {
            let label = self.label(i);
            let mut matching = files.iter().map(|f| &f.header).filter(|h| {
                h.wallet_id == self.wallet && h.metadata.records.iter().any(|r| r.label == label)
            });
            if let Some(h) = matching.next() {
                if h.credential_id != Some(self.profile)
                    || matching.next().is_some()
                    || i != members.len()
                    || h.metadata.name != self.name
                    || h.version
                        != if standard {
                            crate::pc_only::FILE_VERSION
                        } else {
                            crate::tpm_short::FILE_VERSION
                        }
                {
                    return Err(Error::Authentication);
                }
                let member = Member::from_header(h, &self.network)?;
                if h.metadata.records[0].asset != asset {
                    return Err(Error::Authentication);
                }
                members.push(member);
            }
        }
        Ok(members)
    }
    /// Caller holds the profile writer lease and persists Preparation before
    /// requesting any step. A new approval is needed for every new key.
    pub fn next(
        &self,
        root: &Path,
        profile_bytes: usize,
        archive_bytes: usize,
        password: zeroize::Zeroizing<String>,
    ) -> Result<Request> {
        let made = self.progress(root)?.len();
        let keys = Store::read_only(root).list()?.len();
        if made >= self.count
            || self.count - made
                > capacity(keys, profile_bytes, archive_bytes, 64 * 1024, 128 * 1024)?
            || crate::master::Master::load(root, &password)?.id != self.profile
        {
            return Err(Error::Authentication);
        }
        Ok(Request::CreateOffline {
            transfer_tokens: false,
            root: root.into(),
            wallet_id: Some(self.wallet),
            name: self.name.clone(),
            label: self.label(made),
            password: password.to_string(),
            recovery_policy: "strict_pin".into(),
            restore_height: 0,
            asset: self.asset()?,
        })
    }
    pub fn completed(&self, root: &Path) -> Result<Batch> {
        let members = self.progress(root)?;
        if members.len() != self.count {
            return Err(Error::Authentication);
        }
        let batch = Batch {
            version: 1,
            id: self.id,
            profile: self.profile,
            wallet: self.wallet,
            generation: self.generation,
            mode: self.mode,
            phone: self.phone.clone(),
            purpose: self.purpose,
            network: self.network.clone(),
            members,
        };
        batch.validate()?;
        Ok(batch)
    }
}
