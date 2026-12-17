//! Lab broker for the OWNED simulator driver. Never a production CLI transport.
//! Compile with --features tpm-short-lab. Stdout is private parent/child IPC;
//! it carries synthetic test values and MUST NOT be logged verbatim by driver.
use serde_json::{json, Value};
use std::io::{self, BufRead, Write};
use uuid::Uuid;
use wv_core::{crypto::*, format::*, manual_channel, phone, tpm_short::*, Error, Result};
use zeroize::Zeroizing;

struct Broker {
    replies: io::Lines<io::BufReader<io::Stdin>>,
}
impl Broker {
    fn call(&mut self, request: Value) -> Result<Value> {
        let encoded = Zeroizing::new(serde_json::to_string(&request)?);
        writeln!(io::stdout().lock(), "{}", encoded.as_str())?;
        io::stdout().flush()?;
        let reply = Zeroizing::new(self.replies.next().ok_or(Error::Authentication)??);
        if reply.len() > 20_000 {
            return Err(Error::Authentication);
        }
        let value: Value = serde_json::from_str(&reply)?;
        if value["ok"] != true {
            return Err(Error::Authentication);
        }
        Ok(value)
    }
}
impl SealedKeyGate for Broker {
    fn seal(&mut self, key: &[u8; 32], auth: &[u8; 8]) -> Result<Vec<u8>> {
        let reply =
            self.call(json!({"operation":"seal","key":encode(key),"authorization":encode(auth)}))?;
        decode(reply["blob"].as_str().ok_or(Error::Authentication)?)
    }
    fn unseal(&mut self, blob: &[u8], auth: &[u8; 8]) -> Result<Zeroizing<[u8; 32]>> {
        let reply = self
            .call(json!({"operation":"unseal","blob":encode(blob),"authorization":encode(auth)}))?;
        let plain = Zeroizing::new(decode(reply["key"].as_str().ok_or(Error::Authentication)?)?);
        Ok(Zeroizing::new(
            plain
                .as_slice()
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
}
fn main() -> Result<()> {
    const PIN: &str = "72645183";
    const PASSWORD: &str = "Synthetic TPM proof password";
    let directory = tempfile::TempDir::new()?;
    let pair = manual_channel::PairSession::start_compact(directory.path())?;
    let (mut store, _enrollment) = manual_channel::phone_pair(
        &serde_json::to_string(&pair.challenge)?,
        PIN,
        phone::initialize(PIN)?,
    )?;
    let issuer = pair.challenge.desktop_public;
    let pc_private =
        wv_platform::unprotect_local(&std::fs::read(directory.path().join("manual.identity"))?)?;
    // Both actors are local synthetic fixtures; no user pairing is changed.
    store.manual_desktops.insert(issuer.clone(), true);
    let channel = Zeroizing::new(decode(&store.manual_channels[&issuer].0)?);
    let private_key = bs58::encode([9; 32]).into_string();
    let record = SecretRecord {
        id: Uuid::new_v4().to_string(),
        label: "Synthetic TPM signing proof".into(),
        address: wv_core::addresses::derive_address(&Network::Solana, &private_key)?,
        private_key,
        asset: Asset {
            network: Network::Solana,
            symbol: "SOL".into(),
            contract: None,
            decimals: 9,
        },
    };
    let header = OuterHeader {
        magic: "WalletVault".into(),
        version: VERSION,
        vault_id: Uuid::new_v4(),
        credential_id: None,
        wallet_id: Uuid::new_v4(),
        recovery_policy: "strict_pin".into(),
        revision: 1,
        factor_epoch: 1,
        nonce: String::new(),
        metadata: Metadata {
            name: "TPM lab".into(),
            records: vec![PublicRecord::from(&record)],
        },
        phone_only: false,
    };
    let inner = make_inner_for_header(&header, &[record], PASSWORD)?;
    let mut broker = Broker {
        replies: io::BufReader::new(io::stdin()).lines(),
    };
    let file = LabRecord::create(
        &mut broker,
        header,
        &inner,
        &issuer,
        &channel,
        provision(&store, PIN)?,
    )?;
    let plan = wv_core::transactions::TransferPlan::Solana {
        from: file.header.metadata.records[0].address.clone(),
        to: wv_core::addresses::derive_address(
            &Network::Solana,
            &bs58::encode([10; 32]).into_string(),
        )?,
        lamports: 1,
        fee_lamports: 5000,
        blockhash: bs58::encode([1; 32]).into_string(),
    };
    let session = compact::DesktopSession::start(
        &file,
        Action::SignSolanaFreshBlockhash { plan: plan.clone() },
        &channel,
        1,
        &pc_private,
    )?;
    let frame_count = session.request.frames()?.len();
    let session_bytes = session.request.bytes()?.len();
    if let Some(path) = std::env::var_os("WALLETVAULT_SYNTHETIC_TPM_FIXTURE") {
        // Lab-only synthetic fixture. Never enable private-fixture output in the product CLI.
        let private = Zeroizing::new(serde_json::to_vec(&json!({
            "store": store, "pin": PIN, "request": session.request.text()?,
            "frames": session.request.frames()?, "expected_recipient": plan_recipient(&plan),
        }))?);
        std::fs::write(path, private.as_slice())?;
    }
    let phone = compact::PhoneApproval::open_from_store(&session.request.text()?, &store, PIN)?;
    let (updated, code) = phone.approve(store)?;
    store = updated;
    if code.len() != 12 {
        return Err(Error::Authentication);
    }
    let inner = session.finish(&mut broker, &file, &code)?;
    let wrapper = VaultFile {
        header: file.header.clone(),
        ciphertext: String::new(),
    };
    let records = open_inner(&wrapper, &inner, PASSWORD)?;
    let signed = wv_core::transactions::sign(&plan, &records[0])?;
    wv_core::transactions::verify(&signed, &file.header.metadata.records[0])?;
    let fresh = compact::DesktopSession::start(&file, Action::Verify, &channel, 2, &pc_private)?;
    if fresh.finish(&mut broker, &file, &code).is_ok() {
        return Err(Error::Authentication);
    }
    let session = compact::DesktopSession::start(&file, Action::Verify, &channel, 3, &pc_private)?;
    let phone = compact::PhoneApproval::open_from_store(&session.request.text()?, &store, PIN)?;
    let (_store, new_code) = phone.approve(store)?;
    let mut wrong = Zeroizing::new(new_code.to_string());
    let replacement = if &wrong[0..1] == "A" { "B" } else { "A" };
    wrong.replace_range(0..1, replacement);
    if session.finish(&mut broker, &file, &wrong).is_ok() {
        return Err(Error::Authentication);
    }
    writeln!(
        io::stdout().lock(),
        "{}",
        json!({"operation":"complete","code_characters":12,
        "actual_tpm_sealed_key_roundtrip":true,"local_solana_signature_verified":true,
        "old_reply_rejected_by_tpm_on_new_request":true,"wrong_reply_rejected_by_tpm":true,
        "outbound_qr_frames":frame_count,"outbound_qr_binary_bytes":session_bytes,"phone_emulated":true,"funds_broadcast":false})
    )?;
    Ok(())
}
fn plan_recipient(plan: &wv_core::transactions::TransferPlan) -> &str {
    match plan {
        wv_core::transactions::TransferPlan::Solana { to, .. } => to,
        _ => unreachable!("The isolated proof generates only synthetic SOL"),
    }
}
