//! EXPERIMENT ONLY: 12 Base32 symbols carry a 60-bit record factor.
//! Not used by any application, protocol, backup, or production file parser.
//! Demonstrates real decryption, AND the weaker offline-guessing boundary.
//! No real wallet keys, funds, file access, hardware authentication or network.
//! Models a phone private/public pair and a shared channel secret, not the full
//! PC identity/master-token/DPAPI architecture. It also omits the production
//! interactive Noise exchange's fresh-DH forward secrecy. Not a replacement.
use argon2::{Algorithm, Argon2, Params, Version};
use chacha20poly1305::{
    aead::{Aead, KeyInit, Payload},
    XChaCha20Poly1305, XNonce,
};
use hmac::{Hmac, Mac};
use rand::{rngs::OsRng, RngCore};
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::time::{Duration, Instant};
use wv_core::{crypto, Error, Result};
use zeroize::Zeroizing;

const ALPHABET: &[u8; 32] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
const MASK: u64 = (1 << 60) - 1;
const DOMAIN: &[u8] = b"WalletVault/EXPERIMENT-ONLY/short60/v0\0";
const PATTERN: &str = "Noise_Npsk0_25519_ChaChaPoly_SHA256";

fn random<const N: usize>() -> [u8; N] {
    let mut result = [0; N];
    OsRng.fill_bytes(&mut result);
    result
}
fn mac(key: &[u8; 32], data: &[u8]) -> Result<[u8; 32]> {
    let mut h = <Hmac<Sha256> as Mac>::new_from_slice(key).map_err(|_| Error::Authentication)?;
    h.update(DOMAIN);
    h.update(data);
    Ok(h.finalize().into_bytes().into())
}
fn derive(secret: &[u8], salt: &[u8; 16]) -> Result<Zeroizing<[u8; 32]>> {
    let parameters = Params::new(65_536, 3, 4, Some(32))
        .map_err(|_| Error::Invalid("experimental KDF parameters"))?;
    let mut memory = Zeroizing::new(vec![argon2::Block::default(); parameters.block_count()]);
    let mut output = Zeroizing::new([0; 32]);
    Argon2::new(Algorithm::Argon2id, Version::V0x13, parameters)
        .hash_password_into_with_memory(secret, salt, output.as_mut(), &mut *memory)
        .map_err(|_| Error::Authentication)?;
    Ok(output)
}
fn crypt(key: &[u8; 32], nonce: &[u8; 24], data: &[u8], open: bool) -> Result<Vec<u8>> {
    let cipher = XChaCha20Poly1305::new(key.into());
    let payload = Payload {
        msg: data,
        aad: DOMAIN,
    };
    if open {
        cipher.decrypt(XNonce::from_slice(nonce), payload)
    } else {
        cipher.encrypt(XNonce::from_slice(nonce), payload)
    }
    .map_err(|_| Error::Authentication)
}
fn encode(value: u64) -> Zeroizing<String> {
    let mut result = Zeroizing::new(String::with_capacity(12));
    for shift in (0..12).rev() {
        result.push(ALPHABET[((value >> (shift * 5)) & 31) as usize] as char);
    }
    result
}
fn decode(code: &str) -> Result<Zeroizing<u64>> {
    if code.len() != 12 {
        return Err(Error::Invalid("exactly twelve Base32 characters required"));
    }
    let mut result = Zeroizing::new(0_u64);
    for byte in code.bytes() {
        let digit = ALPHABET
            .iter()
            .position(|x| *x == byte)
            .ok_or(Error::Invalid("invalid Base32 character"))?;
        *result = (*result << 5) | digit as u64;
    }
    Ok(result)
}

