//! Evidence attached to existing reads. A transfer event or account balance
//! alone never identifies the signer. Unsupported envelopes remain unknown.
use bitcoin::secp256k1::{
    ecdsa::{RecoverableSignature, RecoveryId},
    Message, Secp256k1,
};
use serde_json::Value;
use sha3::{Digest, Keccak256};

pub(super) fn bitcoin_inputs(tx: &Value, address: &str) -> (bool, bool, bool) {
    let mut spends = false;
    let mut visible = false;
    let mut complete = tx["vin"].as_array().is_some_and(|vin| !vin.is_empty());
    for input in tx["vin"].as_array().into_iter().flatten() {
        if input["is_coinbase"] == true {
            continue;
        }
        let previous = input["prevout"]["scriptpubkey_address"].as_str();
        complete &= previous.is_some();
        spends |= previous == Some(address);
        // Match the actual P2WPKH witness, even if a provider omitted prevout.
        if let Some(raw) = input["witness"][1].as_str().filter(|v| v.len() == 66) {
            if let Some(pk) = hex::decode(raw)
                .ok()
                .and_then(|v| bitcoin::CompressedPublicKey::from_slice(&v).ok())
            {
                visible |= bitcoin::Address::p2wpkh(&pk, bitcoin::KnownHrp::Mainnet).to_string()
                    == address;
            }
        }
    }
    (spends, visible, complete)
}

fn signer(digest: [u8; 32], sig: &[u8], parity: u8) -> Option<[u8; 20]> {
    if parity > 1 {
        return None;
    }
    let sig =
        RecoverableSignature::from_compact(sig, RecoveryId::from_i32(parity.into()).ok()?).ok()?;
    let key = Secp256k1::verification_only()
        .recover_ecdsa(&Message::from_digest(digest), &sig)
        .ok()?;
    Keccak256::digest(&key.serialize_uncompressed()[1..])[12..]
        .try_into()
        .ok()
}

pub(super) fn tron(tx: &Value, address: &str) -> Option<bool> {
    let owner = bs58::decode(address).with_check(None).into_vec().ok()?;
    if owner.len() != 21 || owner[0] != 0x41 {
        return None;
    }
    let raw = hex::decode(tx["raw_data_hex"].as_str()?).ok()?;
    let digest: [u8; 32] = sha2::Sha256::digest(raw).into();
    if hex::encode(digest) != tx["txID"].as_str()? {
        return None;
    }
    for value in tx["signature"].as_array()? {
        let data = hex::decode(value.as_str()?).ok()?;
        if data.len() == 65
            && signer(digest, &data[..64], data[64]).is_some_and(|s| s == owner[1..])
        {
            return Some(true);
        }
    }
    Some(false)
}

fn bytes(value: &Value) -> Option<Vec<u8>> {
    hex::decode(value.as_str()?.strip_prefix("0x")?).ok()
}
fn quantity(value: &Value) -> Option<Vec<u8>> {
    let s = value.as_str()?.strip_prefix("0x")?;
    if s.is_empty() || s.len() > 64 {
        return None;
    }
    let v = s.trim_start_matches('0');
    hex::decode(if v.len() % 2 == 1 {
        format!("0{v}")
    } else {
        v.to_owned()
    })
    .ok()
}
fn number(value: &Value) -> Option<u64> {
    u64::from_str_radix(value.as_str()?.strip_prefix("0x")?, 16).ok()
}

