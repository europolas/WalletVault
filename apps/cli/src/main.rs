use std::io::{self, BufRead, Read, Write};
use zeroize::Zeroizing;
fn emit(value: serde_json::Value) {
    println!("{value}");
    let _ = io::stdout().flush();
}
fn main() -> std::process::ExitCode {
    let args: Vec<_> = std::env::args().skip(1).collect();
    if args.is_empty() || args.len() == 1 && ["--help", "-h"].contains(&args[0].as_str()) {
        println!("WalletVault CLI {}\nUsage: walletvault-cli <mode>\n\nModes:\n  --manual          One JSON operation with optical phone approval\n  --usb             One JSON operation with encrypted USB phone replies\n  --memory-manual   One JSON operation using an in-memory profile and optical approval\n  --memory-usb      One JSON operation using an in-memory profile and USB replies\n\nEach mode reads a JSON request from stdin and emits JSON events and a final result.\nSuccess exits 0; operation failures exit 1; unsupported arguments exit 2.\nLegacy LAN and phone-signing transports are disabled.", env!("CARGO_PKG_VERSION"));
        return std::process::ExitCode::SUCCESS;
    }
    let success = if args.len() == 1 && args[0] == "--profile-key" {
        profile_key()
    } else if args.len() == 1
        && ["--manual", "--usb", "--memory-manual", "--memory-usb"].contains(&args[0].as_str())
    {
        manual(args[0].ends_with("usb"), args[0].starts_with("--memory-"))
    } else {
        emit(
            serde_json::json!({"ok":false,"error":"Unsupported arguments. Use --help for supported modes; legacy LAN/phone-signing transports are disabled"}),
        );
        return std::process::ExitCode::from(2);
    };
    if success {
        std::process::ExitCode::SUCCESS
    } else {
        std::process::ExitCode::FAILURE
    }
}

fn manual(usb: bool, memory: bool) -> bool {
    use std::{sync::mpsc, time::Duration};
    if let Err(e) = wv_platform::harden_signer() {
        let _ = e;
        emit(
            serde_json::json!({"ok":false,"code":"SIGNER_HARDENING_FAILED","error":"Cannot apply signer process protections"}),
        );
        return false;
    }
    emit(
        serde_json::json!({"event":"core_ready","version":env!("CARGO_PKG_VERSION"),"transport":"manual_noise_kn_psk0","hardware_enclave":false}),
    );
    let (send, receive) = mpsc::sync_channel::<wv_core::Result<Zeroizing<String>>>(1);
    let receive = std::sync::Arc::new(std::sync::Mutex::new(receive));
    let input_limit = if memory {
        96 * 1024 * 1024
    } else {
        wv_core::format::MAX_DOCUMENT
    };
    std::thread::spawn(move || {
        let stdin = io::stdin();
        let mut input = stdin.lock();
        loop {
            let mut bytes = Zeroizing::new(Vec::new());
            let result = input
                .by_ref()
                .take((input_limit + 1) as u64)
                .read_until(b'\n', &mut bytes);
            let value = match result {
                Ok(0) => break,
                Ok(_) if bytes.len() <= input_limit => {
                    // No non-zeroizing raw request allocation survives deserialization.
                    String::from_utf8(std::mem::take(&mut *bytes))
                        .map(Zeroizing::new)
                        .map_err(|e| {
                            use zeroize::Zeroize;
                            let mut value = e.into_bytes();
                            value.zeroize();
                            wv_core::Error::Invalid("invalid UTF8")
                        })
                }
                _ => Err(wv_core::Error::Invalid("invalid or oversized manual input")),
            };
            let failed = value.is_err();
            if send.send(value).is_err() || failed {
                break;
            }
        }
    });
    let mut read = |timeout: Duration| {
        receive
            .lock()
            .unwrap()
            .recv_timeout(timeout)
            .map_err(|_| wv_core::Error::Invalid("manual session expired or input closed"))?
    };
    let result = (|| {
        let request = {
            let line = read(Duration::from_secs(45))?;
            if memory {
                #[derive(serde::Deserialize)]
                #[serde(deny_unknown_fields)]
                struct MemoryRequest {
                    request: serde_json::Value,
                    memory_profile: wv_core::profile_fs::Snapshot,
                }
                let envelope: MemoryRequest = serde_json::from_str(&line)?;
                let root = envelope
                    .request
                    .get("root")
                    .and_then(|v| v.as_str())
                    .ok_or(wv_core::Error::Invalid("Missing memory root"))?;
                wv_core::profile_fs::activate(std::path::Path::new(root), envelope.memory_profile)?;
                let input = receive.clone();
                wv_core::profile_fs::set_typed_checkpoint(move |snapshot, runtime| {
                    emit(
                        serde_json::json!({"event":"profile_checkpoint","profile":snapshot,"runtime":runtime}),
                    );
                    let reply = input
                        .lock()
                        .unwrap()
                        .recv_timeout(Duration::from_secs(60))
                        .map_err(|_| io::Error::other("Remote save acknowledgement timed out"))?
                        .map_err(|_| io::Error::other("Remote save failed"))?;
                    if reply.trim() != "profile_saved" {
                        return Err(io::Error::other("Remote save was not acknowledged"));
                    }
                    Ok(())
                });
                serde_json::from_value::<wv_core::service::Request>(envelope.request)?
            } else {
                serde_json::from_str::<wv_core::service::Request>(&line)?
            }
        };
        if !memory {
            if request.root().components().any(|part| {
                part.as_os_str()
                    .to_str()
                    .is_some_and(|name| name.eq_ignore_ascii_case("WalletVault-RAM-Namespace"))
            }) {
                return Err(wv_core::Error::Invalid(
                    "RAM profile namespace requires a memory mode",
                ));
            }
            wv_core::profile_fs::observe_writes(request.root(), |state, bytes, runtime| {
                emit(
                    serde_json::json!({"event":"profile_write","state":state,"bytes":bytes,"runtime":runtime}),
                )
            });
        }
        if usb {
            wv_core::manual_service::execute_usb(request, &mut emit, &mut read)
        } else {
            wv_core::manual_service::execute(request, &mut emit, &mut read)
        }
    })();
    wv_core::profile_fs::clear();
    let success = result.is_ok();
    emit(match result {
        Ok(data) => serde_json::json!({"ok":true,"data":data}),
        Err(e) => serde_json::json!({"ok":false,"code":e.code(),"error":e.to_string()}),
    });
    success
}

fn profile_key() -> bool {
    if wv_platform::harden_signer().is_err() {
        emit(serde_json::json!({"ok":false}));
        return false;
    }
    let mut line = Zeroizing::new(String::new());
    let result = (|| -> wv_core::Result<String> {
        io::stdin().lock().take(8193).read_to_string(&mut line)?;
        if line.len() > 8192 {
            return Err(wv_core::Error::Authentication);
        }
        let value: serde_json::Value = serde_json::from_str(&line)?;
        let password = value["password"]
            .as_str()
            .ok_or(wv_core::Error::Authentication)?;
        let salt = wv_core::crypto::decode(
            value["salt"]
                .as_str()
                .ok_or(wv_core::Error::Authentication)?,
        )?;
        Ok(wv_core::crypto::encode(
            wv_core::crypto::storage_password_key(password.as_bytes(), &salt)?.as_ref(),
        ))
    })();
    let success = result.is_ok();
    emit(match result {
        Ok(key) => serde_json::json!({"ok":true,"key":key}),
        Err(_) => serde_json::json!({"ok":false,"error":"Cannot derive storage key"}),
    });
    success
}
