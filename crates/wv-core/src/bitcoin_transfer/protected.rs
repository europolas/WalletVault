use super::*;
use crate::{
    address_protection::{ledger::Allocation, Purpose},
    format::digest,
};
use ed25519_dalek::{Signature, VerifyingKey};
use uuid::Uuid;

pub struct ChangeReview {
    plan: Plan,
    assignment: Option<crate::address_protection::ledger::Assignment>,
    change: Option<String>,
    session: Uuid,
    issued: u64,
    expires: u64,
}
impl ChangeReview {
    pub fn intent(plan: &Plan, record: &PublicRecord) -> Result<String> {
        if plan.registered_change.is_some() {
            return Err(Error::Authentication);
        }
        plan.validate(record)?;
        Ok(digest(&serde_json::to_vec(&(
            "WalletVault/BtcIntent/1",
            record,
            plan,
        ))?))
    }
    pub fn new(
        plan: &Plan,
        record: &PublicRecord,
        allocated: Option<&Allocation>,
        session: Uuid,
        issued: u64,
        expires: u64,
    ) -> Result<Self> {
        let intent = Self::intent(plan, record)?;
        if session.is_nil()
            || issued == 0
            || !expires
                .checked_sub(issued)
                .is_some_and(|v| v > 0 && v <= 600)
        {
            return Err(Error::Authentication);
        }
        let change = match (plan.change_satoshis, allocated) {
            (0, None) => None,
            (n, Some(a)) if n > 0 && a.matches(&Network::Bitcoin, Purpose::Change, &intent) => {
                let script = address(a.address())?.script_pubkey();
                if !script.is_p2wpkh()
                    || script == address(&plan.to)?.script_pubkey()
                    || script == address(&plan.from)?.script_pubkey()
                {
                    return Err(Error::Authentication);
                }
                Some(a.address().to_owned())
            }
            _ => return Err(Error::Authentication),
        };
        Ok(Self {
            plan: plan.clone(),
            assignment: allocated.map(|a| a.assignment().clone()),
            change,
            session,
            issued,
            expires,
        })
    }
    /// Move only explicitly selected inputs. The entire remainder after
    /// fees goes to the reserved transfer destination, with no change.
    pub fn sweep(
        plan: &Plan,
        record: &PublicRecord,
        destination: &Allocation,
        session: Uuid,
        issued: u64,
        expires: u64,
    ) -> Result<Self> {
        let mut review = Self::new(plan, record, None, session, issued, expires)?;
        if plan.to != destination.address()
            || !destination.matches(
                &Network::Bitcoin,
                Purpose::Transfer,
                &Self::sweep_intent(plan, record)?,
            )
        {
            return Err(Error::Authentication);
        }
        review.assignment = Some(destination.assignment().clone());
        Ok(review)
    }

    /// The registry assigns the recipient after the input set and fee have
    /// been fixed. The final approval additionally commits to the recipient.
    pub fn sweep_intent(plan: &Plan, record: &PublicRecord) -> Result<String> {
        if plan.change_satoshis != 0
            || plan.from != record.address
            || record.asset.network != Network::Bitcoin
            || record.asset.contract.is_some()
        {
            return Err(Error::Authentication);
        }
        let total = plan.previous()?.iter().try_fold(0u64, |sum, out| {
            sum.checked_add(out.value.to_sat())
                .ok_or(Error::Authentication)
        })?;
        if plan.fee_satoshis == 0
            || plan.fee_satoshis > 5_000_000
            || plan.satoshis == 0
            || plan.satoshis.checked_add(plan.fee_satoshis) != Some(total)
        {
            return Err(Error::Authentication);
        }
        Ok(digest(&serde_json::to_vec(&(
            "WalletVault/BtcSweep/1",
            record,
            &plan.inputs,
            plan.satoshis,
            plan.fee_satoshis,
        ))?))
    }

