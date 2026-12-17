//! Single-operation orchestration under manual_service's whole-operation profile lock.
use super::*;
use crate::monero_pc::cross_pc::{self, Command};
fn provider(endpoint: String) -> crate::balances::Provider {
    crate::balances::Provider {
        network: Network::Monero,
        endpoint,
        enabled: true,
        tron_api_key: None,
    }
}
fn password(
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
    deadline: Instant,
    field: &str,
) -> Result<Password> {
    event(
        json!({"event":"secret_required","field":field,"remaining_ms":remaining(deadline)?.as_millis()}),
    );
    Ok(serde_json::from_str(&read(remaining(deadline)?)?)?)
}
pub(super) fn execute(
    root: &Path,
    id: Uuid,
    command: Command,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let list_only = matches!(&command, Command::List);
    let mut result = execute_inner(root, id, command, event, read)?;
    if list_only {
        return Ok(result);
    }
    let file = Store::read_only(root).get(id)?;
    if let Some(plan) = result
        .get("plan")
        .or_else(|| result.get("signed").and_then(|s| s.get("plan")))
    {
        let plan: crate::transactions::TransferPlan = serde_json::from_value(plan.clone())?;
        let crate::transactions::TransferPlan::Monero { transfer } = plan else {
            return Err(Error::Authentication);
        };
        result["summary"] = cross_pc::payment_summary(&transfer, &file.header.metadata.records[0])?;
    }
    match cross_pc::list(root, id, &file.header.metadata.records[0]) {
        Ok(summary) => result["session_summary"] = summary,
        // Never lose a newly committed encrypted reply because another session
        // file is damaged. last_packet still recovers the original ciphertext.
        Err(_) => {
            result["session_summary_error"] =
                json!("Could not read the other Monero exchange sessions")
        }
    }
    Ok(result)
}
fn execute_inner(
    root: &Path,
    id: Uuid,
    command: Command,
    event: &mut impl FnMut(Value),
    read: &mut impl FnMut(Duration) -> Result<Zeroizing<String>>,
) -> Result<Value> {
    let file = Store::new(root)?.get(id)?;
    let r = &file.header.metadata.records[0];
    if r.asset.network != Network::Monero {
        return Err(Error::Authentication);
    }
    // Imported bytes are authenticated and independently checked BEFORE asking
    // the phone to authorize disclosure or a payment. No network API is created
    // anywhere in these two offline branches.
    match command {
        Command::InitializeView => {
            if crate::monero_pc::watch_available(root, id) {
                if !cross_pc::view_initialized(root, id, r) {
                    return Err(Error::Invalid("The protected Monero view state is unreadable or belongs to another wallet; restore it from a valid protected backup before continuing"));
                }
                return Ok(json!({"view_initialized":true,"already_initialized":true}));
            }
            let session = ApprovalSession::start(
                root,
                &Approval::Unlock {
                    file: file.clone(),
                    approval: Intent::MoneroView,
                },
            )?;
            let deadline = session.deadline();
            event(approval_event(&session, "monero_view")?);
            let reply = get_reply(read, deadline)?;
            let password = password(event, read, deadline, "password")?;
            let master = crate::master::Master::for_file(root, &password.password, &file)?;
            drop(password);
            let key = session.finish(&reply.response)?;
            let inner = super::open_approved(&file, &key, &master)?;
            drop(key);
            let (work, micros) = with_inner_records_until(
                &file,
                &inner,
                master.token(),
                Some(deadline),
                |records| crate::monero_pc::ImageWork::from_record(&records[0]),
            )?;
            super::upgrade_legacy_tpm(root, &file, &inner, &master, deadline);
            drop(master);
            remaining(deadline)?;
            work.save(root, id)?;
            Ok(
                json!({"view_initialized":true,"network_freshness_checked":false,"managed_secret_window_micros":micros}),
            )
        }
        Command::Images { packet } => {
            let mut work = cross_pc::ImagesWork::load(root, id, r, &packet)?;
            let session = ApprovalSession::start(
                root,
                &Approval::Unlock {
                    file: file.clone(),
                    approval: Intent::MoneroExchangeImages {
                        exchange: work.approval(),
                    },
                },
            )?;
            let deadline = session.deadline();
            let mut notice = approval_event(&session, "monero_exchange_images")?;
            notice["exchange"] = work.approval().summary(r)?;
            event(notice);
            let reply = get_reply(read, deadline)?;
            session.validate_reply(&reply.response)?;
            let key = session.finish(&reply.response)?;
            let password = password(event, read, deadline, "password")?;
            let master = crate::master::Master::for_file(root, &password.password, &file)?;
            drop(password);
            let inner = super::open_approved(&file, &key, &master)?;
            drop(key);
            let (_, micros) = with_inner_records_until(
                &file,
                &inner,
                master.token(),
                Some(deadline),
                |records| {
                    remaining(deadline)?;
                    work.compute(&records[0])
                },
            )?;
            super::upgrade_legacy_tpm(root, &file, &inner, &master, deadline);
            drop(master);
            remaining(deadline)?;
            Ok(
                json!({"packet":work.finish(root)?,"key_images_exported":true,"spend_key_exported":false,"managed_secret_window_micros":micros,"network_freshness_checked":false}),
            )
        }
        Command::Sign { packet } => {
            let mut work = cross_pc::PaymentWork::load(root, id, r, &packet)?;
            let plan = crate::transactions::TransferPlan::Monero {
                transfer: work.plan(),
            };
            let session = ApprovalSession::start(
                root,
                &Approval::Unlock {
                    file: file.clone(),
                    approval: Intent::Sign { plan: plan.clone() },
                },
            )?;
            let deadline = session.deadline();
            let mut notice = approval_event(&session, "sign")?;
            notice["transfer_summary"] = plan.summary(r)?;
            notice["exchange_session_id"] = json!(packet.session_id);
            notice["encrypted_request_hash"] = json!(packet.hash()?);
            event(notice);
            let reply = get_reply(read, deadline)?;
            session.validate_reply(&reply.response)?;
            let key = session.finish(&reply.response)?;
            let password = password(event, read, deadline, "password")?;
            let master = crate::master::Master::for_file(root, &password.password, &file)?;
            drop(password);
            let inner = super::open_approved(&file, &key, &master)?;
            drop(key);
            let (_, micros) = with_inner_records_until(
                &file,
                &inner,
                master.token(),
                Some(deadline),
                |records| {
                    remaining(deadline)?;
                    work.sign(&records[0])
                },
            )?;
            super::upgrade_legacy_tpm(root, &file, &inner, &master, deadline);
            drop(master);
            remaining(deadline)?;
            Ok(
                json!({"packet":work.finish(root)?,"plan":plan,"signing_location":"single_operation_pc_process","network_freshness_checked":false,"managed_secret_window_micros":micros}),
            )
        }
        other => {
            let deadline = Instant::now() + Duration::from_secs(300);
            let pc = password(event, read, deadline, "password")?;
            let master = crate::master::Master::for_file(root, &pc.password, &file)?;
            drop(master);
            match other {
                Command::ReviewPayment { packet } => {
                    drop(pc);
                    let work = cross_pc::PaymentWork::load(root, id, r, &packet)?;
                    Ok(
                        json!({"plan":crate::transactions::TransferPlan::Monero{transfer:work.plan()},"session_id":packet.session_id,"encrypted_request_hash":packet.hash()?,"network_freshness_checked":false,"independent_output_ownership_checked":true}),
                    )
                }
                Command::List => {
                    drop(pc);
                    cross_pc::list(root, id, r)
                }
                Command::EligibleOutputs { endpoint } => {
                    drop(pc);
                    cross_pc::eligible_outputs(root, id, r, &provider(endpoint))
                }
                Command::Abort { session_id } => {
                    drop(pc);
                    cross_pc::abort(root, id, r, session_id)?;
                    Ok(json!({"aborted":true,"session_id":session_id}))
                }
                Command::RecoverSigned {
                    endpoint,
                    session_id,
                } => {
                    drop(pc);
                    Ok(
                        json!({"signed":cross_pc::recover_signed(root,id,r,&provider(endpoint),session_id)?,"network_freshness_checked":true,"broadcast":false}),
                    )
                }
                Command::Begin | Command::Join { .. } => {
                    event(
                        json!({"event":"secret_required","field":"exchange_password","new_exchange":matches!(&other,Command::Begin),"remaining_ms":remaining(deadline)?.as_millis()}),
                    );
                    let exchange: Password = serde_json::from_str(&read(remaining(deadline)?)?)?;
                    if exchange.password == pc.password {
                        return Err(Error::Invalid(
                            "Use a separate exchange passphrase, not the WalletVault PC password",
                        ));
                    }
                    drop(pc);
                    match other {
                        Command::Begin => {
                            Ok(json!({"descriptor":cross_pc::begin(root,id,r,&exchange.password)?}))
                        }
                        Command::Join { descriptor } => {
                            cross_pc::join(root, id, r, &descriptor, &exchange.password)?;
                            Ok(json!({"joined":true,"session_id":descriptor.session_id}))
                        }
                        _ => unreachable!(),
                    }
                }
                Command::ExportOutputs {
                    endpoint,
                    session_id,
                    output_ids,
                } => {
                    drop(pc);
                    Ok(
                        json!({"packet":cross_pc::export_outputs(root,id,r,&provider(endpoint),session_id,&output_ids)?}),
                    )
                }
                Command::ImportImages { endpoint, packet } => {
                    drop(pc);
                    cross_pc::import_images(root, id, r, &provider(endpoint), &packet)
                }
                Command::Prepare {
                    endpoint,
                    session_id,
                    recipient,
                    amount,
                } => {
                    drop(pc);
                    let (packet, plan) = cross_pc::export_payment(
                        root,
                        id,
                        r,
                        &provider(endpoint),
                        session_id,
                        recipient,
                        &amount,
                    )?;
                    Ok(
                        json!({"packet":packet,"plan":crate::transactions::TransferPlan::Monero{transfer:plan}}),
                    )
                }
                Command::ImportSigned { endpoint, packet } => {
                    drop(pc);
                    Ok(
                        json!({"signed":cross_pc::import_signed(root,id,r,&provider(endpoint),&packet)?,"network_freshness_checked":true,"broadcast":false}),
                    )
                }
                Command::Last { session_id } => {
                    drop(pc);
                    Ok(json!({"packet":cross_pc::last_packet(root,id,r,session_id)?}))
                }
                Command::Images { .. } | Command::Sign { .. } | Command::InitializeView => {
                    unreachable!()
                }
            }
        }
    }
}
