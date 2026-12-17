//! Native entry point for the portable app/ layout. No profile, key or password I/O.
#![cfg_attr(windows, windows_subsystem = "windows")]
use std::{io, path::Path, process::Command};
fn start(root: &Path) -> io::Result<i32> {
    let runtime = root.join("app");
    let child = runtime.join("WalletVault.exe");
    if !child.is_file() {
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            "app/WalletVault.exe is missing",
        ));
    }
    let mut command = Command::new(child);
    // std::process applies Windows argument quoting, including spaces/backslashes.
    command
        .args(std::env::args_os().skip(1))
        .current_dir(runtime);
    let status = command.spawn()?.wait()?;
    Ok(status.code().unwrap_or(1))
}
fn main() {
    let result = std::env::current_exe().and_then(|exe| {
        start(
            exe.parent()
                .ok_or_else(|| io::Error::other("Missing application directory"))?,
        )
    });
    match result {
        Ok(code) => std::process::exit(code),
        Err(_) => {
            #[cfg(windows)]
            {
                let message:Vec<u16>="WalletVault could not start. Extract the complete archive, including its app folder, and try again.".encode_utf16().chain(Some(0)).collect();
                let title: Vec<u16> = "WalletVault".encode_utf16().chain(Some(0)).collect();
                // Owned NUL-terminated buffers remain valid for this synchronous call.
                unsafe {
                    windows_sys::Win32::UI::WindowsAndMessaging::MessageBoxW(
                        std::ptr::null_mut(),
                        message.as_ptr(),
                        title.as_ptr(),
                        windows_sys::Win32::UI::WindowsAndMessaging::MB_OK
                            | windows_sys::Win32::UI::WindowsAndMessaging::MB_ICONERROR,
                    );
                }
            }
            std::process::exit(1);
        }
    }
}
