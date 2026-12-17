//! Encrypted one-payment Monero exchange between separately protected PCs.
//!
//! This is separate from public payment JSON: output offsets/masks, witnesses,
//! key images and outgoing transaction randomness are confidential. Each peer
//! independently authenticates its own vault. The offline peer rescans raw
//! transaction witnesses with its OWN protected view key, then uses the existing
//! phone/password financial callback for key-image proofs and exact signing.
//! Neither a claimed output nor encryption by an online peer establishes ownership.
//! Block membership/hash checks are NOT a proof of mainnet inclusion or PoW.
use super::*;
use curve25519_dalek::traits::IsIdentity;
use monero_wallet::{
    block::Block, ed25519::CompressedPoint, ring_signatures::RingSignature, Scanner,
};
use subtle::ConstantTimeEq;

#[path = "monero_cross_pc/transport.rs"]
mod transport;
#[path = "monero_cross_pc/witness.rs"]
mod witness;
pub use transport::{Descriptor, Envelope};
use transport::{Kind, Role, Session};
use witness::{Claim, OutputBatch};

/// Deliberately bounded; larger wallets can exchange further sessions, selecting
/// already-proven outputs for each payment. No truncation of an oversized witness.
pub const MAX_OUTPUTS: usize = 64;
pub const MAX_PACKET: usize = 1_800_000;
const MAX_PLAIN: usize = 1_250_000;
/// All passphrases arrive through dedicated secret prompts, never this request.
#[derive(Serialize, Deserialize)]
#[serde(tag = "step", rename_all = "snake_case", deny_unknown_fields)]
pub enum Command {
    List,
    EligibleOutputs {
        endpoint: String,
    },
    InitializeView,
    Abort {
        session_id: Uuid,
    },
    RecoverSigned {
        endpoint: String,
        session_id: Uuid,
    },
    ReviewPayment {
        packet: Envelope,
    },
    Begin,
    Join {
        descriptor: Descriptor,
    },
    ExportOutputs {
        endpoint: String,
        session_id: Uuid,
        #[serde(default)]
        output_ids: Vec<String>,
    },
    Images {
        packet: Envelope,
    },
    ImportImages {
        endpoint: String,
        packet: Envelope,
    },
    Prepare {
        endpoint: String,
        session_id: Uuid,
        recipient: String,
        amount: String,
    },
    Sign {
        packet: Envelope,
    },
    ImportSigned {
        endpoint: String,
        packet: Envelope,
    },
    Last {
        session_id: Uuid,
    },
}

