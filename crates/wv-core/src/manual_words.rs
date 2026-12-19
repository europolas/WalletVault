//! Human transcription of complete binary messages. CRC detects mistakes only;
//! cryptographic authentication belongs to Noise. These are not wallet recovery seeds.
use crate::{Error, Result};
use zeroize::Zeroizing;
const MAX: usize = 256;
const ALPHABET: &[u8; 32] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

fn pack(payload: &[u8]) -> Result<Zeroizing<Vec<u8>>> {
    if payload.is_empty() || payload.len() > MAX {
        return Err(Error::Invalid("invalid response length"));
    }
    let mut bytes = Zeroizing::new(vec![3]);
    bytes.extend_from_slice(&(payload.len() as u16).to_le_bytes());
    bytes.extend_from_slice(payload);
    let checksum = crc32fast::hash(&bytes).to_le_bytes();
    bytes.extend_from_slice(&checksum);
    Ok(bytes)
}
fn indices(bytes: &[u8], width: usize) -> Zeroizing<Vec<u16>> {
    let mut output = Zeroizing::new(Vec::new());
    let (mut value, mut bits) = (0u32, 0usize);
    for byte in bytes {
        value = (value << 8) | *byte as u32;
        bits += 8;
        while bits >= width {
            bits -= width;
            output.push(((value >> bits) & ((1 << width) - 1)) as u16);
        }
        value &= (1 << bits) - 1;
    }
    if bits > 0 {
        output.push((value << (width - bits)) as u16);
    }
    output
}
fn unpack(symbols: &[u16], width: usize) -> Result<Zeroizing<Vec<u8>>> {
    if symbols.is_empty() || symbols.len() > (MAX + 8) * 8 / width + 1 {
        return Err(Error::Invalid("response too large"));
    }
    let mut bytes = Zeroizing::new(Vec::new());
    let (mut value, mut bits) = (0u32, 0usize);
    for symbol in symbols {
        value = (value << width) | *symbol as u32;
        bits += width;
        while bits >= 8 {
            bits -= 8;
            bytes.push(((value >> bits) & 255) as u8);
        }
        value &= (1 << bits) - 1;
    }
    if value != 0 || bytes.len() < 8 || bytes[0] != 3 {
        return Err(Error::Invalid("noncanonical response encoding"));
    }
    let size = u16::from_le_bytes([bytes[1], bytes[2]]) as usize;
    let total = size + 7;
    if size == 0
        || size > MAX
        || bytes.len() < total
        || bytes.len() > total + 1
        || bytes[total..].iter().any(|b| *b != 0)
        || symbols.len() != (total * 8).div_ceil(width)
    {
        return Err(Error::Invalid("response framing mismatch"));
    }
    if crc32fast::hash(&bytes[..total - 4]).to_le_bytes() != bytes[total - 4..total] {
        return Err(Error::Invalid("response checksum mismatch"));
    }
    Ok(Zeroizing::new(bytes[3..3 + size].to_vec()))
}
pub fn words(payload: &[u8]) -> Result<String> {
    let list = bip39::Language::English.word_list();
    let symbols = indices(&pack(payload)?, 11);
    let mut text = String::from("WV3W");
    for n in symbols.iter() {
        text.push(' ');
        text.push_str(list[*n as usize]);
    }
    Ok(text)
}
/// First 60 bits of a pairing receipt, without the full-message prefix or CRC.
pub(crate) fn pairing_code(tag: &[u8; 32]) -> Zeroizing<String> {
    Zeroizing::new(
        indices(&tag[..8], 5)
            .iter()
            .take(12)
            .map(|&n| ALPHABET[n as usize] as char)
            .collect(),
    )
}
pub fn code(payload: &[u8]) -> Result<String> {
    let symbols = indices(&pack(payload)?, 5);
    let mut text = String::from("WV3C ");
    for (i, n) in symbols.iter().enumerate() {
        if i > 0 && i % 4 == 0 {
            text.push(' ');
        }
        text.push(ALPHABET[*n as usize] as char);
    }
    Ok(text)
}
pub fn decode(text: &str) -> Result<Zeroizing<Vec<u8>>> {
    if text.len() > 4096 {
        return Err(Error::Invalid("response text too long"));
    }
    let (kind, body) = text
        .trim()
        .split_once(char::is_whitespace)
        .ok_or(Error::Invalid("missing WV3W or WV3C prefix"))?;
    let mut symbols = Zeroizing::new(Vec::new());
    if kind.eq_ignore_ascii_case("WV3W") {
        let list = bip39::Language::English.word_list();
        for word in body.split_whitespace() {
            let word = Zeroizing::new(word.to_ascii_lowercase());
            symbols.push(
                list.binary_search(&word.as_str())
                    .map_err(|_| Error::Invalid("unknown response word"))? as u16,
            );
        }
        unpack(&symbols, 11)
    } else if kind.eq_ignore_ascii_case("WV3C") {
        for ch in body
            .bytes()
            .filter(|c| !c.is_ascii_whitespace() && *c != b'-')
        {
            symbols.push(
                ALPHABET
                    .iter()
                    .position(|c| *c == ch.to_ascii_uppercase())
                    .ok_or(Error::Invalid("invalid Base32 response character"))?
                    as u16,
            );
        }
        unpack(&symbols, 5)
    } else {
        Err(Error::Invalid("unknown manual response version"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn lengths_roundtrip_and_tampering() {
        for n in 1..=MAX {
            let bytes: Vec<_> = (0..n).map(|i| (i * 73 + n) as u8).collect();
            assert_eq!(&*decode(&words(&bytes).unwrap()).unwrap(), &bytes);
            assert_eq!(&*decode(&code(&bytes).unwrap()).unwrap(), &bytes);
            let mut changed = code(&bytes).unwrap();
            changed.replace_range(5..6, if &changed[5..6] == "A" { "B" } else { "A" });
            assert!(decode(&changed).is_err());
        }
        assert!(decode("WV3W unknown response words").is_err());
        assert!(decode("WV3C A").is_err());
        assert!(decode("WV2C ABCD").is_err());
        assert!(words(&[]).is_err());
        assert!(words(&vec![0; MAX + 1]).is_err());
    }
}
