use ring::hmac;
use subtle::ConstantTimeEq;

pub(super) const PERIOD: u64 = 30;

pub(super) fn base32(bytes: &[u8]) -> String {
    const ALPHABET: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    let mut output = String::new();
    let mut bits = 0;
    let mut buffer = 0u16;
    for byte in bytes {
        buffer = (buffer << 8) | u16::from(*byte);
        bits += 8;
        while bits >= 5 {
            bits -= 5;
            output.push(ALPHABET[((buffer >> bits) & 31) as usize] as char);
        }
    }
    if bits > 0 {
        output.push(ALPHABET[((buffer << (5 - bits)) & 31) as usize] as char);
    }
    output
}

fn code(key: &[u8], step: u64) -> [u8; 6] {
    let key = hmac::Key::new(hmac::HMAC_SHA1_FOR_LEGACY_USE_ONLY, key);
    let digest = hmac::sign(&key, &step.to_be_bytes());
    let bytes = digest.as_ref();
    let offset = usize::from(bytes[19] & 15);
    let mut number = u32::from_be_bytes([
        bytes[offset],
        bytes[offset + 1],
        bytes[offset + 2],
        bytes[offset + 3],
    ]) & 0x7fff_ffff;
    let mut code = [b'0'; 6];
    for digit in code.iter_mut().rev() {
        *digit += (number % 10) as u8;
        number /= 10;
    }
    code
}

pub(super) fn accepted_step(
    key: &[u8],
    response: &str,
    time: u64,
    previous: Option<u64>,
) -> Option<u64> {
    let step = time / PERIOD;
    let candidates = [Some(step), step.checked_sub(1), step.checked_add(1)];
    if response.len() != 6 || !response.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let mut matched = None;
    for candidate in candidates.into_iter().flatten() {
        if bool::from(code(key, candidate).ct_eq(response.as_bytes())) {
            matched = Some(matched.map_or(candidate, |old: u64| old.max(candidate)));
        }
    }
    matched.filter(|value| previous.is_none_or(|prior| value > &prior))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rfc6238_sha1_vectors_skew_and_replay() {
        let secret = b"12345678901234567890"; // RFC 6238 public test material
        for (now, value) in [
            (59, "287082"),
            (1111111109, "081804"),
            (1111111111, "050471"),
            (1234567890, "005924"),
            (2000000000, "279037"),
        ] {
            assert_eq!(accepted_step(secret, value, now, None), Some(now / PERIOD));
            assert_eq!(
                accepted_step(secret, value, now + 30, None),
                Some(now / PERIOD)
            );
            assert_eq!(
                accepted_step(secret, value, now.saturating_sub(30), None),
                Some(now / PERIOD)
            );
            assert_eq!(accepted_step(secret, value, now + 60, None), None);
            assert_eq!(accepted_step(secret, value, now, Some(now / PERIOD)), None);
        }
        assert_eq!(base32(b"foobar"), "MZXW6YTBOI");
    }
}
