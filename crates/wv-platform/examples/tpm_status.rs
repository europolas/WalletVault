//! Read-only diagnostic, no wallet paths, keys, TPM provisioning or state writes.
fn main() {
    let status = wv_platform::tpm_status::probe();
    let dictionary_attack = status.dictionary_attack.as_ref().map_or_else(|| "null".to_owned(), |x|
        format!("{{\"counter\":{},\"maximum_failures\":{},\"recovery_seconds\":{},\"lockout_recovery_seconds\":{}}}",
            x.counter, x.maximum_failures, x.recovery_seconds, x.lockout_recovery_seconds));
    println!("{{\"supported_os\":{},\"tpm2_reported\":{},\"tbs_context_opened\":{},\"interface_type\":{},\"native_error\":{},\"dictionary_attack\":{},\"capability_response_valid\":{},\"short_profile_qualified\":false,\"read_only\":true}}",
        status.supported_os,status.tpm2_reported,status.tbs_context_opened,status.interface_type,
        status.native_error.map_or_else(||"null".to_owned(),|x|format!("\"0x{x:08x}\"")), dictionary_attack, status.capability_response_valid);
}
