//! Developer-only offline phone emulator for synthetic and explicitly authorized tests.
//! It is never included in the Windows package and does not prove Android hardware isolation.
use serde_json::{json, Value};
use std::{
    io::{BufRead, BufReader, Write},
    path::{Path, PathBuf},
    process::{Child, ChildStdin, Command, Stdio},
    sync::mpsc,
    time::Duration,
};
use wv_core::{
    airgap::Collector,
    manual_channel,
    phone::{self, PhoneStore},
};
use zeroize::{Zeroize, Zeroizing};
pub const PIN: &str = "72645183";
pub const PASSWORD: &str = "synthetic-test-vault-password-2026";
pub struct Rig {
    pub use_usb: bool,
    pub root: PathBuf,
    pub phone: Option<PhoneStore>,
    pub executable: PathBuf,
    pub reviewed: Vec<Value>,
    pub scan_events: Vec<Value>,
    pub recovery_phrase: Option<Zeroizing<String>>,
    pub memory_profile: Option<Value>,
    pub checkpoint_count: usize,
    pub reject_checkpoint: bool,
    pub corrupt_next_approval: bool,
    pub password_prompts: usize,
    pub last_exit_code: Option<i32>,
}
struct Running {
    child: Child,
    input: Option<ChildStdin>,
}
impl Drop for Running {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}
pub fn clear_secrets(value: &mut Value) {
    if let Some(object) = value.as_object_mut() {
        for name in ["private_key", "password"] {
            if let Some(Value::String(s)) = object.get_mut(name) {
                s.zeroize();
            }
        }
    }
}
impl Rig {
    pub fn new(root: &Path, executable: &Path) -> Self {
        Self {
            use_usb: false,
            root: root.into(),
            phone: Some(phone::initialize(PIN).unwrap()),
            executable: executable.into(),
            reviewed: vec![],
            scan_events: vec![],
            recovery_phrase: None,
            memory_profile: None,
            checkpoint_count: 0,
            reject_checkpoint: false,
            corrupt_next_approval: false,
            password_prompts: 0,
            last_exit_code: None,
        }
    }
    pub fn run(&mut self, mut request: Value, password: &str) -> Value {
        self.scan_events.clear();
        self.password_prompts = 0;
        self.last_exit_code = None;
        request["root"] = json!(self.root);
        let mut child = Command::new(&self.executable)
            .arg(if self.memory_profile.is_some() {
                if self.use_usb {
                    "--memory-usb"
                } else {
                    "--memory-manual"
                }
            } else if self.use_usb {
                "--usb"
            } else {
                "--manual"
            })
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .expect("start standalone signer");
        let input = child.stdin.take().unwrap();
        let output = child.stdout.take().unwrap();
        let mut running = Running {
            child,
            input: Some(input),
        };
        let (send, recv) = mpsc::channel();
        std::thread::spawn(move || {
            for line in BufReader::new(output).lines() {
                let Ok(line) = line else {
                    break;
                };
                let Ok(value) = serde_json::from_str::<Value>(&line) else {
                    break;
                };
                if send.send(value).is_err() {
                    break;
                }
            }
        });
        let mut write = |value: &Value| {
            let text = Zeroizing::new(
                if value == "profile_saved" || value == "profile_save_rejected" {
                    value.as_str().unwrap().to_owned()
                } else {
                    serde_json::to_string(value).unwrap()
                },
            );
            let input = running.input.as_mut().unwrap();
            writeln!(input, "{}", text.as_str()).unwrap();
            input.flush().unwrap();
        };
        let ready = recv
            .recv_timeout(Duration::from_secs(10))
            .expect("ready event");
        assert_eq!(ready["event"], "core_ready");
        assert_eq!(ready["transport"], "manual_noise_kn_psk0");
        assert_eq!(ready["hardware_enclave"], false);
        if let Some(profile) = self.memory_profile.as_ref() {
            write(&json!({"request":request,"memory_profile":profile}));
        } else {
            write(&request);
        }
        clear_secrets(&mut request);
        drop(request);
        loop {
            let event = recv
                .recv_timeout(Duration::from_secs(90))
                .expect("bounded signer output wait");
            match event["event"].as_str() {
                Some("profile_checkpoint") => {
                    assert!(self.memory_profile.is_some());
                    self.checkpoint_count += 1;
                    if std::mem::take(&mut self.reject_checkpoint) {
                        write(&json!("profile_save_rejected"));
                    } else {
                        self.memory_profile = Some(event["profile"].clone());
                        write(&json!("profile_saved"));
                    }
                }
                Some("manual_required") => {
                    let mut collector = Collector::default();
                    let mut text = None;
                    for frame in event["frames"].as_array().unwrap() {
                        text = collector.push(frame.as_str().unwrap()).unwrap();
                    }
                    let wire = text.unwrap();
                    let usb = event["response_transport"] == "encrypted_usb_file";
                    let text = if usb {
                        wv_core::usb_return::Request::parse(&wire).unwrap().request
                    } else {
                        wire.clone()
                    };
                    let mut raw = if event["purpose"] == "pair" {
                        let (store, response) = if usb {
                            let (store, response, _) =
                                wv_core::usb_return::pair(&wire, PIN, self.phone.take().unwrap())
                                    .unwrap();
                            (store, response)
                        } else {
                            manual_channel::phone_pair(&text, PIN, self.phone.take().unwrap())
                                .unwrap()
                        };
                        self.phone = Some(store);
                        Zeroizing::new(response)
                    } else if event["purpose"] == "restore_full" {
                        let (store, words, code) = wv_core::full_backup::phone_recover(
                            &text,
                            self.recovery_phrase
                                .as_ref()
                                .expect("synthetic recovery phrase"),
                            PIN,
                            self.phone.take(),
                        )
                        .unwrap();
                        self.phone = Some(store);
                        let _words = Zeroizing::new(words);
                        Zeroizing::new(code)
                    } else {
                        if usb {
                            wv_core::usb_return::Request::parse(&wire)
                                .unwrap()
                                .verify_channel(self.phone.as_ref().unwrap())
                                .unwrap();
                        }
                        let phone =
                            manual_channel::PhoneSession::open(&text, self.phone.take().unwrap())
                                .unwrap();
                        let described = phone.describe().unwrap();
                        if event["purpose"] == "monero_exchange_images" {
                            assert_eq!(event["exchange"], described["exchange"]);
                        }
                        if let Some(summary) = event.get("transfer_summary") {
                            assert_eq!(Some(summary), described.get("transfer"));
                        }
                        self.reviewed.push(described);
                        let (store, words, code) = phone.prepare(PIN).unwrap();
                        self.phone = Some(store);
                        let words = Zeroizing::new(words);
                        if event["response_expected"] == false {
                            assert_eq!(*words, event["comparison_code"].as_str().unwrap());
                            write(&json!({"acknowledged":true}));
                            continue;
                        }
                        Zeroizing::new(code)
                    };
                    if std::mem::take(&mut self.corrupt_next_approval) {
                        let mut bytes = wv_core::manual_words::decode(&raw).unwrap();
                        bytes[0] ^= 1;
                        raw = Zeroizing::new(wv_core::manual_words::code(&bytes).unwrap());
                    }
                    let mut reply = if usb {
                        json!({"response":wv_core::usb_return::seal(&wire,&raw).unwrap(),"file_compared":event["purpose"] == "pair" || event["purpose"] == "restore_full"})
                    } else {
                        json!({"response":*raw})
                    };
                    write(&reply);
                    if let Some(Value::String(s)) = reply.get_mut("response") {
                        s.zeroize();
                    }
                }
                Some("secret_required") => {
                    self.password_prompts += 1;
                    assert!(
                        event["field"] == "password"
                            || event["field"] == "new_password"
                            || event["field"] == "exchange_password"
                    );
                    let replacement = Zeroizing::new(format!("{password}-rotated"));
                    let exchange = Zeroizing::new(format!("{password}-separate-exchange"));
                    let mut reply = json!({"password":if event["field"] == "new_password" { replacement.as_str() } else if event["field"] == "exchange_password" {exchange.as_str()} else { password }});
                    write(&reply);
                    clear_secrets(&mut reply);
                }
                Some("monero_scan_progress") => {
                    if let Some(saved) = event["saved_height"].as_u64() {
                        assert!(event["scan_height"].as_u64().unwrap() >= saved);
                        if let Some(previous) = self
                            .scan_events
                            .last()
                            .and_then(|e| e["saved_height"].as_u64())
                        {
                            assert!(saved >= previous);
                        }
                    }
                    self.scan_events.push(event);
                }
                Some("profile_write") => {
                    assert_eq!(event.as_object().unwrap().len(), 4);
                    assert!(event["bytes"].is_u64());
                    assert!(event["runtime"].is_boolean());
                    assert!([Some("saving"), Some("saved"), Some("error")]
                        .contains(&event["state"].as_str()));
                }
                Some(other) => panic!("unexpected nonsecret event: {other}"),
                None => {
                    running.input.take();
                    let exit = running.child.wait().unwrap();
                    assert_eq!(exit.success(), event["ok"] == true);
                    self.last_exit_code = exit.code();
                    return event;
                }
            }
        }
    }
}
