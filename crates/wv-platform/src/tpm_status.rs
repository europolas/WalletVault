//! Read-only native TPM capability discovery. Never provisions/clears a TPM,
//! changes DA/PCR settings, or selects a software provider as a fallback.
#[derive(Debug)]
pub struct DictionaryAttackStatus {
    pub counter: u32,
    pub maximum_failures: u32,
    pub recovery_seconds: u32,
    pub lockout_recovery_seconds: u32,
}

// TPM2_GetCapability(TPM_CAP_TPM_PROPERTIES, TPM_PT_LOCKOUT_COUNTER, 4).
// A literal read-only command, never assembled from caller-provided opcodes.
#[cfg(any(windows, test))]
const READ_DA: [u8; 22] = [
    0x80, 0x01, 0, 0, 0, 22, 0, 0, 0x01, 0x7a, 0, 0, 0, 6, 0, 0, 2, 0x0e, 0, 0, 0, 4,
];

#[cfg(any(windows, test))]
fn parse_da(bytes: &[u8]) -> Option<DictionaryAttackStatus> {
    // Full exact-length, successful TPM_ST_NO_SESSIONS response with exactly
    // the requested four ordered property IDs. No partial capability guesses.
    if bytes.len() != 51
        || bytes[..2] != [0x80, 0x01]
        || bytes[2..6] != 51_u32.to_be_bytes()
        || bytes[6..10] != [0; 4]
        || bytes[10] > 1
        || bytes[11..15] != 6_u32.to_be_bytes()
        || bytes[15..19] != 4_u32.to_be_bytes()
    {
        return None;
    }
    let mut values = [0_u32; 4];
    for (index, value) in values.iter_mut().enumerate() {
        let offset = 19 + index * 8;
        if bytes[offset..offset + 4] != (0x20e_u32 + index as u32).to_be_bytes() {
            return None;
        }
        *value = u32::from_be_bytes(bytes[offset + 4..offset + 8].try_into().ok()?);
    }
    Some(DictionaryAttackStatus {
        counter: values[0],
        maximum_failures: values[1],
        recovery_seconds: values[2],
        lockout_recovery_seconds: values[3],
    })
}

#[derive(Debug)]
pub struct Status {
    pub supported_os: bool,
    pub tpm2_reported: bool,
    pub tbs_context_opened: bool,
    pub interface_type: u32,
    pub native_error: Option<u32>,
    pub dictionary_attack: Option<DictionaryAttackStatus>,
    pub capability_response_valid: bool,
    /// Discovery alone never qualifies the short-code encryption profile.
    pub short_profile_qualified: bool,
}
#[cfg(not(windows))]
pub fn probe() -> Status {
    Status {
        supported_os: false,
        tpm2_reported: false,
        tbs_context_opened: false,
        interface_type: 0,
        native_error: None,
        dictionary_attack: None,
        capability_response_valid: false,
        short_profile_qualified: false,
    }
}
#[cfg(windows)]
pub fn probe() -> Status {
    use windows_sys::Win32::System::TpmBaseServices::*;
    let mut result = Status {
        supported_os: true,
        tpm2_reported: false,
        tbs_context_opened: false,
        interface_type: 0,
        native_error: None,
        dictionary_attack: None,
        capability_response_valid: false,
        short_profile_qualified: false,
    };
    let mut info = TPM_DEVICE_INFO::default();
    // SAFETY: Native API is given the exact size of this initialized repr(C)
    // structure; it only writes device metadata and invokes no TPM commands.
    let error = unsafe {
        Tbsi_GetDeviceInfo(
            std::mem::size_of::<TPM_DEVICE_INFO>() as u32,
            (&mut info as *mut TPM_DEVICE_INFO).cast(),
        )
    };
    if error != TBS_SUCCESS {
        result.native_error = Some(error);
        return result;
    }
    result.interface_type = info.tpmInterfaceType;
    result.tpm2_reported = info.tpmVersion == TPM_VERSION_20;
    if !result.tpm2_reported {
        return result;
    }
    let params = TBS_CONTEXT_PARAMS2 {
        version: TBS_CONTEXT_VERSION_TWO,
        Anonymous: TBS_CONTEXT_PARAMS2_0 { asUINT32: 4 },
    }; // includeTpm20 only
    let mut context = std::ptr::null_mut();
    // SAFETY: Windows API expects a version-tagged params header; version TWO
    // makes it read the full repr(C) PARAMS2. Both buffers outlive the call.
    let error = unsafe {
        Tbsi_Context_Create((&params as *const TBS_CONTEXT_PARAMS2).cast(), &mut context)
    };
    if error != TBS_SUCCESS {
        result.native_error = Some(error);
        return result;
    }
    if !context.is_null() {
        result.tbs_context_opened = true;
        let mut response = [0_u8; 4096];
        let mut length = response.len() as u32;
        // SAFETY: Own live context and initialized fixed-size input/output
        // buffers. This opcode only reads public DA parameters. No user auth,
        // hierarchy settings, key creation or dictionary guesses are involved.
        let error = unsafe {
            Tbsip_Submit_Command(
                context,
                TBS_COMMAND_LOCALITY_ZERO,
                TBS_COMMAND_PRIORITY_NORMAL,
                READ_DA.as_ptr(),
                READ_DA.len() as u32,
                response.as_mut_ptr(),
                &mut length,
            )
        };
        if error == TBS_SUCCESS && length as usize <= response.len() {
            result.dictionary_attack = parse_da(&response[..length as usize]);
            result.capability_response_valid = result.dictionary_attack.is_some();
        } else if error != TBS_SUCCESS {
            result.native_error = Some(error);
        }
        // SAFETY: This function owns the successful native context. It submits
        // only the public capability command above and closes it exactly once.
        let error = unsafe { Tbsip_Context_Close(context) };
        if error != TBS_SUCCESS && result.native_error.is_none() {
            result.native_error = Some(error);
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn capability_decoder_rejects_truncation_error_and_mislabelled_properties() {
        assert_eq!(READ_DA[6..10], 0x17a_u32.to_be_bytes());
        let mut response = vec![0x80, 1, 0, 0, 0, 51, 0, 0, 0, 0, 1];
        response.extend_from_slice(&6_u32.to_be_bytes());
        response.extend_from_slice(&4_u32.to_be_bytes());
        for (index, value) in [2_u32, 32, 600, 86400].iter().enumerate() {
            response.extend_from_slice(&(0x20e_u32 + index as u32).to_be_bytes());
            response.extend_from_slice(&value.to_be_bytes());
        }
        let decoded = parse_da(&response).unwrap();
        assert_eq!(decoded.counter, 2);
        assert_eq!(decoded.maximum_failures, 32);
        assert_eq!(decoded.recovery_seconds, 600);
        assert_eq!(decoded.lockout_recovery_seconds, 86400);
        for end in 0..response.len() {
            assert!(parse_da(&response[..end]).is_none());
        }
        for offset in [0, 5, 9, 10, 14, 18, 22, 30, 38, 46] {
            let mut changed = response.clone();
            changed[offset] ^= 0x80;
            assert!(parse_da(&changed).is_none(), "accepted offset {offset}");
        }
        response.push(0);
        assert!(parse_da(&response).is_none());
    }

    #[test]
    fn discovery_never_enables_short_profile_or_software_fallback() {
        let status = super::probe();
        assert!(!status.short_profile_qualified);
        if !status.tpm2_reported {
            assert!(!status.tbs_context_opened);
        }
    }
}
