//! Public, synthetic QR/file input for host UI checks. No private key is exported.
fn main() -> wv_core::Result<()> {
    let path = std::env::args().nth(1).expect("public output file");
    let root = tempfile::TempDir::new()?;
    let pair = wv_core::manual_channel::PairSession::start_compact(root.path())?;
    let session = wv_core::usb_return::Session::new(&serde_json::to_string(&pair.challenge)?)?;
    std::fs::write(path, session.request().text()?)?;
    Ok(())
}
