//! Compact binary key-release approval. Same full X-Wing KEMs and TPM K2/auth.
//! Financial intent + full-plan digest are authenticated; the PC validates the
//! full typed plan. This is NOT a financial transaction signature by the phone.
use super::*;
use serde_json::{json, Value};

pub const PROTOCOL: &str = "WalletVault/TPMCompact/1";
pub const PREFIX: &str = "WVQ4:";
pub const MAX_QR: usize = 2953; // QR version 40, byte mode, ECC L. Never fragment.
const MAGIC: &[u8; 4] = b"WVQ4";
pub(crate) fn validate_response_code(response: &str) -> Result<()> {
    if response.len() != 12
        || !response
            .bytes()
            .all(|b| b.is_ascii_uppercase() || (b'2'..=b'7').contains(&b))
    {
        return Err(Error::Invalid(
            "Enter exactly 12 Base32 characters without a prefix",
        ));
    }
    Ok(())
}
const FIELDS: &[&str] = &[
    "recipient",
    "amount",
    "fee",
    "rollup_l1_fee_additional",
    "rent",
    "create_associated_account",
    "destination_token_account",
    "energy_limit",
    "bandwidth_estimate",
    "activation_estimate",
    "tron_fees_estimated",
    "expires_unix_ms",
    "change",
    "rbf",
    "private_scan_state_in_qr",
    // Append-only wire IDs. Older phone builds reject these new fields rather
    // than silently approving a durable-nonce payment as a recent-blockhash one.
    "durable_nonce_account",
    "durable_nonce_value",
    "valid_until_nonce_changes",
    "exchange_session",
    "encrypted_request_hash",
    "output_count",
    // Append only. Older phones must refuse a new destination.
    "change_address",
];
fn validate_exchange_summary(
    record: &PublicRecord,
    summary: &Value,
    purpose: u8,
    hash: &[u8; 32],
) -> Result<()> {
    let fields = ["exchange_session", "encrypted_request_hash", "output_count"];
    if purpose != 7 {
        if fields.iter().any(|k| summary.get(*k).is_some()) {
            return Err(Error::Authentication);
        }
        return Ok(());
    }
    let exchange = crate::monero_transfer::ExchangeApproval {
        session_id: Uuid::parse_str(
            summary["exchange_session"]
                .as_str()
                .ok_or(Error::Authentication)?,
        )
        .map_err(|_| Error::Authentication)?,
        request_hash: summary["encrypted_request_hash"]
            .as_str()
            .ok_or(Error::Authentication)?
            .into(),
        output_count: u32::try_from(
            summary["output_count"]
                .as_u64()
                .ok_or(Error::Authentication)?,
        )
        .map_err(|_| Error::Authentication)?,
    };
    exchange.validate(record)?;
    if summary.as_object().ok_or(Error::Authentication)?.len() != 7
        || hex::decode(digest(&serde_json::to_vec(&exchange)?))
            .map_err(|_| Error::Authentication)?
            .as_slice()
            != hash
    {
        return Err(Error::Authentication);
    }
    Ok(())
}
fn validate_nonce_summary(record: &PublicRecord, summary: &Value, purpose: u8) -> Result<()> {
    let fields = [
        "durable_nonce_account",
        "durable_nonce_value",
        "valid_until_nonce_changes",
        "nonce_authority",
    ];
    let count = fields
        .iter()
        .filter(|field| summary.get(**field).is_some())
        .count();
    if count == 0 {
        return Ok(());
    }
    if count != fields.len()
        || record.asset.network != Network::Solana
        || purpose != 4
        || summary["valid_until_nonce_changes"] != true
        || summary["nonce_authority"] != record.address
    {
        return Err(Error::Authentication);
    }
    for field in ["durable_nonce_account", "durable_nonce_value"] {
        let text = summary[field].as_str().ok_or(Error::Authentication)?;
        if bs58::decode(text)
            .into_vec()
            .map_err(|_| Error::Authentication)?
            .len()
            != 32
        {
            return Err(Error::Authentication);
        }
    }
    if summary["durable_nonce_account"] == record.address {
        return Err(Error::Authentication);
    }
    Ok(())
}

struct Writer(Vec<u8>);
impl Writer {
    fn fixed(&mut self, bytes: &[u8], size: usize) -> Result<()> {
        if bytes.len() != size {
            return Err(Error::Authentication);
        }
        self.0.extend_from_slice(bytes);
        Ok(())
    }
    fn hex(&mut self, text: &str) -> Result<()> {
        self.fixed(&hex::decode(text).map_err(|_| Error::Authentication)?, 32)
    }
    fn b64(&mut self, text: &str, size: usize) -> Result<()> {
        self.fixed(&decode(text)?, size)
    }
    fn text(&mut self, text: &str) -> Result<()> {
        if text.len() > 128 {
            return Err(Error::Invalid("Compact QR text exceeds bounds"));
        }
        self.0.push(text.len() as u8);
        self.0.extend_from_slice(text.as_bytes());
        Ok(())
    }
    fn u64(&mut self, n: u64) {
        self.0.extend_from_slice(&n.to_be_bytes());
    }
}
struct Reader<'a> {
    bytes: &'a [u8],
    at: usize,
}
impl<'a> Reader<'a> {
    fn take(&mut self, n: usize) -> Result<&'a [u8]> {
        let end = self
            .at
            .checked_add(n)
            .filter(|e| *e <= self.bytes.len())
            .ok_or(Error::Authentication)?;
        let out = &self.bytes[self.at..end];
        self.at = end;
        Ok(out)
    }
    fn byte(&mut self) -> Result<u8> {
        Ok(self.take(1)?[0])
    }
    fn u64(&mut self) -> Result<u64> {
        Ok(u64::from_be_bytes(
            self.take(8)?
                .try_into()
                .map_err(|_| Error::Authentication)?,
        ))
    }
    fn text(&mut self) -> Result<String> {
        let n = self.byte()? as usize;
        if n > 128 {
            return Err(Error::Authentication);
        }
        Ok(std::str::from_utf8(self.take(n)?)
            .map_err(|_| Error::Authentication)?
            .into())
    }
    fn hex(&mut self) -> Result<String> {
        Ok(hex::encode(self.take(32)?))
    }
    fn b64(&mut self, n: usize) -> Result<String> {
        Ok(encode(self.take(n)?))
    }
    fn uuid(&mut self) -> Result<Uuid> {
        Uuid::from_slice(self.take(16)?).map_err(|_| Error::Authentication)
    }
}
fn network_id(n: &Network) -> u8 {
    match n {
        Network::Bitcoin => 0,
        Network::Ethereum => 1,
        Network::Solana => 2,
        Network::Tron => 3,
        Network::Base => 4,
        Network::Arbitrum => 5,
        Network::Monero => 6,
    }
}
fn network(id: u8) -> Result<Network> {
    Ok(match id {
        0 => Network::Bitcoin,
        1 => Network::Ethereum,
        2 => Network::Solana,
        3 => Network::Tron,
        4 => Network::Base,
        5 => Network::Arbitrum,
        6 => Network::Monero,
        _ => return Err(Error::Authentication),
    })
}
fn native(n: &Network) -> (&'static str, u8) {
    match n {
        Network::Bitcoin => ("BTC", 8),
        Network::Solana => ("SOL", 9),
        Network::Tron => ("TRX", 6),
        Network::Monero => ("XMR", 12),
        _ => ("ETH", 18),
    }
}
fn operation(n: u8) -> Result<&'static str> {
    Ok(match n {
        0 => "verify",
        1 => "import_key",
        2 => "monero_view",
        3 => "change_vault_password",
        4 | 5 => "sign_transfer",
        6 => "export_private_key",
        7 => "monero_exchange_images",
        _ => return Err(Error::Authentication),
    })
}

