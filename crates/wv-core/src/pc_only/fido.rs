use crate::{crypto::decode, Error, Result};
use ring::{digest, signature};
use serde::{Deserialize, Serialize};
use serde_cbor::Value;
use subtle::ConstantTimeEq;

pub(super) const RP_ID: &str = "walletvault.dev";
const ORIGIN: &str = "https://walletvault.dev";
const FLAGS: u8 = 0x05; // user presence and user verification

#[derive(Clone, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Credential {
    pub id: String,
    public: Vec<u8>,
    counter: u32,
    #[serde(default)]
    last_assertion: Option<String>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Registration {
    pub id: String,
    pub authenticator_data: String,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Assertion {
    pub id: String,
    pub authenticator_data: String,
    pub signature: String,
    pub client_data: String,
}

fn auth_data(raw: &str) -> Result<(Vec<u8>, u32)> {
    if raw.len() > 8192 {
        return Err(Error::Authentication);
    }
    let bytes = decode(raw)?;
    if bytes.len() < 37
        || !bool::from(
            bytes[..32].ct_eq(digest::digest(&digest::SHA256, RP_ID.as_bytes()).as_ref()),
        )
        || bytes[32] & FLAGS != FLAGS
    {
        return Err(Error::Authentication);
    }
    let counter = u32::from_be_bytes(
        bytes[33..37]
            .try_into()
            .map_err(|_| Error::Authentication)?,
    );
    Ok((bytes, counter))
}

impl Credential {
    pub fn register(reply: Registration) -> Result<Self> {
        let (data, counter) = auth_data(&reply.authenticator_data)?;
        if data.len() < 56 || data[32] & 0x40 == 0 || data[32] & 0x80 != 0 {
            return Err(Error::Authentication);
        }
        let length = usize::from(u16::from_be_bytes([data[53], data[54]]));
        let end = 55 + length;
        if !(1..=1024).contains(&length) || data.get(55..end) != Some(decode(&reply.id)?.as_slice())
        {
            return Err(Error::Authentication);
        }
        let Value::Map(cose) =
            serde_cbor::from_slice(data.get(end..).ok_or(Error::Authentication)?)
                .map_err(|_| Error::Authentication)?
        else {
            return Err(Error::Authentication);
        };
        let field = |key| cose.get(&Value::Integer(key));
        if field(1) != Some(&Value::Integer(2))
            || field(3) != Some(&Value::Integer(-7))
            || field(-1) != Some(&Value::Integer(1))
        {
            return Err(Error::Authentication);
        }
        let coordinate = |key| match field(key) {
            Some(Value::Bytes(value)) if value.len() == 32 => Ok(value.as_slice()),
            _ => Err(Error::Authentication),
        };
        let public = [vec![4], coordinate(-2)?.to_vec(), coordinate(-3)?.to_vec()].concat();
        let credential = Self {
            id: reply.id,
            public,
            counter,
            last_assertion: None,
        };
        credential.validate()?;
        Ok(credential)
    }

    pub fn validate(&self) -> Result<()> {
        if self.id.len() > 1370
            || decode(&self.id)?.is_empty()
            || self.public.len() != 65
            || self.public[0] != 4
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }

    pub fn verify(&mut self, response: &Assertion, expected_challenge: &str) -> Result<()> {
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Client {
            #[serde(rename = "type")]
            kind: String,
            challenge: String,
            origin: String,
            #[serde(default)]
            cross_origin: bool,
        }

        if self.id != response.id
            || response.signature.len() > 120
            || response.client_data.len() > 4096
        {
            return Err(Error::Authentication);
        }
        let (data, counter) = auth_data(&response.authenticator_data)?;
        if data.len() != 37 || data[32] & 0xc0 != 0 || (self.counter > 0 && counter <= self.counter)
        {
            return Err(Error::Authentication);
        }
        let client_bytes = decode(&response.client_data)?;
        let client: Client = serde_json::from_slice(&client_bytes)?;
        if client.kind != "webauthn.get"
            || client.origin != ORIGIN
            || client.cross_origin
            || client.challenge != expected_challenge
        {
            return Err(Error::Authentication);
        }
        let client_hash = digest::digest(&digest::SHA256, &client_bytes);
        let signed_data = [data.as_slice(), client_hash.as_ref()].concat();
        let proof = crate::format::digest(
            &[signed_data.as_slice(), &decode(&response.signature)?].concat(),
        );
        if self.last_assertion.as_deref() == Some(&proof) {
            return Err(Error::Authentication);
        }
        signature::UnparsedPublicKey::new(&signature::ECDSA_P256_SHA256_ASN1, &self.public)
            .verify(&signed_data, &decode(&response.signature)?)
            .map_err(|_| Error::Authentication)?;
        self.counter = counter;
        self.last_assertion = Some(proof);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use ring::{
        rand::SystemRandom,
        signature::{EcdsaKeyPair, KeyPair, ECDSA_P256_SHA256_ASN1_SIGNING},
    };
    use std::collections::BTreeMap;

    #[test]
    fn register_and_require_verified_assertion_for_this_operation() {
        let rng = SystemRandom::new();
        let private = EcdsaKeyPair::generate_pkcs8(&ECDSA_P256_SHA256_ASN1_SIGNING, &rng).unwrap();
        let key = EcdsaKeyPair::from_pkcs8(&ECDSA_P256_SHA256_ASN1_SIGNING, private.as_ref(), &rng)
            .unwrap();
        let pubkey = key.public_key().as_ref();
        let auth = |flags, counter: u32| {
            [
                digest::digest(&digest::SHA256, RP_ID.as_bytes()).as_ref(),
                &[flags],
                &counter.to_be_bytes(),
            ]
            .concat()
        };
        let id = crate::crypto::encode(&[4, 5, 6]);
        let cose = Value::Map(BTreeMap::from([
            (Value::Integer(1), Value::Integer(2)),
            (Value::Integer(3), Value::Integer(-7)),
            (Value::Integer(-1), Value::Integer(1)),
            (Value::Integer(-2), Value::Bytes(pubkey[1..33].to_vec())),
            (Value::Integer(-3), Value::Bytes(pubkey[33..].to_vec())),
        ]));
        let packed = [
            auth(0x45, 0),
            vec![0; 16],
            vec![0, 3, 4, 5, 6],
            serde_cbor::to_vec(&cose).unwrap(),
        ]
        .concat();
        let mut credential = Credential::register(Registration {
            id: id.clone(),
            authenticator_data: crate::crypto::encode(&packed),
        })
        .unwrap();
        let assertion = |challenge: &str, flags, counter| {
            let client = serde_json::to_vec(
                &serde_json::json!({"origin":ORIGIN,"type":"webauthn.get","challenge":challenge}),
            )
            .unwrap();
            let ad = auth(flags, counter);
            let bytes = [
                ad.as_slice(),
                digest::digest(&digest::SHA256, &client).as_ref(),
            ]
            .concat();
            Assertion {
                id: id.clone(),
                authenticator_data: crate::crypto::encode(&ad),
                client_data: crate::crypto::encode(&client),
                signature: crate::crypto::encode(key.sign(&rng, &bytes).unwrap().as_ref()),
            }
        };
        assert!(credential
            .verify(&assertion("operation-a", 0x01, 1), "operation-a")
            .is_err());
        assert!(credential
            .verify(&assertion("operation-a", 0x05, 1), "operation-b")
            .is_err());
        let mut wrong_id = assertion("operation-a", 0x05, 1);
        wrong_id.id = crate::crypto::encode(&[0, 0, 0]);
        assert!(credential.verify(&wrong_id, "operation-a").is_err());
        let zero = assertion("operation-zero", 0x05, 0);
        credential.verify(&zero, "operation-zero").unwrap();
        assert!(credential.verify(&zero, "operation-zero").is_err());
        let reply = assertion("operation-a", 0x05, 1);
        credential.verify(&reply, "operation-a").unwrap();
        assert!(credential.verify(&reply, "operation-a").is_err());
    }
}
