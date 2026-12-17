use crate::format::{digest, MAX_DOCUMENT};
use crate::storage::{atomic_create, bounded_read};
use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    io::{Read, Write},
    net::{TcpListener, TcpStream},
    path::Path,
    time::{Duration, Instant},
};
use uuid::Uuid;
use zeroize::Zeroizing;

const PATTERN: &str = "Noise_XX_25519_ChaChaPoly_SHA256";

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Challenge {
    pub protocol: String,
    pub session_id: Uuid,
    pub host: String,
    pub port: u16,
    pub desktop_public: String,
    pub operation: String,
}

impl Challenge {
    pub fn validate(&self) -> Result<()> {
        if self.protocol != "WalletVault/NoiseXX/v1"
            || self.host.is_empty()
            || self.host.len() > 253
            || self.port == 0
            || ![
                "pair",
                "seal",
                "verify",
                "export",
                "create_on_phone",
                "verify_on_phone",
                "sign_transfer",
            ]
            .contains(&self.operation.as_str())
            || hex::decode(&self.desktop_public).map_or(true, |b| b.len() != 32)
        {
            return Err(Error::Invalid("invalid session QR"));
        }
        Ok(())
    }
}

pub fn keypair() -> Result<snow::Keypair> {
    snow::Builder::new(
        PATTERN
            .parse()
            .map_err(|_| Error::Invalid("Noise pattern"))?,
    )
    .generate_keypair()
    .map_err(|_| Error::Authentication)
}

pub fn identity(root: &Path) -> Result<Zeroizing<Vec<u8>>> {
    let path = root.join("desktop.identity");
    if !crate::profile_fs::exists(&path) {
        let pair = keypair()?;
        let private = Zeroizing::new(pair.private);
        atomic_create(&path, &private)?;
    }
    let bytes = Zeroizing::new(bounded_read(&path, 32)?);
    if bytes.len() != 32 {
        return Err(Error::Invalid("invalid desktop identity"));
    }
    Ok(bytes)
}

fn write_frame(stream: &mut TcpStream, bytes: &[u8]) -> Result<()> {
    if bytes.len() > 65535 {
        return Err(Error::Invalid("Noise frame too large"));
    }
    stream.write_all(&(bytes.len() as u32).to_be_bytes())?;
    stream.write_all(bytes)?;
    Ok(())
}
fn read_frame(stream: &mut TcpStream) -> Result<Vec<u8>> {
    let mut length = [0; 4];
    stream.read_exact(&mut length)?;
    let n = u32::from_be_bytes(length) as usize;
    if n == 0 || n > 65535 {
        return Err(Error::Invalid("invalid Noise frame"));
    }
    let mut data = vec![0; n];
    stream.read_exact(&mut data)?;
    Ok(data)
}

pub struct Channel {
    stream: TcpStream,
    noise: snow::TransportState,
}
impl Channel {
    pub fn send(&mut self, value: &Value) -> Result<()> {
        let bytes = Zeroizing::new(serde_json::to_vec(value)?);
        if bytes.len() > MAX_DOCUMENT {
            return Err(Error::Invalid("session payload too large"));
        }
        let mut out = vec![0; 65535];
        let n = self
            .noise
            .write_message(&(bytes.len() as u32).to_be_bytes(), &mut out)
            .map_err(|_| Error::Authentication)?;
        write_frame(&mut self.stream, &out[..n])?;
        for chunk in bytes.chunks(60000) {
            let n = self
                .noise
                .write_message(chunk, &mut out)
                .map_err(|_| Error::Authentication)?;
            write_frame(&mut self.stream, &out[..n])?;
        }
        Ok(())
    }
    pub fn receive(&mut self) -> Result<Value> {
        let mut plain = Zeroizing::new(vec![0; 65535]);
        let first = read_frame(&mut self.stream)?;
        let n = self
            .noise
            .read_message(&first, &mut plain)
            .map_err(|_| Error::Authentication)?;
        if n != 4 {
            return Err(Error::Invalid("invalid session payload length"));
        }
        let total =
            u32::from_be_bytes(plain[..4].try_into().map_err(|_| Error::Authentication)?) as usize;
        if total == 0 || total > MAX_DOCUMENT {
            return Err(Error::Invalid("session payload too large"));
        }
        let mut bytes = Zeroizing::new(Vec::with_capacity(total));
        while bytes.len() < total {
            let frame = read_frame(&mut self.stream)?;
            let n = self
                .noise
                .read_message(&frame, &mut plain)
                .map_err(|_| Error::Authentication)?;
            if n == 0 || bytes.len() + n > total {
                return Err(Error::Invalid("invalid session chunk"));
            }
            bytes.extend_from_slice(&plain[..n]);
        }
        Ok(serde_json::from_slice(&bytes)?)
    }
}