#[derive(Serialize)]
struct Record {
    password_salt: [u8; 16],
    factor_salt: [u8; 16],
    inner_nonce: [u8; 24],
    outer_nonce: [u8; 24],
    body: Vec<u8>,
    capsule: Vec<u8>,
}
impl Record {
    fn create(password: &str, phone_public: &[u8], channel: &[u8; 32]) -> Result<Self> {
        let mut record = Self {
            password_salt: random(),
            factor_salt: random(),
            inner_nonce: random(),
            outer_nonce: random(),
            body: Vec::new(),
            capsule: Vec::new(),
        };
        // PC-generated record secret, NOT the phone's private root.
        // Its independent entropy is only 60 bits, regardless of KDF output size.
        let secret = Zeroizing::new((OsRng.next_u64() & MASK).to_be_bytes());
        let password_key = derive(password.as_bytes(), &record.password_salt)?;
        let inner = Zeroizing::new(crypt(
            &password_key,
            &record.inner_nonce,
            b"synthetic payload; NOT a wallet private key",
            false,
        )?);
        let factor = derive(secret.as_ref(), &record.factor_salt)?;
        record.body = crypt(&factor, &record.outer_nonce, &inner, false)?;
        // Creation needs only the paired public recipient; phone is absent.
        let mut sender = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .remote_public_key(phone_public)
            .psk(0, channel)
            .prologue(DOMAIN)
            .build_initiator()
            .map_err(|_| Error::Authentication)?;
        let mut capsule = [0; 128];
        let length = sender
            .write_message(secret.as_ref(), &mut capsule)
            .map_err(|_| Error::Authentication)?;
        record.capsule.extend_from_slice(&capsule[..length]);
        Ok(record)
    }
    fn hash(&self) -> Result<[u8; 32]> {
        Ok(Sha256::digest(serde_json::to_vec(self)?).into())
    }
    fn open(&self, secret: u64, password: &str) -> Result<Zeroizing<Vec<u8>>> {
        let secret_bytes = Zeroizing::new(secret.to_be_bytes());
        let factor = derive(secret_bytes.as_ref(), &self.factor_salt)?;
        let inner = Zeroizing::new(crypt(&factor, &self.outer_nonce, &self.body, true)?);
        let password_key = derive(password.as_bytes(), &self.password_salt)?;
        Ok(Zeroizing::new(crypt(
            &password_key,
            &self.inner_nonce,
            &inner,
            true,
        )?))
    }
}

#[derive(Serialize)]
struct Challenge {
    nonce: [u8; 32],
    record_hash: [u8; 32],
    action: String,
    recipient: String,
    amount: u64,
    fee: u64,
}
impl Challenge {
    fn new(record: &Record, recipient: &str) -> Result<Self> {
        Ok(Self {
            nonce: random(),
            record_hash: record.hash()?,
            action: "synthetic-payment".into(),
            recipient: recipient.into(),
            amount: 10,
            fee: 1,
        })
    }
    fn bytes(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(self)?)
    }
    fn tag(&self, channel: &[u8; 32]) -> Result<[u8; 32]> {
        let mut bytes = b"request\0".to_vec();
        bytes.extend(self.bytes()?);
        mac(channel, &bytes)
    }
    fn pad(&self, channel: &[u8; 32]) -> Result<Zeroizing<u64>> {
        let mut bytes = b"response-mask\0".to_vec();
        bytes.extend(self.bytes()?);
        let tag = Zeroizing::new(mac(channel, &bytes)?);
        Ok(Zeroizing::new(
            u64::from_be_bytes(tag[..8].try_into().map_err(|_| Error::Authentication)?) & MASK,
        ))
    }
}

