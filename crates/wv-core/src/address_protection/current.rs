//! Interactive check for an existing key. This endpoint deliberately cannot
//! certify a new reserve or nominate the authority that may allocate it.
use super::*;
use crate::{manual_channel, storage::Store};
use serde::Deserialize;
use serde_json::json;
use std::{
    path::Path,
    time::{Duration, Instant},
};
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};

#[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Code {
    code: String,
}
#[derive(Deserialize, Zeroize, zeroize::ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Answer {
    response: String,
    file_compared: bool,
}

/// A preview or a restored profile can ask for a rehearsal but cannot certify
/// a batch. Read members exclusively from this profile in creation order.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct AuditSelection {
    pub id: Uuid,
    pub purpose: Purpose,
    pub generation: Uuid,
    pub members: Vec<Uuid>,
    #[serde(default)]
    pub qr: bool,
}
impl AuditSelection {
    fn resolve(&self, root: &Path, name: &str, anchor: &Batch) -> Result<Batch> {
        if self.members.len() > 10 || !self.members.contains(&anchor.members[0].vault) {
            return Err(Error::Authentication);
        }
        let prepared = prepare::Preparation {
            network: anchor.network.clone(),
            id: self.id,
            profile: anchor.profile,
            generation: self.generation,
            wallet: anchor.wallet,
            name: name.to_string(),
            purpose: self.purpose,
            count: self.members.len(),
            mode: anchor.mode,
            phone: anchor.phone.clone(),
        };
        let batch = prepared.completed(root)?;
        if !batch
            .members
            .iter()
            .map(|m| m.vault)
            .eq(self.members.iter().copied())
        {
            return Err(Error::Authentication);
        }
        Ok(batch)
    }
}
pub(crate) fn audit_current(
    root: &Path,
    input: &Path,
    id: Uuid,
    reserve: Option<AuditSelection>,
    password: Zeroizing<String>,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let file = Store::read_only(root).get(id)?;
    let header = &file.header;
    let network = header
        .metadata
        .records
        .first()
        .ok_or(Error::Authentication)?
        .asset
        .network
        .clone();
    let member = Member::from_header(header, &network)?;
    let profile = header.credential_id.ok_or(Error::Authentication)?;
    if crate::master::Master::load(root, &password)?.id != profile {
        return Err(Error::Authentication);
    }
    let standard = crate::pc_only::enabled(root);
    let expected_version = if standard {
        crate::pc_only::FILE_VERSION
    } else {
        crate::tpm_short::FILE_VERSION
    };
    if header.version != expected_version || header.vault_id != id {
        return Err(Error::Authentication);
    }
    let mut batch = Batch {
        version: 1,
        id: Uuid::new_v4(),
        profile,
        wallet: header.wallet_id,
        generation: Uuid::new_v4(),
        network,
        mode: Mode::Standard,
        purpose: Purpose::Audit,
        phone: None,
        members: vec![member],
    };
    let scope = |batch: Batch| match &reserve {
        Some(choice) => choice.resolve(root, &header.metadata.name, &batch),
        None => Ok(batch),
    };
    let qr = reserve.as_ref().is_some_and(|choice| choice.qr);
    let checked = if standard {
        if qr {
            return Err(Error::Authentication);
        }
        let batch = scope(batch)?;
        let start = Instant::now();
        event(
            json!({"event":"secret_required","field":"pc_backup_recovery","purpose":"audit_backup","remaining_ms":600000}),
        );
        let reply: Code = serde_json::from_str(&read(Duration::from_secs(600))?)?;
        let checked = CheckedBatch::standard(input, &password, &reply.code, batch)?;
        if start.elapsed() >= Duration::from_secs(600) {
            return Err(Error::Authentication);
        }
        checked
    } else {
        let (pair, key) = manual_channel::pairing_data(root, false)?;
        batch.mode = Mode::Maximum;
        batch.phone = Some(
            pair["offline_strict_public"]
                .as_str()
                .ok_or(Error::Authentication)?
                .into(),
        );
        let audit =
            crate::full_backup::RecoverySession::start_audit(input, &password, scope(batch)?)?;
        if pair["desktop_public"] != audit.packet().header.issuer {
            return Err(Error::Authentication);
        }
        drop(password);
        let transport = crate::usb_return::Session::new_authenticated(
            &serde_json::to_string(audit.packet())?,
            Some(&key),
        )?;
        let report = transport.request();
        let frames = if qr { report.frames()? } else { Vec::new() };
        event(
            json!({"event":"manual_required","purpose":"audit_backup","file_comparison_required":true,
            "frames":frames,"qr_enrollment":qr,"desktop_public":audit.packet().desktop_public,"response_transport":"encrypted_usb_file",
            "request_file":report.text()?,"request_hash":report.hash()?,"remaining_ms":audit.remaining()?.as_millis(),"response_expected":true}),
        );
        let answer: Answer = serde_json::from_str(&read(audit.remaining()?)?)?;
        if !answer.file_compared {
            return Err(Error::Authentication);
        }
        audit.finish(&transport.open(&answer.response)?)?
    };
    if reserve.is_some() {
        return checked.public_report();
    }
    Ok(json!({"verified":1,"profile_changed":false,"allocation_authorized":false}))
}
