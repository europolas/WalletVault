//! Public recipient metadata, not payment authorization. All spends keep phone approval.
use crate::{
    addresses::validate_address,
    format::{validate_asset, Asset, Network},
    storage::{atomic_replace, bounded_read},
    Error, Result,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{collections::HashSet, path::Path};
use uuid::Uuid;
use zeroize::Zeroizing;

pub const FILE: &str = "address-book.dpapi";
const MAX_BYTES: usize = 512 * 1024;
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(deny_unknown_fields)]
pub struct Recipient {
    pub name: String,
    pub asset: Asset,
    pub address: String,
}
impl Recipient {
    pub fn validate(&self) -> Result<()> {
        if self.name.trim() != self.name
            || self.name.is_empty()
            || self.name.chars().count() > 80
            || self.name.chars().any(|c| {
                c.is_control() || matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')
            })
            || self.address.len() > 200
            || self.address.trim() != self.address
        {
            return Err(Error::Invalid("Invalid recipient name or address"));
        }
        validate_asset(&self.asset)?;
        validate_address(&self.asset.network, &self.address)?;
        Ok(())
    }
    fn same_destination(&self, other: &Self) -> bool {
        let evm = matches!(
            self.asset.network,
            Network::Ethereum | Network::Base | Network::Arbitrum
        );
        self.asset.network == other.asset.network
            && self.asset.symbol == other.asset.symbol
            && self.asset.decimals == other.asset.decimals
            && match (&self.asset.contract, &other.asset.contract) {
                (Some(a), Some(b)) if evm => a.eq_ignore_ascii_case(b),
                (a, b) => a == b,
            }
            && if evm {
                self.address.eq_ignore_ascii_case(&other.address)
            } else {
                self.address == other.address
            }
    }
}
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Entry {
    pub id: Uuid,
    #[serde(flatten)]
    pub recipient: Recipient,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Book {
    pub version: u32,
    pub revision: u64,
    pub entries: Vec<Entry>,
}
impl Default for Book {
    fn default() -> Self {
        Self {
            version: 1,
            revision: 0,
            entries: vec![],
        }
    }
}
impl Book {
    pub fn validate(&self) -> Result<()> {
        if self.version != 1 || self.entries.len() > 500 {
            return Err(Error::Invalid("Unsupported or oversized address book"));
        }
        let mut ids = HashSet::new();
        for (i, e) in self.entries.iter().enumerate() {
            e.recipient.validate()?;
            if e.id.is_nil()
                || !ids.insert(e.id)
                || self.entries[..i]
                    .iter()
                    .any(|old| old.recipient.same_destination(&e.recipient))
            {
                return Err(Error::Invalid("Duplicate recipient"));
            }
        }
        Ok(())
    }
}
pub fn decode(bytes: &[u8]) -> Result<Book> {
    if bytes.len() > MAX_BYTES {
        return Err(Error::Invalid("Address book is too large"));
    }
    let book: Book = serde_json::from_slice(bytes)?;
    book.validate()?;
    Ok(book)
}
pub fn load(root: &Path) -> Result<Book> {
    let path = root.join(FILE);
    if !crate::profile_fs::exists(&path) {
        return Ok(Book::default());
    }
    let plain = wv_platform::unprotect_local(&bounded_read(&path, MAX_BYTES + 65536)?)?;
    decode(&plain)
}
fn persist(root: &Path, book: &Book) -> Result<()> {
    book.validate()?;
    let plain = Zeroizing::new(serde_json::to_vec(book)?);
    if plain.len() > MAX_BYTES {
        return Err(Error::Invalid("Address book is too large"));
    }
    atomic_replace(&root.join(FILE), &wv_platform::protect_local(&plain)?)
}
pub fn list(root: &Path) -> Result<Value> {
    Ok(serde_json::to_value(load(root)?)?)
}
pub fn save(
    root: &Path,
    id: Option<Uuid>,
    expected_revision: u64,
    recipient: Recipient,
) -> Result<Value> {
    recipient.validate()?;
    crate::addresses::validate_recipient(&recipient.asset.network, &recipient.address)?;
    let mut book = load(root)?;
    if book.revision != expected_revision {
        return Err(Error::Invalid(
            "Address book changed. Reload it before saving",
        ));
    }
    let id = if let Some(id) = id {
        let entry = book
            .entries
            .iter_mut()
            .find(|e| e.id == id)
            .ok_or(Error::Invalid("Recipient no longer exists"))?;
        entry.recipient = recipient;
        id
    } else {
        let id = Uuid::new_v4();
        book.entries.push(Entry { id, recipient });
        id
    };
    book.revision = book
        .revision
        .checked_add(1)
        .ok_or(Error::Invalid("Address book revision exhausted"))?;
    persist(root, &book)?;
    Ok(json!({"id":id,"revision":book.revision,"standard_approval_required":true}))
}
pub fn delete(root: &Path, id: Uuid, expected_revision: u64) -> Result<Value> {
    let mut book = load(root)?;
    if book.revision != expected_revision {
        return Err(Error::Invalid(
            "Address book changed. Reload it before deleting",
        ));
    }
    let index = book
        .entries
        .iter()
        .position(|e| e.id == id)
        .ok_or(Error::Invalid("Recipient no longer exists"))?;
    book.entries.remove(index);
    book.revision = book
        .revision
        .checked_add(1)
        .ok_or(Error::Invalid("Address book revision exhausted"))?;
    persist(root, &book)?;
    Ok(json!({"deleted":true,"revision":book.revision}))
}
#[cfg(test)]
mod tests {
    use super::*;
    fn person() -> Recipient {
        Recipient {
            name: "Olivia Martin".into(),
            asset: Asset {
                network: Network::Ethereum,
                symbol: "ETH".into(),
                contract: None,
                decimals: 18,
            },
            address: "0x7e5f4552091a69125d5dfcb7b8c2659029395bdf".into(),
        }
    }
    #[test]
    fn crud_reload_revisions_and_duplicate_destinations() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let r = save(dir.path(), None, 0, person())?;
        let id = serde_json::from_value(r["id"].clone())?;
        assert_eq!(load(dir.path())?.entries.len(), 1);
        assert!(save(dir.path(), None, 1, person()).is_err());
        assert!(delete(dir.path(), id, 0).is_err());
        let mut edited = person();
        edited.name = "Renamed".into();
        save(dir.path(), Some(id), 1, edited)?;
        assert_eq!(load(dir.path())?.entries[0].recipient.name, "Renamed");
        delete(dir.path(), id, 2)?;
        assert!(load(dir.path())?.entries.is_empty());
        Ok(())
    }
    #[test]
    fn invalid_network_checksum_spoofed_names_and_unknown_privileges_fail() {
        let mut p = person();
        p.asset.network = Network::Solana;
        assert!(p.validate().is_err());
        p = person();
        p.name = "A\u{202e}B".into();
        assert!(p.validate().is_err());
        p = person();
        p.address = "0x7E5f4552091a69125d5dfcb7b8c2659029395bdf".into();
        assert!(p.validate().is_err());
        let mut value = serde_json::to_value(person()).unwrap();
        value["skip_approval"] = json!(true);
        assert!(serde_json::from_value::<Recipient>(value).is_err());
    }
    #[test]
    fn corrupt_file_is_not_silently_replaced_by_an_empty_book() -> Result<()> {
        let dir = tempfile::tempdir()?;
        crate::profile_fs::write(dir.path().join(FILE), b"damaged")?;
        assert!(load(dir.path()).is_err());
        assert!(save(dir.path(), None, 0, person()).is_err());
        assert_eq!(crate::profile_fs::read(dir.path().join(FILE))?, b"damaged");
        Ok(())
    }
    #[test]
    fn token_case_is_not_a_different_destination_but_chain_and_asset_are() -> Result<()> {
        let dir = tempfile::tempdir()?;
        let mut p = person();
        p.asset.symbol = "USDC".into();
        p.asset.decimals = 6;
        p.asset.contract = Some("0xabcdef1111111111111111111111111111111111".into());
        save(dir.path(), None, 0, p.clone())?;
        p.asset.contract = Some("0xABCDEF1111111111111111111111111111111111".into());
        assert!(save(dir.path(), None, 1, p.clone()).is_err());
        p.asset.network = Network::Base;
        save(dir.path(), None, 1, p)?;
        save(dir.path(), None, 2, person())?;
        assert_eq!(load(dir.path())?.entries.len(), 3);
        Ok(())
    }
}
