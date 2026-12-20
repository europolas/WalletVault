//! Small native OS boundary; no enclave, installed service, or external runtime.
//! DPAPI protects local channel keys, not against compromise of the logged-in account.
#![deny(unsafe_op_in_unsafe_fn)]
use std::io;
use zeroize::Zeroizing;

pub mod tpm_status;

pub fn protection_name() -> &'static str {
    if cfg!(windows) {
        "windows_dpapi_current_user"
    } else {
        "unix_owner_permissions"
    }
}

#[cfg(not(windows))]
pub fn protect_local(bytes: &[u8]) -> io::Result<Vec<u8>> {
    Ok(bytes.to_vec())
}
#[cfg(not(windows))]
pub fn unprotect_local(bytes: &[u8]) -> io::Result<Zeroizing<Vec<u8>>> {
    Ok(Zeroizing::new(bytes.to_vec()))
}

#[cfg(windows)]
mod dpapi {
    use super::*;
    use windows_sys::Win32::{Foundation::LocalFree, Security::Cryptography::*};
    use zeroize::Zeroize;
    struct OwnedBlob(CRYPT_INTEGER_BLOB);
    impl Drop for OwnedBlob {
        fn drop(&mut self) {
            if !self.0.pbData.is_null() {
                // SAFETY: Successful DPAPI returns an allocation of cbData bytes owned by us.
                // It remains allocated until LocalFree; no references escape this guard.
                unsafe {
                    std::slice::from_raw_parts_mut(self.0.pbData, self.0.cbData as usize).zeroize();
                    LocalFree(self.0.pbData.cast());
                }
            }
        }
    }
    fn transform(bytes: &[u8], protect: bool, limit: usize) -> io::Result<Zeroizing<Vec<u8>>> {
        if bytes.is_empty() || bytes.len() > limit {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "invalid protected payload length",
            ));
        }
        let input = CRYPT_INTEGER_BLOB {
            cbData: bytes.len() as u32,
            pbData: bytes.as_ptr().cast_mut(),
        };
        let mut output = OwnedBlob(CRYPT_INTEGER_BLOB {
            cbData: 0,
            pbData: std::ptr::null_mut(),
        });
        // SAFETY: DPAPI only reads the input blob. Input lives for this call, all optional
        // pointers are null, and output is owned by a zeroizing LocalFree RAII guard.
        let ok = unsafe {
            if protect {
                CryptProtectData(
                    &input,
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    CRYPTPROTECT_UI_FORBIDDEN,
                    &mut output.0,
                )
            } else {
                CryptUnprotectData(
                    &input,
                    std::ptr::null_mut(),
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    CRYPTPROTECT_UI_FORBIDDEN,
                    &mut output.0,
                )
            }
        };
        if ok == 0 {
            return Err(io::Error::last_os_error());
        }
        if output.0.pbData.is_null()
            || output.0.cbData == 0
            || output.0.cbData as usize > limit + 4096
        {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "invalid DPAPI output length",
            ));
        }
        // SAFETY: Successful DPAPI returned this bounded allocation, alive through the copy.
        Ok(Zeroizing::new(
            unsafe { std::slice::from_raw_parts(output.0.pbData, output.0.cbData as usize) }
                .to_vec(),
        ))
    }
    // A restore journal holds all encoded profile entries in one DPAPI blob.
    // Leave room for DPAPI overhead so every successful write is readable.
    const JOURNAL_LIMIT: usize = 64 * 1024 * 1024;
    pub fn protect_restore_journal(bytes: &[u8]) -> io::Result<Vec<u8>> {
        Ok(transform(bytes, true, JOURNAL_LIMIT - 4096)?.to_vec())
    }
    pub fn unprotect_restore_journal(bytes: &[u8]) -> io::Result<Zeroizing<Vec<u8>>> {
        transform(bytes, false, JOURNAL_LIMIT)
    }
    pub fn protect(bytes: &[u8]) -> io::Result<Vec<u8>> {
        Ok(transform(bytes, true, 32 * 1024 * 1024)?.to_vec())
    }
    pub fn unprotect(bytes: &[u8]) -> io::Result<Zeroizing<Vec<u8>>> {
        transform(bytes, false, 32 * 1024 * 1024)
    }
}
#[cfg(not(windows))]
pub use self::{
    protect_local as protect_restore_journal, unprotect_local as unprotect_restore_journal,
};
#[cfg(windows)]
pub use dpapi::{
    protect as protect_local, protect_restore_journal, unprotect as unprotect_local,
    unprotect_restore_journal,
};