fn record(r: &PublicRecord) -> Result<()> {
    if r.asset.network != Network::Monero
        || r.asset.symbol != "XMR"
        || r.asset.decimals != 12
        || r.asset.contract.is_some()
    {
        return Err(Error::Authentication);
    }
    address(&r.address)?;
    Ok(())
}
fn image_proof(output: &WalletOutput, spend: &Scalar) -> Result<ImageProof> {
    // Monero wallet2 export_key_images: a one-member classic ring signature,
    // prefix_hash = key-image bytes. Preserve upstream's transcript exactly.
    let spend: Zeroizing<curve25519_dalek::Scalar> = Zeroizing::new((*spend).into());
    let offset: Zeroizing<curve25519_dalek::Scalar> = Zeroizing::new(output.key_offset().into());
    let secret = Zeroizing::new(*spend + *offset);
    if Point::from(&*secret * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE) != output.key()
    {
        return Err(Error::Authentication);
    }
    let hp = Point::biased_hash(output.key().compress().to_bytes());
    let hp: curve25519_dalek::EdwardsPoint = hp.into();
    let image = Point::from(*secret * hp).compress();
    let nonce = Zeroizing::new(curve25519_dalek::Scalar::random(&mut OsRng));
    let mut transcript = Vec::with_capacity(96);
    transcript.extend(image.to_bytes());
    transcript.extend(
        (&*nonce * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE)
            .compress()
            .to_bytes(),
    );
    transcript.extend((*nonce * hp).compress().to_bytes());
    let challenge = Scalar::hash(&transcript);
    let challenge: curve25519_dalek::Scalar = challenge.into();
    let response = Zeroizing::new(*nonce - challenge * *secret);
    let mut signature = Vec::with_capacity(64);
    signature.extend(challenge.to_bytes());
    signature.extend(response.to_bytes());
    let proof = ImageProof {
        output_id: output_id(output),
        key_image: hex::encode(image.to_bytes()),
        signature: hex::encode(signature),
    };
    Ok(proof)
}
#[derive(Clone, Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct ImageProof {
    output_id: String,
    key_image: String,
    signature: String,
}
impl ImageProof {
    fn verify(&self, output: &WalletOutput) -> Result<()> {
        if self.output_id != output_id(output) {
            return Err(Error::Authentication);
        }
        let image: [u8; 32] = hex::decode(&self.key_image)
            .map_err(fail)?
            .try_into()
            .map_err(fail)?;
        let image = CompressedPoint::from(image);
        let point = image.decompress().ok_or(Error::Authentication)?;
        let dalek: curve25519_dalek::EdwardsPoint = point.into();
        if !dalek.is_torsion_free() || dalek.is_identity() {
            return Err(Error::Authentication);
        }
        let bytes = hex::decode(&self.signature).map_err(fail)?;
        if bytes.len() != 64 {
            return Err(Error::Authentication);
        }
        let mut bytes = bytes.as_slice();
        let sig = RingSignature::read(1, &mut bytes).map_err(fail)?;
        if !bytes.is_empty() || !sig.verify(&image.to_bytes(), &[output.key().compress()], &image) {
            return Err(Error::Authentication);
        }
        Ok(())
    }
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct ImageReply {
    request_hash: String,
    proofs: Vec<ImageProof>,
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct PaymentRequest {
    images_hash: String,
    prepared: Prepared,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct SignedReply {
    request_hash: String,
    signed: SignedTransfer,
}

/// Start on the online PC. Exchange passphrase is a NEW, separate secret,
/// supplied to each PC through the dedicated secret prompt, never the descriptor.
pub fn begin(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    exchange_password: &str,
) -> Result<Descriptor> {
    record(r)?;
    transport::begin(root, id, r, exchange_password)
}
pub fn join(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    descriptor: &Descriptor,
    exchange_password: &str,
) -> Result<()> {
    record(r)?;
    transport::join(root, id, r, descriptor, exchange_password)
}
/// Recover the exact previously emitted ciphertext after a crash/file-copy failure.
/// Importing an already-consumed packet remains an error; it never signs again.
pub fn last_packet(root: &Path, id: Uuid, r: &PublicRecord, session_id: Uuid) -> Result<Envelope> {
    Session::load(root, id, r, session_id)?
        .last_packet
        .clone()
        .ok_or(Error::Invalid("No exchange packet has been created"))
}
pub fn list(root: &Path, id: Uuid, r: &PublicRecord) -> Result<Value> {
    record(r)?;
    let present = watch_available(root, id);
    let initialized = view_initialized(root, id, r);
    let (sessions, partial) = transport::list(root, id, r)
        .map_err(|_| Error::Invalid("Saved Monero exchange sessions could not be read"))?;
    Ok(
        json!({"view_initialized":initialized,"view_state":if initialized{"ready"}else if present{"repair_required"}else{"not_initialized"},"sessions":sessions,"session_registry_partial":partial,"max_packet_bytes":MAX_PACKET,"max_outputs":MAX_OUTPUTS}),
    )
}
pub fn view_initialized(root: &Path, id: Uuid, r: &PublicRecord) -> bool {
    read_watch(root, id, r).and_then(|w| pair(&w)).is_ok()
}
pub fn payment_summary(plan: &Plan, r: &PublicRecord) -> Result<Value> {
    let mut summary = plan.summary(r)?;
    summary["expires_unix"] = json!(plan.expires_unix);
    Ok(summary)
}
pub fn abort(root: &Path, id: Uuid, r: &PublicRecord, session_id: Uuid) -> Result<()> {
    transport::abort(root, id, r, session_id)
}
pub fn eligible_outputs(root: &Path, id: Uuid, r: &PublicRecord, p: &Provider) -> Result<Value> {
    probe(p)?;
    let status = scan(root, id, r, p)?;
    if status["scan_complete"] != true {
        return Ok(json!({"scan_complete":false,"outputs":[],"view_initialized":true}));
    }
    let watch = read_watch(root, id, r)?;
    let known = watch
        .images
        .iter()
        .filter(|(id, _)| watch.outputs.contains_key(*id))
        .collect::<Vec<_>>();
    let statuses = spent(
        p,
        &known
            .iter()
            .map(|(_, image)| (*image).clone())
            .collect::<Vec<_>>(),
    )?;
    let spent_ids = known
        .into_iter()
        .zip(statuses)
        .filter_map(|((id, _), status)| (status != 0).then_some(id))
        .collect::<std::collections::HashSet<_>>();
    let mut outputs = vec![];
    for (id, v) in &watch.outputs {
        let o = output(&v.serialized)?;
        if !spent_ids.contains(id) && !v.legacy && unlocked(v, &o, watch.next_height) {
            outputs.push(json!({"output_id":id,"amount":crate::balances::format_units(&o.commitment().amount.to_string(),12)?,"height":v.height,"key_image_known":watch.images.contains_key(id)}));
        }
    }
    Ok(
        json!({"scan_complete":true,"outputs":outputs,"view_initialized":true,"max_outputs":MAX_OUTPUTS}),
    )
}

pub fn export_outputs(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    session_id: Uuid,
    ids: &[String],
) -> Result<Envelope> {
    let mut session = Session::load(root, id, r, session_id)?;
    session.expect(Role::Online, 0)?;
    probe(p)?;
    let status = scan(root, id, r, p)?;
    if status["scan_complete"] != true {
        return Err(Error::Invalid(
            "Finish the local Monero view scan before exporting witnesses",
        ));
    }
    let watch = read_watch(root, id, r)?;
    let batch = OutputBatch::export(&watch, p, ids)?;
    session.outputs = batch.claims.clone();
    let packet = session.seal(Kind::Outputs, 0, &batch)?;
    session.request_hash = packet.hash()?;
    session.stage = 1;
    session.finish(root, &packet)?;
    Ok(packet)
}

/// Authenticated input, independently rescanned before requesting any spend key.
/// This work object owns no financial spend key and performs no networking.
pub struct ImagesWork {
    session: Session,
    outputs: Vec<WalletOutput>,
    approval: crate::monero_transfer::ExchangeApproval,
    reply: Option<ImageReply>,
}
impl ImagesWork {
    pub fn load(root: &Path, id: Uuid, r: &PublicRecord, packet: &Envelope) -> Result<Self> {
        let mut session = Session::load(root, id, r, packet.session_id)?;
        session.expect(Role::Offline, 0)?;
        let batch: OutputBatch = session.open(packet, Kind::Outputs, 0)?;
        let watch = read_watch(root, id, r)?;
        let outputs = batch.verify(&watch)?;
        session.outputs = batch.claims.clone();
        session.request_hash = packet.hash()?;
        // Never import a private view key or trust an online serialized offset.
        let approval = crate::monero_transfer::ExchangeApproval {
            session_id: session.descriptor.session_id,
            request_hash: session.request_hash.clone(),
            output_count: u32::try_from(outputs.len()).map_err(fail)?,
        };
        approval.validate(r)?;
        Ok(Self {
            session,
            outputs,
            approval,
            reply: None,
        })
    }
    pub fn approval(&self) -> crate::monero_transfer::ExchangeApproval {
        self.approval.clone()
    }
    /// Only call inside the phone/password-authorized Rust financial callback.
    /// No I/O, KDF, network or wait occurs with the financial scalar exposed.
    pub fn compute(&mut self, r: &SecretRecord) -> Result<()> {
        self.session.ensure_live()?;
        if self.reply.is_some() || r.address != self.session.descriptor.address {
            return Err(Error::Authentication);
        }
        let keys: crate::monero_keys::MoneroKeys = serde_json::from_str(&r.private_key)?;
        if crate::monero_keys::derive_address(&r.private_key)? != r.address {
            return Err(Error::Authentication);
        }
        let spend = scalar(&keys.spend)?;
        let proofs = self
            .outputs
            .iter()
            .map(|o| image_proof(o, &spend))
            .collect::<Result<Vec<_>>>()?;
        self.reply = Some(ImageReply {
            request_hash: self.session.request_hash.clone(),
            proofs,
        });
        Ok(())
    }
    pub fn finish(mut self, root: &Path) -> Result<Envelope> {
        let reply = self.reply.take().ok_or(Error::PhoneRequired)?;
        for (proof, owned) in reply.proofs.iter().zip(&self.outputs) {
            proof.verify(owned)?;
        }
        self.session.images = reply.proofs.clone();
        let packet = self.session.seal(Kind::Images, 0, &reply)?;
        self.session.images_hash = packet.hash()?;
        self.session.stage = 1;
        self.session.finish(root, &packet)?;
        Ok(packet)
    }
}

pub fn import_images(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    packet: &Envelope,
) -> Result<Value> {
    let mut session = Session::load(root, id, r, packet.session_id)?;
    session.expect(Role::Online, 1)?;
    let reply: ImageReply = session.open(packet, Kind::Images, 0)?;
    if reply.request_hash != session.request_hash || reply.proofs.len() != session.outputs.len() {
        return Err(Error::Authentication);
    }
    let mut watch = read_watch(root, id, r)?;
    let mut used = std::collections::HashSet::new();
    for (proof, claim) in reply.proofs.iter().zip(&session.outputs) {
        let owned = output(&claim.serialized)?;
        proof.verify(&owned)?;
        if !used.insert(proof.key_image.clone()) {
            return Err(Error::Authentication);
        }
        let current = watch.outputs.get(&claim.id).ok_or(Error::Authentication)?;
        if !claim.same_output(current)? {
            return Err(Error::Authentication);
        }
    }
    probe(p)?;
    witness::validate_claims_live(&session.outputs, p)?;
    // A complete validation pass precedes persistence of any images.
    for proof in &reply.proofs {
        watch
            .images
            .insert(proof.output_id.clone(), proof.key_image.clone());
    }
    write_protected(&watch_path(root, id), &watch)?;
    session.images = reply.proofs.clone();
    session.images_hash = packet.hash()?;
    session.stage = 2;
    session.save(root)?;
    Ok(
        json!({"imported":reply.proofs.len(),"independent_key_image_proofs_verified":true,"session_id":packet.session_id}),
    )
}

pub fn export_payment(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    session_id: Uuid,
    to: String,
    amount: &str,
) -> Result<(Envelope, Plan)> {
    let mut session = Session::load(root, id, r, session_id)?;
    session.expect(Role::Online, 2)?;
    witness::validate_claims_live(&session.outputs, p)?;
    let selected = session
        .outputs
        .iter()
        .map(|c| c.id.clone())
        .collect::<Vec<_>>();
    let plan = prepare_selected(root, id, r, p, to, amount, Some(&selected))?;
    let prepared: Prepared = read_protected(&prepared_path(root, plan.id))?;
    let watch = read_watch(root, id, r)?;
    let signing = Signing::from_prepared(id, r, &plan, &prepared, &watch)?;
    witness::validate_rings_live(&signing, p)?;
    let packet = session.seal(
        Kind::Payment,
        1,
        &PaymentRequest {
            images_hash: session.images_hash.clone(),
            prepared,
        },
    )?;
    session.request_hash = packet.hash()?;
    session.plan = Some(plan.clone());
    session.stage = 3;
    session.finish(root, &packet)?;
    Ok((packet, plan))
}

pub struct PaymentWork {
    session: Session,
    signing: Signing,
    signed: Option<SignedTransfer>,
}
impl PaymentWork {
    pub fn load(root: &Path, id: Uuid, r: &PublicRecord, packet: &Envelope) -> Result<Self> {
        let mut session = Session::load(root, id, r, packet.session_id)?;
        session.expect(Role::Offline, 1)?;
        let mut request: PaymentRequest = session.open(packet, Kind::Payment, 1)?;
        if request.images_hash != session.images_hash {
            return Err(Error::Authentication);
        }
        let mut watch = read_watch(root, id, r)?;
        watch.outputs.clear();
        watch.images.clear();
        for claim in &session.outputs {
            watch.outputs.insert(claim.id.clone(), claim.watched()?);
        }
        for proof in &session.images {
            watch
                .images
                .insert(proof.output_id.clone(), proof.key_image.clone());
        }
        // Vault UUID is machine-local and is deliberately re-bound after AEAD
        // authentication to THIS independently authenticated financial record.
        request.prepared.vault_id = id.to_string();
        if request
            .prepared
            .input_ids
            .iter()
            .any(|input| !watch.outputs.contains_key(input))
        {
            return Err(Error::Authentication);
        }
        let signing =
            Signing::from_prepared(id, r, &request.prepared.plan, &request.prepared, &watch)?;
        session.request_hash = packet.hash()?;
        session.plan = Some(signing.plan.clone());
        Ok(Self {
            session,
            signing,
            signed: None,
        })
    }
    pub fn plan(&self) -> Plan {
        self.signing.plan.clone()
    }
    pub fn sign(&mut self, r: &SecretRecord) -> Result<()> {
        self.session.ensure_live()?;
        if self.signed.is_some() {
            return Err(Error::Authentication);
        }
        let signed = self.signing.sign(r)?;
        self.signed = Some(signed);
        Ok(())
    }
    pub fn finish(mut self, root: &Path) -> Result<Envelope> {
        let signed = self.signed.take().ok_or(Error::PhoneRequired)?;
        self.signing.verify(&signed)?;
        let packet = self.session.seal(
            Kind::Signed,
            1,
            &SignedReply {
                request_hash: self.session.request_hash.clone(),
                signed,
            },
        )?;
        self.session.stage = 2;
        self.session.finish(root, &packet)?;
        Ok(packet)
    }
}

/// Validate the returned signature against the ORIGINAL protected online context.
/// No transaction bytes are rebuilt/re-signed. Actual publication is a separate
/// explicit BroadcastTransfer request, whose existing fresh-spent guard remains.
pub fn import_signed(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    packet: &Envelope,
) -> Result<SignedTransfer> {
    let mut session = Session::load(root, id, r, packet.session_id)?;
    session.expect(Role::Online, 3)?;
    let reply: SignedReply = session.open(packet, Kind::Signed, 1)?;
    if reply.request_hash != session.request_hash {
        return Err(Error::Authentication);
    }
    let plan = session.plan.as_ref().ok_or(Error::Authentication)?;
    let signing = Signing::load(root, id, r, plan)?;
    let tx = signing.verify(&reply.signed)?;
    validate_current_fee(p, &tx, plan.fee_atomic)?;
    probe(p)?;
    witness::validate_claims_live(&session.outputs, p)?;
    witness::validate_rings_live(&signing, p)?;
    if spent(p, &signing.rings.keys().cloned().collect::<Vec<_>>())?
        .iter()
        .any(|s| *s != 0)
    {
        return Err(Error::Invalid(
            "Monero input has already been spent or is pending",
        ));
    }
    session.stage = 4;
    session.finish(root, packet)?;
    Ok(reply.signed)
}
pub fn recover_signed(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    session_id: Uuid,
) -> Result<SignedTransfer> {
    let session = Session::load(root, id, r, session_id)?;
    session.expect(Role::Online, 4)?;
    let packet = session.last_packet.as_ref().ok_or(Error::Authentication)?;
    let reply: SignedReply = session.open(packet, Kind::Signed, 1)?;
    if reply.request_hash != session.request_hash {
        return Err(Error::Authentication);
    }
    let signing = Signing::load(
        root,
        id,
        r,
        session.plan.as_ref().ok_or(Error::Authentication)?,
    )?;
    let tx = signing.verify(&reply.signed)?;
    validate_current_fee(p, &tx, signing.plan.fee_atomic)?;
    probe(p)?;
    witness::validate_claims_live(&session.outputs, p)?;
    witness::validate_rings_live(&signing, p)?;
    if spent(p, &signing.rings.keys().cloned().collect::<Vec<_>>())?
        .iter()
        .any(|s| *s != 0)
    {
        return Err(Error::Invalid(
            "Monero input has already been spent or is pending",
        ));
    }
    Ok(reply.signed)
}
pub(super) fn validate_signing_live(signing: &Signing, p: &Provider) -> Result<()> {
    witness::validate_rings_live(signing, p)
}

#[cfg(test)]
#[path = "monero_cross_pc/tests.rs"]
mod tests;
