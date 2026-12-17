#!/usr/bin/env python3
"""Developer-only TPM 2.0 authorization test in an OWNED swtpm instance.

Never opens a system TPM, changes a physical TPM, or reads a user wallet.
The tpm2-tools/swtpm binaries are development tools, not app dependencies.
Only public pass/fail and attribute evidence are exported.
"""
import argparse
import base64
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--tools", type=Path, required=True, help="extracted tools /usr directory")
    parser.add_argument("--result", type=Path, required=True)
    parser.add_argument("--harness", type=Path, help="explicit lab-only Rust core broker executable")
    args = parser.parse_args()
    tools = args.tools.resolve()
    env = os.environ.copy()
    env["LD_LIBRARY_PATH"] = str(tools / "lib/x86_64-linux-gnu") + ":" + str(tools / "lib/x86_64-linux-gnu/swtpm")
    report = {"scope": "isolated_software_tpm_implementation", "physical_tpm_tested": False,
              "real_wallet_keys_used": False, "system_tpm_opened": False, "tests": {}}
    with tempfile.TemporaryDirectory(prefix="wv-tpm-gate-") as temporary:
        root = Path(temporary)
        state = root / "state"
        state.mkdir()
        # Localhost only. Both sockets are owned by this test, never a host TPM.
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            port = reservation.getsockname()[1]
        env["TPM2TOOLS_TCTI"] = f"swtpm:host=127.0.0.1,port={port}"
        process = None

        def start():
            nonlocal process
            process = subprocess.Popen([str(tools / "bin/swtpm"), "socket", "--tpm2",
                "--tpmstate", f"dir={state}", "--server", f"type=tcp,bindaddr=127.0.0.1,port={port}",
                "--ctrl", f"type=tcp,bindaddr=127.0.0.1,port={port+1}",
                "--flags", "not-need-init", "--seccomp", "action=none"],
                env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
            for _ in range(100):
                if process.poll() is not None:
                    raise RuntimeError("Owned simulator failed to start: " + process.stderr.read().decode()[-400:])
                try:
                    with socket.create_connection(("127.0.0.1", port), timeout=.1):
                        return
                except OSError:
                    time.sleep(.02)
            raise RuntimeError("Owned simulator did not become ready")

        def stop():
            nonlocal process
            if process is not None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)
                process.stderr.close()
                process = None

        def command(name, *parameters, success=True):
            result = subprocess.run([str(tools / "bin/tpm2"), name, *map(str, parameters)],
                cwd=root, env=env, capture_output=True, timeout=30)
            if success and result.returncode != 0:
                raise RuntimeError(name + ": " + result.stderr.decode(errors="replace")[-1600:])
            if not success and result.returncode == 0:
                raise AssertionError(name + " unexpectedly succeeded")
            return result

        def flush():
            command("flushcontext", "-t")

        def properties():
            return command("getcap", "properties-variable").stdout.decode()

        def counter():
            value = properties()
            match = re.search(r"TPM2_PT_LOCKOUT_COUNTER:\s*[^\n]*\n\s*(?:raw:|value:)\s*(0x[0-9a-fA-F]+|\d+)", value)
            if not match:
                match = re.search(r"TPM2_PT_LOCKOUT_COUNTER:\s*(0x[0-9a-fA-F]+|\d+)", value)
            if not match:
                raise AssertionError("Lockout counter missing from TPM capability output")
            return int(match.group(1), 0)

        def sealed_unseal(auth_file, output, success=True):
            flush()
            # A salted HMAC session protects auth traffic and the unsealed output.
            command("startauthsession", "--hmac-session", "--tpmkey-context", "parent.ctx", "-S", "session.ctx")
            command("sessionconfig", "--enable-encrypt", "session.ctx")
            result = command("unseal", "-c", "sealed.ctx", "-p", f"session:session.ctx+file:{auth_file}",
                             "-o", output, success=success)
            command("flushcontext", "session.ctx")
            return result

        def create_sealed():
            flush()
            command("startauthsession", "--hmac-session", "--tpmkey-context", "parent.ctx", "-S", "create.session")
            command("sessionconfig", "--enable-decrypt", "create.session")
            flush()
            command("create", "-C", "parent.ctx", "-g", "sha256",
                    "-a", "fixedtpm|fixedparent|userwithauth", "-p", "file:right.auth",
                    "-i", "synthetic-dek", "-u", "sealed.pub", "-r", "sealed.priv", "-S", "create.session")
            command("flushcontext", "create.session")
            flush()
            command("load", "-C", "parent.ctx", "-u", "sealed.pub", "-r", "sealed.priv", "-c", "sealed.ctx")

        def check_attributes():
            flush()
            public = command("readpublic", "-c", "sealed.ctx").stdout.decode()
            assert "fixedtpm" in public.lower() and "fixedparent" in public.lower()
            assert "noda" not in public.lower()

        def run_core_harness():
            if args.harness is None:
                return
            child = subprocess.Popen([str(args.harness.resolve())], stdin=subprocess.PIPE,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, cwd=root)
            def decoded(packet, field, limit):
                value = packet.get(field)
                if not isinstance(value, str) or len(value)>limit*2:
                    raise RuntimeError("Malformed private lab broker packet")
                data = base64.b64decode(value, validate=True)
                if len(data)>limit:
                    raise RuntimeError("Oversized private lab broker packet")
                return data
            try:
                completed = False
                for _ in range(16):
                    # Never print/log these private synthetic IPC packets.
                    line = child.stdout.readline(20_001)
                    if not line or len(line)>20_000:
                        raise RuntimeError("Lab core broker terminated or returned oversized packet")
                    packet = json.loads(line)
                    operation = packet.get("operation")
                    if operation == "complete":
                        report["core_flow"] = packet
                        completed = True
                        break
                    authorization = decoded(packet, "authorization", 8)
                    assert len(authorization)==8 and authorization[0] < 16
                    (root/"right.auth").write_bytes(authorization)
                    if operation == "seal":
                        key = decoded(packet, "key", 32)
                        assert len(key)==32
                        (root/"synthetic-dek").write_bytes(key)
                        create_sealed()
                        check_attributes()
                        opaque = json.dumps({"public":base64.b64encode((root/"sealed.pub").read_bytes()).decode(),
                            "private":base64.b64encode((root/"sealed.priv").read_bytes()).decode()}, separators=(",",":")).encode()
                        reply={"ok":True,"blob":base64.b64encode(opaque).decode()}
                        (root/"synthetic-dek").unlink()
                    elif operation == "unseal":
                        blob=json.loads(decoded(packet,"blob",8192))
                        assert set(blob)=={"public","private"}
                        for field,filename in [("public","sealed.pub"),("private","sealed.priv")]:
                            (root/filename).write_bytes(decoded(blob,field,4096))
                        flush()
                        command("load","-C","parent.ctx","-u","sealed.pub","-r","sealed.priv","-c","sealed.ctx")
                        check_attributes()
                        # Wrong auth is an expected TPM result; do not auto-retry.
                        flush()
                        command("startauthsession","--hmac-session","--tpmkey-context","parent.ctx","-S","session.ctx")
                        command("sessionconfig","--enable-encrypt","session.ctx")
                        output=root/"broker-output"
                        output.unlink(missing_ok=True)
                        result=subprocess.run([str(tools/"bin/tpm2"),"unseal","-c","sealed.ctx","-p",
                            "session:session.ctx+file:right.auth","-o",str(output)],cwd=root,env=env,capture_output=True,timeout=30)
                        command("flushcontext","session.ctx")
                        if result.returncode==0:
                            value=output.read_bytes();assert len(value)==32
                            reply={"ok":True,"key":base64.b64encode(value).decode()}
                            output.unlink()
                        else:
                            reply={"ok":False}
                    else:
                        raise RuntimeError("Unknown lab broker operation")
                    child.stdin.write(json.dumps(reply)+"\n");child.stdin.flush()
                assert completed
                child.stdin.close()
                assert child.wait(timeout=30)==0,child.stderr.read()[-1000:]
                assert report["core_flow"]["code_characters"]==12
                assert report["core_flow"]["local_solana_signature_verified"]
                assert not report["core_flow"]["funds_broadcast"]
                report["tests"]["twelve_character_core_flow_uses_actual_tpm_implementation"]=True
                report["core_wrong_auth_counter"]=counter()
                assert report["core_wrong_auth_counter"]==2
                # Reset ONLY this disposable emulator's known-empty lockout auth.
                command("dictionarylockout","--clear-lockout")
            finally:
                if child.poll() is None:
                    child.terminate();child.wait(timeout=5)
                child.stdout.close();child.stderr.close()

        try:
            start()
            command("startup", "-c")
            # ONLY the disposable emulator's hierarchy is configured.
            command("dictionarylockout", "--setup-parameters", "--max-tries", "3",
                    "--recovery-time", "3600", "--lockout-recovery-time", "3600")
            command("createprimary", "-C", "o", "-G", "rsa", "-g", "sha256", "-c", "parent.ctx")
            run_core_harness()
            secret = os.urandom(32)
            auth = (int.from_bytes(os.urandom(8), "big") & ((1 << 60) - 1)).to_bytes(8, "big")
            (root / "synthetic-dek").write_bytes(secret)
            (root / "right.auth").write_bytes(auth)
            (root / "wrong.auth").write_bytes((int.from_bytes(auth, "big") ^ 1).to_bytes(8, "big"))
            create_sealed()
            check_attributes()
            report["tests"]["fixed_tpm_parent_and_dictionary_attack_protection"] = True
            before = counter()
            sealed_unseal("wrong.auth", "wrong-output", success=False)
            after = counter()
            assert after > before
            assert not (root / "wrong-output").exists() or not (root / "wrong-output").read_bytes()
            report["tests"]["incorrect_auth_rejected_and_hardware_counter_incremented"] = True
            sealed_unseal("right.auth", "right-output")
            assert (root / "right-output").read_bytes() == secret
            report["tests"]["correct_auth_unseals_full_random_256bit_key"] = True
            report["tests"]["salted_hmac_output_encryption_used"] = True
            report["counter_before_wrong"] = before
            report["counter_after_wrong"] = after
            # A normal reboot must neither lose the sealed key nor reset DA state.
            command("shutdown", "-c")
            stop(); start()
            command("startup", "-c")
            command("createprimary", "-C", "o", "-G", "rsa", "-g", "sha256", "-c", "parent.ctx")
            flush()
            command("load", "-C", "parent.ctx", "-u", "sealed.pub", "-r", "sealed.priv", "-c", "sealed.ctx")
            sealed_unseal("right.auth", "after-reboot")
            assert (root/"after-reboot").read_bytes()==secret
            assert counter()==after
            report["tests"]["normal_reboot_keeps_key_and_does_not_reset_da_counter"]=True
            sealed_unseal("wrong.auth", "wrong-output-2", success=False)
            sealed_unseal("wrong.auth", "wrong-output-3", success=False)
            result = sealed_unseal("right.auth", "locked-output", success=False)
            assert b"lockout" in result.stderr.lower() or b"0x921" in result.stderr.lower()
            report["tests"]["real_tpm_lockout_blocks_even_correct_auth_after_limit"] = True
            # Copying the blob to a different disposable TPM must fail.
            stop()
            state=root/"different-device-state"
            state.mkdir()
            start();command("startup","-c")
            command("createprimary","-C","o","-G","rsa","-g","sha256","-c","different-parent.ctx")
            flush()
            command("load","-C","different-parent.ctx","-u","sealed.pub","-r","sealed.priv",
                    "-c","foreign-child.ctx",success=False)
            report["tests"]["copied_blob_rejected_by_different_simulated_device"]=True
            report["passed"] = True
        finally:
            stop()
    args.result.write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
