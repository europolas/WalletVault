//! Two independent client caches and a separate, disposable coordination directory.
//! The directory models a trusted service for this test only. Ordinary files do
//! not provide rollback resistance or authenticate the machine hosting them.
#![cfg(feature = "tpm-short")]
use ed25519_dalek::{Signer, SigningKey, VerifyingKey};
use std::{
    fs,
    path::{Path, PathBuf},
    process::Command,
    time::{Duration, Instant},
};
use uuid::Uuid;
use wv_core::{
    address_protection::{
        ledger::{phone_confirmation, Anchor, Authority, Head, Live},
        Batch, Member, Mode, Purpose, Receipt,
    },
    crypto::random_key,
    format::{digest, Network},
    storage::{atomic_replace, bounded_read},
    Error, Result,
};

const ARCHIVE: &[u8] = b"disposable issuance test";
struct TestAnchor {
    service: PathBuf,
    client: Option<usize>,
    lose_reply: bool,
}
impl TestAnchor {
    fn latest(&self, profile: Uuid) -> Result<Option<Head>> {
        let path = self.service.join(profile.to_string());
        if !path.try_exists()? {
            return Ok(None);
        }
        let (revision, digest) = serde_json::from_slice(&bounded_read(&path, 1024)?)?;
        Ok(Some(Head { revision, digest }))
    }
}
impl Anchor for TestAnchor {
    fn head(&self, profile: Uuid) -> Result<Option<Head>> {
        let expected = self.latest(profile)?;
        if let Some(client) = self.client {
            // Both processes must read the same old head before either may commit.
            fs::write(self.service.join(format!("arrived-{client}")), [])?;
            let other = self.service.join(format!("arrived-{}", 1 - client));
            let started = Instant::now();
            while !other.try_exists()? {
                if started.elapsed() > Duration::from_secs(15) {
                    return Err(Error::Invalid("test peer absent"));
                }
                std::thread::sleep(Duration::from_millis(5));
            }
        }
        Ok(expected)
    }
    fn commit(
        &self,
        profile: Uuid,
        expected: Option<&Head>,
        next: &Head,
        live: &Live,
    ) -> Result<()> {
        let lock = fs::OpenOptions::new()
            .create(true)
            .truncate(false)
            .read(true)
            .write(true)
            .open(self.service.join("cas.lock"))?;
        fs2::FileExt::lock_exclusive(&lock)?;
        if live.revision != 1
            || live.profile != profile
            || self.latest(profile)?.as_ref() != expected
        {
            return Err(Error::Authentication);
        }
        atomic_replace(
            &self.service.join(profile.to_string()),
            &serde_json::to_vec(&(next.revision, &next.digest))?,
        )?;
        if self.lose_reply {
            return Err(Error::Invalid("simulated lost acknowledgement"));
        }
        Ok(())
    }
}
fn state(b: &Batch) -> Live {
    Live {
        profile: b.profile,
        generation: b.generation,
        revision: 1,
        mode: b.mode,
        phone: b.phone.clone(),
        now: 10,
    }
}
fn issue(dir: &Path, db: &TestAnchor, b: &Batch, request: Uuid) -> Result<String> {
    let read_key = |name: &str| -> Result<VerifyingKey> {
        let bytes = bounded_read(&db.service.join(name), 32)?;
        VerifyingKey::try_from(bytes.as_slice()).map_err(|_| Error::Authentication)
    };
    let authority = Authority {
        anchor: db,
        directory: dir,
        recovery_key: read_key("recovery")?,
        phone_key: if b.mode == Mode::Maximum {
            Some(read_key("phone")?)
        } else {
            None
        },
    };
    let allocated = authority.issue(&state(b), b, ARCHIVE, request, &digest(request.as_bytes()))?;
    Ok(allocated.address().to_owned())
}
fn prepare(root: &Path, mode: Mode) -> (TestAnchor, Batch) {
    let service = root.join("independent");
    fs::create_dir(&service).unwrap();
    let db = TestAnchor {
        service,
        client: None,
        lose_reply: false,
    };
    let members = (0..2)
        .map(|_| {
            let key = wv_core::phone::generate_private_key(&Network::Bitcoin).unwrap();
            Member {
                vault: Uuid::new_v4(),
                epoch: 1,
                revision: 1,
                address: wv_core::addresses::derive_address(&Network::Bitcoin, &key).unwrap(),
            }
        })
        .collect();
    let b = Batch {
        version: 1,
        id: Uuid::new_v4(),
        profile: Uuid::new_v4(),
        wallet: Uuid::new_v4(),
        generation: Uuid::new_v4(),
        network: Network::Bitcoin,
        mode,
        phone: (mode == Mode::Maximum).then(|| digest(b"test identity")),
        purpose: Purpose::Receive,
        members,
    };
    let recovery = SigningKey::from_bytes(&random_key());
    let phone = SigningKey::from_bytes(&random_key());
    fs::write(
        db.service.join("recovery"),
        recovery.verifying_key().as_bytes(),
    )
    .unwrap();
    fs::write(db.service.join("phone"), phone.verifying_key().as_bytes()).unwrap();
    let authority = Authority {
        anchor: &db,
        directory: root,
        recovery_key: recovery.verifying_key(),
        phone_key: (mode == Mode::Maximum).then(|| phone.verifying_key()),
    };
    let c = authority.stage(&state(&b), b.clone(), ARCHIVE).unwrap();
    // Model an external verifier and exercise the public wire format. The
    // separate reserve_audit tests cover actual archive decryption.
    let bytes = serde_json::to_vec(&("WalletVault/ReserveRecovery/1", &c)).unwrap();
    let receipt = Receipt {
        challenge: c.clone(),
        signature: hex::encode(recovery.sign(&bytes).to_bytes()),
    };
    let signature = (mode == Mode::Maximum).then(|| phone.sign(&phone_confirmation(&c).unwrap()));
    authority
        .certify(&state(&b), b.id, &receipt, signature.as_ref())
        .unwrap();
    (db, b)
}

