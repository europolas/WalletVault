use crate::{Error, Result};
use serde::{Deserialize, Serialize};
use uuid::Uuid;
use zeroize::{Zeroize, ZeroizeOnDrop};

pub const MAX_DOCUMENT: usize = 2 * 1024 * 1024;
pub const MAX_KEYS: usize = 512;
pub const VERSION: u32 = 1;

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum Network {
    Bitcoin,
    Ethereum,
    Solana,
    Tron,
    Base,
    Arbitrum,
    Monero,
}

impl Network {
    pub fn chain_id(&self) -> Option<u64> {
        match self {
            Self::Ethereum => Some(1),
            Self::Base => Some(8453),
            Self::Arbitrum => Some(42161),
            _ => None,
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Asset {
    pub network: Network,
    pub symbol: String,
    pub contract: Option<String>,
    pub decimals: u8,
}

#[derive(Clone, Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub struct SecretRecord {
    pub id: String,
    pub label: String,
    pub private_key: String,
    #[zeroize(skip)]
    pub asset: Asset,
    pub address: String,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct PublicRecord {
    pub id: String,
    pub label: String,
    pub asset: Asset,
    pub address: String,
}

impl From<&SecretRecord> for PublicRecord {
    fn from(value: &SecretRecord) -> Self {
        Self {
            id: value.id.clone(),
            label: value.label.clone(),
            asset: value.asset.clone(),
            address: value.address.clone(),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Metadata {
    pub name: String,
    pub records: Vec<PublicRecord>,
}

impl Metadata {
    pub fn validate(&self) -> Result<()> {
        if self.name.trim().is_empty() || self.name.len() > 128 {
            return Err(Error::Invalid(
                "wallet name must contain 1 to 128 UTF-8 bytes",
            ));
        }
        if self.records.is_empty() || self.records.len() > MAX_KEYS {
            return Err(Error::Invalid("wallet must contain 1 to 512 records"));
        }
        let mut ids = std::collections::HashSet::new();
        for record in &self.records {
            Uuid::parse_str(&record.id).map_err(|_| Error::Invalid("invalid record id"))?;
            if !ids.insert(&record.id) || record.label.len() > 128 || record.address.len() > 128 {
                return Err(Error::Invalid("duplicate id or oversized record"));
            }
            validate_asset(&record.asset)?;
            crate::addresses::validate_address(&record.asset.network, &record.address)?;
        }
        Ok(())
    }
}

pub fn validate_asset(asset: &Asset) -> Result<()> {
    if asset.symbol.is_empty()
        || asset.symbol.len() > 20
        || !asset
            .symbol
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '-')
        || asset.decimals > 30
    {
        return Err(Error::Invalid("invalid symbol or decimals"));
    }
    if let Some(contract) = &asset.contract {
        if matches!(asset.network, Network::Bitcoin | Network::Monero) {
            return Err(Error::Invalid(
                "this network does not support token contracts",
            ));
        }
        crate::addresses::validate_address(&asset.network, contract)?;
    } else {
        let (symbol, decimals) = match asset.network {
            Network::Bitcoin => ("BTC", 8),
            Network::Solana => ("SOL", 9),
            Network::Tron => ("TRX", 6),
            Network::Monero => ("XMR", 12),
            _ => ("ETH", 18),
        };
        if asset.symbol != symbol || asset.decimals != decimals {
            return Err(Error::Invalid("native asset symbol or decimals mismatch"));
        }
    }
    Ok(())
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct OuterHeader {
    pub magic: String,
    pub version: u32,
    pub vault_id: Uuid,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub credential_id: Option<Uuid>,
    pub wallet_id: Uuid,
    #[serde(default = "strict_recovery")]
    pub recovery_policy: String,
    pub revision: u64,
    pub factor_epoch: u32,
    pub nonce: String,
    pub metadata: Metadata,
    /// Omitted for existing v1 records so their authenticated byte representation stays unchanged.
    #[serde(default, skip_serializing_if = "is_false")]
    pub phone_only: bool,
}

impl OuterHeader {
    pub fn validate(&self) -> Result<()> {
        #[cfg(feature = "tpm-short")]
        let is_tpm = matches!(
            self.version,
            crate::tpm_short::FILE_VERSION | crate::pc_only::FILE_VERSION
        );
        #[cfg(not(feature = "tpm-short"))]
        let is_tpm = false;
        if self.magic != "WalletVault"
            || (self.version != VERSION && self.version != crate::offline_keys::VERSION && !is_tpm)
        {
            return Err(Error::Invalid("unsupported WalletVault format"));
        }
        if self.version == crate::offline_keys::VERSION && self.phone_only {
            return Err(Error::Invalid(
                "offline-created files cannot use the phone-only role",
            ));
        }
        if self.credential_id.is_some()
            && ((self.version != crate::offline_keys::VERSION && !is_tpm)
                || self.phone_only
                || self.recovery_policy != "strict_pin")
        {
            return Err(Error::Authentication);
        }
        #[cfg(feature = "tpm-short")]
        if self.version == crate::pc_only::FILE_VERSION && self.credential_id.is_none() {
            return Err(Error::Authentication);
        }
        if self.revision == 0 || self.factor_epoch == 0 {
            return Err(Error::Invalid("invalid revision or factor epoch"));
        }
        if !["strict_pin", "no_factor_backup"].contains(&self.recovery_policy.as_str()) {
            return Err(Error::Invalid("unsupported recovery policy"));
        }
        if self.metadata.records.len() != 1 {
            return Err(Error::Invalid(
                "version 1 uses one independently encrypted shard per private key",
            ));
        }
        self.metadata.validate()
    }
}

fn strict_recovery() -> String {
    "strict_pin".into()
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct VaultFile {
    pub header: OuterHeader,
    pub ciphertext: String,
}

impl VaultFile {
    pub fn parse(bytes: &[u8]) -> Result<Self> {
        if bytes.len() > MAX_DOCUMENT {
            return Err(Error::Invalid("document too large"));
        }
        let file: Self = serde_json::from_slice(bytes)?;
        file.header.validate()?;
        if crate::crypto::decode(&file.header.nonce)?.len() != 24
            || crate::crypto::decode(&file.ciphertext)?.len() < 16
        {
            return Err(Error::Invalid("invalid nonce or ciphertext length"));
        }
        if file.header.version == crate::offline_keys::VERSION {
            crate::offline_keys::validate(&file)?;
        }
        #[cfg(feature = "tpm-short")]
        if file.header.version == crate::tpm_short::FILE_VERSION {
            crate::tpm_short::LabRecord::from_vault(&file)?;
        }
        #[cfg(feature = "tpm-short")]
        if file.header.version == crate::pc_only::FILE_VERSION {
            crate::pc_only::validate_record(&file)?;
        }
        Ok(file)
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct InnerHeader {
    pub version: u32,
    pub wallet_id: Uuid,
    pub recovery_policy: String,
    pub vault_id: Uuid,
    pub revision: u64,
    pub metadata_hash: String,
    pub kdf_profile: String,
    pub salt: String,
    pub nonce: String,
    #[serde(default, skip_serializing_if = "is_false")]
    pub phone_only: bool,
}

pub(crate) fn is_false(value: &bool) -> bool {
    !*value
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct InnerFile {
    pub header: InnerHeader,
    pub ciphertext: String,
}

pub fn digest(bytes: &[u8]) -> String {
    use sha2::Digest;
    hex::encode(sha2::Sha256::digest(bytes))
}
