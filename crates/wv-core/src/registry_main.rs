//! One request per SSH forced command. Never inspect SSH_ORIGINAL_COMMAND.
#[cfg(all(unix, not(target_os = "android")))]
fn run() -> wv_core::Result<()> {
    use std::{
        io::{Read, Write},
        path::PathBuf,
    };
    use wv_core::{address_protection::registry, Error};
    let mut args = std::env::args_os().skip(1);
    let op = args.next().ok_or(Error::Authentication)?;
    let root = PathBuf::from(args.next().ok_or(Error::Authentication)?);
    let witness = PathBuf::from(args.next().ok_or(Error::Authentication)?);
    let checkpoint = PathBuf::from(args.next().ok_or(Error::Authentication)?);
    use std::os::unix::fs::MetadataExt;
    let device = checkpoint.metadata()?.dev();
    if args.next().is_some()
        || device == root.metadata()?.dev()
        || device == witness.metadata()?.dev()
    {
        return Err(Error::Authentication);
    }
    if op == "check" {
        std::io::stdout().write_all(&registry::inspect(&root, &witness, &checkpoint)?)?;
        return Ok(());
    }
    let mut input = Vec::new();
    let max = wv_core::format::MAX_DOCUMENT;
    std::io::stdin()
        .lock()
        .take((max + 1) as u64)
        .read_to_end(&mut input)?;
    if input.len() > max {
        return Err(Error::Authentication);
    }
    if op == "serve" {
        let result = registry::serve(&root, &witness, &checkpoint, &input)?;
        std::io::stdout().write_all(&result)?;
    } else if op == "init" {
        registry::provision(
            &root,
            &witness,
            &checkpoint,
            &serde_json::from_slice(&input)?,
        )?;
    } else if op == "update" {
        registry::update(
            &root,
            &witness,
            &checkpoint,
            &serde_json::from_slice(&input)?,
        )?;
    } else {
        return Err(Error::Authentication);
    }
    Ok(())
}
fn main() {
    #[cfg(all(unix, not(target_os = "android")))]
    if run().is_ok() {
        return;
    }
    eprintln!("Registry unavailable or request rejected.");
    std::process::exit(1)
}