pub struct Listener {
    listener: TcpListener,
    private: Zeroizing<Vec<u8>>,
    pub challenge: Challenge,
}
impl Listener {
    pub fn start(root: &Path, host: &str, operation: &str) -> Result<Self> {
        let private = identity(root)?;
        // Derive the static public key through the selected Noise implementation.
        let builder = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .local_private_key(&private);
        let probe = builder
            .build_responder()
            .map_err(|_| Error::Authentication)?;
        drop(probe);
        // X25519 public derivation is supplied by the same Noise resolver.
        let resolver = snow::resolvers::DefaultResolver;
        use snow::resolvers::CryptoResolver;
        let mut dh = resolver
            .resolve_dh(&snow::params::DHChoice::Curve25519)
            .ok_or(Error::Authentication)?;
        dh.set(&private);
        let public = hex::encode(dh.pubkey());
        let listener = TcpListener::bind(("0.0.0.0", 0))?;
        listener.set_nonblocking(true)?;
        let challenge = Challenge {
            protocol: "WalletVault/NoiseXX/v1".into(),
            session_id: Uuid::new_v4(),
            host: host.into(),
            port: listener.local_addr()?.port(),
            desktop_public: public,
            operation: operation.into(),
        };
        challenge.validate()?;
        Ok(Self {
            listener,
            private,
            challenge,
        })
    }
    pub fn accept(&self, expected_phone: Option<&str>) -> Result<(Channel, String, String)> {
        let start = Instant::now();
        let (mut stream, _) = loop {
            match self.listener.accept() {
                Ok(pair) => break pair,
                Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                    if start.elapsed() > Duration::from_secs(120) {
                        return Err(Error::Invalid("phone approval timed out"));
                    }
                    std::thread::sleep(Duration::from_millis(50));
                }
                Err(e) => return Err(e.into()),
            }
        };
        // Winsock inherits the listener's nonblocking mode on accepted sockets.
        stream.set_nonblocking(false)?;
        stream.set_read_timeout(Some(Duration::from_secs(90)))?;
        stream.set_write_timeout(Some(Duration::from_secs(30)))?;
        let prologue = serde_json::to_vec(&self.challenge)?;
        let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
            .local_private_key(&self.private)
            .prologue(&prologue)
            .build_responder()
            .map_err(|_| Error::Authentication)?;
        let mut out = vec![0; 65535];
        noise
            .read_message(&read_frame(&mut stream)?, &mut out)
            .map_err(|_| Error::Authentication)?;
        let n = noise
            .write_message(&[], &mut out)
            .map_err(|_| Error::Authentication)?;
        write_frame(&mut stream, &out[..n])?;
        noise
            .read_message(&read_frame(&mut stream)?, &mut out)
            .map_err(|_| Error::Authentication)?;
        let phone = hex::encode(noise.get_remote_static().ok_or(Error::Authentication)?);
        if expected_phone.is_some_and(|p| p != phone) {
            return Err(Error::Authentication);
        }
        let code = digest(noise.get_handshake_hash())[..20].to_string();
        Ok((
            Channel {
                stream,
                noise: noise
                    .into_transport_mode()
                    .map_err(|_| Error::Authentication)?,
            },
            phone,
            code,
        ))
    }
}

pub fn connect(challenge: &Challenge, private: &[u8]) -> Result<(Channel, String)> {
    use std::net::ToSocketAddrs;
    challenge.validate()?;
    let address = (challenge.host.as_str(), challenge.port)
        .to_socket_addrs()?
        .next()
        .ok_or(Error::Network)?;
    let mut stream = TcpStream::connect_timeout(&address, Duration::from_secs(10))?;
    stream.set_read_timeout(Some(Duration::from_secs(120)))?;
    stream.set_write_timeout(Some(Duration::from_secs(30)))?;
    let prologue = serde_json::to_vec(challenge)?;
    let mut noise = snow::Builder::new(PATTERN.parse().map_err(|_| Error::Authentication)?)
        .local_private_key(private)
        .prologue(&prologue)
        .build_initiator()
        .map_err(|_| Error::Authentication)?;
    let mut out = vec![0; 65535];
    let n = noise
        .write_message(&[], &mut out)
        .map_err(|_| Error::Authentication)?;
    write_frame(&mut stream, &out[..n])?;
    noise
        .read_message(&read_frame(&mut stream)?, &mut out)
        .map_err(|_| Error::Authentication)?;
    if hex::encode(noise.get_remote_static().ok_or(Error::Authentication)?)
        != challenge.desktop_public
    {
        return Err(Error::Authentication);
    }
    let n = noise
        .write_message(&[], &mut out)
        .map_err(|_| Error::Authentication)?;
    write_frame(&mut stream, &out[..n])?;
    let code = digest(noise.get_handshake_hash())[..20].to_string();
    Ok((
        Channel {
            stream,
            noise: noise
                .into_transport_mode()
                .map_err(|_| Error::Authentication)?,
        },
        code,
    ))
}
