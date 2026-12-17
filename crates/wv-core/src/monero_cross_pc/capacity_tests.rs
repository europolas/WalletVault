use super::*;

const PASSWORD: &str = "synthetic-capacity-exchange-password";
fn account() -> (Uuid, PublicRecord) {
    let id = Uuid::new_v4();
    let private = crate::monero_keys::generate().unwrap();
    (
        id,
        PublicRecord {
            id: Uuid::new_v4().to_string(),
            label: "Synthetic registry".into(),
            asset: Asset {
                network: Network::Monero,
                symbol: "XMR".into(),
                contract: None,
                decimals: 12,
            },
            address: crate::monero_keys::derive_address(&private).unwrap(),
        },
    )
}
fn fixture(id: Uuid, r: &PublicRecord, created: u64) -> Session {
    let key = random_key();
    let mut d = Descriptor {
        format: FORMAT.into(),
        version: 1,
        session_id: Uuid::new_v4(),
        address: r.address.clone(),
        chain: "monero-mainnet".into(),
        salt: hex::encode(&random_key()[..]),
        created_unix: created,
        expires_unix: created + SESSION_TTL_SECONDS,
        key_check: String::new(),
    };
    d.key_check = hex::encode(
        crate::manual_channel::mac(key.as_ref(), CHECK_DOMAIN, &d.context().unwrap())
            .unwrap()
            .as_slice(),
    );
    Session::new(d, Role::Online, id, key.as_ref())
}
fn persist(root: &Path, s: &Session) {
    let bytes = Zeroizing::new(serde_json::to_vec(s).unwrap());
    atomic_create(
        &path(root, s.descriptor.session_id),
        &wv_platform::protect_local(&bytes).unwrap(),
    )
    .unwrap();
}
fn files(root: &Path) -> BTreeMap<String, String> {
    std::fs::read_dir(root.join("monero/cross-pc"))
        .unwrap()
        .map(|e| e.unwrap())
        .filter(|e| e.path().extension().is_some_and(|v| v == "dpapi"))
        .map(|e| {
            (
                e.file_name().to_string_lossy().to_string(),
                digest(&std::fs::read(e.path()).unwrap()),
            )
        })
        .collect()
}
#[test]
fn capacity_refuses_begin_and_join_without_wedging_existing_list_or_changing_ciphertext() {
    let area = tempfile::TempDir::new().unwrap();
    let (id, r) = account();
    let _lock = crate::storage::profile_lock(area.path()).unwrap();
    let time = now().unwrap();
    let mut first = fixture(id, &r, time - 10);
    // Retained encrypted data is opaque to capacity accounting and must not be
    // erased or re-encrypted when a new operation is refused.
    let packet = first
        .seal(
            Kind::Outputs,
            0,
            &json!({"synthetic_capacity_payload":true}),
        )
        .unwrap();
    first.last_packet = Some(packet.clone());
    persist(area.path(), &first);
    for _ in 1..MAX_SESSIONS {
        persist(area.path(), &fixture(id, &r, time - 10));
    }
    let before = files(area.path());
    let (listed, partial) = list(area.path(), id, &r).unwrap();
    assert_eq!(listed.len(), MAX_SESSIONS);
    assert!(!partial);
    assert!(
        matches!(begin(area.path(),id,&r,PASSWORD),Err(Error::Invalid(message))if message.contains("registry is full"))
    );
    let other = tempfile::TempDir::new().unwrap();
    let d = begin(other.path(), id, &r, PASSWORD).unwrap();
    assert!(
        matches!(join(area.path(),id,&r,&d,PASSWORD),Err(Error::Invalid(message))if message.contains("registry is full"))
    );
    assert_eq!(files(area.path()), before);
    assert_eq!(list(area.path(), id, &r).unwrap().0.len(), MAX_SESSIONS);
    let restored = Session::load(area.path(), id, &r, first.descriptor.session_id).unwrap();
    assert_eq!(
        serde_json::to_value(restored.last_packet.as_ref().unwrap()).unwrap(),
        serde_json::to_value(packet).unwrap()
    );
}
#[test]
fn damaged_session_does_not_hide_healthy_sessions_or_free_its_replay_id() {
    let source = tempfile::TempDir::new().unwrap();
    let area = tempfile::TempDir::new().unwrap();
    let (id, r) = account();
    let _lock = crate::storage::profile_lock(area.path()).unwrap();
    assert_eq!(list(area.path(), id, &r).unwrap(), (vec![], false));
    let incoming = begin(source.path(), id, &r, PASSWORD).unwrap();
    let healthy = begin(area.path(), id, &r, PASSWORD).unwrap();
    let damaged = path(area.path(), incoming.session_id);
    atomic_create(&damaged, b"damaged synthetic encrypted session").unwrap();
    let before = files(area.path());
    let (sessions, partial) = list(area.path(), id, &r).unwrap();
    assert!(partial);
    assert_eq!(sessions.len(), 1);
    assert_eq!(
        sessions[0]["descriptor"]["session_id"],
        json!(healthy.session_id)
    );
    assert!(join(area.path(), id, &r, &incoming, PASSWORD).is_err());
    assert_eq!(files(area.path()), before);
    let new_session = begin(area.path(), id, &r, PASSWORD).unwrap();
    assert_ne!(new_session.session_id, incoming.session_id);
    assert_eq!(
        files(area.path()).get(&format!("{}.dpapi", incoming.session_id)),
        before.get(&format!("{}.dpapi", incoming.session_id))
    );
}

