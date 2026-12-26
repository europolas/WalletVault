//! Independent verifier. Only a successfully decrypted matching archive can
//! construct CheckedBatch. Trust anchors are provisioned outside the archive.
use crate::{
    addresses::validate_address,
    crypto::with_inner_records_until,
    format::{digest, Network, OuterHeader, VaultFile, MAX_KEYS},
    full_backup::{RecoverySession, Snapshot},
    master::Master,
    Error, Result,
};
use ed25519_dalek::{Signature, Signer, SigningKey, VerifyingKey};
use serde::{Deserialize, Serialize};
use std::{collections::HashSet, path::Path, time::Instant};
use uuid::Uuid;
use zeroize::Zeroizing;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Mode {
    Standard,
    Maximum,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Purpose {
    Audit,
    Receive,
    Change,
    Transfer,
}
#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Member {
    pub vault: Uuid,
    pub revision: u64,
    pub epoch: u32,
    pub address: String,
}
impl Member {
    pub fn from_header(h: &OuterHeader, network: &Network) -> Result<Self> {
        h.validate()?;
        let [record] = h.metadata.records.as_slice() else {
            return Err(Error::Authentication);
        };
        if record.asset.network != *network || record.asset.contract.is_some() {
            return Err(Error::Authentication);
        }
        Ok(Self {
            vault: h.vault_id,
            revision: h.revision,
            epoch: h.factor_epoch,
            address: record.address.clone(),
        })
    }
}
#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Batch {
    pub version: u8,
    pub id: Uuid,
    pub profile: Uuid,
    pub wallet: Uuid,
    pub mode: Mode,
    pub phone: Option<String>,
    pub generation: Uuid,
    pub network: Network,
    pub purpose: Purpose,
    pub members: Vec<Member>,
}
fn hex32(text: &str) -> bool {
    text.len() == 64
        && text
            .bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
}
impl Batch {
    pub fn validate(&self) -> Result<()> {
        if self.version != 1
            || [self.id, self.profile, self.wallet, self.generation]
                .iter()
                .any(Uuid::is_nil)
            || self.members.is_empty()
            || (self.purpose == Purpose::Audit && self.members.len() != 1)
            || self.members.len() > MAX_KEYS
            || !matches!((&self.mode, &self.phone), (Mode::Standard, None))
                && !(self.mode == Mode::Maximum && self.phone.as_deref().is_some_and(hex32))
            || self.network != Network::Bitcoin
                && (!matches!(self.purpose, Purpose::Transfer | Purpose::Audit)
                    || !matches!(
                        self.network,
                        Network::Base | Network::Arbitrum | Network::Ethereum | Network::Tron
                    ))
        {
            return Err(Error::Authentication);
        }
        let mut ids = HashSet::new();
        let mut addresses = HashSet::new();
        for m in &self.members {
            validate_address(&self.network, &m.address)?;
            if m.vault.is_nil()
                || m.epoch == 0
                || m.revision == 0
                || !ids.insert(m.vault)
                || !addresses.insert(m.address.to_ascii_lowercase())
                || self.network == Network::Bitcoin
                    && (!m.address.starts_with("bc1q") || m.address.len() != 42)
            {
                return Err(Error::Authentication);
            }
        }
        Ok(())
    }
    pub fn commitment(&self) -> Result<String> {
        self.validate()?;
        Ok(digest(&serde_json::to_vec(&(
            "WalletVault/Reserve/1",
            self,
        ))?))
    }
    pub(crate) fn includes_header(&self, h: &OuterHeader) -> bool {
        self.members.iter().any(|m| {
            h.vault_id == m.vault
                || matches!(self.purpose, Purpose::Transfer | Purpose::Audit)
                    && h.metadata.records.iter().any(|r| r.address == m.address)
        })
    }
    pub(crate) fn matches_headers<'a>(
        &self,
        headers: impl Iterator<Item = &'a OuterHeader>,
    ) -> Result<()> {
        self.validate()?;
        let all: Vec<_> = headers.collect();
        for m in &self.members {
            let h = all
                .iter()
                .find(|h| h.vault_id == m.vault)
                .ok_or(Error::Authentication)?;
            if h.credential_id != Some(self.profile)
                || h.wallet_id != self.wallet
                || Member::from_header(h, &self.network)? != *m
            {
                return Err(Error::Authentication);
            }
            let mut seen = HashSet::new();
            for other in all.iter().filter(|other| {
                other.vault_id != m.vault
                    && other
                        .metadata
                        .records
                        .iter()
                        .any(|r| r.address.eq_ignore_ascii_case(&m.address))
            }) {
                let [r] = other.metadata.records.as_slice() else {
                    return Err(Error::Authentication);
                };
                if !matches!(self.purpose, Purpose::Transfer | Purpose::Audit)
                    || self.network == Network::Bitcoin
                    || other.wallet_id != self.wallet
                    || other.credential_id != Some(self.profile)
                    || other.version != h.version
                    || other.metadata.name != h.metadata.name
                    || r.address != m.address
                    || r.asset.network != self.network
                    || r.asset.contract.is_none()
                    || r.label != format!("Transfer asset {} {}", m.vault, r.asset.symbol)
                    || !seen.insert(r.asset.symbol.clone())
                {
                    return Err(Error::Authentication);
                }
                other.validate()?;
                let catalog: Vec<crate::format::Asset> = serde_json::from_str(include_str!(
                    "../../../../apps/windows/TokenAssets.json"
                ))?;
                if !catalog.contains(&r.asset) {
                    return Err(Error::Authentication);
                }
            }
        }
        Ok(())
    }
    pub(crate) fn check_snapshot(
        &self,
        snapshot: &Snapshot,
        master: &Master,
        deadline: Instant,
        mut open: impl FnMut(&VaultFile) -> Result<Zeroizing<Vec<u8>>>,
    ) -> Result<()> {
        if self.profile != master.id || self.profile != snapshot.credential.id {
            return Err(Error::Authentication);
        }
        self.matches_headers(snapshot.files.iter().map(|f| &f.header))?;
        for file in snapshot
            .files
            .iter()
            .filter(|f| self.includes_header(&f.header))
        {
            let inner = open(file)?;
            // This authenticates metadata and recomputes each address from the private key.
            with_inner_records_until(file, &inner, master.token(), Some(deadline), |_| Ok(()))?;
        }
        if Instant::now() >= deadline {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}

pub struct MaximumAudit {
    session: RecoverySession,
    isolated: tempfile::TempDir,
    archive: String,
    batch: Batch,
}
impl MaximumAudit {
    pub(crate) fn new(
        session: RecoverySession,
        isolated: tempfile::TempDir,
        archive: String,
        batch: Batch,
    ) -> Self {
        Self {
            session,
            isolated,
            archive,
            batch,
        }
    }
    pub fn remaining(&self) -> Result<std::time::Duration> {
        self.session.remaining()
    }
    pub fn packet(&self) -> &crate::full_backup::RecoveryPacket {
        &self.session.packet
    }
    pub fn finish(self, response: &str) -> Result<CheckedBatch> {
        let phone = self
            .session
            .audit_members(self.isolated.path(), response, &self.batch)?;
        Ok(CheckedBatch {
            batch: self.batch,
            archive: self.archive,
            phone,
        })
    }
}
pub struct CheckedBatch {
    phone: Option<PhoneSeal>,
    batch: Batch,
    archive: String,
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct PhoneSeal {
    pub key: String,
    pub signature: String,
}
impl CheckedBatch {
    pub(super) fn public_report(&self) -> Result<serde_json::Value> {
        Ok(
            serde_json::json!({"batch":self.batch,"commitment":self.batch.commitment()?,
        "archive":self.archive,"verified":self.batch.members.len(),
        "allocation_authorized":false,"profile_changed":false}),
        )
    }

    pub fn phone_seal(&self) -> Option<&PhoneSeal> {
        self.phone.as_ref()
    }
    pub fn standard(path: &Path, password: &str, code: &str, batch: Batch) -> Result<Self> {
        batch.validate()?;
        let code = Zeroizing::new(
            code.chars()
                .filter(|c| !matches!(c, '-' | ' '))
                .collect::<String>()
                .to_ascii_uppercase(),
        );
        let archive = crate::pc_only::audit_members(path, password, &code, &batch)?;
        Ok(Self {
            batch,
            archive,
            phone: None,
        })
    }
    pub fn attest(&self, challenge: &Challenge, verifier: &SigningKey) -> Result<Receipt> {
        if self.batch.commitment()? != challenge.batch || self.archive != challenge.archive {
            return Err(Error::Authentication);
        }
        Ok(Receipt {
            challenge: challenge.clone(),
            signature: hex::encode(verifier.sign(&challenge.bytes()?).to_bytes()),
        })
    }
}
#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Challenge {
    pub nonce: Uuid,
    pub batch: String,
    pub archive: String,
    pub issued: u64,
}
impl Challenge {
    pub fn new(batch: &Batch, archive: &[u8], now: u64) -> Result<Self> {
        if archive.is_empty() || archive.len() > crate::full_backup::MAX_FULL_ARCHIVE || now == 0 {
            return Err(Error::Authentication);
        }
        Ok(Self {
            nonce: Uuid::new_v4(),
            batch: batch.commitment()?,
            archive: digest(archive),
            issued: now,
        })
    }
    pub(crate) fn bytes(&self) -> Result<Vec<u8>> {
        if self.nonce.is_nil() || !hex32(&self.batch) || !hex32(&self.archive) || self.issued == 0 {
            return Err(Error::Authentication);
        }
        Ok(serde_json::to_vec(&(
            "WalletVault/ReserveRecovery/1",
            self,
        ))?)
    }
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Receipt {
    pub challenge: Challenge,
    pub signature: String,
}
impl Receipt {
    pub fn verify(&self, pinned: &VerifyingKey, expected: &Challenge, now: u64) -> Result<()> {
        if self.challenge != *expected
            || !now.checked_sub(expected.issued).is_some_and(|v| v < 600)
            || self.signature.len() != 128
        {
            return Err(Error::Authentication);
        }
        let signature = Signature::from_slice(
            &hex::decode(&self.signature).map_err(|_| Error::Authentication)?,
        )
        .map_err(|_| Error::Authentication)?;
        pinned
            .verify_strict(&expected.bytes()?, &signature)
            .map_err(|_| Error::Authentication)
    }
}

#[cfg(test)]
impl CheckedBatch {
    pub(super) fn fixture(batch: Batch, copy: &[u8]) -> Self {
        Self {
            batch,
            archive: digest(copy),
            phone: None,
        }
    }
}