struct Phone {
    protected_private: Vec<u8>,
    public: Vec<u8>,
    channel: Zeroizing<[u8; 32]>,
}
impl Phone {
    fn new(pin: &str) -> Result<Self> {
        let pair = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .generate_keypair()
            .map_err(|_| Error::Authentication)?;
        let private = Zeroizing::new(pair.private);
        let key: &[u8; 32] = private
            .as_slice()
            .try_into()
            .map_err(|_| Error::Authentication)?;
        Ok(Self {
            protected_private: crypto::wrap_factor(key, pin)?,
            public: pair.public,
            channel: crypto::random_key(),
        })
    }
    fn reply(
        &self,
        record: &Record,
        challenge: &Challenge,
        tag: &[u8],
        pin: &str,
    ) -> Result<Zeroizing<String>> {
        // No PIN/hardware bypass is being proposed. This example models only PIN wrapping;
        // real Android Keystore/lifecycle and trusted display are outside this experiment.
        let mut bytes = b"request\0".to_vec();
        bytes.extend(challenge.bytes()?);
        let mut h = <Hmac<Sha256> as Mac>::new_from_slice(self.channel.as_ref())
            .map_err(|_| Error::Authentication)?;
        h.update(DOMAIN);
        h.update(&bytes);
        h.verify_slice(tag).map_err(|_| Error::Authentication)?;
        if challenge.record_hash != record.hash()? {
            return Err(Error::Authentication);
        }
        let private = crypto::unwrap_factor(&self.protected_private, pin)?;
        let mut receiver = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .local_private_key(private.as_ref())
            .psk(0, self.channel.as_ref())
            .prologue(DOMAIN)
            .build_responder()
            .map_err(|_| Error::Authentication)?;
        let mut plain = Zeroizing::new([0; 128]);
        let length = receiver
            .read_message(&record.capsule, plain.as_mut())
            .map_err(|_| Error::Authentication)?;
        if length != 8 {
            return Err(Error::Authentication);
        }
        let secret = Zeroizing::new(u64::from_be_bytes(
            plain[..8].try_into().map_err(|_| Error::Authentication)?,
        ));
        if *secret > MASK {
            return Err(Error::Authentication);
        }
        Ok(encode(*secret ^ *challenge.pad(&self.channel)?))
    }
}
struct Session {
    started: Instant,
    ttl: Duration,
    used: bool,
}
impl Session {
    fn new() -> Self {
        Self {
            started: Instant::now(),
            ttl: Duration::from_secs(600),
            used: false,
        }
    }
    fn finish(
        &mut self,
        record: &Record,
        challenge: &Challenge,
        channel: &[u8; 32],
        code: &str,
        password: &str,
    ) -> Result<Zeroizing<Vec<u8>>> {
        if self.used
            || self.started.elapsed() >= self.ttl
            || record.hash()? != challenge.record_hash
        {
            return Err(Error::Authentication);
        }
        self.used = true; // Experiment: even a failed attempt consumes this session.
        let secret = Zeroizing::new(*decode(code)? ^ *challenge.pad(channel)?);
        let plaintext = record.open(*secret, password)?;
        if self.started.elapsed() >= self.ttl {
            return Err(Error::Authentication);
        }
        Ok(plaintext)
    }
}
fn main() -> Result<()> {
    let phone = Phone::new("12345678")?;
    let record = Record::create("synthetic-password", &phone.public, &phone.channel)?;
    let request = Challenge::new(&record, "synthetic-recipient")?;
    let code = phone.reply(&record, &request, &request.tag(&phone.channel)?, "12345678")?;
    let plain = Session::new().finish(
        &record,
        &request,
        &phone.channel,
        &code,
        "synthetic-password",
    )?;
    println!(
        "{}",
        serde_json::json!({"status":"experimental_only_not_integrated_or_audited", "code_characters":code.len(), "independent_factor_bits":60, "real_double_decryption":plain.as_slice()==b"synthetic payload; NOT a wallet private key", "funds_or_real_wallet_keys_used":false})
    );
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> Result<(Phone, Record, Challenge)> {
        let phone = Phone::new("12345678")?;
        let record = Record::create("PASSWORD", &phone.public, &phone.channel)?;
        let challenge = Challenge::new(&record, "Alice")?;
        Ok((phone, record, challenge))
    }
    #[test]
    fn twelve_characters_perform_real_decryption_and_session_is_consumed() -> Result<()> {
        let (phone, record, challenge) = fixture()?;
        let code = phone.reply(
            &record,
            &challenge,
            &challenge.tag(&phone.channel)?,
            "12345678",
        )?;
        assert_eq!(code.len(), 12);
        let mut session = Session::new();
        let plain = session.finish(&record, &challenge, &phone.channel, &code, "PASSWORD")?;
        assert_eq!(
            plain.as_slice(),
            b"synthetic payload; NOT a wallet private key"
        );
        assert!(session
            .finish(&record, &challenge, &phone.channel, &code, "PASSWORD")
            .is_err());
        Ok(())
    }
    #[test]
    fn pin_password_and_code_are_all_required() -> Result<()> {
        let (phone, record, challenge) = fixture()?;
        assert!(phone
            .reply(
                &record,
                &challenge,
                &challenge.tag(&phone.channel)?,
                "87654321"
            )
            .is_err());
        let code = phone.reply(
            &record,
            &challenge,
            &challenge.tag(&phone.channel)?,
            "12345678",
        )?;
        assert!(Session::new()
            .finish(&record, &challenge, &phone.channel, &code, "WRONG-PASSWORD")
            .is_err());
        let incorrect = encode(*decode(&code)? ^ 1);
        assert!(Session::new()
            .finish(&record, &challenge, &phone.channel, &incorrect, "PASSWORD")
            .is_err());
        Ok(())
    }
    #[test]
    fn reply_does_not_open_other_sessions_payments_or_records() -> Result<()> {
        let (phone, record, challenge) = fixture()?;
        let code = phone.reply(
            &record,
            &challenge,
            &challenge.tag(&phone.channel)?,
            "12345678",
        )?;
        let another_session = Challenge::new(&record, "Alice")?;
        assert!(Session::new()
            .finish(&record, &another_session, &phone.channel, &code, "PASSWORD")
            .is_err());
        let another_payment = Challenge {
            recipient: "Mallory".into(),
            ..challenge
        };
        assert!(Session::new()
            .finish(&record, &another_payment, &phone.channel, &code, "PASSWORD")
            .is_err());
        let another_record = Record::create("PASSWORD", &phone.public, &phone.channel)?;
        assert!(Session::new()
            .finish(
                &another_record,
                &another_payment,
                &phone.channel,
                &code,
                "PASSWORD"
            )
            .is_err());
        Ok(())
    }
    #[test]
    fn changed_request_capsule_and_expired_session_fail_closed() -> Result<()> {
        let (phone, mut record, mut challenge) = fixture()?;
        let tag = challenge.tag(&phone.channel)?;
        challenge.amount += 1;
        assert!(phone.reply(&record, &challenge, &tag, "12345678").is_err());
        let tag = challenge.tag(&phone.channel)?;
        let code = phone.reply(&record, &challenge, &tag, "12345678")?;
        let mut expired = Session::new();
        expired.ttl = Duration::ZERO;
        assert!(expired
            .finish(&record, &challenge, &phone.channel, &code, "PASSWORD")
            .is_err());
        record.capsule[40] ^= 1;
        challenge.record_hash = record.hash()?;
        assert!(phone
            .reply(
                &record,
                &challenge,
                &challenge.tag(&phone.channel)?,
                "12345678"
            )
            .is_err());
        Ok(())
    }
    #[test]
    fn boundary_values_use_exactly_sixty_bits_and_no_ambiguous_digits() -> Result<()> {
        for value in [0, 1, MASK - 1, MASK] {
            let code = encode(value);
            assert_eq!(code.len(), 12);
            assert_eq!(*decode(&code)?, value);
        }
        for bad in [
            "",
            "AAAAAAAAAAA",
            "AAAAAAAAAAAAA",
            "000000000000",
            "111111111111",
            "AAAAAAAAAAA8",
            "AAAAAAAAAAA9",
        ] {
            assert!(decode(bad).is_err());
        }
        Ok(())
    }
    #[test]
    fn negative_security_result_pc_pairing_secret_plus_reply_reveals_record_factor() -> Result<()> {
        let (phone, record, challenge) = fixture()?;
        let code = phone.reply(
            &record,
            &challenge,
            &challenge.tag(&phone.channel)?,
            "12345678",
        )?;
        // Demonstrates a LIMIT, not a security feature: the masked code carries a
        // stable 60-bit record secret. Learning it defeats future approval for that
        // ciphertext if the attacker also has the PC password. No claims of
        // everlasting or compromised-PC protection are made.
        let recovered = Zeroizing::new(*decode(&code)? ^ *challenge.pad(&phone.channel)?);
        assert!(record.open(*recovered, "PASSWORD").is_ok());
        Ok(())
    }
}
