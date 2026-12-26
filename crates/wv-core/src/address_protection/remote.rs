//! Only use with a pinned, independently provisioned transport. A transport
//! error, an ambiguous acknowledgement or a replay never reaches the sender.
use super::{
    ledger::{check_batch, hex_id, Allocation, Assignment, AttemptRegistry, Live, State},
    Batch, Purpose,
};
use crate::{Error, Result};
use serde_json::json;
use uuid::Uuid;

pub struct RemoteAttempts<F> {
    /// The caller checks the SSH host identity, exit status, timeouts and
    /// output limit, and holds the matching SFTP lease throughout the call.
    pub exchange: F,
    pub lease: Option<(String, String)>,
}
impl<F: Fn(&[u8]) -> Result<Vec<u8>>> RemoteAttempts<F> {
    // All reads that can create a spendable allocation bind a fresh request
    // nonce to the exact, already verified batch. The network cannot supply
    // a new destination or a different plan when resuming an existing move.
    fn query(
        &self,
        live: &Live,
        batch: &Batch,
        action: serde_json::Value,
    ) -> Result<serde_json::Value> {
        check_batch(batch, live)?;
        if live.revision == 0
            || self
                .lease
                .as_ref()
                .is_some_and(|(head, owner)| !hex_id(head) || !hex_id(owner))
        {
            return Err(Error::Authentication);
        }
        let nonce = Uuid::new_v4();
        let lease = self
            .lease
            .as_ref()
            .map(|(head, owner)| json!({"head":head,"owner":owner}));
        let body = json!({"version":2,"profile":live.profile,"generation":live.generation,
            "revision":live.revision,"batch":batch.id,"lease":lease,"nonce":nonce,"action":action});
        let bytes = (self.exchange)(&serde_json::to_vec(&body)?)?;
        if bytes.len() > 65536 {
            return Err(Error::Authentication);
        }
        let envelope: serde_json::Value = serde_json::from_slice(&bytes)?;
        let result = &envelope["result"];
        let expected = json!({"version":2,"profile":live.profile,"generation":live.generation,
            "revision":live.revision,"batch":batch.id,"commitment":batch.commitment()?,
            "nonce":nonce,"result":result});
        if bytes != serde_json::to_vec(&expected)? {
            return Err(Error::Authentication);
        }
        Ok(result.clone())
    }
    pub fn issue(
        &self,
        live: &Live,
        batch: &Batch,
        request: Uuid,
        plan: &str,
    ) -> Result<Allocation> {
        if request.is_nil() || !hex_id(plan) {
            return Err(Error::Authentication);
        }
        let data = self.query(
            live,
            batch,
            json!({"op":"issue","request":request,"plan":plan}),
        )?;
        let member: Uuid = serde_json::from_value(data["vault"].clone())?;
        let m = batch
            .members
            .iter()
            .find(|m| m.vault == member)
            .ok_or(Error::Authentication)?;
        if data
            != json!({"vault":m.vault,"key_revision":m.revision,"epoch":m.epoch,"wallet":batch.wallet,
            "mode":batch.mode,"address":m.address,"state":State::Issued,"request":request,"plan":plan,
            "purpose":batch.purpose,"network":batch.network})
        {
            return Err(Error::Authentication);
        }
        Allocation::from_registry(batch, request, member, plan, State::Issued)
    }
    /// Rebuild the assignment from a fresh registry response after a restart.
    /// Quote::bind subsequently checks its digest and original plan against
    /// the authenticated journey before the next step can be approved.
    pub fn resume_move(
        &self,
        live: &Live,
        batch: &Batch,
        request: Uuid,
        previous: &[String],
    ) -> Result<Allocation> {
        if request.is_nil()
            || previous.is_empty()
            || previous.len() >= 3
            || previous.iter().any(|id| !hex_id(id))
            || previous.windows(2).any(|s| s[0] == s[1])
            || batch.purpose != Purpose::Transfer
        {
            return Err(Error::Authentication);
        }
        let data = self.query(
            live,
            batch,
            json!({"op":"resume_move","request":request,"previous":previous}),
        )?;
        let member: Uuid = serde_json::from_value(data["assignment"]["member"].clone())?;
        let plan = data["plan"].as_str().ok_or(Error::Authentication)?;
        let slot = Allocation::from_registry(batch, request, member, plan, State::Confirmed)?;
        if data
            != json!({"assignment":slot.assignment(),"address":slot.address(),"previous":previous,
                    "plan":plan,"state":State::Confirmed})
        {
            return Err(Error::Authentication);
        }
        Ok(slot)
    }
    /// Report a previously verified outcome. A registry acknowledgement
    /// itself does not establish a blockchain confirmation.
    pub fn record(
        &self,
        live: &Live,
        batch: &Batch,
        request: Uuid,
        state: State,
        tx: Option<&str>,
    ) -> Result<()> {
        if request.is_nil()
            || !match state {
                State::Retired => tx.is_none(),
                State::NeedsReview | State::Confirmed => tx.is_some_and(hex_id),
                _ => false,
            }
        {
            return Err(Error::Authentication);
        }
        let data = self.query(
            live,
            batch,
            json!({"op":"record","request":request,"state":state,"tx":tx}),
        )?;
        if data != json!({"recorded":true,"request":request,"state":state,"tx":tx}) {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    fn submit(
        &self,
        live: &Live,
        a: &Assignment,
        tx: &str,
        sequence: Option<&str>,
        previous: &[String],
    ) -> Result<()> {
        if a.profile.is_nil()
            || a.generation.is_nil()
            || !hex_id(tx)
            || !hex_id(&a.commitment)
            || sequence.is_some_and(|s| !hex_id(s))
            || previous.iter().any(|id| !hex_id(id) || id == tx)
            || a.profile != live.profile
            || a.generation != live.generation
            || a.request.is_nil()
            || a.member.is_nil()
            || a.batch.is_nil()
            || live.revision == 0
            || previous.len() >= 3
        {
            return Err(Error::Authentication);
        }
        let nonce = Uuid::new_v4();
        let lease = self
            .lease
            .as_ref()
            .map(|(head, owner)| json!({"head":head,"owner":owner}));
        let body = json!({"version":2,"profile":live.profile,"generation":live.generation,
            "revision":live.revision,"batch":a.batch,"lease":lease,
            "action":{"op":"claim","assignment":a,"nonce":nonce,"tx":tx,"sequence":sequence,"previous":previous}});
        let reply = (self.exchange)(&serde_json::to_vec(&body)?)?;
        // v2 sends compact JSON from serde_json::Value. Compare the canonical
        // reply bytes so duplicated or unexpected fields are never accepted.
        let expected = json!({"version":2,"profile":live.profile,"generation":live.generation,
            "revision":live.revision,"batch":a.batch,"commitment":a.commitment,
            "result":{"assignment":a,"nonce":nonce,"tx":tx,"sequence":sequence,"previous":previous,"state":"Attempted"}});
        if reply.len() > 65536 || reply != serde_json::to_vec(&expected)? {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}
impl<F: Fn(&[u8]) -> Result<Vec<u8>>> AttemptRegistry for RemoteAttempts<F> {
    fn claim(&self, live: &Live, a: &Assignment, tx: &str) -> Result<()> {
        self.submit(live, a, tx, None, &[])
    }
    fn claim_step(
        &self,
        live: &Live,
        a: &Assignment,
        sequence: &str,
        previous: &[String],
        tx: &str,
    ) -> Result<()> {
        self.submit(live, a, tx, Some(sequence), previous)
    }
}
