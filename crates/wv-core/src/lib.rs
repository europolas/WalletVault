#![forbid(unsafe_code)]

pub mod address_book;
pub mod address_protection;
pub mod addresses;
pub mod airgap;
pub mod balances;
pub mod bitcoin_transfer;
pub mod crypto;
pub mod format;
pub mod full_backup;
pub mod manual_channel;
pub mod manual_service;
pub mod manual_words;
pub mod master;
pub mod mnemonic;
pub mod monero_keys;
#[cfg(feature = "monero-pc")]
pub mod monero_pc;
pub mod monero_transfer;
pub mod offline_keys;
pub mod offline_transfer;
pub mod phone;
pub mod phone_maintenance;
mod private_key_export;
pub mod profile_fs;
pub mod protocol;
pub mod public_history;
pub mod recovery_phrase_file;
pub mod replace_phone;
pub mod solana_nonce;
pub mod solana_token;
pub mod storage;
pub mod transactions;
pub mod transfer_journal;
pub mod tron_transfer;

use thiserror::Error;

#[derive(Debug, Error)]
pub enum Error {
    #[error("Invalid input: {0}")]
    Invalid(&'static str),
    #[error("{message}")]
    ImportInput {
        code: &'static str,
        message: &'static str,
    },
    #[error("Authentication failed: wrong factor, password, or modified data")]
    Authentication,
    #[error("This action requires an authenticated phone")]
    PhoneRequired,
    #[error("Storage operation failed ({:?})", .0.kind())]
    Io(#[from] std::io::Error),
    #[error("Invalid or unsupported document")]
    Json(#[from] serde_json::Error),
    #[error("Network request failed")]
    Network,
    #[error("{message}")]
    Tpm {
        code: &'static str,
        message: &'static str,
    },
    #[error("This asset and address are already in WalletVault as {0}.")]
    DuplicateRecord(String),
}

pub type Result<T> = std::result::Result<T, Error>;

impl Error {
    /// Stable identifiers contain no user input and are safe for activity logs.
    pub fn code(&self) -> &'static str {
        match self {
            Self::Io(error) if error.kind() == std::io::ErrorKind::NotFound => "FILE_NOT_FOUND",
            Self::Io(error) if error.kind() == std::io::ErrorKind::PermissionDenied => "FILE_UNREADABLE",
            Self::Io(_) => "STORAGE_UNAVAILABLE",
            Self::Json(_) => "DOCUMENT_INVALID_JSON",
            Self::Network => "RPC_UNAVAILABLE",
            Self::Tpm { code, .. } | Self::ImportInput { code, .. } => code,
            Self::DuplicateRecord(_) => "RECORD_ADDRESS_DUPLICATE",
            Self::Authentication => "APPROVAL_REJECTED",
            Self::PhoneRequired => "PHONE_REQUIRED",
            Self::Invalid(message) => match *message {
                "Full backup JSON document is incomplete" => "BACKUP_INCOMPLETE_JSON",
                "Full backup JSON document is invalid" => "BACKUP_INVALID_JSON",
                "Document is not a full WalletVault backup" => "BACKUP_NOT_WALLETVAULT",
                "Full backup magic does not match" => "BACKUP_MAGIC_MISMATCH",
                "Full backup format version is unsupported" => "BACKUP_UNSUPPORTED_VERSION",
                "Full backup structure is invalid" => "BACKUP_INVALID_STRUCTURE",
                "Full backup content encoding is invalid" => "BACKUP_INVALID_CONTENT",
                "EVM address checksum does not match" => "ADDRESS_CHECKSUM_INVALID",
                "provider response too large" => "RPC_RESPONSE_TOO_LARGE",
                "provider log range is too large" => "RPC_LOG_RANGE_TOO_LARGE",
                "provider limits prevented a complete history page" => "EVM_HISTORY_LIMITED",
                "provider rate limit reached (429); wait or check your provider plan" => "RPC_RATE_LIMITED",
                "provider rejected access (401/403); check API credentials and account restrictions" => "RPC_ACCESS_DENIED",
                "Recovery phrase must contain 24 valid English words with a valid checksum" => "RECOVERY_PHRASE_INVALID",
                "Recovery phrase does not match the enrolled phrase for this profile" => "RECOVERY_PHRASE_MISMATCH",
                "The recovery phrase and original WalletVault PIN do not match this profile" => "RECOVERY_CREDENTIALS_MISMATCH",
                "Stored wallet record failed integrity validation" => "RECORD_INTEGRITY_FAILED",
                "Wallet record credential does not match this profile" => "TPM_RECORD_CREDENTIAL_MISMATCH",
                "Wallet record phone binding does not match this profile" => "TPM_PHONE_BINDING_MISMATCH",
                "The recipient is a known burn address" => "RECIPIENT_BURN_ADDRESS",
                "Backup file is damaged" => "BACKUP_CONTENT_DAMAGED",
                "The WalletVault PC password was not accepted for this backup" => "BACKUP_PASSWORD_NOT_ACCEPTED",
                "The protected Monero view state is unreadable or belongs to another wallet; restore it from a valid protected backup before continuing" => "MONERO_VIEW_STATE_INVALID",
                "Saved Monero exchange sessions could not be read" => "MONERO_EXCHANGE_STATUS_UNREADABLE",
                "TPM approval response must contain 12 Base32 characters" | "Verification response packet is invalid" => "VERIFY_RESPONSE_INVALID",
                "WalletVault PC password is incorrect, or the vault credential is damaged" => "PASSWORD_NOT_ACCEPTED",
                "Restore requires an empty, unpaired WalletVault profile. Existing wallet data will not be overwritten." => "RESTORE_PROFILE_NOT_EMPTY",
                _ if message.contains("session expired") || message.contains("approval expired") => "APPROVAL_EXPIRED",
                _ if message.contains("TPM") && (message.contains("not available") || message.contains("requires Windows")) => "TPM_UNAVAILABLE",
                _ => "INVALID_INPUT",
            },
        }
    }
}

pub mod service;

pub mod usb_return;

// Stage-4 feasibility build only. Not linked into ordinary apps or file parsers.
#[cfg(feature = "tpm-short")]
pub mod tpm_short;

#[cfg(feature = "tpm-short")]
pub mod verify_batch;

#[cfg(feature = "tpm-short")]
pub mod tpm_native;

#[cfg(feature = "tpm-short")]
pub mod tpm_profile;

#[cfg(feature = "tpm-short")]
mod pc_only;

pub mod organization;

pub mod app_reset;
