//! Private, synthetic fixture for Android/UI acceptance. Never bundled in the
//! product CLI, and never emitted to stdout or a tracked source path.
fn main() -> wv_core::Result<()> {
    use wv_core::{manual_channel as channel, phone};
    let path = std::env::args()
        .nth(1)
        .expect("provide a private synthetic fixture output file");
    let root = tempfile::TempDir::new()?;
    const PIN: &str = "72645183";
    wv_core::master::Master::create(root.path(), "Synthetic phone maintenance fixture password")?;
    let pair = channel::PairSession::start_compact(root.path())?;
    let (mut phone, reply) = channel::phone_pair(
        &serde_json::to_string(&pair.challenge)?,
        PIN,
        phone::initialize(PIN)?,
    )?;
    phone
        .manual_desktops
        .insert(pair.challenge.desktop_public.clone(), true);
    pair.finish(root.path(), &reply)?;
    std::fs::rename(
        root.path().join("pair.pending"),
        root.path().join("phone.pairing"),
    )?;
    let desktop = wv_core::phone_maintenance::DesktopSession::start(root.path())?;
    let bytes = zeroize::Zeroizing::new(serde_json::to_vec(
        &serde_json::json!({"synthetic_only":true,"store":serde_json::to_string(&phone)?,"pin":PIN,"new_pin":"18456327","request":desktop.packet.text()?}),
    )?);
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    use std::io::Write;
    let mut output = options.open(path)?;
    output.write_all(&bytes)?;
    output.sync_all()?;
    Ok(())
}
