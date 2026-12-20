//! Private pipe to the pinned official wallet2 engine, in view-only RAM mode.
//! Native cache/output messages never become UI progress or plaintext profile files.
use super::*;
use std::{
    io::{BufRead, BufReader, Write},
    process::{Child, Command, Stdio},
};
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub(super) struct Cache {
    pub keys: String,
    #[serde(with = "stored_cache")]
    pub cache: Vec<u8>,
    pub password: String,
}
// The helper's pipe uses hex. A persisted hex string for the 479,100
// blocks between pinned checkpoints alone takes over 29 MiB. Keep every
// wallet2 byte, but use a tagged, denser representation inside DPAPI.
// Legacy profiles and restored archives migrate on the next successful save.
mod stored_cache {
    use super::*;
    use base64::{engine::general_purpose::STANDARD, Engine};
    use serde::{Deserializer, Serializer};

    pub fn serialize<S: Serializer>(
        bytes: &[u8],
        serializer: S,
    ) -> std::result::Result<S::Ok, S::Error> {
        let mut encoded = Zeroizing::new(String::from("b64:"));
        STANDARD.encode_string(bytes, &mut encoded);
        serializer.serialize_str(&encoded)
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(
        input: D,
    ) -> std::result::Result<Vec<u8>, D::Error> {
        let text = Zeroizing::new(String::deserialize(input)?);
        if let Some(encoded) = text.strip_prefix("b64:") {
            STANDARD.decode(encoded).map_err(serde::de::Error::custom)
        } else {
            hex::decode(text.as_bytes()).map_err(serde::de::Error::custom)
        }
    }
}
#[derive(Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct NativeOutput {
    txid: String,
    index: u64,
    global_index: u64,
    key: String,
    offset: String,
    mask: String,
    amount: u64,
    height: u64,
    unlock_time: u64,
    account: u32,
    subaddress: u32,
    coinbase: bool,
    ringct: bool,
}
#[derive(Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct Checkpoint {
    event: String,
    keys: String,
    cache: String,
    scan_height: u64,
    chain_height: u64,
    outputs: Vec<NativeOutput>,
    #[serde(default)]
    history: String,
}
#[derive(Deserialize)]
struct Header {
    event: Option<String>,
    ok: Option<bool>,
}
struct Running(Child);
impl Drop for Running {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}
fn bounded_line(reader: &mut impl BufRead) -> Result<Zeroizing<String>> {
    let mut bytes = Zeroizing::new(Vec::new());
    reader
        .take(64 * 1024 * 1024 + 1)
        .read_until(b'\n', &mut bytes)
        .map_err(|_| Error::Network)?;
    if bytes.len() > 64 * 1024 * 1024 || bytes.last() != Some(&b'\n') {
        return Err(Error::Invalid(
            "Official Monero engine response outside bounds",
        ));
    }
    let line = std::str::from_utf8(&bytes)
        .map_err(fail)?
        .trim_end_matches(['\n', '\r'])
        .to_owned();
    Ok(Zeroizing::new(line))
}
fn helper() -> Result<PathBuf> {
    #[cfg(any(debug_assertions, feature = "monero-regtest"))]
    if let Some(path) = std::env::var_os("WV_MONERO_HELPER") {
        return Ok(path.into());
    }
    let exe = std::env::current_exe()?;
    let parent = exe.parent().ok_or(Error::Network)?;
    let path = parent.join(if cfg!(windows) {
        "WalletVault-Monero.exe"
    } else {
        "WalletVault-Monero"
    });
    if !path.is_file() {
        return Err(Error::Invalid(
            "Official Monero engine is missing; extract the complete WalletVault package",
        ));
    }
    Ok(path)
}
fn put_varint(mut value: u64, bytes: &mut Vec<u8>) {
    while value >= 128 {
        bytes.push((value as u8 & 127) | 128);
        value >>= 7;
    }
    bytes.push(value as u8);
}
impl NativeOutput {
    fn signing_output(&self, w: &Watch) -> Result<(String, Watched)> {
        // Adapter serialization for the pinned signing SDK, not a second scanner.
        // Verify the derived public key against the wallet's primary spend point.
        let mut bytes = Zeroizing::new(Vec::new());
        let tx = hex::decode(&self.txid).map_err(fail)?;
        if tx.len() != 32 {
            return Err(Error::Authentication);
        }
        bytes.extend(tx);
        bytes.extend(self.index.to_le_bytes());
        bytes.extend(self.global_index.to_le_bytes());
        for text in [&self.key, &self.offset, &self.mask] {
            let b = Zeroizing::new(hex::decode(text).map_err(fail)?);
            if b.len() != 32 {
                return Err(Error::Authentication);
            }
            bytes.extend(&*b);
        }
        bytes.extend(self.amount.to_le_bytes());
        put_varint(self.unlock_time, &mut bytes);
        if self.account == 0 && self.subaddress == 0 {
            bytes.push(0);
        } else {
            bytes.push(1);
            bytes.extend(self.account.to_le_bytes());
            bytes.extend(self.subaddress.to_le_bytes());
        }
        bytes.extend([0, 0]); // No payment-id/arbitrary-data signing dependency.
        let serialized = encode(&bytes);
        let output = output(&serialized)?;
        let spend: curve25519_dalek::EdwardsPoint = address(&w.address)?.spend().into();
        let offset: curve25519_dalek::Scalar = output.key_offset().into();
        if Point::from(spend + &offset * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE)
            != output.key()
        {
            return Err(Error::Authentication);
        }
        Ok((
            output_id(&output),
            Watched {
                serialized,
                height: self.height,
                coinbase: self.coinbase,
                legacy: !self.ringct,
            },
        ))
    }
}
pub(super) fn scan(
    root: &Path,
    id: Uuid,
    r: &PublicRecord,
    p: &Provider,
    event: &mut impl FnMut(Value),
) -> Result<Value> {
    event(
        json!({"event":"monero_scan_progress","phase":"connecting","engine":"official-monero-wallet2"}),
    );
    let scan_started = std::time::Instant::now();
    probe(p)?;
    let probe_ms = scan_started.elapsed().as_millis();
    let mut checkpoint_ms = 0u128;
    let mut checkpoint_count = 0u64;
    let mut w = read_watch(root, id, r)?;
    pair(&w)?;
    let password = Zeroizing::new(
        w.official
            .as_ref()
            .map(|s| s.password.clone())
            .unwrap_or_else(|| hex::encode(*random_key())),
    );
    let path = helper()?;
    let mut command = Command::new(&path);
    command
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x08000000);
    }
    let helper_started = std::time::Instant::now();
    let mut process = Running(command.spawn()?);
    let mut input = process.0.stdin.take().ok_or(Error::Network)?;
    let mut output = BufReader::new(process.0.stdout.take().ok_or(Error::Network)?);
    let ready = bounded_line(&mut output)?;
    let ready: Value = serde_json::from_str(&ready)?;
    if ready["event"] != "ready"
        || ready["protocol"] != "walletvault_monero_official/1"
        || ready["upstream"] != "0.18.5.4"
        || ready["commit"] != "85f036ba7019cd36f08e8a38a27c37ea7b522618"
    {
        return Err(Error::Invalid("Official Monero engine version mismatch"));
    }
    let helper_start_ms = helper_started.elapsed().as_millis();
    let starting_height = w.next_height;
    let mut request = json!({"action":"scan","endpoint":p.endpoint,"address":w.address,"view":w.view,"password":password.as_str(),"restore_height":w.restore_height,"saved_height":if w.official.is_some(){w.next_height}else{0},"budget_ms":90000,"subaddresses":w.subaddresses,"images":w.images.iter().map(|(id,image)|json!({"id":id,"image":image})).collect::<Vec<_>>()});
    if let Some(cache) = &w.official {
        request["keys"] = json!(cache.keys);
        request["cache"] = Value::String(hex::encode(&cache.cache));
    }
    #[cfg(feature = "monero-regtest")]
    {
        request["regtest"] = json!(p.endpoint.starts_with("http://127.0.0.1:"));
    }
    let payload = Zeroizing::new(serde_json::to_string(&request)?);
    for key in ["view", "password", "keys", "cache"] {
        if let Some(Value::String(s)) = request.get_mut(key) {
            s.zeroize();
        }
    }
    drop(request);
    writeln!(input, "{}", payload.as_str())?;
    input.flush()?;
    drop(payload);
    loop {
        let line = bounded_line(&mut output)?;
        let header: Header = serde_json::from_str(&line)
            .map_err(|_| Error::Invalid("Invalid official Monero message header"))?;
        match header.event.as_deref() {
            Some("monero_scan_progress") => {
                let progress: Value = serde_json::from_str(&line)?;
                let phase = progress["phase"].as_str().ok_or(Error::Network)?;
                if !["connecting", "ready", "scanning", "saved", "reorg", "headers"].contains(&phase) {
                    return Err(Error::Authentication);
                }
                event(json!({
                    "event":"monero_scan_progress", "phase":phase,
                    "scan_height":progress["scan_height"].as_u64().ok_or(Error::Network)?,
                    "saved_height":progress["saved_height"].as_u64().ok_or(Error::Network)?,
                    "chain_height":progress["chain_height"].as_u64().ok_or(Error::Network)?,
                    "engine":"official-monero-wallet2"
                }));
            }
            Some("checkpoint") => {
                let mut checkpoint: Checkpoint = serde_json::from_str(&line)
                    .map_err(|_| Error::Invalid("Invalid official Monero checkpoint schema"))?;
                if checkpoint.outputs.len() > 50000
                    || checkpoint.scan_height > checkpoint.chain_height
                    || checkpoint.keys.is_empty() || checkpoint.cache.is_empty()
                    || !checkpoint.keys.len().is_multiple_of(2) || !checkpoint.cache.len().is_multiple_of(2)
                    || !checkpoint.keys.bytes().all(|b| b.is_ascii_hexdigit())
                    || checkpoint.keys.len() > 1024 * 1024
                    || checkpoint.cache.len() > MAX_WATCH * 2 {
                    return Err(Error::Invalid("Official Monero checkpoint outside bounds"));
                }
                let mut outputs = BTreeMap::new();
                for native in &checkpoint.outputs {
                    if native.height >= checkpoint.scan_height { return Err(Error::Authentication); }
                    let (key, value) = native.signing_output(&w)?;
                    if outputs.insert(key, value).is_some() { return Err(Error::Authentication); }
                }
                if checkpoint.history.len()>4*1024*1024{return Err(Error::Invalid("Official Monero history outside bounds"));}
                let history:Vec<Value>=serde_json::from_str(if checkpoint.history.is_empty(){"[]"}else{&checkpoint.history})?;
                if history.len()>50000 || history.iter().any(|v|v["txid"].as_str().is_none_or(|id|id.len()!=64||hex::decode(id).is_err())||v["height"].as_u64().is_none_or(|h|h>checkpoint.scan_height)||v["raw"].as_str().is_none_or(|a|a!="unknown"&&a.parse::<u64>().is_err())||![Some("Sent"),Some("Received")].contains(&v["direction"].as_str())||![Some("Confirmed"),Some("Pending"),Some("Failed")].contains(&v["state"].as_str())) {return Err(Error::Authentication);}
                w.history=std::mem::take(&mut checkpoint.history);
                w.outputs = outputs;
                w.images.retain(|key, _| w.outputs.contains_key(key));
                w.next_height = checkpoint.scan_height;
                w.anchor.clear();
                w.new_address = false;
                w.official = Some(Cache {keys: std::mem::take(&mut checkpoint.keys), cache: hex::decode(&checkpoint.cache).map_err(fail)?, password: password.to_string()});
                let save_started = std::time::Instant::now();
                write_protected(&watch_path(root, id), &w)?;
                checkpoint_ms += save_started.elapsed().as_millis();
                checkpoint_count += 1;
                writeln!(input, "saved")?;
                input.flush()?;
            }
            None if header.ok == Some(true) => {
                let result: Value = serde_json::from_str(&line)?;
                if result["scan_height"].as_u64() != Some(w.next_height)
                    || result["engine"] != "official-monero-wallet2" {
                    return Err(Error::Authentication);
                }
                let amount = result["raw"].as_str().ok_or(Error::Network)?.parse::<u64>().map_err(fail)?;
                let unlocked = result["unlocked_raw"].as_str().ok_or(Error::Network)?.parse::<u64>().map_err(fail)?;
                let chain = result["chain_height"].as_u64().ok_or(Error::Network)?;
                let cache_offset=result["cache_chain_offset"].as_u64().ok_or(Error::Network)?;
                if cache_offset>w.next_height{return Err(Error::Authentication);}
                if unlocked > amount || w.next_height > chain { return Err(Error::Authentication); }
                let missing = w.outputs.keys().filter(|key| !w.images.contains_key(*key)).count() as u64;
                let native_missing = result["missing_key_images"].as_u64().ok_or(Error::Network)?;
                let missing = missing.max(native_missing);
                let result = json!({
                    "record_id":r.id, "raw":amount.to_string(),
                    "amount":crate::balances::format_units(&amount.to_string(),12)?,
                    "symbol":"XMR", "unlocked_raw":unlocked.to_string(),
                    "scan_height":w.next_height,"chain_height":chain,
                    "scan_complete":w.next_height==chain,"missing_key_images":missing,
                    "balance_complete":w.next_height==chain&&missing==0,
                    "engine":"official-monero-wallet2", "cache_chain_offset":cache_offset,
                    "scan_phase":if w.next_height<w.restore_height {"headers"} else {"blocks"},
                    "checked_unix":now()?, "private_view_sent_to_rpc":false,
                    "scan_elapsed_ms":scan_started.elapsed().as_millis(),"probe_ms":probe_ms,
                    "helper_start_ms":helper_start_ms,"checkpoint_save_ms":checkpoint_ms,
                    "checkpoint_count":checkpoint_count,"blocks_scanned":w.next_height.saturating_sub(starting_height),
                    "engine_refresh_ms":result["refresh_ms"].as_u64(),
                    "engine_checkpoint_serialize_ms":result["checkpoint_serialize_ms"].as_u64(),
                    "engine_checkpoint_ack_ms":result["checkpoint_ack_ms"].as_u64(),
                    "engine_refresh_calls":result["refresh_calls"].as_u64(),
                    "engine_offset_derivations":result["offset_derivations"].as_u64(),
                    "balance_scope":"official wallet2 view-only local scan; configured daemon supplies chain and spent status"
                });
                drop(input);
                if !process.0.wait()?.success() {
                    return Err(Error::Invalid("Official Monero engine did not complete"));
                }
                return Ok(result);
            }
            _ => return Err(Error::Invalid("Official Monero scan failed; check the daemon and saved view state; completed checkpoints are preserved")),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> (Watch, NativeOutput) {
        let secret = crate::monero_keys::generate().unwrap();
        let record: crate::monero_keys::MoneroKeys = serde_json::from_str(&secret).unwrap();
        let address = crate::monero_keys::derive_address(&secret).unwrap();
        let spend: curve25519_dalek::EdwardsPoint =
            super::address(&address).unwrap().spend().into();
        let offset = curve25519_dalek::Scalar::ONE;
        let key = (spend + &offset * curve25519_dalek::constants::ED25519_BASEPOINT_TABLE)
            .compress()
            .to_bytes();
        let watch = Watch {
            address,
            view: record.view.clone(),
            restore_height: 0,
            next_height: 2,
            anchor: String::new(),
            new_address: false,
            outputs: BTreeMap::new(),
            images: BTreeMap::new(),
            subaddresses: vec![],
            official: None,
            history: String::new(),
        };
        let output = NativeOutput {
            txid: hex::encode([7u8; 32]),
            index: 2,
            global_index: 123,
            key: hex::encode(key),
            offset: hex::encode(offset.to_bytes()),
            mask: hex::encode(offset.to_bytes()),
            amount: 300,
            height: 1,
            unlock_time: 0,
            account: 0,
            subaddress: 0,
            coinbase: false,
            ringct: true,
        };
        (watch, output)
    }
    #[test]
    fn native_output_bridge_preserves_signing_data() {
        let (watch, native) = fixture();
        let (id, watched) = native.signing_output(&watch).unwrap();
        let decoded = super::output(&watched.serialized).unwrap();
        assert_eq!(id, format!("{}:2", hex::encode([7u8; 32])));
        assert_eq!(decoded.commitment().amount, 300);
        assert_eq!(decoded.index_on_blockchain(), 123);
        assert_eq!(
            decoded.key_offset(),
            Scalar::from(curve25519_dalek::Scalar::ONE)
        );
        assert!(!watched.legacy);
    }
    #[test]
    fn native_output_bridge_rejects_foreign_or_noncanonical_data() {
        let (watch, mut native) = fixture();
        native.offset = hex::encode(curve25519_dalek::Scalar::from(2u8).to_bytes());
        assert!(native.signing_output(&watch).is_err());
        native.offset = hex::encode([255u8; 32]);
        assert!(native.signing_output(&watch).is_err());
        let (_, mut native) = fixture();
        assert!(native.signing_output(&watch).is_err());
        native.mask = hex::encode([255u8; 32]);
        assert!(native.signing_output(&watch).is_err());
    }
    #[test]
    fn legacy_checkpoint_resumes_across_long_mainnet_gap_with_other_profile_data() {
        use crate::profile_fs as fs;
        let temp = tempfile::TempDir::new().unwrap();
        let root = temp.path().join("remote");
        let path = watch_path(&root, Uuid::new_v4());
        let (mut watch, _) = fixture();
        let anchor = 2_182_500;
        watch.next_height = 2_652_523;
        let mut bytes = vec![0x9d; (watch.next_height as usize - anchor) * 32];
        let mut old = serde_json::to_value(&watch).unwrap();
        old["official"] = json!({"keys":"ab", "password":"test", "cache":hex::encode(&bytes)});
        fs::activate(&root, fs::Snapshot::default()).unwrap();
        atomic_replace(&root.join("other"), &vec![0; 3328 * 1024]).unwrap();
        write_protected(&path, &old).unwrap();
        let mut resumed: Watch = read_protected(&path).unwrap();
        assert_eq!(resumed.next_height, watch.next_height);
        assert!(resumed.official.as_ref().unwrap().cache == bytes);
        resumed.next_height = 2_661_600;
        bytes.resize((resumed.next_height as usize - anchor) * 32, 0x31);
        old["official"]["cache"] = Value::String(hex::encode(&bytes));
        assert!(
            matches!(write_protected(&path, &old), Err(Error::Invalid(message)) if message.contains("SFTP working profile limit"))
        );
        drop(old);
        assert_eq!(
            read_protected::<Watch>(&path).unwrap().next_height,
            watch.next_height
        );
        resumed.official.as_mut().unwrap().cache = bytes.clone();
        write_protected(&path, &resumed).unwrap();
        assert!(fs::read(&path).unwrap().len() < 20 * 1024 * 1024);
        let saved = fs::snapshot();
        fs::clear();
        fs::activate(&root, saved).unwrap();
        let loaded: Watch = read_protected(&path).unwrap();
        fs::clear();
        assert_eq!(loaded.next_height, resumed.next_height);
        assert!(loaded.official.as_ref().unwrap().cache == bytes);
        assert!(!root.exists());
    }
    #[test]
    fn oversized_checkpoint_keeps_the_previous_readable_state() {
        let folder = tempfile::TempDir::new().unwrap();
        let path = folder.path().join("view.dpapi");
        write_protected(&path, &json!({"saved_height":42})).unwrap();
        let before = std::fs::read(&path).unwrap();
        assert!(write_protected(&path, &"x".repeat(MAX_WATCH + 1)).is_err());
        assert_eq!(std::fs::read(&path).unwrap(), before);
        assert_eq!(read_protected::<Value>(&path).unwrap()["saved_height"], 42);
    }
    #[test]
    fn private_checkpoint_never_accepts_unknown_fields() {
        assert!(serde_json::from_value::<Checkpoint>(json!({"event":"checkpoint","keys":"00","cache":"00","scan_height":1,"chain_height":2,"outputs":[],"spend":"forbidden"})).is_err());
    }
}
