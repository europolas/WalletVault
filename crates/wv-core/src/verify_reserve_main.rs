use std::io::IsTerminal;
fn main() {
    let input = std::io::stdin();
    if std::env::args_os().len() == 1
        && !input.is_terminal()
        && wv_core::address_protection::verifier::audit(
            &mut input.lock(),
            &mut std::io::stdout().lock(),
        )
        .is_ok()
    {
        return;
    }
    eprintln!("No proof issued. Check the batch, archive, trust settings and session.");
    std::process::exit(1)
}