#[derive(Clone)]
pub struct Request {
    pub session_id: Uuid,
    pub desktop_public: String,
    pub source_root_id: String,
    pub recipient_id: String,
    pub counter: u64,
    pub issued_ms: u64,
    pub expires_ms: u64,
    pub vault_id: Uuid,
    pub epoch: u64,
    pub record: PublicRecord,
    wallet_name: Option<String>,
    header_hash: String,
    blob_hash: String,
    purpose: u8,
    plan_hash: [u8; 32],
    summary: Option<Value>,
    kem: String,
    authorization: Capsule,
    tag: String,
}
impl Request {
    pub(crate) fn is_verify(&self) -> bool {
        self.purpose == 0
    }

    pub fn preview(&self) -> Result<Value> {
        let mut display = self.record.clone();
        display.address = crate::addresses::for_display(&display.asset.network, &display.address);
        let mut v = json!({"operation":operation(self.purpose)?,"metadata":{"name":self.wallet_name.as_deref().unwrap_or("WalletVault"),"records":[display]}});
        if let Some(summary) = &self.summary {
            v[if self.purpose == 7 {
                "exchange"
            } else {
                "transfer"
            }] = summary.clone();
            v["allow_recent_blockhash_refresh"] = json!(self.purpose == 5);
            v["full_plan_hash"] = json!(hex::encode(self.plan_hash));
        }
        Ok(v)
    }
    pub fn allows_recent_blockhash_refresh(&self) -> bool {
        self.purpose == 5
    }
    fn context(&self) -> Result<Vec<u8>> {
        auth_context(
            &self.header_hash,
            &self.desktop_public,
            &self.recipient_id,
            &self.blob_hash,
        )
    }
    fn financial_hash(&self) -> Result<[u8; 32]> {
        financial_descriptor_digest(self.vault_id, self.epoch, &self.record)
    }
    fn unsigned(&self) -> Result<Vec<u8>> {
        let mut w = Writer(MAGIC.to_vec());
        w.fixed(self.session_id.as_bytes(), 16)?;
        w.hex(&self.desktop_public)?;
        w.hex(&self.source_root_id)?;
        w.hex(&self.recipient_id)?;
        w.u64(self.counter);
        w.u64(self.issued_ms);
        w.fixed(self.vault_id.as_bytes(), 16)?;
        w.u64(self.epoch);
        w.fixed(
            Uuid::parse_str(&self.record.id)
                .map_err(|_| Error::Authentication)?
                .as_bytes(),
            16,
        )?;
        w.0.push(network_id(&self.record.asset.network));
        w.text(&self.record.asset.symbol)?;
        w.0.push(self.record.asset.decimals);
        w.text(self.record.asset.contract.as_deref().unwrap_or(""))?;
        w.text(&self.record.address)?;
        w.hex(&self.header_hash)?;
        w.hex(&self.blob_hash)?;
        w.0.push(self.purpose);
        w.fixed(&self.plan_hash, 32)?;
        if let Some(value) = &self.summary {
            validate_nonce_summary(&self.record, value, self.purpose)?;
            validate_exchange_summary(&self.record, value, self.purpose, &self.plan_hash)?;
            let object = value.as_object().ok_or(Error::Authentication)?;
            // Derive these fields from the capsule-bound source asset, never accept a second copy.
            for (k, expected) in [
                ("network", serde_json::to_value(&self.record.asset.network)?),
                ("symbol", json!(self.record.asset.symbol)),
                ("contract", json!(self.record.asset.contract)),
                ("fee_symbol", json!(native(&self.record.asset.network).0)),
            ] {
                if object.get(k) != Some(&expected) {
                    return Err(Error::Authentication);
                }
            }
            if let Some(change) = object.get("change_address") {
                if change != &json!(self.record.address) {
                    let text = change.as_str().ok_or(Error::Authentication)?;
                    if self.record.asset.network != Network::Bitcoin
                        || self.purpose != 4
                        || !text.starts_with("bc1q")
                        || text.len() != 42
                        || object.get("recipient") == Some(change)
                        || !object
                            .get("change")
                            .and_then(Value::as_str)
                            .is_some_and(|v| v.bytes().any(|b| matches!(b, b'1'..=b'9')))
                    {
                        return Err(Error::Authentication);
                    }
                    crate::addresses::validate_address(&Network::Bitcoin, text)?;
                }
            }
            let mut fields = Vec::new();
            for (k, v) in object {
                if [
                    "network",
                    "symbol",
                    "contract",
                    "fee_symbol",
                    "nonce_authority",
                ]
                .contains(&k.as_str())
                    || (k == "change_address" && v == &json!(self.record.address))
                {
                    continue;
                }
                let id = FIELDS
                    .iter()
                    .position(|f| f == k)
                    .ok_or(Error::Invalid("Unknown compact payment field"))?;
                fields.push((id as u8, v));
            }
            fields.sort_by_key(|f| f.0);
            w.0.push(fields.len() as u8);
            for (id, v) in fields {
                w.0.push(id);
                if matches!(
                    FIELDS[id as usize],
                    "durable_nonce_account" | "durable_nonce_value"
                ) || FIELDS[id as usize] == "recipient"
                    && object.contains_key("durable_nonce_account")
                {
                    // Base58 expands 32 bytes to 43–44 characters. Encode these
                    // typed fields as fixed binary to keep the full hybrid
                    // authorization and SPL/rent details within one QR.
                    w.0.push(5);
                    w.fixed(
                        &bs58::decode(v.as_str().ok_or(Error::Authentication)?)
                            .into_vec()
                            .map_err(|_| Error::Authentication)?,
                        32,
                    )?;
                    continue;
                }
                match v {
                    Value::Null => w.0.push(0),
                    Value::Bool(false) => w.0.push(1),
                    Value::Bool(true) => w.0.push(2),
                    Value::Number(n) => {
                        w.0.push(3);
                        w.u64(n.as_u64().ok_or(Error::Authentication)?);
                    }
                    Value::String(s) => {
                        w.0.push(4);
                        w.text(s)?;
                    }
                    _ => return Err(Error::Authentication),
                }
            }
        } else {
            w.0.push(0);
        }
        w.b64(&self.kem, x_wing::CIPHERTEXT_SIZE)?;
        w.b64(&self.authorization.kem, x_wing::CIPHERTEXT_SIZE)?;
        w.b64(&self.authorization.nonce, 24)?;
        w.b64(&self.authorization.body, 56)?;
        if let Some(name) = &self.wallet_name {
            if !matches!(self.purpose, 0 | 1) || name.trim().is_empty() {
                return Err(Error::Authentication);
            }
            w.text(name)?;
            w.text(&self.record.label)?;
        }
        if w.0.len() + 32 > MAX_QR {
            return Err(Error::Invalid(
                "Daily request cannot fit one QR; no multi-part fallback",
            ));
        }
        Ok(w.0)
    }
    pub fn bytes(&self) -> Result<Vec<u8>> {
        let mut bytes = self.unsigned()?;
        let tag = decode(&self.tag)?;
        if tag.len() != 32 {
            return Err(Error::Authentication);
        }
        bytes.extend(tag);
        Ok(bytes)
    }
    pub fn text(&self) -> Result<String> {
        Ok(json!({"protocol":PROTOCOL,"packet":encode(&self.bytes()?)}).to_string())
    }
    pub fn frames(&self) -> Result<Vec<String>> {
        Ok(vec![format!("{PREFIX}{}", encode(&self.bytes()?))])
    }
    pub(crate) fn from_frame(frame: &str) -> Result<Self> {
        let packet = frame.strip_prefix(PREFIX).ok_or(Error::Authentication)?;
        if packet.len() > MAX_QR.div_ceil(3) * 4 {
            return Err(Error::Authentication);
        }
        Self::from_bytes(&decode(packet)?)
    }
    pub fn parse(text: &str) -> Result<Self> {
        #[derive(Deserialize)]
        #[serde(deny_unknown_fields)]
        struct Wrapper {
            protocol: String,
            packet: String,
        }
        if text.len() > 5000 {
            return Err(Error::Authentication);
        }
        let w: Wrapper = serde_json::from_str(text)?;
        if w.protocol != PROTOCOL {
            return Err(Error::Authentication);
        }
        Self::from_bytes(&decode(&w.packet)?)
    }
    pub fn from_bytes(bytes: &[u8]) -> Result<Self> {
        if bytes.len() > MAX_QR {
            return Err(Error::Authentication);
        }
        let mut r = Reader { bytes, at: 0 };
        if r.take(4)? != MAGIC {
            return Err(Error::Authentication);
        }
        let session_id = r.uuid()?;
        let desktop_public = r.hex()?;
        let source_root_id = r.hex()?;
        let recipient_id = r.hex()?;
        let counter = r.u64()?;
        let issued_ms = r.u64()?;
        let expires_ms = issued_ms.checked_add(TTL_MS).ok_or(Error::Authentication)?;
        let vault_id = r.uuid()?;
        let epoch = r.u64()?;
        let record_id = r.uuid()?;
        let asset_network = network(r.byte()?)?;
        let symbol = r.text()?;
        let decimals = r.byte()?;
        let contract = r.text()?;
        let address = r.text()?;
        let mut record = PublicRecord {
            id: record_id.to_string(),
            label: String::new(),
            address,
            asset: Asset {
                network: asset_network,
                symbol,
                decimals,
                contract: if contract.is_empty() {
                    None
                } else {
                    Some(contract)
                },
            },
        };
        let header_hash = r.hex()?;
        let blob_hash = r.hex()?;
        let purpose = r.byte()?;
        operation(purpose)?;
        let plan_hash = r.take(32)?.try_into().map_err(|_| Error::Authentication)?;
        let count = r.byte()? as usize;
        if count > FIELDS.len() {
            return Err(Error::Authentication);
        }
        let mut values = serde_json::Map::new();
        let mut previous = None;
        for _ in 0..count {
            let id = r.byte()? as usize;
            if id >= FIELDS.len() || previous.is_some_and(|old| old >= id) {
                return Err(Error::Authentication);
            }
            previous = Some(id);
            let v = match r.byte()? {
                0 => Value::Null,
                1 => json!(false),
                2 => json!(true),
                3 => json!(r.u64()?),
                4 => json!(r.text()?),
                5 if matches!(FIELDS[id], "durable_nonce_account" | "durable_nonce_value")
                    || FIELDS[id] == "recipient" && record.asset.network == Network::Solana =>
                {
                    json!(bs58::encode(r.take(32)?).into_string())
                }
                _ => return Err(Error::Authentication),
            };
            values.insert(FIELDS[id].into(), v);
        }
        let summary = if matches!(purpose, 4 | 5 | 7) {
            values.insert(
                "network".into(),
                serde_json::to_value(&record.asset.network)?,
            );
            values.insert("symbol".into(), json!(record.asset.symbol));
            values.insert("contract".into(), json!(record.asset.contract));
            values.insert("fee_symbol".into(), json!(native(&record.asset.network).0));
            if values.contains_key("change") && !values.contains_key("change_address") {
                values.insert("change_address".into(), json!(record.address));
            }
            if values.contains_key("durable_nonce_account") {
                values.insert("nonce_authority".into(), json!(record.address));
            }
            Some(Value::Object(values))
        } else {
            if count != 0 || plan_hash != [0; 32] {
                return Err(Error::Authentication);
            }
            None
        };
        let kem = r.b64(x_wing::CIPHERTEXT_SIZE)?;
        let authorization = Capsule {
            kem: r.b64(x_wing::CIPHERTEXT_SIZE)?,
            nonce: r.b64(24)?,
            body: r.b64(56)?,
        };
        let wallet_name = if matches!(purpose, 0 | 1) && bytes.len() - r.at > 32 {
            let name = r.text()?;
            record.label = r.text()?;
            Some(name)
        } else {
            None
        };
        let tag = r.b64(32)?;
        if r.at != bytes.len() || counter == 0 || epoch == 0 || epoch > u32::MAX as u64 {
            return Err(Error::Authentication);
        }
        Metadata {
            name: wallet_name.clone().unwrap_or_else(|| "WalletVault".into()),
            records: vec![record.clone()],
        }
        .validate()?;
        if purpose == 5 && record.asset.network != Network::Solana {
            return Err(Error::Authentication);
        }
        if let Some(v) = &summary {
            validate_nonce_summary(&record, v, purpose)?;
            validate_exchange_summary(&record, v, purpose, &plan_hash)?;
            if purpose != 7 {
                let to = v["recipient"].as_str().ok_or(Error::Authentication)?;
                crate::addresses::validate_address(&record.asset.network, to)?;
                let amount = v["amount"].as_str().ok_or(Error::Authentication)?;
                if crate::transactions::parse_units(amount, record.asset.decimals)? == "0" {
                    return Err(Error::Authentication);
                }
                crate::transactions::parse_units(
                    v["fee"].as_str().ok_or(Error::Authentication)?,
                    native(&record.asset.network).1,
                )?;
            }
            if plan_hash == [0; 32] {
                return Err(Error::Authentication);
            }
        }
        let out = Self {
            session_id,
            desktop_public,
            source_root_id,
            recipient_id,
            counter,
            issued_ms,
            expires_ms,
            vault_id,
            epoch,
            record,
            wallet_name,
            header_hash,
            blob_hash,
            purpose,
            plan_hash,
            summary,
            kem,
            authorization,
            tag,
        };
        if out.bytes()? != bytes {
            return Err(Error::Authentication);
        }
        Ok(out)
    }
    fn verify_change(&self, store: &PhoneStore) -> Result<()> {
        if let Some(address) = self
            .summary
            .as_ref()
            .and_then(|v| v["change_address"].as_str())
            .filter(|a| *a != self.record.address)
        {
            let id = store
                .change_members
                .get(&digest(address.as_bytes()))
                .ok_or(Error::Authentication)?;
            if self.record.asset.network != Network::Bitcoin
                || !store.reserve_confirmations.contains_key(id)
            {
                return Err(Error::Authentication);
            }
        }
        Ok(())
    }
    fn verify(&self, store: &PhoneStore) -> Result<Zeroizing<Vec<u8>>> {
        self.verify_change(store)?;
        if store.manual_desktops.get(&self.desktop_public) != Some(&true)
            || self.counter
                <= store
                    .manual_counters
                    .get(&self.desktop_public)
                    .copied()
                    .unwrap_or(0)
        {
            return Err(Error::Authentication);
        }
        let channel = Zeroizing::new(decode(
            &store
                .manual_channels
                .get(&self.desktop_public)
                .ok_or(Error::PhoneRequired)?
                .0,
        )?);
        let tag = manual_channel::mac(
            &channel,
            b"WalletVault/TPMCompact/request/v1\0",
            &self.unsigned()?,
        )?;
        if !bool::from(decode(&self.tag)?.ct_eq(tag.as_ref())) {
            return Err(Error::Authentication);
        }
        Ok(channel)
    }
}
fn mask(secret: &[u8], bound: &[u8], r: &Request) -> Result<Zeroizing<u64>> {
    let bytes = mix(
        secret,
        bound,
        b"WalletVault/TPMCompact/response-mask/v1\0",
        &r.bytes()?,
    )?;
    Ok(Zeroizing::new(
        u64::from_be_bytes(bytes[..8].try_into().map_err(|_| Error::Authentication)?) & MASK,
    ))
}
pub fn describe_request(text: &str, store: &PhoneStore) -> Result<Value> {
    let r = Request::parse(text)?;
    r.verify(store)?;
    r.preview()
}
pub struct DesktopSession {
    pub request: Request,
    mask: Zeroizing<u64>,
    file_hash: String,
    started: Instant,
}
impl DesktopSession {
    pub fn start(
        file: &LabRecord,
        action: Action,
        channel: &[u8],
        counter: u64,
        pc_private: &[u8],
    ) -> Result<Self> {
        Self::start_with_display(file, action, channel, counter, pc_private, None)
    }