#[test]
fn separate_processes_cannot_issue_the_same_address() {
    const WORKER: &str = "WV_AP_ISSUANCE_TEST_WORKER";
    if let Ok(index) = std::env::var(WORKER) {
        let dir = std::env::current_dir().unwrap();
        let db = TestAnchor {
            service: dir.join("../independent"),
            client: Some(index.parse().unwrap()),
            lose_reply: false,
        };
        let (batch, req): (Batch, Uuid) =
            serde_json::from_slice(&bounded_read(&dir.join("input"), 4096).unwrap()).unwrap();
        match issue(&dir, &db, &batch, req) {
            Ok(address) => fs::write(dir.join("issued"), address).unwrap(),
            Err(Error::Authentication) => (),
            _ => panic!("unexpected issuance result"),
        }
        return;
    }
    for mode in [Mode::Standard, Mode::Maximum] {
        let tmp = tempfile::tempdir().unwrap();
        let root = tmp.path();
        let (db, b) = prepare(root, mode);
        let mut clients = vec![];
        for i in 0..2 {
            let req = Uuid::new_v4();
            let dir = root.join(i.to_string());
            fs::create_dir(&dir).unwrap();
            let cache = b.profile.to_string();
            fs::copy(root.join(&cache), dir.join(cache)).unwrap();
            fs::write(dir.join("input"), serde_json::to_vec(&(&b, req)).unwrap()).unwrap();
            let child = Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    "separate_processes_cannot_issue_the_same_address",
                ])
                .env(WORKER, i.to_string())
                .current_dir(&dir)
                .stdout(std::process::Stdio::null())
                .spawn()
                .unwrap();
            clients.push((dir, req, child));
        }
        for (_, _, child) in &mut clients {
            assert!(child.wait().unwrap().success());
        }
        let mut issued = 0;
        for (dir, req, _) in clients {
            if dir.join("issued").exists() {
                issued += 1;
                let address = fs::read_to_string(dir.join("issued")).unwrap();
                assert_eq!(address, b.members[0].address);
                assert_eq!(issue(&dir, &db, &b, req).unwrap(), address);
            } else {
                assert!(issue(&dir, &db, &b, req).is_err());
            }
        }
        assert_eq!(issued, 1);
        assert!(issue(root, &db, &b, Uuid::new_v4()).is_err());
    }
}

#[test]
fn lost_acknowledgement_preserves_reservation_and_only_reopens_original_request() {
    let tmp = tempfile::tempdir().unwrap();
    let root = tmp.path();
    let (mut db, b) = prepare(root, Mode::Maximum);
    let req = Uuid::new_v4();
    db.lose_reply = true;
    assert!(matches!(
        issue(root, &db, &b, req),
        Err(Error::Invalid("simulated lost acknowledgement"))
    ));
    db.lose_reply = false;
    assert_eq!(
        issue(root, &db, &b, Uuid::new_v4()).unwrap(),
        b.members[1].address
    );
    assert_eq!(issue(root, &db, &b, req).unwrap(), b.members[0].address);
    assert!(issue(root, &db, &b, Uuid::new_v4()).is_err());
}
