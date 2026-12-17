//! Synthetic DPAPI-bound legacy fixture for native import retry UI regression.
//! No financial wallet keys, hardware gate bypass or user profile is involved.
fn main() -> wv_core::Result<()> {
    use std::io::Read;
    let args: Vec<String> = std::env::args().collect();
    if args.get(1).map(String::as_str) == Some("--respond") {
        let path = args.get(2).expect("synthetic fixture path");
        let mut fixture: serde_json::Value = serde_json::from_slice(&std::fs::read(path)?)?;
        assert_eq!(fixture["synthetic_only"], true);
        let mut packet = String::new();
        std::io::stdin().take(120001).read_to_string(&mut packet)?;
        assert!(packet.len() <= 120000);
        let phone = serde_json::from_value(fixture["phone_store"].clone())?;
        let (phone, _words, code) =
            wv_core::manual_channel::PhoneSession::open(&packet, phone)?.prepare("738291")?;
        fixture["phone_store"] = serde_json::to_value(phone)?;
        std::fs::write(path, serde_json::to_vec_pretty(&fixture)?)?;
        println!("{}", serde_json::json!({ "response": code }));
        return Ok(());
    }
    let path = args.get(1).expect("test fixture output path");
    let root = tempfile::TempDir::new()?;
    let pair = wv_core::manual_channel::PairSession::start_compact(root.path())?;
    let (mut phone, response) = wv_core::manual_channel::phone_pair(
        &serde_json::to_string(&pair.challenge)?,
        "738291",
        wv_core::phone::initialize("738291")?,
    )?;
    phone
        .manual_desktops
        .insert(pair.challenge.desktop_public.clone(), true);
    pair.finish(root.path(), &response)?;
    std::fs::rename(
        root.path().join("pair.pending"),
        root.path().join("phone.pairing"),
    )?;
    assert!(wv_core::offline_keys::capable(root.path()));
    let password = "Synthetic UI retry correct password";
    drop(wv_core::master::Master::create_or_load(
        root.path(),
        password,
    )?);
    let mut files = serde_json::Map::new();
    for name in ["manual.identity", "phone.pairing", "vault.credential"] {
        files.insert(
            name.into(),
            serde_json::json!(wv_core::crypto::encode(&std::fs::read(
                root.path().join(name)
            )?)),
        );
    }
    std::fs::write(
        path,
        serde_json::to_vec_pretty(&serde_json::json!({
            "synthetic_only": true,
            "financial_keys_used": false,
            "correct_password": password,
            "files": files,
            "phone_store": phone
        }))?,
    )?;
    Ok(())
}
