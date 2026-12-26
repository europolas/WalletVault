//! Bounded public-node history. Continuations are data, never URLs supplied by a server.
//! No private key or phone response is accepted by this module.
use crate::{
    balances::{client, format_units, response_json, rpc, Provider},
    format::{Network, PublicRecord},
    Error, Result,
};
use base64::Engine;
use serde_json::{json, Value};
#[path = "public_history/evm_logs.rs"]
mod evm_logs;
mod exposure;
#[path = "public_history/solana_rpc.rs"]
mod solana_rpc;
fn list(v: &Value) -> Result<&Vec<Value>> {
    v.as_array().ok_or(Error::Network)
}
fn text<'a>(v: &'a Value, k: &str) -> Result<&'a str> {
    v[k].as_str().ok_or(Error::Network)
}
fn get(http: &reqwest::blocking::Client, url: &reqwest::Url, path: &str) -> Result<Value> {
    let u = format!("{}/{}", url.as_str().trim_end_matches('/'), path);
    response_json(http.get(u).send().map_err(|_| Error::Network)?)
}
fn row(
    txid: &str,
    direction: &str,
    amount: String,
    symbol: &str,
    state: &str,
    time: u64,
    confirmations: u64,
) -> Value {
    json!({"txid":txid,"direction":direction,"amount":amount,"symbol":symbol,"state":state,"time":time,"confirmations":confirmations})
}
fn signed_amount(before: u128, after: u128, decimals: u8) -> Result<(String, &'static str)> {
    Ok((
        format_units(&before.abs_diff(after).to_string(), decimals)?,
        if after > before {
            "Received"
        } else if before > after {
            "Sent"
        } else {
            "Self / activity"
        },
    ))
}
fn tron_address_matches(value: &str, expected: &str) -> bool {
    let Ok(expected) = bs58::decode(expected).with_check(None).into_vec() else {
        return false;
    };
    if expected.len() != 21 || expected[0] != 0x41 {
        return false;
    }
    if value.len() == 42 && value.bytes().all(|b| b.is_ascii_hexdigit()) {
        return hex::decode(value).is_ok_and(|bytes| bytes == expected);
    }
    bs58::decode(value)
        .with_check(None)
        .into_vec()
        .is_ok_and(|bytes| bytes == expected)
}
fn tron_sender(value: &str) -> Option<String> {
    let bytes = if value.len() == 42 && value.bytes().all(|b| b.is_ascii_hexdigit()) {
        hex::decode(value).ok()?
    } else {
        bs58::decode(value).with_check(None).into_vec().ok()?
    };
    if bytes.len() != 21 || bytes[0] != 0x41 {
        return None;
    }
    Some(bs58::encode(bytes).with_check().into_string())
}
pub fn fetch(record: &PublicRecord, provider: &Provider, cursor: Option<&str>) -> Result<Value> {
    crate::format::validate_asset(&record.asset)?;
    crate::addresses::validate_address(&record.asset.network, &record.address)?;
    if record.asset.network != provider.network {
        return Err(Error::Authentication);
    }
    if cursor.is_some_and(|c| {
        c.len() > 2048
            || !c
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_' || b == b'=')
    }) {
        return Err(Error::Invalid("invalid history cursor"));
    }
    crate::balances::probe(provider)?;
    let (http, url) = client(provider)?;
    let address = &record.address;
    let mut entries = vec![];
    match record.asset.network {
 Network::Solana=>{
  let (signatures,next)=if let Some(mint)=&record.asset.contract {
    // Incoming SPL transfers reference token accounts, often not the owner.
    // Include the deterministic ATA even after closure, plus current auxiliary
    // classic-token accounts. Keep a separate continuation for every account.
    let accounts=rpc(&http,&url,"getTokenAccountsByOwner",json!([address,{"mint":mint},{"encoding":"jsonParsed","commitment":"confirmed"}]))?;
    let mut owned=std::collections::BTreeSet::from([crate::solana_token::associated(address,mint)?]);
    for account in list(&accounts["value"])? {
      let info=&account["account"]["data"]["parsed"]["info"];
      if info["owner"]!=address.as_str() || info["mint"]!=mint.as_str(){return Err(Error::Network);}
      let key=text(account,"pubkey")?;crate::addresses::validate_address(&Network::Solana,key)?;owned.insert(key.to_string());
    }
    if owned.len()>8{return Err(Error::Invalid("More than eight SPL token accounts require an indexed history provider"));}
    let cursors:std::collections::BTreeMap<String,Option<String>>=if let Some(c)=cursor {
      let bytes=base64::engine::general_purpose::URL_SAFE_NO_PAD.decode(c).map_err(|_|Error::Invalid("invalid SPL history cursor"))?;
      let map:std::collections::BTreeMap<String,Option<String>>=serde_json::from_slice(&bytes)?;
      if map.len()>8||map.keys().any(|key|!owned.contains(key)){return Err(Error::Invalid("SPL history cursor does not match this wallet"));}map
    }else{owned.into_iter().map(|key|(key,None)).collect()};
    let mut signatures=vec![];let mut continuation=std::collections::BTreeMap::new();let mut seen=std::collections::BTreeSet::new();
    let accounts=cursors.into_iter().collect::<Vec<_>>();
    let queries=accounts.iter().map(|(account,before)| {
      let mut config=json!({"limit":4,"commitment":"confirmed"});if let Some(value)=before{config["before"]=json!(value);}
      json!([account,config])
    }).collect();
    for ((account,_),rows) in accounts.into_iter().zip(solana_rpc::read(&http,&url,"getSignaturesForAddress",queries)?) {
      let rows=list(&rows)?;
      if rows.len()>4{return Err(Error::Network);}
      if rows.len()==4{continuation.insert(account,Some(text(rows.last().ok_or(Error::Network)?,"signature")?.to_string()));}
      for item in rows{if seen.insert(text(item,"signature")?.to_string()){signatures.push(item.clone());}}
    }
    signatures.sort_by_key(|v|std::cmp::Reverse(v["blockTime"].as_u64().unwrap_or(0)));
    let next=if continuation.is_empty(){None}else{Some(base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(serde_json::to_vec(&continuation)?))};
    (Value::Array(signatures),next)
  } else {
    let mut config=json!({"limit":10,"commitment":"confirmed"});if let Some(c)=cursor{config["before"]=json!(c);}
    let signatures=rpc(&http,&url,"getSignaturesForAddress",json!([address,config]))?;
    let rows=list(&signatures)?;if rows.len()>10{return Err(Error::Network);}let next=if rows.len()==10{rows.last().and_then(|s|s["signature"].as_str()).map(str::to_owned)}else{None};
    (signatures,next)
  };
  let mut seen=std::collections::BTreeSet::new();
  let mut unique=vec![];
  for sig in list(&signatures)? {
   let id=text(sig,"signature")?;
   if bs58::decode(id).into_vec().map_err(|_|Error::Network)?.len()!=64{return Err(Error::Network);}
   if seen.insert(id){unique.push(sig);}
  }
  let queries=unique.iter().map(|sig|json!([sig["signature"],{"encoding":"jsonParsed","commitment":"confirmed","maxSupportedTransactionVersion":0}])).collect();
  let transactions=solana_rpc::read(&http,&url,"getTransaction",queries)?;
  for (sig,tx) in unique.into_iter().zip(transactions) {
   let id=text(sig,"signature")?;
   if tx.is_null(){entries.push(row(id,"Unknown","—".into(),&record.asset.symbol,"Details pending",sig["blockTime"].as_u64().unwrap_or(0),0));continue;}
   let state=if !sig["err"].is_null(){"Failed"}else if sig["confirmationStatus"]=="finalized"{"Confirmed"}else{"Confirming"};
   let mut before=0u128;let mut after=0u128;
   if record.asset.contract.is_some(){
    for (key,amount) in [("preTokenBalances",&mut before),("postTokenBalances",&mut after)] {
     if let Some(balances)=tx["meta"][key].as_array(){for balance in balances{
      if balance["owner"]==address.as_str()&&balance["mint"].as_str()==record.asset.contract.as_deref(){
       *amount=amount.checked_add(balance["uiTokenAmount"]["amount"].as_str().ok_or(Error::Network)?.parse::<u128>().map_err(|_|Error::Network)?).ok_or(Error::Network)?;
      }
     }}
    }
   }else if let Some(keys)=tx["transaction"]["message"]["accountKeys"].as_array(){
    if let Some(index)=keys.iter().position(|k|k["pubkey"]==address.as_str()){
     before=tx["meta"]["preBalances"][index].as_u64().ok_or(Error::Network)? as u128;
     after=tx["meta"]["postBalances"][index].as_u64().ok_or(Error::Network)? as u128;
     if index==0 {after+=tx["meta"]["fee"].as_u64().unwrap_or(0) as u128;}
    }
   }
   let (amount,direction)=signed_amount(before,after,record.asset.decimals)?;
   entries.push(row(id,direction,amount,&record.asset.symbol,state,sig["blockTime"].as_u64().unwrap_or(0),if state=="Confirmed"{1}else{0}));
  }
    Ok(json!({"entries":entries,"next":next,"scope":if record.asset.contract.is_some(){"SPL associated account and current auxiliary token accounts. Closed non-associated accounts and archival gaps require an indexer."}else{"Public Solana address references; node archival retention applies."}}))
 },
 Network::Bitcoin=>{
  let path=if let Some(c)=cursor{format!("address/{address}/txs/chain/{c}")}else{format!("address/{address}/txs")};
  let txs=get(&http,&url,&path)?;
  for tx in list(&txs)?{
   let incoming=tx["vout"].as_array().ok_or(Error::Network)?.iter().filter(|v|v["scriptpubkey_address"]==address.as_str()).try_fold(0u128,|sum,v|sum.checked_add(v["value"].as_u64().ok_or(Error::Network)? as u128).ok_or(Error::Network))?;
   let outgoing=tx["vin"].as_array().ok_or(Error::Network)?.iter().filter(|v|v["prevout"]["scriptpubkey_address"]==address.as_str()).try_fold(0u128,|sum,v|sum.checked_add(v["prevout"]["value"].as_u64().ok_or(Error::Network)? as u128).ok_or(Error::Network))?;
   let (amount,direction)=signed_amount(outgoing,incoming,8)?;
   let confirmed=tx["status"]["confirmed"].as_bool()==Some(true);
   let (spends, visible, complete)=exposure::bitcoin_inputs(tx,address);
   let mut entry=row(text(tx,"txid")?,direction,amount,"BTC",if confirmed{"Confirmed"}else{"Pending"},tx["status"]["block_time"].as_u64().unwrap_or(0),if confirmed{1}else{0});
   entry["key_visible"]=json!(visible);
   entry["inputs_checked"]=json!(complete&&!spends);
   // One source only. Multi-input mixes are not attributed to an external payer.
   if complete&&!spends&&tx["vin"].as_array().is_some_and(|vin|vin.len()==1) {
    entry["sender"]=tx["vin"][0]["prevout"]["scriptpubkey_address"].clone();
   }
   entries.push(entry);
  }
  let confirmed:Vec<_>=list(&txs)?.iter().filter(|v|v["status"]["confirmed"]==true).collect();
  Ok(json!({"entries":entries,"next":if confirmed.len()>=25{confirmed.last().and_then(|v|v["txid"].as_str())}else{None},"scope":"Esplora address history; sent amount is the address net change including fees."}))
 },
 Network::Ethereum|Network::Base|Network::Arbitrum=>{
  let tip=rpc(&http,&url,"eth_blockNumber",json!([]))?;let tip=u64::from_str_radix(tip.as_str().ok_or(Error::Network)?.trim_start_matches("0x"),16).map_err(|_|Error::Network)?;
  let end=cursor.map(|v|v.parse::<u64>().map_err(|_|Error::Invalid("invalid block cursor"))).transpose()?.unwrap_or(tip).min(tip);
  if let Some(contract) = &record.asset.contract {
    return evm_logs::history(record, contract, &http, &url, end);
  }
  let start=end.saturating_sub(19);
   for height in (start..=end).rev(){
    let block=rpc(&http,&url,"eth_getBlockByNumber",json!([format!("0x{height:x}"),true]))?;
    let time=u64::from_str_radix(block["timestamp"].as_str().unwrap_or("0x0").trim_start_matches("0x"),16).map_err(|_|Error::Network)?;
    for tx in list(&block["transactions"])?{
     let from=tx["from"].as_str().unwrap_or("");let to=tx["to"].as_str().unwrap_or("");if !from.eq_ignore_ascii_case(address)&&!to.eq_ignore_ascii_case(address){continue;}
     let receipt=rpc(&http,&url,"eth_getTransactionReceipt",json!([tx["hash"]]))?;
     let status=match receipt["status"].as_str(){Some("0x1")=>"Confirmed",Some("0x0")=>"Failed",_=>"Pending"};
     let mut entry=row(text(tx,"hash")?,if from.eq_ignore_ascii_case(address)&&to.eq_ignore_ascii_case(address){"Self / activity"}else if from.eq_ignore_ascii_case(address){"Sent"}else{"Received"},format_units(&crate::balances::hex_to_decimal(text(tx,"value")?)?,18)?,&record.asset.symbol,status,time,tip-height+1);
     if !from.eq_ignore_ascii_case(address) && from.len()==42 && from.starts_with("0x") && hex::decode(&from[2..]).is_ok(){
      entry["sender"]=json!(from);
     }
     let chain=record.asset.network.chain_id().ok_or(Error::Network)?;
     entry["block"]=json!(height);
     entry["key_visible"]=json!(exposure::evm(tx,address,chain)==Some(true));
     entries.push(entry);
    }
   }
  Ok(json!({"entries":entries,"next":if start>0{Some((start-1).to_string())}else{None},"scope":format!("Blocks {start}–{end}. Load older for earlier blocks. Standard RPC covers direct transactions / token logs; internal calls require an indexer.")}))
 },
 Network::Tron=>{
  // FullNode standard RPC has no indexed account-history method. Use only a
  // configured TronGrid v1 endpoint; never silently leak addresses to another host.
  let path=if record.asset.contract.is_some(){format!("v1/accounts/{address}/transactions/trc20")}else{format!("v1/accounts/{address}/transactions")};
  let mut u=reqwest::Url::parse(&format!("{}/{}",url.as_str().trim_end_matches('/'),path)).map_err(|_|Error::Network)?;
  u.query_pairs_mut().append_pair("limit","20").append_pair("order_by","block_timestamp,desc").append_pair("only_confirmed","true");if let Some(c)=cursor{u.query_pairs_mut().append_pair("fingerprint",c);}
  if let Some(c)=&record.asset.contract{u.query_pairs_mut().append_pair("contract_address",c);}
  let data=response_json(http.get(u).send().map_err(|_|Error::Network)?)?;
  let mut signers=Vec::new();
  for tx in list(&data["data"])?{
   if let Some(contract_address)=&record.asset.contract{
    // TronGrid returns authorizations and TRC-721 records through this same
    // endpoint. An API query filter is not evidence that a row is a payment
    // in this wallet's asset. Check the returned event, contract and precision.
    if tx["type"]!="Transfer"||!tron_address_matches(tx["token_info"]["address"].as_str().unwrap_or(""),contract_address)||tx["token_info"]["decimals"].as_u64()!=Some(record.asset.decimals.into()){continue;}
    let from=tron_address_matches(tx["from"].as_str().unwrap_or(""),address);let to=tron_address_matches(tx["to"].as_str().unwrap_or(""),address);if !from&&!to{continue;}
    let mut entry = row(text(tx,"transaction_id")?,if from&&to{"Self / activity"}else if from{"Sent"}else{"Received"},format_units(text(tx,"value")?,record.asset.decimals)?,&record.asset.symbol,"Confirmed",tx["block_timestamp"].as_u64().unwrap_or(0)/1000,1);
    if !from { entry["sender"] = json!(tron_sender(tx["from"].as_str().unwrap_or(""))); }
    entries.push(entry);
   }else{
    let state=if tx["ret"].as_array().is_some_and(|r|r.iter().any(|x|x["contractRet"]!="SUCCESS")){"Failed"}else if tx["blockNumber"].as_u64().is_some(){"Confirmed"}else{"Pending"};
    if exposure::tron(tx,address)==Some(true){signers.push(json!({"txid":text(tx,"txID")?,"time":tx["block_timestamp"].as_u64().unwrap_or(0)/1000}));}
    for contract in list(&tx["raw_data"]["contract"])?{
     let v=&contract["parameter"]["value"];if contract["type"]!="TransferContract"{continue;}
     let from=tron_address_matches(v["owner_address"].as_str().unwrap_or(""),address);let to=tron_address_matches(v["to_address"].as_str().unwrap_or(""),address);if !from&&!to{continue;}
     let mut entry = row(text(tx,"txID")?,if from&&to{"Self / activity"}else if from{"Sent"}else{"Received"},format_units(&v["amount"].as_u64().ok_or(Error::Network)?.to_string(),6)?,"TRX",state,tx["block_timestamp"].as_u64().unwrap_or(0)/1000,if state=="Confirmed"{1}else{0});
     if !from { entry["sender"] = json!(tron_sender(v["owner_address"].as_str().unwrap_or(""))); }
     entries.push(entry);
    }
   }
  }
  Ok(json!({"signers":signers,"entries":entries,"next":data["meta"]["fingerprint"],"scope":"Configured TronGrid v1 indexed history. Generic FullNode endpoints may not support this API."}))
 },
 Network::Monero=>Err(Error::Invalid("Monero history is read from the protected official wallet2 scan, never by public address lookup")),
 }
}