// Rebuild both envelopes. Bind the hash and chain ID before attributing an
// EOA signature. Unknown transaction types do not break ordinary history.
pub(super) fn evm(tx: &Value, address: &str, chain: u64) -> Option<bool> {
    if !tx["from"].as_str()?.eq_ignore_ascii_case(address) {
        return Some(false);
    }
    let kind = if tx["type"].is_null() {
        0
    } else {
        number(&tx["type"])?
    };
    let v = number(&tx["v"])?;
    let parity = match kind {
        0 if v >= 35 && (v - 35) / 2 == chain => (v - 35) % 2,
        1 | 2 if number(&tx["chainId"])? == chain && v <= 1 => v,
        _ => return None,
    };
    let r = quantity(&tx["r"])?;
    let s = quantity(&tx["s"])?;
    let mut sig = [0u8; 64];
    sig[32 - r.len()..32].copy_from_slice(&r);
    sig[64 - s.len()..].copy_from_slice(&s);
    let envelope = |signed: bool| -> Option<Vec<u8>> {
        let fields = match kind {
            0 => 6,
            1 => 8,
            _ => 9,
        };
        let mut stream = rlp::RlpStream::new_list(fields + if signed || kind == 0 { 3 } else { 0 });
        if kind != 0 {
            stream.append(&chain);
        }
        stream.append(&quantity(&tx["nonce"])?);
        if kind == 2 {
            stream
                .append(&quantity(&tx["maxPriorityFeePerGas"])?)
                .append(&quantity(&tx["maxFeePerGas"])?);
        } else {
            stream.append(&quantity(&tx["gasPrice"])?);
        }
        stream.append(&quantity(&tx["gas"])?);
        if tx["to"].is_null() {
            stream.append_empty_data();
        } else {
            stream.append(&bytes(&tx["to"])?);
        }
        stream
            .append(&quantity(&tx["value"])?)
            .append(&bytes(&tx["input"])?);
        if kind != 0 {
            let list = tx["accessList"].as_array()?;
            stream.begin_list(list.len());
            for item in list {
                let keys = item["storageKeys"].as_array()?;
                stream
                    .begin_list(2)
                    .append(&bytes(&item["address"])?)
                    .begin_list(keys.len());
                for key in keys {
                    stream.append(&bytes(key)?);
                }
            }
        }
        if signed {
            stream.append(&v).append(&r).append(&s);
        } else if kind == 0 {
            stream
                .append(&chain)
                .append_empty_data()
                .append_empty_data();
        }
        let mut out = vec![];
        if kind != 0 {
            out.push(kind as u8);
        }
        out.extend_from_slice(&stream.out());
        Some(out)
    };
    if Keccak256::digest(envelope(true)?)[..] != bytes(&tx["hash"])? {
        return None;
    }
    let id = signer(
        Keccak256::digest(envelope(false)?).into(),
        &sig,
        parity as u8,
    )?;
    Some(hex::encode(id).eq_ignore_ascii_case(address.strip_prefix("0x")?))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn witness_matches_only_its_address() {
        let key = bitcoin::secp256k1::PublicKey::from_secret_key(
            &Secp256k1::new(),
            &bitcoin::secp256k1::SecretKey::from_slice(&[4; 32]).unwrap(),
        );
        let addr = bitcoin::Address::p2wpkh(
            &bitcoin::CompressedPublicKey(key),
            bitcoin::KnownHrp::Mainnet,
        )
        .to_string();
        let mut tx = json!({"vin":[{"prevout":{"scriptpubkey_address":addr},"witness":["",key.to_string()]}]});
        assert_eq!(bitcoin_inputs(&tx, &addr), (true, true, true));
        assert_eq!(bitcoin_inputs(&tx, "other"), (false, false, true));
        tx["vin"][0]["witness"] = Value::Null;
        assert_eq!(bitcoin_inputs(&tx, &addr), (true, false, true));
        tx["vin"][0]["prevout"] = Value::Null;
        assert_eq!(bitcoin_inputs(&tx, &addr), (false, false, false));
    }
    #[test]
    fn tron_checks_actual_signer_and_payload() {
        let secp = Secp256k1::new();
        let key = bitcoin::secp256k1::SecretKey::from_slice(&[6; 32]).unwrap();
        let pk = key.public_key(&secp).serialize_uncompressed();
        let owner = bs58::encode([&[0x41][..], &Keccak256::digest(&pk[1..])[12..]].concat())
            .with_check()
            .into_string();
        let hash: [u8; 32] = sha2::Sha256::digest([7]).into();
        let (rec, sig) = secp
            .sign_ecdsa_recoverable(&Message::from_digest(hash), &key)
            .serialize_compact();
        let mut tx = json!({"txID":hex::encode(hash),"raw_data_hex":"07","signature":[hex::encode([&sig[..],&[rec.to_i32() as u8]].concat())]});
        assert_eq!(tron(&tx, &owner), Some(true));
        tx["signature"] = json!([]);
        assert_eq!(tron(&tx, &owner), Some(false));
        tx["raw_data_hex"] = json!("08");
        assert_eq!(tron(&tx, &owner), None);
    }
    #[test]
    fn verify_evm_envelopes_and_reject_wrong_chain_or_sender() {
        let secp = Secp256k1::new();
        let key = bitcoin::secp256k1::SecretKey::from_slice(&[21; 32]).unwrap();
        let pk = key.public_key(&secp).serialize_uncompressed();
        let owner = format!("0x{}", hex::encode(&Keccak256::digest(&pk[1..])[12..]));
        for (kind, chain) in [(0u8, 1u64), (1, 8453), (2, 42161)] {
            let mut prefix = rlp::RlpStream::new();
            if kind != 0 {
                prefix.append(&chain);
            }
            prefix.append(&0u8);
            if kind == 2 {
                prefix.append(&1u8);
            }
            prefix
                .append(&9u8)
                .append(&21000u64)
                .append(&vec![4u8; 20])
                .append(&2u8)
                .append_empty_data();
            if kind != 0 {
                prefix.begin_list(0);
            }
            let raw = prefix.out();
            let fields = match kind {
                0 => 6,
                1 => 8,
                _ => 9,
            };
            let make = |signature: Option<(u64, &[u8])>| {
                let mut stream = rlp::RlpStream::new_list(
                    fields
                        + if signature.is_some() || kind == 0 {
                            3
                        } else {
                            0
                        },
                );
                stream.append_raw(&raw, fields);
                if let Some((v, sig)) = signature {
                    stream.append(&v);
                    for part in sig.as_chunks::<32>().0 {
                        let start = part.iter().position(|v| *v != 0).unwrap();
                        stream.append(&&part[start..]);
                    }
                } else if kind == 0 {
                    stream
                        .append(&chain)
                        .append_empty_data()
                        .append_empty_data();
                }
                let mut bytes = if kind == 0 { vec![] } else { vec![kind] };
                bytes.extend_from_slice(&stream.out());
                Keccak256::digest(bytes)
            };
            let (rec, sig) = secp
                .sign_ecdsa_recoverable(&Message::from_digest(make(None).into()), &key)
                .serialize_compact();
            let v = rec.to_i32() as u64 + if kind == 0 { 35 + 2 * chain } else { 0 };
            let mut tx = json!({"hash":format!("0x{}",hex::encode(make(Some((v,&sig))))),
                "from":owner,"to":format!("0x{}",hex::encode([4u8;20])),"chainId":format!("0x{chain:x}"),
                "input":"0x","value":"0x2","gas":"0x5208","gasPrice":"0x9","nonce":"0x0",
                "maxPriorityFeePerGas":"0x1","maxFeePerGas":"0x9","accessList":[],
                "type":format!("0x{kind:x}"),"v":format!("0x{v:x}"),
                "r":format!("0x{}",hex::encode(&sig[..32])),"s":format!("0x{}",hex::encode(&sig[32..]))});
            assert_eq!(evm(&tx, &owner, chain), Some(true));
            assert_ne!(evm(&tx, &owner, chain + 1), Some(true));
            assert_ne!(evm(&tx, "0x00", chain), Some(true));
            tx["value"] = json!("0x0");
            assert_ne!(evm(&tx, &owner, chain), Some(true));
        }
    }
}