/// Apply only to the short-lived CLI signer, never to the graphical host process.
pub fn harden_signer() -> io::Result<()> {
    #[cfg(unix)]
    {
        let limit = libc::rlimit {
            rlim_cur: 0,
            rlim_max: 0,
        };
        // SAFETY: setrlimit reads a valid initialized rlimit; it affects only this process.
        if unsafe { libc::setrlimit(libc::RLIMIT_CORE, &limit) } != 0 {
            return Err(io::Error::last_os_error());
        }
        #[cfg(target_os = "linux")]
        // SAFETY: PR_SET_DUMPABLE accepts the integer zero; no pointer arguments.
        if unsafe { libc::prctl(libc::PR_SET_DUMPABLE, 0, 0, 0, 0) } != 0 {
            return Err(io::Error::last_os_error());
        }
    }
    #[cfg(windows)]
    {
        use windows_sys::Win32::System::Threading::{
            ProcessExtensionPointDisablePolicy, SetProcessMitigationPolicy,
        };
        let disable_extension_points: u32 = 1;
        // SAFETY: This policy is a four-byte flag structure; API reads it during the call.
        if unsafe {
            SetProcessMitigationPolicy(
                ProcessExtensionPointDisablePolicy,
                (&disable_extension_points as *const u32).cast(),
                std::mem::size_of::<u32>(),
            )
        } == 0
        {
            return Err(io::Error::last_os_error());
        }
    }
    Ok(())
}

/// Elapsed seconds within the current Windows boot, independent of civil time.
#[cfg(windows)]
pub fn boot_clock() -> io::Result<([u8; 16], u64)> {
    use std::ffi::c_void;
    #[link(name = "ntdll")]
    extern "system" {
        fn NtQuerySystemInformation(
            class: u32,
            data: *mut c_void,
            len: u32,
            written: *mut u32,
        ) -> i32;
    }
    #[link(name = "kernel32")]
    extern "system" {
        fn GetTickCount64() -> u64;
    }
    // SystemBootEnvironmentInformation starts with the boot GUID.
    let mut buffer = [0u64; 4];
    // SAFETY: The aligned 32-byte buffer is writable for the supplied length.
    let status = unsafe {
        NtQuerySystemInformation(90, buffer.as_mut_ptr().cast(), 32, std::ptr::null_mut())
    };
    if status < 0 || buffer[..2] == [0, 0] {
        return Err(io::Error::other("Windows boot clock unavailable"));
    }
    let mut id = [0; 16];
    id[..8].copy_from_slice(&buffer[0].to_ne_bytes());
    id[8..].copy_from_slice(&buffer[1].to_ne_bytes());
    // SAFETY: GetTickCount64 has no arguments.
    Ok((id, unsafe { GetTickCount64() } / 1000))
}

#[cfg(not(windows))]
pub fn boot_clock() -> io::Result<([u8; 16], u64)> {
    Err(io::Error::new(
        io::ErrorKind::Unsupported,
        "Standard protection requires a Windows boot clock",
    ))
}

#[cfg(test)]
mod tests {
    #[test]
    fn native_protection_roundtrip() {
        let value = b"synthetic channel key, never a financial key";
        let protected = super::protect_local(value).unwrap();
        assert_eq!(
            super::unprotect_local(&protected).unwrap().as_slice(),
            value
        );
        #[cfg(windows)]
        {
            assert_ne!(protected.as_slice(), value);
            let mut modified = protected;
            let n = modified.len();
            modified[n / 2] ^= 1;
            assert!(super::unprotect_local(&modified).is_err());
        }
    }
}
