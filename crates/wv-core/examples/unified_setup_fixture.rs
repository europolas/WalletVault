//! Synthetic unified setup exchange for native Windows regression checks.
//! Exports only public request data and an encrypted one-session response.
fn main() -> wv_core::Result<()> {
    let path = std::env::args().nth(1).expect("public fixture output file");
    let root = tempfile::TempDir::new()?;
    let mut pair = wv_core::manual_channel::PairSession::start_compact(root.path())?;
    pair.challenge.protocol = "WalletVault/ManualPair/6".into();
    let desktop_public = pair.challenge.desktop_public.clone();
    let session = wv_core::usb_return::Session::new(&serde_json::to_string(&pair.challenge)?)?;
    let request = session.request().text()?;
    let (_phone, plain, _phrase) =
        wv_core::usb_return::pair(&request, "729183", wv_core::phone::initialize("729183")?)?;
    let response = wv_core::usb_return::seal(&request, &plain)?;
    let opened = session.open(&response)?;
    let result = pair.finish(root.path(), &opened)?;
    assert_eq!(result["pending_pair"], true);
    let pending: serde_json::Value =
        serde_json::from_slice(&std::fs::read(root.path().join("pair.pending"))?)?;
    assert!(pending["tpm_recipient"].is_object());
    let fixture = serde_json::json!({
        "crypto_roundtrip_verified": true,
        "desktop_public": desktop_public,
        "response_file": response,
        "event": {
            "event": "manual_required", "purpose": "pair",
            "frames": session.request().frames()?,
            "response_transport": "encrypted_usb_file",
            "request_file": request,
            "request_hash": session.request().hash()?,
            "remaining_ms": 600000
        }
    });
    std::fs::write(path, serde_json::to_vec_pretty(&fixture)?)?;
    Ok(())
}
