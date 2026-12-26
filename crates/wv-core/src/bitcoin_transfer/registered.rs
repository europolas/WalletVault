//! Only a complete, current, independently registered batch may supply change.
//! Legacy callers never construct this proof. The desktop additionally checks
//! the live registry before the request and consumes its assignment before I/O.
use super::*;
use crate::{
    address_protection::{prepare::Preparation, Mode, Purpose},
    format::VaultFile,
    storage::Store,
};
use std::{path::Path, time::Instant};

pub(crate) struct Checked {
    destination: VaultFile,
    intent: RegisteredChange,
}
impl Checked {
    pub(crate) fn open(
        root: &Path,
        source: &VaultFile,
        plan: &TransferPlan,
        online: bool,
    ) -> Result<Option<Self>> {
        let TransferPlan::Bitcoin { transfer } = plan else {
            return Ok(None);
        };
        let Some(slot) = &transfer.registered_change else {
            return Ok(None);
        };
        let h = &source.header;
        if !online || h.vault_id == slot.member || h.metadata.records.len() != 1 {
            return Err(Error::Authentication);
        }
        transfer.validate(&h.metadata.records[0])?;
        let (mode, phone) = match h.version {
            crate::pc_only::FILE_VERSION => (Mode::Standard, None),
            crate::tpm_short::FILE_VERSION => (
                Mode::Maximum,
                Some(
                    crate::manual_channel::pairing_data(root, false)?.0["offline_strict_public"]
                        .as_str()
                        .ok_or(Error::Authentication)?
                        .to_owned(),
                ),
            ),
            _ => return Err(Error::Authentication),
        };
        let batch = Preparation {
            network: Network::Bitcoin,
            id: slot.batch,
            profile: h.credential_id.ok_or(Error::Authentication)?,
            wallet: h.wallet_id,
            generation: slot.generation,
            mode,
            phone,
            purpose: Purpose::Change,
            name: h.metadata.name.clone(),
            count: slot.count,
        }
        .completed(root)?;
        let files = Store::read_only(root).list()?;
        batch.matches_headers(files.iter().map(|f| &f.header))?;
        let destination = files
            .into_iter()
            .find(|f| f.header.vault_id == slot.member)
            .ok_or(Error::Authentication)?;
        if batch.commitment()? != slot.commitment
            || !batch
                .members
                .iter()
                .any(|m| m.vault == slot.member && m.address == slot.address)
            || destination.header.metadata.records[0].address != slot.address
        {
            return Err(Error::Authentication);
        }
        Ok(Some(Self {
            destination,
            intent: *slot.clone(),
        }))
    }

    pub(crate) fn check_standard(
        &self,
        key: &[u8; 32],
        token: &str,
        deadline: Instant,
    ) -> Result<()> {
        let inner = crate::pc_only::open_record(&self.destination, key)?;
        crate::crypto::with_inner_records_until(
            &self.destination,
            &inner,
            token,
            Some(deadline),
            |records| {
                if records.len() != 1 || records[0].address != self.intent.address {
                    return Err(Error::Authentication);
                }
                Ok(())
            },
        )?;
        Ok(())
    }
    pub(crate) fn sign(
        &self,
        plan: &TransferPlan,
        source: &SecretRecord,
    ) -> Result<SignedTransfer> {
        let TransferPlan::Bitcoin { transfer } = plan else {
            return Err(Error::Authentication);
        };
        if transfer.registered_change.as_deref() != Some(&self.intent) {
            return Err(Error::Authentication);
        }
        sign_outputs(transfer, source, &self.intent.address)
    }
}