    pub fn summary(&self, record: &PublicRecord) -> Result<Value> {
        let mut summary = self.plan.summary(record)?;
        summary["change_address"] = json!(self.change);
        if self.assignment.is_some() && self.change.is_none() {
            summary["purpose"] = json!("Transfer");
        }
        summary["source"] = json!(self.plan.from);
        summary["input_count"] = json!(self.plan.inputs.len());
        Ok(summary)
    }
    pub fn commitment(&self, record: &PublicRecord) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            "WalletVault/BtcChange/1",
            self.session,
            self.issued,
            self.expires,
            Self::intent(&self.plan, record)?,
            &self.assignment,
            self.summary(record)?,
        ))?)
    }
    /// Only after existing key-release controls have provided the record.
    /// No legacy transfer deserializer can choose an arbitrary change address.
    pub fn sign_approved(
        self,
        record: &SecretRecord,
        pinned: &VerifyingKey,
        approval: &Signature,
        now: u64,
    ) -> Result<SignedTransfer> {
        let public = PublicRecord::from(record);
        if pinned.is_weak() || !(self.issued..self.expires).contains(&now) {
            return Err(Error::Authentication);
        }
        pinned
            .verify_strict(&self.commitment(&public)?, approval)
            .map_err(|_| Error::Authentication)?;
        let signed = sign_outputs(
            &self.plan,
            record,
            self.change.as_deref().unwrap_or(&self.plan.from),
        )?;
        self.verify(&public, &signed, pinned, approval, now)?;
        Ok(signed)
    }
    /// Only reserved outputs use this path. A stale allocation or an
    /// ambiguous response leaves no permission to invoke the sender.
    pub fn submit_once<T>(
        &self,
        record: &PublicRecord,
        signed: &SignedTransfer,
        approval: (&VerifyingKey, &Signature),
        authority: &dyn crate::address_protection::ledger::AttemptRegistry,
        live: &crate::address_protection::ledger::Live,
        send: impl FnOnce(&SignedTransfer) -> Result<T>,
    ) -> Result<T> {
        let assigned = self.assignment.as_ref().ok_or(Error::Authentication)?;
        self.verify(record, signed, approval.0, approval.1, live.now)?;
        authority.claim(live, assigned, &signed.txid)?;
        send(signed)
    }
    pub fn verify(
        &self,
        record: &PublicRecord,
        signed: &SignedTransfer,
        pinned: &VerifyingKey,
        approval: &Signature,
        now: u64,
    ) -> Result<()> {
        if pinned.is_weak() || !(self.issued..self.expires).contains(&now) {
            return Err(Error::Authentication);
        }
        pinned
            .verify_strict(&self.commitment(record)?, approval)
            .map_err(|_| Error::Authentication)?;
        verify_outputs(
            &self.plan,
            signed,
            record,
            self.change.as_deref().unwrap_or(&self.plan.from),
        )
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use ed25519_dalek::{Signer, SigningKey};
    fn wallet() -> SecretRecord {
        let private = crate::phone::generate_private_key(&Network::Bitcoin).unwrap();
        SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "QA".into(),
            asset: crate::format::Asset {
                network: Network::Bitcoin,
                symbol: "BTC".into(),
                decimals: 8,
                contract: None,
            },
            address: crate::addresses::derive_address(&Network::Bitcoin, &private).unwrap(),
            private_key: private.to_string(),
        }
    }
    #[test]
    fn bitcoin_max_prices_all_verified_inputs_before_subtracting_fees() {
        let sender = wallet();
        let public = PublicRecord::from(&sender);

        let mut prev = Transaction {
            version: bitcoin::transaction::Version::TWO,
            lock_time: absolute::LockTime::ZERO,
            input: vec![TxIn::default()],
            output: vec![TxOut {
                value: Amount::from_sat(100_000),
                script_pubkey: address(&sender.address).unwrap().script_pubkey(),
            }],
        };
        let mut plan = Plan {
            from: sender.address.clone(),
            to: wallet().address.clone(),
            satoshis: 85_000,
            registered_change: None,
            change_satoshis: 0,
            fee_satoshis: 0,
            inputs: vec![Input {
                txid: prev.compute_txid().to_string(),
                previous_transaction: hex::encode(serialize(&prev)),
                vout: 0,
            }],
        };

        let own = address(&public.address).unwrap().script_pubkey();
        let dest_len = address(&plan.to).unwrap().script_pubkey().len();
        assert!(plan.fund(100_000, 1, false, dest_len, &own).unwrap());
        assert_eq!(plan.fee_satoshis, 142);
        let probe_fee = plan.fee_satoshis;
        prev.output[0].value = Amount::from_sat(70_000);
        plan.inputs.push(Input {
            txid: prev.compute_txid().to_string(),
            previous_transaction: hex::encode(serialize(&prev)),
            vout: 0,
        });
        let total = plan
            .previous()
            .unwrap()
            .iter()
            .map(|o| o.value.to_sat())
            .sum::<u64>();
        plan.satoshis = total - probe_fee;
        assert!(!plan.fund(total, 1, false, dest_len, &own).unwrap());
        assert!(plan.fund(total, 1, true, dest_len, &own).is_err());
        plan.satoshis = total;
        assert!(plan.fund(total, 1, true, dest_len, &own).unwrap());
        assert_eq!(
            (plan.satoshis, plan.fee_satoshis, plan.change_satoshis),
            (169_789, 211, 0)
        );
        plan.validate(&public).unwrap();
        let signed = super::super::sign(&plan, &sender).unwrap();
        super::super::verify(&plan, &signed, &public).unwrap();
        let mut exact = plan.clone();
        assert!(exact.fund(total, 1, false, dest_len, &own).unwrap());
        assert_eq!(plan, exact);
        plan.satoshis = 100;
        assert!(plan.fund(100, 1, true, dest_len, &own).is_err());
    }
    #[test]
    fn exact_change_and_final_bytes_or_no_change() {
        let sender = wallet();
        let public = PublicRecord::from(&sender);
        let change = wallet().address.clone();
        let prev = Transaction {
            version: bitcoin::transaction::Version::TWO,
            lock_time: absolute::LockTime::ZERO,
            input: vec![TxIn::default()],
            output: vec![TxOut {
                value: Amount::from_sat(100_000),
                script_pubkey: address(&sender.address).unwrap().script_pubkey(),
            }],
        };
        let mut plan = Plan {
            from: sender.address.clone(),
            to: wallet().address.clone(),
            satoshis: 80_000,
            registered_change: None,
            change_satoshis: 19_000,
            fee_satoshis: 1_000,
            inputs: vec![Input {
                txid: prev.compute_txid().to_string(),
                previous_transaction: hex::encode(serialize(&prev)),
                vout: 0,
            }],
        };
        let mut bound = plan.clone();
        bound.registered_change = Some(Box::new(RegisteredChange {
            address: change.clone(),
            generation: Uuid::new_v4(),
            batch: Uuid::new_v4(),
            member: Uuid::new_v4(),
            request: Uuid::new_v4(),
            count: 1,
            commitment: "a".repeat(64),
            intent: ChangeReview::intent(&plan, &public).unwrap(),
        }));
        bound.validate(&public).unwrap();
        assert!(super::sign(&bound, &sender).is_err());
        let signed = sign_outputs(&bound, &sender, &change).unwrap();
        super::verify(&bound, &signed, &public).unwrap();
        assert!(super::verify(&plan, &signed, &public).is_err());
        let mut altered = bound.clone();
        altered.change_satoshis -= 1;
        altered.fee_satoshis += 1;
        assert!(altered.validate(&public).is_err());
        altered = bound.clone();
        altered.registered_change.as_mut().unwrap().address = plan.to.clone();
        assert!(altered.validate(&public).is_err());
        let offline =
            crate::offline_transfer::Package::unsigned(TransferPlan::Bitcoin { transfer: bound });
        assert!(offline.inspect(&public).is_err());
        let key = SigningKey::from_bytes(&[3; 32]);
        let id = Uuid::new_v4();
        let allocation = Allocation::fixture(
            change.clone(),
            ChangeReview::intent(&plan, &public).unwrap(),
        );
        let build = |p: &Plan, a| ChangeReview::new(p, &public, a, id, 1, 601);
        assert!(build(&plan, None).is_err());
        let review = build(&plan, Some(&allocation)).unwrap();
        let approval = key.sign(&review.commitment(&public).unwrap());
        let other = Allocation::fixture(
            change.clone(),
            ChangeReview::intent(&plan, &public).unwrap(),
        );
        assert!(build(&plan, Some(&other))
            .unwrap()
            .sign_approved(&sender, &key.verifying_key(), &approval, 2)
            .is_err());
        assert!(build(&plan, Some(&allocation))
            .unwrap()
            .sign_approved(&sender, &key.verifying_key(), &approval, 601)
            .is_err());
        let signed = build(&plan, Some(&allocation))
            .unwrap()
            .sign_approved(&sender, &key.verifying_key(), &approval, 2)
            .unwrap();
        let check =
            |s: &SignedTransfer, at| review.verify(&public, s, &key.verifying_key(), &approval, at);
        check(&signed, 2).unwrap();
        assert!(check(&signed, 601).is_err());
        assert!(check(&sign(&plan, &sender).unwrap(), 2).is_err());
        assert!(verify(&plan, &signed, &public).is_err());
        let mut modified = signed.clone();
        let mut tx: Transaction = deserialize(&hex::decode(&signed.raw).unwrap()).unwrap();
        tx.output.push(tx.output[0].clone());
        modified.raw = hex::encode(serialize(&tx));
        modified.txid = tx.compute_txid().to_string();
        assert!(check(&modified, 2).is_err());
        let mut forged = plan.clone();
        forged.inputs[0].vout = 1;
        assert!(build(&forged, Some(&allocation)).is_err());
        plan.satoshis += 1;
        plan.fee_satoshis -= 1;
        assert!(build(&plan, Some(&allocation)).is_err());
        plan.satoshis += plan.change_satoshis;
        plan.change_satoshis = 0;
        assert!(build(&plan, Some(&allocation)).is_err());
        let no_change = build(&plan, None).unwrap();
        assert!(no_change.summary(&public).unwrap()["change_address"].is_null());
        let tx = sign(&plan, &sender).unwrap();
        let target = Allocation::transfer_fixture(
            plan.to.clone(),
            Network::Bitcoin,
            ChangeReview::sweep_intent(&plan, &public).unwrap(),
        );
        let sweep = |p: &Plan| ChangeReview::sweep(p, &public, &target, id, 1, 601);
        let move_review = sweep(&plan).unwrap();
        assert_eq!(move_review.summary(&public).unwrap()["purpose"], "Transfer");
        let consent = key.sign(&move_review.commitment(&public).unwrap());
        assert!(no_change
            .verify(&public, &tx, &key.verifying_key(), &consent, 2)
            .is_err());
        let moved = sweep(&plan)
            .unwrap()
            .sign_approved(&sender, &key.verifying_key(), &consent, 2)
            .unwrap();
        move_review
            .verify(&public, &moved, &key.verifying_key(), &consent, 2)
            .unwrap();
        let mut altered = plan.clone();
        altered.to = wallet().address.clone();
        assert!(sweep(&altered).is_err());
        altered = plan.clone();
        altered.fee_satoshis += 1;
        altered.satoshis -= 1;
        assert!(sweep(&altered).is_err());
        altered.change_satoshis = 1000;
        assert!(sweep(&altered).is_err());
        assert!(no_change
            .verify(&public, &tx, &key.verifying_key(), &approval, 4)
            .is_err());
        no_change
            .verify(
                &public,
                &tx,
                &key.verifying_key(),
                &key.sign(&no_change.commitment(&public).unwrap()),
                4,
            )
            .unwrap();
    }
}
