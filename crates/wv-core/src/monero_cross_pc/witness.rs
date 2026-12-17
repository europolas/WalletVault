use super::*;
#[derive(Clone, Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub(super) struct Claim {
    pub id: String,
    pub serialized: String,
    pub height: u64,
    pub coinbase: bool,
    pub block_hash: String,
}
impl Claim {
    pub fn watched(&self) -> Result<Watched> {
        let o = output(&self.serialized)?;
        if output_id(&o) != self.id {
            return Err(Error::Authentication);
        }
        Ok(Watched {
            serialized: self.serialized.clone(),
            height: self.height,
            coinbase: self.coinbase,
            legacy: false,
        })
    }
    pub fn same_output(&self, w: &Watched) -> Result<bool> {
        Ok(!w.legacy
            && w.height == self.height
            && w.coinbase == self.coinbase
            && same(&output(&self.serialized)?, &output(&w.serialized)?))
    }
}
// The official adapter deliberately strips payment-id/arbitrary-data metadata.
// Compare every economic/ownership/index/unlock field; never trust metadata bytes.
fn same(a: &WalletOutput, b: &WalletOutput) -> bool {
    a.transaction() == b.transaction()
        && a.index_in_transaction() == b.index_in_transaction()
        && a.index_on_blockchain() == b.index_on_blockchain()
        && a.key() == b.key()
        && a.key_offset() == b.key_offset()
        && a.commitment().amount == b.commitment().amount
        && a.commitment().mask == b.commitment().mask
        && a.additional_timelock() == b.additional_timelock()
        && a.subaddress() == b.subaddress()
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct TxWitness {
    pruned: String,
    prunable_hash: String,
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
struct BlockWitness {
    block: String,
    transactions: Vec<TxWitness>,
    first_ringct_index: u64,
}
#[derive(Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(deny_unknown_fields)]
pub(super) struct OutputBatch {
    pub claims: Vec<Claim>,
    blocks: Vec<BlockWitness>,
}
fn read_block(encoded: &str) -> Result<Block> {
    let bytes = decode(encoded)?;
    let mut reader = bytes.as_slice();
    // The SDK's general Block parser permits a consensus maximum far larger
    // than a private exchange file. Bound the vector BEFORE any reservation.
    let header = monero_wallet::block::BlockHeader::read(&mut reader).map_err(fail)?;
    let miner = Transaction::read(&mut reader).map_err(fail)?;
    let count =
        usize::try_from(<u64 as monero_wallet::io::VarInt>::read(&mut reader).map_err(fail)?)
            .map_err(fail)?;
    if count > 10_000 || count > reader.len() / 32 || reader.len() != count * 32 {
        return Err(Error::Authentication);
    }
    let transactions = reader.as_chunks::<32>().0.to_vec();
    let b = Block::new(header, miner, transactions).ok_or(Error::Authentication)?;
    if b.transactions.len() > 10_000 {
        return Err(Error::Authentication);
    }
    Ok(b)
}
fn charge(budget: &mut usize, bytes: usize) -> Result<()> {
    *budget = budget.checked_sub(bytes).ok_or(Error::Invalid(
        "Monero block witnesses exceed one exchange batch; choose fewer outputs",
    ))?;
    Ok(())
}
fn pruned_transactions(
    p: &Provider,
    hashes: &[[u8; 32]],
    budget: &mut usize,
) -> Result<Vec<TxWitness>> {
    // Request public transaction bytes, never an address/view/spend key. A pruned
    // own node can serve these witnesses; full historical proofs are unnecessary.
    let (client, mut url) = crate::balances::client(p)?;
    url.set_path(&format!(
        "{}/get_transactions",
        url.path().trim_end_matches('/')
    ));
    let mut result = vec![];
    for hashes in hashes.chunks(32) {
        let response=client.post(url.clone()).json(&json!({"txs_hashes":hashes.iter().map(hex::encode).collect::<Vec<_>>(),"decode_as_json":false,"prune":true})).send().map_err(fail)?.error_for_status().map_err(fail)?;
        let mut bytes = vec![];
        response
            .take((MAX_PLAIN * 2 + 1) as u64)
            .read_to_end(&mut bytes)
            .map_err(fail)?;
        if bytes.len() > MAX_PLAIN * 2 {
            return Err(Error::Invalid(
                "Monero witness response exceeds the bounded batch limit",
            ));
        }
        let value: Value = serde_json::from_slice(&bytes)?;
        let txs = value["txs"].as_array().ok_or(Error::Network)?;
        if value["status"] != "OK" || txs.len() != hashes.len() {
            return Err(Error::Network);
        }
        for (tx, hash) in txs.iter().zip(hashes) {
            if tx["tx_hash"] != hex::encode(hash) || tx["in_pool"] == true {
                return Err(Error::Authentication);
            }
            let raw = tx["pruned_as_hex"]
                .as_str()
                .filter(|s| !s.is_empty())
                .or_else(|| tx["as_hex"].as_str())
                .ok_or(Error::Network)?;
            let raw = hex::decode(raw).map_err(fail)?;
            let h = tx["prunable_hash"]
                .as_str()
                .ok_or(Error::Network)?
                .to_owned();
            charge(
                budget,
                raw.len()
                    .saturating_mul(4)
                    .div_ceil(3)
                    .saturating_add(h.len())
                    .saturating_add(128),
            )?;
            result.push(TxWitness {
                pruned: encode(&raw),
                prunable_hash: h,
            });
        }
    }
    Ok(result)
}
impl BlockWitness {
    fn export(d: &Daemon, p: &Provider, block: Block, budget: &mut usize) -> Result<Self> {
        if block.transactions.len() > 10_000 {
            return Err(Error::Invalid(
                "Monero block has too many transactions for this bounded exchange",
            ));
        }
        let encoded = encode(&block.serialize());
        charge(budget, encoded.len().saturating_add(128))?;
        let txs = pruned_transactions(p, &block.transactions, budget)?;
        let first = futures::executor::block_on(d.output_indexes(block.miner_transaction().hash()))
            .map_err(fail)?;
        let first_ringct_index = *first.first().ok_or(Error::Network)?;
        Ok(Self {
            block: encoded,
            transactions: txs,
            first_ringct_index,
        })
    }
    fn parse(&self) -> Result<ScannableBlock> {
        let block = read_block(&self.block)?;
        if block.transactions.len() != self.transactions.len()
            || block.miner_transaction().version() != 2
        {
            return Err(Error::Invalid(
                "Cross-PC Monero witnesses require modern RingCT blocks",
            ));
        }
        let mut transactions = vec![];
        for (witness, hash) in self.transactions.iter().zip(&block.transactions) {
            let raw = decode(&witness.pruned)?;
            let mut bytes = raw.as_slice();
            let tx = Transaction::<Pruned>::read(&mut bytes).map_err(fail)?;
            let prunable: [u8; 32] = hex::decode(&witness.prunable_hash)
                .map_err(fail)?
                .try_into()
                .map_err(fail)?;
            if !bytes.is_empty()
                || tx.version() != 2
                || tx.hash_with_prunable_hash(prunable) != Some(*hash)
            {
                return Err(Error::Authentication);
            }
            transactions.push(tx);
        }
        Ok(ScannableBlock {
            block,
            transactions,
            output_index_for_first_ringct_output: Some(self.first_ringct_index),
        })
    }
}
impl OutputBatch {
    pub fn export(watch: &Watch, p: &Provider, ids: &[String]) -> Result<Self> {
        if ids.len() > MAX_OUTPUTS
            || ids.iter().collect::<std::collections::HashSet<_>>().len() != ids.len()
        {
            return Err(Error::Invalid(
                "Choose at most 64 distinct Monero outputs for one exchange",
            ));
        }
        let mut claims = vec![];
        let mut blocks = BTreeMap::new();
        let d = daemon(p)?;
        let mut budget = MAX_PLAIN;
        let height = futures::executor::block_on(d.latest_block_number()).map_err(fail)? as u64 + 1;
        let selected = watch
            .outputs
            .iter()
            .filter(|(id, _)| ids.is_empty() || ids.contains(id))
            .collect::<Vec<_>>();
        if selected.is_empty()
            || selected.len() > MAX_OUTPUTS
            || (!ids.is_empty() && selected.len() != ids.len())
        {
            return Err(Error::Invalid(
                "Choose 1 to 64 known Monero outputs; no output may be silently omitted",
            ));
        }
        for (id, watched) in selected {
            let o = output(&watched.serialized)?;
            charge(
                &mut budget,
                watched
                    .serialized
                    .len()
                    .saturating_add(id.len())
                    .saturating_add(256),
            )?;
            if watched.legacy || !unlocked(watched, &o, height) {
                return Err(Error::Invalid(
                    "Monero exchange only accepts mature unlocked RingCT outputs",
                ));
            }
            if let std::collections::btree_map::Entry::Vacant(entry) = blocks.entry(watched.height)
            {
                let b = futures::executor::block_on(
                    d.block_by_number(usize::try_from(watched.height).map_err(fail)?),
                )
                .map_err(fail)?;
                entry.insert(BlockWitness::export(&d, p, b, &mut budget)?);
            }
            let b = read_block(&blocks[&watched.height].block)?;
            claims.push(Claim {
                id: id.clone(),
                serialized: watched.serialized.clone(),
                height: watched.height,
                coinbase: watched.coinbase,
                block_hash: hex::encode(b.hash()),
            });
        }
        validate_claims_live(&claims, p)?;
        Ok(Self {
            claims,
            blocks: blocks.into_values().collect(),
        })
    }
    pub fn verify(&self, watch: &Watch) -> Result<Vec<WalletOutput>> {
        if self.claims.is_empty()
            || self.claims.len() > MAX_OUTPUTS
            || self.blocks.is_empty()
            || self.blocks.len() > self.claims.len()
        {
            return Err(Error::Authentication);
        }
        let mut scanner = Scanner::new(pair(watch)?);
        // Same recoverable fixed look-ahead as official view-only scanning.
        for account in 0..=1 {
            for index in 0..=20 {
                if let Some(sub) = SubaddressIndex::new(account, index) {
                    scanner.register_subaddress(sub);
                }
            }
        }
        for (account, index) in &watch.subaddresses {
            if let Some(sub) = SubaddressIndex::new(*account, *index) {
                scanner.register_subaddress(sub);
            }
        }
        let mut found = BTreeMap::new();
        let mut block_meta = BTreeMap::new();
        let mut observed_keys = std::collections::HashSet::new();
        for witness in &self.blocks {
            let block = witness.parse()?;
            let height = block.block.number() as u64;
            let hash = hex::encode(block.block.hash());
            let miner = block.block.miner_transaction().hash();
            if block_meta.insert(height, (hash, miner)).is_some() {
                return Err(Error::Authentication);
            }
            for o in scanner
                .scan(block)
                .map_err(fail)?
                .ignore_additional_timelock()
            {
                if !observed_keys.insert(o.key().compress().to_bytes())
                    || found.insert(output_id(&o), o).is_some()
                {
                    return Err(Error::Invalid("Duplicate Monero output keys or identifiers; refusing a possible burning-bug output"));
                }
            }
        }
        let mut used = std::collections::HashSet::new();
        let mut used_blocks = std::collections::HashSet::new();
        let mut verified = vec![];
        for claim in &self.claims {
            let advertised = output(&claim.serialized)?;
            let actual = found.get(&claim.id).ok_or(Error::Authentication)?;
            let (block_hash, miner) = block_meta.get(&claim.height).ok_or(Error::Authentication)?;
            if !used.insert(&claim.id)
                || claim.block_hash != *block_hash
                || claim.coinbase != (actual.transaction() == *miner)
                || !same(&advertised, actual)
                || claim.id != output_id(actual)
            {
                return Err(Error::Authentication);
            }
            for (known_id, known) in &watch.outputs {
                if known_id != &claim.id && output(&known.serialized)?.key() == actual.key() {
                    return Err(Error::Invalid(
                        "Monero output key was already observed under a different transaction",
                    ));
                }
            }
            // Additional lock is authenticated by the raw transaction. Global
            // index/maturity/mainnet inclusion still require fresh online checks.
            if actual.additional_timelock() != Timelock::None && !claim.coinbase {
                return Err(Error::Invalid(
                    "Additionally timelocked Monero outputs are unsupported for cross-PC signing",
                ));
            }
            used_blocks.insert(claim.height);
            verified.push(actual.clone());
        }
        if used_blocks.len() != self.blocks.len() {
            return Err(Error::Authentication);
        }
        Ok(verified)
    }
}
pub(super) fn validate_claims_live(claims: &[Claim], p: &Provider) -> Result<()> {
    let d = daemon(p)?;
    let mut blocks = BTreeMap::new();
    let mut tx_indexes = BTreeMap::new();
    for claim in claims {
        let o = output(&claim.serialized)?;
        if let std::collections::btree_map::Entry::Vacant(entry) = blocks.entry(claim.height) {
            entry.insert(
                futures::executor::block_on(
                    d.block_by_number(usize::try_from(claim.height).map_err(fail)?),
                )
                .map_err(fail)?,
            );
        }
        let block = &blocks[&claim.height];
        if hex::encode(block.hash()) != claim.block_hash
            || claim.coinbase != (o.transaction() == block.miner_transaction().hash())
            || (!claim.coinbase && !block.transactions.contains(&o.transaction()))
        {
            return Err(Error::Invalid(
                "Monero output witness is no longer in the selected node's chain",
            ));
        }
        if let std::collections::btree_map::Entry::Vacant(entry) = tx_indexes.entry(o.transaction())
        {
            entry.insert(
                futures::executor::block_on(d.output_indexes(o.transaction())).map_err(fail)?,
            );
        }
        if tx_indexes[&o.transaction()]
            .get(usize::try_from(o.index_in_transaction()).map_err(fail)?)
            != Some(&o.index_on_blockchain())
        {
            return Err(Error::Authentication);
        }
        let live = futures::executor::block_on(d.ringct_outputs(&[o.index_on_blockchain()]))
            .map_err(fail)?;
        let live = live.first().ok_or(Error::Network)?;
        if !live.unlocked
            || live.block_number as u64 != claim.height
            || live.transaction != o.transaction()
            || live.key != o.key().compress()
            || live.commitment != o.commitment().commit()
        {
            return Err(Error::Authentication);
        }
    }
    Ok(())
}
pub(super) fn validate_rings_live(signing: &Signing, p: &Provider) -> Result<()> {
    let d = daemon(p)?;
    for ring in signing.rings.values() {
        let indexes = ring.decoys().positions();
        let outputs = futures::executor::block_on(d.ringct_outputs(&indexes)).map_err(fail)?;
        if outputs.len() != ring.decoys().ring().len() {
            return Err(Error::Authentication);
        }
        for (live, expected) in outputs.iter().zip(ring.decoys().ring()) {
            if !live.unlocked
                || live.key.decompress() != Some(expected[0])
                || live.commitment != expected[1]
            {
                return Err(Error::Invalid(
                    "Monero ring member or commitment changed; prepare a new payment",
                ));
            }
        }
    }
    Ok(())
}
