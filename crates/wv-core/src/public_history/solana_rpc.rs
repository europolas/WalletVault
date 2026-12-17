//! A small paced read pool, never a fire-and-forget RPC burst. The caller keeps
//! pages bounded and validates/deduplicates signatures before requesting details.
use crate::{balances::rpc, Error, Result};
use serde_json::Value;
use std::{
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Mutex,
    },
    time::{Duration, Instant},
};
const PARALLEL_READS: usize = 2;
// Public Solana documents 40 calls per method per 10 seconds. This is per fetch,
// not a promise about another process or an account-specific provider quota.
const LAUNCH_INTERVAL: Duration = Duration::from_millis(250);

pub(super) fn read(
    http: &reqwest::blocking::Client,
    url: &reqwest::Url,
    method: &str,
    params: Vec<Value>,
) -> Result<Vec<Value>> {
    if params.is_empty() {
        return Ok(vec![]);
    }
    let jobs = Mutex::new((0usize, Instant::now()));
    let stopped = AtomicBool::new(false);
    let (sender, receiver) = mpsc::channel();
    std::thread::scope(|scope| -> Result<()> {
        let mut workers = vec![];
        for _ in 0..PARALLEL_READS.min(params.len()) {
            workers.push(scope.spawn(|| -> Result<()> {
                loop {
                    let index = {
                        let mut next = jobs.lock().map_err(|_| Error::Network)?;
                        if stopped.load(Ordering::Acquire) || next.0 >= params.len() {
                            break;
                        }
                        std::thread::sleep(next.1.saturating_duration_since(Instant::now()));
                        if stopped.load(Ordering::Acquire) {
                            break;
                        }
                        let index = next.0;
                        next.0 += 1;
                        next.1 = Instant::now() + LAUNCH_INTERVAL;
                        index
                    };
                    let result = rpc(http, url, method, params[index].clone());
                    if result.is_err() {
                        stopped.store(true, Ordering::Release);
                    }
                    sender.send((index, result)).map_err(|_| Error::Network)?;
                }
                Ok(())
            }));
        }
        for worker in workers {
            worker.join().map_err(|_| Error::Network)??;
        }
        Ok(())
    })?;
    drop(sender);
    let mut results = receiver.into_iter().collect::<Vec<_>>();
    results.sort_by_key(|(index, _)| *index);
    let values = results
        .into_iter()
        .map(|(_, result)| result)
        .collect::<Result<Vec<_>>>()?;
    if values.len() != params.len() {
        return Err(Error::Network);
    }
    Ok(values)
}
