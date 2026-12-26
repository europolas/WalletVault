//! Run only under an isolated offline verifier account. Input is a private pipe,
//! never a terminal, CLI argument, profile request or registry command.
use crate::{
    address_protection::{Batch, Challenge, CheckedBatch, Mode, Purpose},
    full_backup::RecoverySession,
    usb_return::{Session, MAX_FILE},
    Error, Result,
};
use ed25519_dalek::SigningKey;
use serde::Deserialize;
use std::{
    io::{BufRead, Read, Write},
    path::PathBuf,
    time::{SystemTime, UNIX_EPOCH},
};
use zeroize::Zeroizing;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Job {
    batch: Batch,
    challenge: Challenge,
    // These are provided locally by the verifier operator.
    file: PathBuf,
    expected_commitment: String,
    recovery_key: String,
    phone_key: Option<String>,
}

fn line(reader: &mut impl BufRead, limit: usize) -> Result<Zeroizing<String>> {
    let mut s = Zeroizing::new(String::new());
    reader.take((limit + 2) as u64).read_line(&mut s)?;
    if s.pop() != Some('\n') || s.is_empty() || s.len() > limit {
        return Err(Error::Authentication);
    }
    Ok(s)
}
fn secret(reader: &mut impl BufRead) -> Result<Zeroizing<[u8; 32]>> {
    let mut bytes = Zeroizing::new([0; 32]);
    hex::decode_to_slice(line(reader, 64)?.as_bytes(), bytes.as_mut())
        .map_err(|_| Error::Authentication)?;
    Ok(bytes)
}
fn clock() -> Result<u64> {
    Ok(SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| Error::Authentication)?
        .as_secs())
}
pub fn audit(reader: &mut impl BufRead, output: &mut impl Write) -> Result<()> {
    let job: Job = serde_json::from_str(&line(reader, MAX_FILE)?)?;
    let q = &job.challenge;
    if job.batch.commitment()? != job.expected_commitment
        || q.batch != job.expected_commitment
        || q.nonce.is_nil()
        || job.batch.purpose == Purpose::Audit
        || !job.file.is_absolute()
        || !job.file.symlink_metadata()?.is_file()
        || !clock()?.checked_sub(q.issued).is_some_and(|age| age < 600)
    {
        return Err(Error::Authentication);
    }
    let verifier = SigningKey::from_bytes(&*secret(reader)?);
    let pk = hex::encode(verifier.verifying_key().to_bytes());
    if pk != job.recovery_key || Some(&pk) == job.phone_key.as_ref() {
        return Err(Error::Authentication);
    }
    let password = line(reader, 4096)?;
    let checked = match (job.batch.mode, &job.phone_key) {
        (Mode::Standard, None) => {
            CheckedBatch::standard(&job.file, &password, &line(reader, 256)?, job.batch)?
        }
        (Mode::Maximum, Some(_)) => {
            let channel = secret(reader)?;
            let session = RecoverySession::start_registry_audit(
                &job.file,
                &password,
                job.batch,
                Some(q.clone()),
            )?;
            let inner = serde_json::to_string(session.packet())?;
            let usb = Session::new_authenticated(&inner, Some(channel.as_ref()))?;
            writeln!(output, "{}", usb.request().text()?)?;
            output.flush()?;
            session.finish(&usb.open(&line(reader, MAX_FILE)?)?)?
        }
        _ => return Err(Error::Authentication),
    };
    let phone = checked.phone_seal();
    if phone.map(|s| &s.key) != job.phone_key.as_ref() {
        return Err(Error::Authentication);
    }
    if let Some(seal) = phone {
        let bytes = hex::decode(&seal.key).map_err(|_| Error::Authentication)?;
        let key = ed25519_dalek::VerifyingKey::from_bytes(
            &bytes.try_into().map_err(|_| Error::Authentication)?,
        )
        .map_err(|_| Error::Authentication)?;
        let sig = hex::decode(&seal.signature).map_err(|_| Error::Authentication)?;
        let sig = ed25519_dalek::Signature::from_slice(&sig).map_err(|_| Error::Authentication)?;
        if key.is_weak() {
            return Err(Error::Authentication);
        }
        key.verify_strict(
            &crate::address_protection::ledger::phone_confirmation(q)?,
            &sig,
        )
        .map_err(|_| Error::Authentication)?;
    }
    let receipt = checked.attest(q, &verifier)?;
    receipt.verify(&verifier.verifying_key(), q, clock()?)?;
    writeln!(
        output,
        "{}",
        serde_json::json!({"op":"certify","receipt":receipt,"phone":phone})
    )?;
    Ok(())
}
#[cfg(all(test, unix, not(target_os = "android")))]
pub(crate) fn exchange(
    job: serde_json::Value,
    verifier: &SigningKey,
    password: &str,
    secret: &str,
    phone: Option<&dyn Fn(&str) -> String>,
) -> crate::address_protection::Receipt {
    use std::{io::BufReader, os::unix::net::UnixStream, time::Duration};
    let (a, b) = UnixStream::pair().unwrap();
    for stream in [&a, &b] {
        stream
            .set_read_timeout(Some(Duration::from_secs(60)))
            .unwrap();
        stream
            .set_write_timeout(Some(Duration::from_secs(60)))
            .unwrap();
    }
    let thread = std::thread::spawn(move || audit(&mut BufReader::new(&a), &mut &a));
    let mut input = BufReader::new(&b);
    let mut output = &b;
    writeln!(output, "{job}").unwrap();
    let seed = Zeroizing::new(hex::encode(verifier.as_bytes()));
    writeln!(output, "{}\n{password}\n{secret}", seed.as_str()).unwrap();
    if let Some(answer) = phone {
        let text = line(&mut input, MAX_FILE).unwrap();
        writeln!(output, "{}", answer(&text)).unwrap();
    }
    let reply = line(&mut input, MAX_FILE).unwrap();
    thread.join().unwrap().unwrap();
    let mut data: serde_json::Value = serde_json::from_str(&reply).unwrap();
    assert_eq!(data["op"], "certify");
    assert_eq!(data["phone"].is_object(), phone.is_some());
    serde_json::from_value(data["receipt"].take()).unwrap()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_secret_input_never_echoes_or_accepts_truncation() {
        assert!(secret(&mut &b"bad\n"[..]).is_err());
        assert!(line(&mut &b"partial"[..], 10).is_err());
        assert!(line(&mut &b"overflow\n"[..], 4).is_err());
        let mut out = Vec::new();
        assert!(audit(&mut &b"{}\n"[..], &mut out).is_err());
        assert!(out.is_empty());
    }
}