#[test]
fn expired_owned_sessions_free_capacity_but_old_descriptors_and_packets_stay_rejected() {
    let (id, r) = account();
    let source = tempfile::TempDir::new().unwrap();
    let incoming = begin(source.path(), id, &r, PASSWORD).unwrap();
    for joining in [false, true] {
        let area = tempfile::TempDir::new().unwrap();
        let _lock = crate::storage::profile_lock(area.path()).unwrap();
        let time = now().unwrap();
        let expired = fixture(id, &r, time - SESSION_TTL_SECONDS - 1);
        let expired_id = expired.descriptor.session_id;
        persist(area.path(), &expired);
        // This is a historical encrypted frame. It is never decrypted after its
        // persisted session has expired/disappeared, regardless of its payload.
        let mut old = Envelope {
            format: FORMAT.into(),
            version: 1,
            session_id: expired_id,
            descriptor_hash: expired.descriptor.hash().unwrap(),
            kind: Kind::Outputs,
            sequence: 0,
            nonce: hex::encode([7; 24]),
            ciphertext: String::new(),
        };
        let key: [u8; 32] = hex::decode(&expired.key).unwrap().try_into().unwrap();
        old.ciphertext = encode(
            &encrypt(
                &key,
                &[7; 24],
                b"historical synthetic frame",
                &old.aad().unwrap(),
            )
            .unwrap(),
        );
        let active = fixture(id, &r, time - 10);
        let active_id = active.descriptor.session_id;
        persist(area.path(), &active);
        for _ in 2..MAX_SESSIONS {
            persist(area.path(), &fixture(id, &r, time - 10));
        }
        let active_before = bounded_read(&path(area.path(), active_id), MAX_WATCH).unwrap();
        // Listing is deliberately read-only, including expired entries.
        assert_eq!(list(area.path(), id, &r).unwrap().0.len(), MAX_SESSIONS);
        assert!(path(area.path(), expired_id).exists());
        if joining {
            join(area.path(), id, &r, &incoming, PASSWORD).unwrap();
        } else {
            begin(area.path(), id, &r, PASSWORD).unwrap();
        }
        assert!(!path(area.path(), expired_id).exists());
        assert_eq!(list(area.path(), id, &r).unwrap().0.len(), MAX_SESSIONS);
        assert_eq!(
            bounded_read(&path(area.path(), active_id), MAX_WATCH).unwrap(),
            active_before
        );
        assert!(join(area.path(), id, &r, &expired.descriptor, PASSWORD).is_err());
        assert!(super::super::ImagesWork::load(area.path(), id, &r, &old).is_err());
    }
}
#[test]
fn cleanup_retains_boundary_unknown_misnamed_and_unreadable_records() {
    let area = tempfile::TempDir::new().unwrap();
    let (id, r) = account();
    let _lock = crate::storage::profile_lock(area.path()).unwrap();
    let time = now().unwrap();
    let boundary = fixture(id, &r, time - SESSION_TTL_SECONDS);
    let boundary_id = boundary.descriptor.session_id;
    persist(area.path(), &boundary);
    for which in 0..9 {
        let mut s = fixture(id, &r, time - SESSION_TTL_SECONDS - 1);
        match which {
            0 => s.descriptor.format = "Unknown protected format".into(),
            1 => s.descriptor.version = 2,
            2 => s.descriptor.chain = "another-chain".into(),
            3 => s.descriptor.created_unix -= 1,
            4 => s.vault_id = "not-a-vault-id".into(),
            5 => s.descriptor.address = "not-an-address".into(),
            6 => s.descriptor.key_check = hex::encode([0; 32]),
            7 => s.stage = 99,
            8 => s.key = "invalid key".into(),
            _ => unreachable!(),
        }
        persist(area.path(), &s);
    }
    let misnamed = fixture(id, &r, time - SESSION_TTL_SECONDS - 1);
    let wrong_path = path(area.path(), Uuid::new_v4());
    atomic_create(
        &wrong_path,
        &wv_platform::protect_local(&Zeroizing::new(serde_json::to_vec(&misnamed).unwrap()))
            .unwrap(),
    )
    .unwrap();
    atomic_create(
        &path(area.path(), Uuid::new_v4()),
        b"unreadable synthetic data",
    )
    .unwrap();
    let before = files(area.path());
    prepare_registry_at(area.path(), time).unwrap();
    assert_eq!(files(area.path()), before);
    let aborted = fixture(id, &r, time - SESSION_TTL_SECONDS - 1);
    let aborted_id = aborted.descriptor.session_id;
    persist(area.path(), &aborted);
    // Expired sessions still permit deliberate abort. Its cleared-key tombstone
    // is recognized without requiring the erased HMAC key to be restored.
    abort(area.path(), id, &r, aborted_id).unwrap();
    let expired = fixture(id, &r, time - SESSION_TTL_SECONDS - 1);
    let expired_id = expired.descriptor.session_id;
    persist(area.path(), &expired);
    prepare_registry_at(area.path(), time).unwrap();
    assert!(!path(area.path(), expired_id).exists());
    assert!(!path(area.path(), aborted_id).exists());
    assert_eq!(files(area.path()), before);
    assert!(path(area.path(), boundary_id).exists());
}

#[test]
fn cleanup_retains_nonfiles_and_symlinks() {
    let area = tempfile::TempDir::new().unwrap();
    let (id, r) = account();
    let time = now().unwrap();
    let expired = fixture(id, &r, time - SESSION_TTL_SECONDS - 1);
    let file = path(area.path(), expired.descriptor.session_id);
    std::fs::create_dir_all(file.parent().unwrap()).unwrap();
    std::fs::create_dir(&file).unwrap();
    prepare_registry_at(area.path(), time).unwrap();
    assert!(file.is_dir());
    #[cfg(unix)]
    {
        let target = area.path().join("owned-expired-fixture");
        std::fs::write(
            &target,
            wv_platform::protect_local(&Zeroizing::new(serde_json::to_vec(&expired).unwrap()))
                .unwrap(),
        )
        .unwrap();
        let link = path(area.path(), Uuid::new_v4());
        std::os::unix::fs::symlink(&target, &link).unwrap();
        prepare_registry_at(area.path(), time).unwrap();
        assert!(std::fs::symlink_metadata(&link)
            .unwrap()
            .file_type()
            .is_symlink());
        assert!(target.is_file());
    }
}