    pub(crate) fn start_with_display(
        file: &LabRecord,
        action: Action,
        channel: &[u8],
        counter: u64,
        pc_private: &[u8],
        display: Option<&crate::organization::Entry>,
    ) -> Result<Self> {
        file.validate()?;
        action.validate(file)?;
        if channel.len() != 32 || manual_channel::public(pc_private)? != file.issuer {
            return Err(Error::Authentication);
        }
        let (purpose, summary, plan_hash) = match &action {
            Action::Verify => (0, None, [0; 32]),
            Action::Import => (1, None, [0; 32]),
            Action::MoneroView => (2, None, [0; 32]),
            Action::MoneroExchangeImages { exchange } => {
                let mut summary = exchange.summary(&file.header.metadata.records[0])?;
                let r = &file.header.metadata.records[0];
                summary["network"] = serde_json::to_value(&r.asset.network)?;
                summary["symbol"] = json!(r.asset.symbol);
                summary["contract"] = json!(r.asset.contract);
                summary["fee_symbol"] = json!("XMR");
                (
                    7,
                    Some(summary),
                    hex::decode(digest(&serde_json::to_vec(exchange)?))
                        .map_err(|_| Error::Authentication)?
                        .try_into()
                        .map_err(|_| Error::Authentication)?,
                )
            }
            Action::ChangePassword => (3, None, [0; 32]),
            Action::ExportPrivateKey => (6, None, [0; 32]),
            Action::Sign { plan } | Action::SignSolanaFreshBlockhash { plan } => {
                let hash: [u8; 32] = hex::decode(digest(&serde_json::to_vec(plan)?))
                    .map_err(|_| Error::Authentication)?
                    .try_into()
                    .map_err(|_| Error::Authentication)?;
                (
                    if matches!(&action, Action::SignSolanaFreshBlockhash { .. }) {
                        5
                    } else {
                        4
                    },
                    Some(plan.summary(&file.header.metadata.records[0])?),
                    hash,
                )
            }
        };
        let public =
            x_wing::EncapsulationKey::try_from(decode(&file.recipient.public_key)?.as_slice())
                .map_err(|_| Error::Authentication)?;
        let (ct, ss) = public.encapsulate();
        let ss = Zeroizing::new(ss);
        let now = manual_channel::now_ms()?;
        let mut record = file.header.metadata.records[0].clone();
        let wallet_name = if let Some(display) = display.filter(|_| purpose == 0) {
            record.label.clone_from(&display.label);
            Some(display.wallet_name.clone())
        } else if matches!(purpose, 0 | 1) {
            Some(file.header.metadata.name.clone())
        } else {
            record.label.clear();
            None
        };
        let mut request = Request {
            session_id: Uuid::new_v4(),
            desktop_public: file.issuer.clone(),
            source_root_id: file.recipient.source_root_id.clone(),
            recipient_id: file.recipient.id()?,
            counter,
            issued_ms: now,
            expires_ms: now + TTL_MS,
            vault_id: file.header.vault_id,
            epoch: u64::from(file.header.factor_epoch),
            record,
            wallet_name,
            header_hash: digest(&serde_json::to_vec(&file.header)?),
            blob_hash: digest(&decode(&file.tpm_blob)?),
            purpose,
            plan_hash,
            summary,
            kem: encode(ct.as_slice()),
            authorization: file.authorization.clone(),
            tag: String::new(),
        };
        // Verification remains a single QR even for a maximum-length name.
        // The batch review uses the PC's current label even if the wallet name does not fit.
        if display.is_some() && purpose == 0 && request.unsigned().is_err() {
            request.wallet_name = Some("WalletVault".into());
        }
        if purpose == 0 && request.unsigned().is_err() {
            request.wallet_name = None;
            request.record.label.clear();
        }
        request.tag = encode(
            manual_channel::mac(
                channel,
                b"WalletVault/TPMCompact/request/v1\0",
                &request.unsigned()?,
            )?
            .as_ref(),
        );
        Request::from_bytes(&request.bytes()?)?;
        let bound = bound_channel(pc_private, &file.recipient.identity_public, channel)?;
        let mask = mask(ss.as_slice(), bound.as_ref(), &request)?;
        Ok(Self {
            request,
            mask,
            file_hash: file.hash()?,
            started: Instant::now(),
        })
    }
    pub(crate) fn deadline(&self) -> Instant {
        self.started + Duration::from_millis(TTL_MS)
    }
    pub(crate) fn remaining(&self) -> Result<Duration> {
        self.deadline()
            .checked_duration_since(Instant::now())
            .filter(|d| !d.is_zero())
            .ok_or(Error::Invalid("Approval session expired"))
    }
    pub(crate) fn finish_factor(
        self,
        gate: &mut impl SealedKeyGate,
        file: &LabRecord,
        code: &str,
    ) -> Result<Zeroizing<[u8; 32]>> {
        self.remaining()?;
        if self.file_hash != file.hash()? {
            return Err(Error::Authentication);
        }
        let reply = decode_code(code)?;
        let auth = Zeroizing::new((*reply ^ *self.mask).to_be_bytes());
        gate.unseal(&decode(&file.tpm_blob)?, &auth)
    }
    pub fn finish(
        self,
        gate: &mut impl SealedKeyGate,
        file: &LabRecord,
        code: &str,
    ) -> Result<Zeroizing<Vec<u8>>> {
        let key = self.finish_factor(gate, file, code)?;
        file.open_with(&key)
    }
}
pub struct PhoneApproval {
    request: Request,
    code: Zeroizing<String>,
    started: Instant,
}
impl PhoneApproval {
    pub fn open_from_store(text: &str, store: &PhoneStore, pin: &str) -> Result<Self> {
        let started = Instant::now();
        let request = Request::parse(text)?;
        let channel = request.verify(store)?;
        let root = root_for(store, pin, &request.source_root_id)?;
        let private = private(&root)?;
        if digest(private.encapsulation_key().to_bytes().as_slice()) != request.recipient_id {
            return Err(Error::Authentication);
        }
        let ct: x_wing::Ciphertext = decode(&request.kem)?
            .as_slice()
            .try_into()
            .map_err(|_| Error::Authentication)?;
        let ss = Zeroizing::new(private.decapsulate(&ct));
        let identity = crate::offline_keys::private(&root)?;
        let bound = bound_channel(identity.as_ref(), &request.desktop_public, &channel)?;
        let mask = mask(ss.as_slice(), bound.as_ref(), &request)?;
        let value = request.authorization.open(
            &private,
            &channel,
            b"WalletVault/TPMShort/object-auth/v1\0",
            &request.context()?,
        )?;
        if value.len() != 40 || !bool::from(value[8..].ct_eq(&request.financial_hash()?)) {
            return Err(Error::Authentication);
        }
        let auth = Zeroizing::new(u64::from_be_bytes(
            value[..8].try_into().map_err(|_| Error::Authentication)?,
        ));
        if *auth > MASK {
            return Err(Error::Authentication);
        }
        let code = encode_code(*auth ^ *mask);
        Ok(Self {
            request,
            code,
            started,
        })
    }
    /// Persist this returned OS-encrypted store BEFORE exposing the code.
    pub fn approve(self, mut store: PhoneStore) -> Result<(PhoneStore, Zeroizing<String>)> {
        if self.started.elapsed() >= Duration::from_millis(TTL_MS) {
            return Err(Error::Authentication);
        }
        self.request.verify(&store)?;
        store
            .manual_counters
            .insert(self.request.desktop_public, self.request.counter);
        Ok((store, self.code))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn one_usb_batch_reviews_and_verifies_two_independent_tpm_records() -> Result<()> {
        use crate::{
            tpm_short::tests::{fixture, PC_PRIVATE, PIN},
            usb_return, verify_batch,
        };
        let (mut gate, store, channel, first) = fixture()?;
        let mut header = first.header.clone();
        header.vault_id = Uuid::new_v4();
        let second = LabRecord::create(
            &mut gate,
            header,
            b"second encrypted payload",
            &first.issuer,
            &channel,
            first.recipient.clone(),
        )?;
        let mut files = [first, second];
        files.sort_unstable_by_key(|file| file.header.vault_id);
        let renamed = crate::organization::Entry {
            wallet_id: files[0].header.wallet_id,
            wallet_name: "Wallet name".into(),
            label: "Renamed on Windows".into(),
        };
        let a = DesktopSession::start_with_display(
            &files[0],
            Action::Verify,
            &channel,
            1,
            &PC_PRIVATE,
            Some(&renamed),
        )?;
        let b = DesktopSession::start(&files[1], Action::Verify, &channel, 2, &PC_PRIVATE)?;
        let mut batch = verify_batch::Batch {
            protocol: verify_batch::PROTOCOL.into(),
            desktop_public: a.request.desktop_public.clone(),
            issued_ms: a.request.issued_ms,
            expires_ms: a.request.expires_ms,
            members: vec![a.request.text()?, b.request.text()?],
        };
        let transport = usb_return::Session::new_authenticated(
            &serde_json::to_string(&batch)?,
            Some(&channel),
        )?;
        let packet = transport.request().text()?;
        let preview = verify_batch::describe(&packet, &store)?;
        assert_eq!(preview.len(), 2);
        assert_eq!(preview[0]["metadata"]["records"][0]["label"], renamed.label);
        assert_eq!(
            preview[1]["metadata"]["records"][0]["label"],
            files[1].header.metadata.records[0].label
        );
        batch.members.swap(0, 1);
        let mut altered = transport.request().clone();
        altered.request = serde_json::to_string(&batch)?;
        assert!(verify_batch::describe(&altered.text()?, &store).is_err());
        let duplicate = [a.request.text()?, a.request.text()?];
        batch.members = duplicate.into();
        let duplicate = usb_return::Session::new_authenticated(
            &serde_json::to_string(&batch)?,
            Some(&channel),
        )?;
        assert!(verify_batch::describe(&duplicate.request().text()?, &store).is_err());
        let (store, file) = verify_batch::approve(&packet, store, PIN)?;
        assert!(verify_batch::describe(&packet, &store).is_err());
        let codes = transport.open(&file)?;
        assert!(transport.open(&file).is_err());
        let (a_code, b_code) = codes.split_once('\n').ok_or(Error::Authentication)?;
        assert_ne!(a_code.len(), codes.len());
        a.finish(&mut gate, &files[0], a_code)?;
        b.finish(&mut gate, &files[1], b_code)?;
        Ok(())
    }

    #[test]
    fn daily_password_approval_over_usb_keeps_the_same_tpm_session() -> Result<()> {
        use crate::tpm_short::tests::{fixture, PC_PRIVATE, PIN};
        use crate::usb_return::{self, Session};

        let (mut gate, store, channel, file) = fixture()?;
        let desktop =
            DesktopSession::start(&file, Action::ChangePassword, &channel, 1, &PC_PRIVATE)?;
        let frame = desktop.request.frames()?.remove(0);
        let inner = Request::from_frame(&frame)?.text()?;
        assert!(Session::new(&inner).is_err());
        let wrong_channel = Session::new_authenticated(&inner, Some(&[0; 32]))?;
        assert!(wrong_channel.request().verify_channel(&store).is_err());
        let transport = Session::new_authenticated(&inner, Some(&channel))?;
        let request = transport.request().text()?;
        transport.request().verify_channel(&store)?;
        assert_eq!(
            describe_request(&inner, &store)?["operation"],
            "change_vault_password"
        );
        assert!(usb_return::seal(&request, "wrong length").is_err());
        let (store, code) = PhoneApproval::open_from_store(&inner, &store, PIN)?.approve(store)?;
        assert!(PhoneApproval::open_from_store(&inner, &store, PIN).is_err());
        let reply = usb_return::seal(&request, &code)?;
        let another = Session::new_authenticated(&inner, Some(&channel))?;
        assert!(another.open(&reply).is_err());
        let returned = transport.open(&reply)?;
        assert_eq!(&*returned, &*code);
        assert!(transport.open(&reply).is_err());
        desktop.finish_factor(&mut gate, &file, &returned)?;
        assert_eq!(gate.calls, 1);
        Ok(())
    }
    #[test]
    fn cross_pc_images_use_real_phone_release_and_emit_private_native_fixture() -> Result<()> {
        use crate::tpm_short::tests::{fixture, PASSWORD, PC_PRIVATE, PIN};
        let (mut gate, store, channel, old_file) = fixture()?;
        let private_key = crate::monero_keys::generate()?.to_string();
        let secret = SecretRecord {
            id: Uuid::new_v4().to_string(),
            label: "Synthetic Monero exchange".into(),
            address: crate::monero_keys::derive_address(&private_key)?,
            private_key,
            asset: Asset {
                network: Network::Monero,
                symbol: "XMR".into(),
                contract: None,
                decimals: 12,
            },
        };
        let mut header = old_file.header.clone();
        header.metadata.records = vec![PublicRecord::from(&secret)];
        let inner = make_inner_for_header(&header, &[secret], PASSWORD)?;
        let file = LabRecord::create(
            &mut gate,
            header,
            &inner,
            &old_file.issuer,
            &channel,
            old_file.recipient.clone(),
        )?;
        let exchange = crate::monero_transfer::ExchangeApproval {
            session_id: Uuid::new_v4(),
            request_hash: hex::encode([0x3c; 32]),
            output_count: 64,
        };
        let session = DesktopSession::start(
            &file,
            Action::MoneroExchangeImages {
                exchange: exchange.clone(),
            },
            &channel,
            1,
            &PC_PRIVATE,
        )?;
        let text = session.request.text()?;
        assert_eq!(session.request.frames()?.len(), 1);
        let preview = describe_request(&text, &store)?;
        assert_eq!(preview["operation"], "monero_exchange_images");
        assert_eq!(
            preview["exchange"]["exchange_session"],
            exchange.session_id.to_string()
        );
        assert!(preview.get("transfer").is_none());
        let mut tampered = Vec::new();
        for which in 0..2 {
            let mut bad = exchange.clone();
            if which == 0 {
                bad.output_count = 63;
            } else {
                bad.request_hash = hex::encode([0x3d; 32]);
            }
            let mut request = session.request.clone();
            let summary = request.summary.as_mut().unwrap();
            summary["output_count"] = json!(bad.output_count);
            summary["encrypted_request_hash"] = json!(bad.request_hash);
            request.plan_hash = hex::decode(digest(&serde_json::to_vec(&bad)?))
                .unwrap()
                .try_into()
                .unwrap();
            let changed = request.text()?;
            assert!(PhoneApproval::open_from_store(&changed, &store, PIN).is_err());
            tampered.push(changed);
        }
        if let Ok(path) = std::env::var("WALLETVAULT_SYNTHETIC_XMR_EXCHANGE_FIXTURE") {
            let fixture = json!({"synthetic_only":true,"request":text,"store":serde_json::to_string(&store)?,"pin":PIN,"expected_exchange":exchange.summary(&file.header.metadata.records[0])?,"tampered_count_request":tampered[0],"tampered_hash_request":tampered[1]});
            crate::storage::atomic_create(
                std::path::Path::new(&path),
                &serde_json::to_vec(&fixture)?,
            )?;
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                assert_eq!(std::fs::metadata(&path)?.permissions().mode() & 0o077, 0);
            }
        }
        let (_, code) = PhoneApproval::open_from_store(&text, &store, PIN)?.approve(store)?;
        session.finish(&mut gate, &file, &code)?;
        assert_eq!(gate.calls, 1);
        Ok(())
    }
    #[test]
    fn cross_pc_images_are_a_distinct_bounded_digest_bound_privacy_approval() -> Result<()> {
        let mut r = request(Network::Monero, false)?;
        let exchange = crate::monero_transfer::ExchangeApproval {
            session_id: Uuid::new_v4(),
            request_hash: hex::encode([27; 32]),
            output_count: 64,
        };
        r.purpose = 7;
        r.plan_hash = hex::decode(digest(&serde_json::to_vec(&exchange)?))
            .unwrap()
            .try_into()
            .unwrap();
        let mut summary = exchange.summary(&r.record)?;
        summary["network"] = json!("monero");
        summary["symbol"] = json!("XMR");
        summary["contract"] = Value::Null;
        summary["fee_symbol"] = json!("XMR");
        r.summary = Some(summary);
        let bytes = r.bytes()?;
        assert!(bytes.len() <= MAX_QR);
        let parsed = Request::from_bytes(&bytes)?;
        let preview = parsed.preview()?;
        assert_eq!(preview["operation"], "monero_exchange_images");
        assert_eq!(preview["exchange"]["output_count"], 64);
        assert_eq!(
            preview["exchange"]["encrypted_request_hash"],
            exchange.request_hash
        );
        assert!(preview.get("transfer").is_none());
        for field in ["exchange_session", "encrypted_request_hash", "output_count"] {
            let mut wrong = r.clone();
            wrong.summary.as_mut().unwrap()[field] = match field {
                "output_count" => json!(63),
                "exchange_session" => json!(Uuid::new_v4()),
                _ => json!(hex::encode([28; 32])),
            };
            assert!(wrong.bytes().is_err());
        }
        let mut wrong = r.clone();
        wrong.purpose = 4;
        assert!(wrong.bytes().is_err());
        let mut wrong = r.clone();
        wrong.record.asset.network = Network::Solana;
        assert!(wrong.bytes().is_err());
        Ok(())
    }
    #[test]
    fn private_key_export_has_distinct_authenticated_purpose_and_one_qr() -> Result<()> {
        use crate::tpm_short::tests::{fixture, PC_PRIVATE, PIN};
        let (mut gate, store, channel, file) = fixture()?;
        let session =
            DesktopSession::start(&file, Action::ExportPrivateKey, &channel, 1, &PC_PRIVATE)?;
        let text = session.request.text()?;
        assert_eq!(session.request.frames()?.len(), 1);
        assert_eq!(
            describe_request(&text, &store)?["operation"],
            "export_private_key"
        );
        if let Ok(path) = std::env::var("WALLETVAULT_SYNTHETIC_EXPORT_FIXTURE") {
            let usb = crate::usb_return::Session::new_authenticated(&text, Some(&channel))?;
            crate::storage::atomic_create(
                std::path::Path::new(&path),
                &serde_json::to_vec(
                    &json!({"synthetic_only":true,"request":text,"usb_request":usb.request().text()?,"store":serde_json::to_string(&store)?,"pin":PIN}),
                )?,
            )?;
        }
        assert!(PhoneApproval::open_from_store(&text, &store, "00000000").is_err());
        let mut changed = session.request.clone();
        changed.purpose = 0;
        assert!(PhoneApproval::open_from_store(&changed.text()?, &store, PIN).is_err());
        let (updated, code) = PhoneApproval::open_from_store(&text, &store, PIN)?.approve(store)?;
        assert_eq!(code.len(), 12);
        assert!(PhoneApproval::open_from_store(&text, &updated, PIN).is_err());
        let verify = DesktopSession::start(&file, Action::Verify, &channel, 2, &PC_PRIVATE)?;
        assert!(verify.finish(&mut gate, &file, &code).is_err());
        let inner = session.finish(&mut gate, &file, &code)?;
        assert!(!inner.is_empty());
        Ok(())
    }
    #[test]
    fn offline_clock_skew_keeps_full_decryption_replay_and_monotonic_deadlines() -> Result<()> {
        use crate::tpm_short::tests::{fixture, PC_PRIVATE, PIN};
        let (mut gate, mut store, channel, file) = fixture()?;
        for (index, pc_time) in [946684800000, 4102444800000].into_iter().enumerate() {
            let session = manual_channel::with_test_wall_clock(pc_time, || {
                DesktopSession::start(
                    &file,
                    Action::Verify,
                    &channel,
                    index as u64 + 1,
                    &PC_PRIVATE,
                )
            })?;
            let text = session.request.text()?;
            let mut expired_phone = PhoneApproval::open_from_store(&text, &store, PIN)?;
            expired_phone.started = Instant::now() - Duration::from_secs(601);
            assert!(expired_phone
                .approve(serde_json::from_slice(&serde_json::to_vec(&store)?)?)
                .is_err());
            let (updated, code) =
                PhoneApproval::open_from_store(&text, &store, PIN)?.approve(store)?;
            assert!(PhoneApproval::open_from_store(&text, &updated, PIN).is_err());
            assert!(!session.finish(&mut gate, &file, &code)?.is_empty());
            store = updated;
        }
        assert_eq!(gate.calls, 2);
        let mut expired_pc =
            DesktopSession::start(&file, Action::Verify, &channel, 3, &PC_PRIVATE)?;
        let (_, code) = PhoneApproval::open_from_store(&expired_pc.request.text()?, &store, PIN)?
            .approve(store)?;
        expired_pc.started = Instant::now() - Duration::from_secs(601);
        assert!(expired_pc.finish(&mut gate, &file, &code).is_err());
        assert_eq!(
            gate.calls, 2,
            "Expired PC sessions never attempt TPM unseal"
        );
        Ok(())
    }
    fn request(network: Network, token: bool) -> Result<Request> {
        let from_key = crate::phone::generate_private_key(&network)?;
        let to_key = crate::phone::generate_private_key(&network)?;
        let from = crate::addresses::derive_address(&network, &from_key)?;
        let to = crate::addresses::derive_address(&network, &to_key)?;
        let (symbol, decimals) = native(&network);
        let record = PublicRecord {
            id: Uuid::new_v4().to_string(),
            label: String::new(),
            address: from.clone(),
            asset: Asset {
                network: network.clone(),
                symbol: if token {
                    "MAXIMUM-TOKEN-SYMBOL".into()
                } else {
                    symbol.into()
                },
                decimals: if token { 30 } else { decimals },
                contract: if token { Some(to.clone()) } else { None },
            },
        };
        let mut summary = json!({"network":network,"symbol":record.asset.symbol,"contract":record.asset.contract,"fee_symbol":symbol,"recipient":to,"amount":"0.000000000000000000000000000001","fee":"0.000001"});
        if !token {
            summary["amount"] = json!("1");
        }
        match network {
            Network::Bitcoin => {
                summary["change"] = json!("0.00001");
                summary["change_address"] = json!(from);
                summary["rbf"] = json!(true);
                summary["rollup_l1_fee_additional"] = json!(false);
            }
            Network::Solana if token => {
                summary["create_associated_account"] = json!(true);
                summary["rent"] = json!("0.00203928");
                summary["destination_token_account"] =
                    json!(crate::solana_token::associated(&from, &to)?);
                summary["rollup_l1_fee_additional"] = json!(false);
            }
            Network::Tron => {
                summary["energy_limit"] = json!("100");
                summary["bandwidth_estimate"] = json!("0.3");
                summary["activation_estimate"] = json!("1");
                summary["expires_unix_ms"] = json!(u64::MAX);
                summary["tron_fees_estimated"] = json!(true);
            }
            Network::Monero => {
                summary["private_scan_state_in_qr"] = json!(false);
            }
            _ => {
                summary["rollup_l1_fee_additional"] = json!(network == Network::Base);
            }
        }
        let now = manual_channel::now_ms()?;
        Ok(Request {
            wallet_name: None,
            session_id: Uuid::new_v4(),
            desktop_public: hex::encode([1; 32]),
            source_root_id: hex::encode([2; 32]),
            recipient_id: hex::encode([3; 32]),
            counter: u64::MAX,
            issued_ms: now,
            expires_ms: now + TTL_MS,
            vault_id: Uuid::new_v4(),
            epoch: u32::MAX.into(),
            record,
            header_hash: hex::encode([4; 32]),
            blob_hash: hex::encode([5; 32]),
            purpose: 4,
            plan_hash: [6; 32],
            summary: Some(summary),
            kem: encode(&[7; x_wing::CIPHERTEXT_SIZE]),
            authorization: Capsule {
                kem: encode(&[8; x_wing::CIPHERTEXT_SIZE]),
                nonce: encode(&[9; 24]),
                body: encode(&[10; 56]),
            },
            tag: encode(&[11; 32]),
        })
    }
    #[test]
    fn change_requires_exact_reviewed_phone_member_and_one_frame() -> Result<()> {
        let mut r = request(Network::Bitcoin, false)?;
        let other = request(Network::Bitcoin, false)?.record.address;
        let mut store = PhoneStore::default();
        r.verify_change(&store)?;
        r.summary.as_mut().unwrap()["change_address"] = json!(other);
        let wire = r.bytes()?;
        let decoded = Request::from_bytes(&wire)?;
        assert_eq!(decoded.preview()?, r.preview()?);
        assert!(decoded.verify_change(&store).is_err());
        let id = Uuid::new_v4();
        store.change_members.insert(digest(other.as_bytes()), id);
        assert!(decoded.verify_change(&store).is_err());
        store.reserve_confirmations.insert(id, "b".repeat(64));
        decoded.verify_change(&store)?;
        r.summary.as_mut().unwrap()["change"] = json!("0");
        assert!(r.bytes().is_err());
        Ok(())
    }
    #[test]
    fn durable_nonce_summary_is_authenticated_bounded_and_has_no_refresh_permission() -> Result<()>
    {
        for token in [false, true] {
            let mut r = request(Network::Solana, token)?;
            let authority = r.record.address.clone();
            let summary = r.summary.as_mut().unwrap();
            summary["durable_nonce_account"] = json!(bs58::encode([71; 32]).into_string());
            summary["durable_nonce_value"] = json!(bs58::encode([72; 32]).into_string());
            summary["nonce_authority"] = json!(authority);
            summary["valid_until_nonce_changes"] = json!(true);
            let bytes = r.bytes()?;
            eprintln!("nonce compact token={token} binary={}", bytes.len());
            assert!(bytes.len() <= MAX_QR);
            assert_eq!(r.frames()?.len(), 1);
            let decoded = Request::from_bytes(&bytes)?;
            assert_eq!(decoded.preview()?, r.preview()?);
            assert!(!decoded.allows_recent_blockhash_refresh());
            let mut wrong = r.clone();
            wrong.summary.as_mut().unwrap()["nonce_authority"] =
                json!(bs58::encode([73; 32]).into_string());
            assert!(wrong.bytes().is_err());
            let mut wrong = r.clone();
            wrong.purpose = 5;
            assert!(wrong.bytes().is_err());
            let mut wrong = r.clone();
            wrong
                .summary
                .as_mut()
                .unwrap()
                .as_object_mut()
                .unwrap()
                .remove("durable_nonce_value");
            assert!(wrong.bytes().is_err());
        }
        Ok(())
    }
    #[test]
    fn durable_nonce_payment_uses_real_phone_approval_and_exact_plan_digest() -> Result<()> {
        use crate::tpm_short::tests::{fixture, PC_PRIVATE, PIN};
        let (mut gate, store, channel, file) = fixture()?;
        let record = &file.header.metadata.records[0];
        let plan = crate::transactions::TransferPlan::SolanaDurable {
            transfer: Box::new(crate::solana_nonce::Plan {
                nonce_account: bs58::encode([25; 32]).into_string(),
                payment: Box::new(crate::transactions::TransferPlan::Solana {
                    from: record.address.clone(),
                    to: crate::addresses::derive_address(
                        &Network::Solana,
                        &bs58::encode([24; 32]).into_string(),
                    )?,
                    lamports: 10_000,
                    blockhash: bs58::encode([27; 32]).into_string(),
                    fee_lamports: 5000,
                }),
            }),
        };
        let session = DesktopSession::start(
            &file,
            Action::Sign { plan: plan.clone() },
            &channel,
            1,
            &PC_PRIVATE,
        )?;
        let preview = session.request.preview()?;
        assert_eq!(
            preview["full_plan_hash"],
            digest(&serde_json::to_vec(&plan)?)
        );
        assert_eq!(preview["transfer"]["nonce_authority"], record.address);
        assert_eq!(preview["allow_recent_blockhash_refresh"], false);
        let approval = PhoneApproval::open_from_store(&session.request.text()?, &store, PIN)?;
        let (_, code) = approval.approve(store)?;
        assert_eq!(code.len(), 12);
        session.finish(&mut gate, &file, &code)?;
        assert_eq!(gate.calls, 1);
        Ok(())
    }
    #[test]
    fn durable_nonce_maximum_economic_strings_and_source_labels_fit_one_qr() -> Result<()> {
        let mut r = request(Network::Solana, true)?;
        r.record.address = bs58::encode([255; 32]).into_string();
        r.record.label = "L".repeat(128);
        // Require maximum-length canonical Base58 source, contract and ATA.
        let mut selected = None;
        for index in 0..=255u8 {
            let mut bytes = [254; 32];
            bytes[31] = index;
            let mint = bs58::encode(bytes).into_string();
            let ata = crate::solana_token::associated(&r.record.address, &mint)?;
            if mint.len() == 44 && ata.len() == 44 {
                selected = Some((mint, ata));
                break;
            }
        }
        let (mint, ata) = selected.ok_or(Error::Authentication)?;
        r.record.asset.contract = Some(mint.clone());
        r.record.asset.symbol = "S".repeat(20);
        r.record.asset.decimals = 30;
        Metadata {
            name: "W".repeat(128),
            records: vec![r.record.clone()],
        }
        .validate()?;
        assert_eq!(r.record.address.len(), 44);
        let summary = r.summary.as_mut().unwrap();
        summary["symbol"] = json!(r.record.asset.symbol);
        summary["contract"] = json!(mint);
        summary["recipient"] = json!(bs58::encode([253; 32]).into_string());
        summary["destination_token_account"] = json!(ata);
        summary["amount"] = json!(crate::balances::format_units(&u64::MAX.to_string(), 30)?);
        summary["fee"] = json!(crate::balances::format_units("99999", 9)?);
        summary["rent"] = json!(crate::balances::format_units("9999999", 9)?);
        summary["durable_nonce_account"] = json!(bs58::encode([71; 32]).into_string());
        summary["durable_nonce_value"] = json!(bs58::encode([72; 32]).into_string());
        summary["nonce_authority"] = json!(r.record.address);
        summary["valid_until_nonce_changes"] = json!(true);
        let bytes = r.bytes()?;
        eprintln!("nonce compact maximum bytes={}", bytes.len());
        assert!(bytes.len() <= MAX_QR);
        assert_eq!(r.frames()?.len(), 1);
        let decoded = Request::from_bytes(&bytes)?;
        assert_eq!(decoded.preview()?["transfer"], r.preview()?["transfer"]);
        // Source names/labels are bound by the fixed header digest, not copied
        // into the compact packet; their allowed length cannot expand this QR.
        r.record.label.clear();
        assert_eq!(r.bytes()?, bytes);
        // Even an out-of-schema economic string must fail at the capacity gate,
        // not silently drop fields or fragment an approval.
        r.summary.as_mut().unwrap()["rent"] = json!("9".repeat(128));
        assert!(matches!(
            r.bytes(),
            Err(Error::Invalid(
                "Daily request cannot fit one QR; no multi-part fallback"
            ))
        ));
        Ok(())
    }
    #[test]
    fn source_substitution_valid_mac_replay_expiry_and_wrong_reply_fail() -> Result<()> {
        use crate::tpm_short::tests::{fixture, PC_PRIVATE, PIN};
        let (mut gate, store, channel, file) = fixture()?;
        let session = DesktopSession::start(&file, Action::Verify, &channel, 1, &PC_PRIVATE)?;
        let mut changed = session.request.clone();
        changed.record.address = crate::addresses::derive_address(
            &Network::Solana,
            &bs58::encode([19; 32]).into_string(),
        )?;
        let mut wire = changed.bytes()?;
        let end = wire.len() - 32;
        let tag = manual_channel::mac(
            &channel,
            b"WalletVault/TPMCompact/request/v1\0",
            &wire[..end],
        )?;
        wire[end..].copy_from_slice(tag.as_ref());
        let evil = json!({"protocol":PROTOCOL,"packet":encode(&wire)}).to_string();
        assert!(
            describe_request(&evil, &store).is_ok(),
            "The known-PC MAC is deliberately valid"
        );
        assert!(
            PhoneApproval::open_from_store(&evil, &store, PIN).is_err(),
            "Capsule financial digest must reject source substitution"
        );
        let approval = PhoneApproval::open_from_store(&session.request.text()?, &store, PIN)?;
        let (updated, code) = approval.approve(store)?;
        assert!(PhoneApproval::open_from_store(&session.request.text()?, &updated, PIN).is_err());
        let next = DesktopSession::start(&file, Action::Verify, &channel, 2, &PC_PRIVATE)?;
        assert!(next.finish(&mut gate, &file, &code).is_err());
        assert_eq!(gate.calls, 1);
        let mut expired = DesktopSession::start(&file, Action::Verify, &channel, 3, &PC_PRIVATE)?;
        expired.started = Instant::now() - Duration::from_secs(601);
        assert!(expired.finish(&mut gate, &file, "AAAAAAAAAAAA").is_err());
        assert_eq!(
            gate.calls, 1,
            "Expired sessions must never call the hardware"
        );
        let invalid = DesktopSession::start(&file, Action::Verify, &channel, 4, &PC_PRIVATE)?;
        assert!(invalid.finish(&mut gate, &file, "000000000000").is_err());
        assert_eq!(gate.calls, 1);
        Ok(())
    }
    #[test]
    fn every_supported_network_and_token_intent_fits_one_binary_qr() -> Result<()> {
        for n in [
            Network::Bitcoin,
            Network::Ethereum,
            Network::Base,
            Network::Arbitrum,
            Network::Solana,
            Network::Tron,
            Network::Monero,
        ] {
            for token in [false, true] {
                if token && matches!(n, Network::Bitcoin | Network::Monero) {
                    continue;
                }
                let r = request(n.clone(), token)?;
                let bytes = r.bytes()?;
                eprintln!("capacity {:?} token={} bytes={}", n, token, bytes.len());
                assert!(bytes.len() <= MAX_QR);
                assert_eq!(r.frames()?.len(), 1);
                assert_eq!(Request::from_bytes(&bytes)?.preview()?, r.preview()?);
                for end in [0, 4, 100, bytes.len() - 1] {
                    assert!(Request::from_bytes(&bytes[..end]).is_err());
                }
                let mut trailing = bytes.clone();
                trailing.push(0);
                assert!(Request::from_bytes(&trailing).is_err());
            }
        }
        Ok(())
    }
}
