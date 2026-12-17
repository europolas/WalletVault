//! Read-only developer probe. Input/output contain public addresses only.
use serde::Deserialize;
use serde_json::json;
use std::io::Read;
use wv_core::{balances::Provider, format::PublicRecord};
#[derive(Deserialize)]
struct Input {
    record: PublicRecord,
    provider: Provider,
    cursor: Option<String>,
}
fn main() {
    let mut input = String::new();
    std::io::stdin()
        .take(16385)
        .read_to_string(&mut input)
        .unwrap();
    let result = (|| -> wv_core::Result<serde_json::Value> {
        if input.len() > 16384 {
            return Err(wv_core::Error::Invalid("oversized probe"));
        }
        let request: Input = serde_json::from_str(&input)?;
        wv_core::public_history::fetch(
            &request.record,
            &request.provider,
            request.cursor.as_deref(),
        )
    })();
    match result {
        Ok(data) => println!("{}", json!({"ok":true,"data":data})),
        Err(e) => {
            println!("{}", json!({"ok":false,"error":e.to_string()}));
            std::process::exit(1);
        }
    }
}
