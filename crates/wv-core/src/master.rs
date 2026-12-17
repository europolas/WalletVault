//! One user PC password for the complete WalletVault. Record keys/salts are
//! independent random encryption material, never independently chosen passwords.
use crate::{crypto::*, format::*, storage::*, Error, Result};
use serde::{Deserialize, Serialize};
use std::path::Path;
use uuid::Uuid;
use zeroize::Zeroizing;
#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Credential {
    pub id: Uuid,
    version: u32,
    kdf: String,
    salt: String,
    nonce: String,
    ciphertext: String,
}
pub struct Master {
    pub id: Uuid,
    token: Zeroizing<String>,
}
impl Master {
    /// Explicit onboarding step. Never replace an existing credential.
    pub fn create(root: &Path, password: &str) -> Result<Self> {
        if crate::profile_fs::exists(root.join("vault.credential")) {
            return Err(Error::Invalid(
                "WalletVault PC password is already set; use Change password",
            ));
        }
        Self::create_or_load(root, password)
    }
    pub fn require_configured(root: &Path) -> Result<()> {
        if !crate::profile_fs::exists(root.join("vault.credential")) {
            return Err(Error::Invalid(
                "Create the WalletVault PC password in Phone & security first",
            ));
        }
        Credential::read(root).map(|_| ())
    }
    pub fn token(&self) -> &str {
        &self.token
    }
    pub fn load(root: &Path, password: &str) -> Result<Self> {
        Credential::read(root)?.unlock(password)
    }
    pub fn for_file(root: &Path, password: &str, file: &VaultFile) -> Result<Self> {
        let master = Self::load(root, password)?;
        if file.header.credential_id != Some(master.id) {
            return Err(Error::Invalid(
                "Record does not belong to this WalletVault credential",
            ));
        }
        Ok(master)
    }
    pub fn create_or_load(root: &Path, password: &str) -> Result<Self> {
        if crate::profile_fs::exists(root.join("vault.credential")) {
            return Self::load(root, password);
        }
        if !Store::new(root)?.list()?.is_empty() {
            return Err(Error::Invalid(
                "This fresh-start version requires an empty WalletVault profile",
            ));
        }
        let key = random_key();
        let credential = Credential::seal(Uuid::new_v4(), &key, password)?;
        atomic_create(
            &root.join("vault.credential"),
            &serde_json::to_vec(&credential)?,
        )?;
        Ok(Self {
            id: credential.id,
            token: Zeroizing::new(encode(key.as_ref())),
        })
    }
}
impl Credential {
    fn context(&self) -> Result<Vec<u8>> {
        Ok(serde_json::to_vec(&(
            "WalletVault/master-credential/v1",
            self.version,
            self.id,
            &self.kdf,
            &self.salt,
            &self.nonce,
        ))?)
    }
    pub fn read(root: &Path) -> Result<Self> {
        let c: Self = serde_json::from_slice(&bounded_read(&root.join("vault.credential"), 4096)?)?;
        c.validate()?;
        Ok(c)
    }
    pub(crate) fn validate(&self) -> Result<()> {
        if self.version != 1
            || self.kdf != KDF_PROFILE
            || decode(&self.salt)?.len() != 16
            || decode(&self.nonce)?.len() != 24
            || decode(&self.ciphertext)?.len() != 48
        {
            return Err(Error::Authentication);
        }
        Ok(())
    }
    pub fn unlock(&self, password: &str) -> Result<Master> {
        self.validate()?;
        if password.len() > 1024 {
            return Err(Error::Authentication);
        }
        let key = derive(password.as_bytes(), &decode(&self.salt)?)?;
        self.unlock_derived(&key)
    }
    pub(crate) fn encoded_salt(&self) -> &str {
        &self.salt
    }
    pub(crate) fn unlock_derived(&self, key: &[u8; 32]) -> Result<Master> {
        self.validate()?;
        let nonce: [u8; 24] = decode(&self.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let secret =
            decrypt(key, &nonce, &decode(&self.ciphertext)?, &self.context()?).map_err(|_| {
                Error::Invalid(
                    "WalletVault PC password is incorrect, or the vault credential is damaged",
                )
            })?;
        if secret.len() != 32 {
            return Err(Error::Authentication);
        }
        Ok(Master {
            id: self.id,
            token: Zeroizing::new(encode(&secret)),
        })
    }
    fn seal(id: Uuid, secret: &[u8; 32], password: &str) -> Result<Self> {
        if !(12..=1024).contains(&password.len()) {
            return Err(Error::Invalid(
                "WalletVault PC password must contain 12 to 1024 UTF-8 bytes",
            ));
        }
        let mut c = Self {
            id,
            version: 1,
            kdf: KDF_PROFILE.into(),
            salt: encode(&random_key()[..16]),
            nonce: encode(&random_key()[..24]),
            ciphertext: String::new(),
        };
        let key = derive(password.as_bytes(), &decode(&c.salt)?)?;
        let nonce: [u8; 24] = decode(&c.nonce)?
            .try_into()
            .map_err(|_| Error::Authentication)?;
        c.ciphertext = encode(&encrypt(&key, &nonce, secret, &c.context()?)?);
        Ok(c)
    }
}
pub fn change_password(root: &Path, old: &str, new: &str) -> Result<()> {
    let master = Master::load(root, old)?;
    let secret = Zeroizing::new(decode(master.token())?);
    let secret: &[u8; 32] = secret
        .as_slice()
        .try_into()
        .map_err(|_| Error::Authentication)?;
    let credential = Credential::seal(master.id, secret, new)?;
    atomic_replace(
        &root.join("vault.credential"),
        &serde_json::to_vec(&credential)?,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn one_password_is_enforced_and_changing_it_keeps_one_shared_secret() {
        let dir = tempfile::TempDir::new().unwrap();
        let original =
            Master::create_or_load(dir.path(), "Synthetic common password 2026").unwrap();
        assert!(Master::create_or_load(dir.path(), "Different record password 2026").is_err());
        assert!(change_password(
            dir.path(),
            "Wrong original password",
            "New common password 2026"
        )
        .is_err());
        change_password(
            dir.path(),
            "Synthetic common password 2026",
            "New common password 2026",
        )
        .unwrap();
        assert!(Master::load(dir.path(), "Synthetic common password 2026").is_err());
        let updated = Master::load(dir.path(), "New common password 2026").unwrap();
        assert_eq!(updated.id, original.id);
        assert_eq!(updated.token(), original.token());
    }
}

#[cfg(test)]
mod onboarding_tests {
    use super::*;
    #[test]
    fn explicit_password_precedes_phone_and_cannot_replace_existing_credential() {
        let dir = tempfile::TempDir::new().unwrap();
        assert!(Master::require_configured(dir.path()).is_err());
        assert!(crate::manual_service::execute(
            crate::service::Request::Pair {
                root: dir.path().into(),
                host: String::new()
            },
            &mut |_| panic!("unconfigured pairing emitted a challenge"),
            &mut |_| panic!("unconfigured pairing requested approval")
        )
        .is_err());
        assert!(Master::create(dir.path(), "short").is_err());
        Master::create(dir.path(), "Synthetic explicit onboarding password").unwrap();
        let original = std::fs::read(dir.path().join("vault.credential")).unwrap();
        assert!(Master::create(dir.path(), "Another synthetic onboarding password").is_err());
        assert!(Master::load(dir.path(), "Incorrect common password").is_err());
        assert_eq!(
            original,
            std::fs::read(dir.path().join("vault.credential")).unwrap()
        );
        Master::require_configured(dir.path()).unwrap();
    }
}
