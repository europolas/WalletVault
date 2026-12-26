#!/usr/bin/env python3
"""Exercise the actual forced-command binary with disposable SSH keys.
The independent verifier signs synthetic vectors here. Real archive checks
are separate Rust tests and never give this test a credential.
"""
import concurrent.futures
import getpass
import hashlib
import json
import os
from pathlib import Path
import socket
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey


def wire(value):
    return json.dumps(value, separators=(",", ":")).encode()


def sha(data):
    return hashlib.sha256(data).hexdigest()


def uid():
    return str(uuid.uuid4())


def exercise(binary, root, base, checkpoint, desktop=None):
    witness = root.parent/"witness"
    witness.mkdir()
    owner = Ed25519PrivateKey.generate()
    phone = Ed25519PrivateKey.generate()
    archive = os.urandom(8192)
    batch = dict(version=1, id=uid(), profile=uid(), wallet=uid(), mode="Maximum",
                 phone=sha(os.urandom(32)), generation=uid(), network="ethereum",
                 purpose="Transfer", members=[dict(vault=uid(), revision=1, epoch=1,
                 address="0x"+os.urandom(20).hex()) for _ in range(2)])
    if desktop:
        batch.update(network=desktop["network"],purpose=desktop["purpose"], phone=None, mode="Standard")
    if desktop and desktop["network"]=="tron":
        batch["members"][0]["address"]="TJRabPrwbZy45sbavfcjinPJC18kjpRTv8"
        batch["members"][1]["address"]="TXLAQ63Xg1NAzckPwKHvzw7CSEmLMEqcdj"
    if desktop and desktop["network"]=="bitcoin":
        batch["members"][0]["address"]="bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4"
        batch["members"][1]["address"]="bc1q5guz72dv5rxhpk2rp06jprhhz74xzy8r8qj5jm"
    commitment = sha(wire(["WalletVault/Reserve/1", batch]))
    policy = dict(version=2, profile=batch["profile"], generation=batch["generation"],
                  revision=8, mode=batch["mode"], phone=batch["phone"],
                  phone_key=phone.public_key().public_bytes_raw().hex(),
                  recovery_key=owner.public_key().public_bytes_raw().hex(),
                  expires=int(time.time())+600, enabled=True,
                  batches={batch["id"]: dict(commitment=commitment, archive=sha(archive))})
    if desktop:
        policy["phone_key"] = None
    config = {k: policy[k] for k in ("version", "profile", "generation", "revision")}
    config["batch"] = batch["id"]
    if not desktop:
        active = root.parent/"sftp"
        active.mkdir()
        (active/"current.wvs").write_bytes(os.urandom(8192))
        lease = uuid.uuid4().hex.encode()
        (active/"session.lock").write_bytes(lease)
        head = sha((active/"current.wvs").read_bytes())
        policy["sftp"] = dict(directory=str(active),hash=head)
        config["lease"] = dict(head=head,owner=sha(lease))
    artifact = root/(sha(archive)+".wvbackup")
    artifact.write_bytes(archive)
    (root/(batch["id"]+".json")).write_bytes(wire(batch))

    def local(cmd, ok=True):
        result = subprocess.run([binary, cmd, root, witness, checkpoint], input=wire(policy), capture_output=True, timeout=10)
        assert (result.returncode == 0) == ok, cmd
        if not ok:
            assert not result.stdout
        if cmd == "check" and ok:
            return json.loads(result.stdout)

    def send(op, ok=True, override=None, **data):
        req = dict(config, action=dict(op=op, **data))
        req.update(override or {})
        result = subprocess.run(base, input=wire(req), capture_output=True, timeout=10)
        assert (result.returncode == 0) == ok, (op, result.returncode, result.stderr[:130])
        if not ok:
            assert not result.stdout
            return
        response = json.loads(result.stdout)
        assert all(response[k] == v for k, v in config.items() if k != "lease")
        assert response["commitment"] == commitment
        if "nonce" in req:
            assert response["nonce"] == req["nonce"]
        return response["result"]

    local("init")
    local("init", False)
    fresh = local("check")
    assert fresh == dict(version=2, revision=policy["revision"], checkpoint=1,
                         journal=0, enabled=True, expired=False, batches=1, archives=1)
    send("stage", False, {"revision": 7})
    send("stage", False, {"generation": uid()})
    challenge = send("stage")
    assert challenge["archive"] == sha(archive) and challenge["batch"] == commitment
    challenge = {k:challenge[k] for k in ("nonce","batch","archive","issued")}
    plan = sha(os.urandom(40))
    first, second = uid(), uid()
    send("issue", False, request=first, plan=plan)
    receipt = dict(challenge=challenge, signature=owner.sign(wire(["WalletVault/ReserveRecovery/1", challenge])).hex())
    seal = dict(key=policy["phone_key"], signature=phone.sign(wire(["WalletVault/ReservePhone/1", challenge])).hex())
    if desktop:
        send("certify", receipt=receipt, phone=None)
        meta=root.parent/"desktop.json"
        meta.write_bytes(wire(dict(config, wallet=batch["wallet"], commitment=commitment,
            first=batch["members"][0]["address"], **desktop)))
        subprocess.run(["dotnet", "tests/SftpProfile.Integration/bin/Debug/net10.0/SftpProfile.Integration.dll",
                        "--registry",meta],check=True,timeout=60)
        return
    send("certify", False, receipt=receipt, phone=None)
    send("certify", False, receipt=receipt, phone=dict(seal, signature=receipt["signature"]))
    send("certify", False, receipt=dict(receipt, signature=seal["signature"]), phone=seal)
    send("certify", receipt=receipt, phone=seal)
    send("certify", False, receipt=receipt, phone=seal)
    print("PASS restricted SSH, pinned host, stale writer, mandatory dual approval, no certificate replay")
    before = local("check")
    assert before["checkpoint"] > 1 and before == local("check")
    first_epoch = checkpoint/"1"
    original = first_epoch.read_bytes()
    first_epoch.write_bytes(wire(dict(json.loads(original), generation=uid())))
    local("check", False)
    send("inventory", False)
    first_epoch.write_bytes(original)
    assert before == local("check")
    print("PASS operator preflight, historical checkpoint corruption rejected, no state changes")
    old_book = (root/policy["profile"]).read_bytes()
    old_tip = int((witness/"tip").read_bytes())
    send("issue", False, {"lease":None},request=first,plan=plan)
    send("issue", False, {"version":1},request=first,plan=plan)
    (active/"session.lock").write_bytes(uuid.uuid4().hex.encode())
    send("issue", False, request=first,plan=plan)
    (active/"session.lock").write_bytes(lease)
    profile = (active/"current.wvs").read_bytes()
    (active/"current.wvs").write_bytes(os.urandom(8192))
    send("issue", False, request=first,plan=plan)
    (active/"current.wvs").write_bytes(profile)
    barrier=active/".walletvault-head.lock"
    barrier.mkdir()
    send("issue", False, request=first,plan=plan)
    barrier.rmdir()
    assert send("inventory")["ready"] == 2
    print("PASS server rejects lease changes, stale SFTP head, old client, concurrent publication")
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        a, b, c, d = pool.map(lambda x: send("issue", request=x, plan=plan)["address"], [first, second, first, second])
    assert a == c and b == d and a != b
    send("issue", False, {"nonce": str(uuid.UUID(int=0))}, request=first, plan=plan)
    assert send("issue", override={"nonce": uid()}, request=first, plan=plan)["address"] == a
    assert {a,b} == {m["address"] for m in batch["members"]}
    # Roll back BOTH the registry and its local witness. A third
    # filesystem must reject this internally consistent but stale pair.
    current = (root/policy["profile"]).read_bytes()
    shutil.copytree(witness,root.parent/"saved")
    (root/policy["profile"]).write_bytes(old_book)
    (witness/"tip").write_text(str(old_tip))
    for f in (witness/"history").iterdir():
        if int(f.name)>old_tip:
            f.unlink()
    send("issue", False, request=uid(),plan=plan)
    (root/policy["profile"]).write_bytes(current)
    shutil.rmtree(witness)
    (root.parent/"saved").rename(witness)
    print("PASS coupled registry and journal rollback stopped on separate volume")
    send("issue", False, request=first, plan=sha(b"new"))
    send("issue", False, request=uid(), plan=plan)
    assert send("inventory")["ready"] == 0
    print("PASS parallel clients, lost response recovery, plan binding and reserve exhaustion")
    tx = sha(os.urandom(32))
    def attempt(req, address):
        member = next(m for m in batch["members"] if m["address"] == address)
        assignment = dict(profile=batch["profile"], generation=batch["generation"], batch=batch["id"],
                          request=req, member=member["vault"], commitment=commitment)
        return dict(assignment=assignment, nonce=uid(), tx=tx, sequence=sha(b"journey"), previous=[])

    original = attempt(first, a)
    send("record", False, request=first, state="Attempted", tx=tx)
    send("claim", False, **attempt(first, b))
    send("claim", False, **dict(original, sequence=None))
    send("claim", False, **dict(original, previous=[tx]))
    assert send("claim", **original) == dict(original, state="Attempted")
    send("claim", False, **attempt(second, b))
    send("claim", False, **original)
    send("issue", False, request=first, plan=plan)
    for state in ("Confirmed", "NeedsReview", "Confirmed"):
        send("record", request=first, state=state, tx=tx)
        assert send("status", request=first)["state"] == state
    print("PASS persistent tx identity, duplicate send prevention, reorg and reconfirmation")
    prior = [tx]
    send("resume_move", False, request=first, previous=[sha(b"wrong")])
    resumed = send("resume_move", request=first, previous=prior)
    assert resumed == dict(assignment=original["assignment"], previous=prior, state="Confirmed", address=a)
    assert send("resume_move", override={"nonce": uid()}, request=first, previous=prior) == dict(resumed, plan=plan)
    assert send("record", override={"nonce": uid()}, request=first, state="Confirmed", tx=tx) == dict(
        recorded=True, request=first, state="Confirmed", tx=tx)
    print("PASS fresh registry nonces bind issue, confirmed plan on restart and exact outcome")
    step = dict(original, nonce=uid(), previous=prior, tx=sha(b"second"))
    send("claim", False, **dict(step, sequence=sha(b"other")))
    assert send("claim", **step) == dict(step, state="Attempted")
    send("claim", False, **step)
    send("resume_move", False, request=first, previous=prior)
    send("record", request=first, state="Confirmed", tx=step["tx"])
    send("record", request=first, state="NeedsReview", tx=tx)
    history=send("status", request=first)
    assert history["earlier"] == history["disputed"] == prior and history["state"] == "NeedsReview"
    final = dict(step, nonce=uid(), previous=[tx, step["tx"]], tx=sha(b"third"))
    send("resume_move", False, request=first, previous=final["previous"])
    send("claim", False, **final)
    send("record", request=first, state="Confirmed", tx=tx)
    send("claim", False, **dict(final, previous=list(reversed(final["previous"]))))
    def compete(_):
        req = dict(config, action=dict(op="claim", **dict(final, nonce=uid())))
        r = subprocess.run(base, input=wire(req), capture_output=True, timeout=10)
        if r.returncode:
            assert not r.stdout
            return False
        assert json.loads(r.stdout)["result"]["nonce"] == req["action"]["nonce"]
        return True
    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        replies = list(pool.map(compete, range(2)))
    assert sum(replies) == 1
    send("record", request=first, state="Confirmed", tx=final["tx"])
    send("claim", False, **dict(final, previous=final["previous"]+[final["tx"]], tx=sha(b"fourth")))
    print("PASS three remote steps, concurrent attempts, recovery and earlier confirmation reversal")
    artifact.unlink()
    local("check", False)
    send("issue", False, request=second, plan=plan)
    artifact.write_bytes(b"edited")
    local("check", False)
    send("issue", False, request=second, plan=plan)
    artifact.write_bytes(archive)
    name = root/policy["profile"]
    saved = name.read_bytes()
    name.write_bytes(old_book)
    send("inventory", False)
    name.write_bytes(saved)
    tip = (witness/"tip").read_bytes()
    (witness/"tip").write_bytes(b"0")
    send("inventory", False)
    (witness/"tip").write_bytes(tip)
    assert send("inventory")["used"] == 2
    print("PASS archive loss or tampering, old snapshot and interrupted journal are rejected")
    policy["revision"] += 1
    old_generation = policy["generation"]
    policy["batches"][batch["id"]]["archive"] = sha(b"different")
    local("update", False)
    policy["batches"][batch["id"]]["archive"] = sha(archive)
    policy["generation"] = uid()
    local("update", False)
    policy.update(enabled=False, batches={},phone_key=Ed25519PrivateKey.generate().public_key().public_bytes_raw().hex())
    new_generation = policy["generation"]
    local("update")
    send("inventory", False)
    local("update", False)
    policy["revision"] += 1
    policy["generation"] = old_generation
    local("update", False)
    # A new phone may certify new keys only. Reintroducing an old member
    # under the new generation, even with a new batch ID, is forbidden.
    new_key = policy["phone_key"]
    policy.update(phone_key=seal["key"],generation=uid())
    local("update", False)
    policy.update(phone_key=new_key, enabled=True, generation=new_generation)
    policy["revision"] += 1
    batch.update(id=uid(),generation=new_generation)
    config.update(generation=new_generation,revision=policy["revision"],batch=batch["id"])
    commitment=sha(wire(["WalletVault/Reserve/1",batch]))
    policy["batches"][batch["id"]]=dict(commitment=commitment,archive=sha(archive))
    (root/(batch["id"]+".json")).write_bytes(wire(batch))
    local("update")
    send("stage",False)
    policy["revision"]+=1
    batch.update(id=uid(),members=[dict(vault=uid(),revision=1,epoch=1,address="0x"+os.urandom(20).hex())])
    config.update(revision=policy["revision"],batch=batch["id"])
    commitment=sha(wire(["WalletVault/Reserve/1",batch]))
    policy["batches"][batch["id"]]=dict(commitment=commitment,archive=sha(archive))
    (root/(batch["id"]+".json")).write_bytes(wire(batch))
    local("update")
    assert send("stage")["batch"]==commitment
    assert send("inventory")["ready"]==0
    print("PASS replacing the phone preserves used addresses and requires fresh proofs")
    print("PASS independent witness refuses archive substitution and retired generation")
    print("PASS new generation requires freeze, stale policy cannot be reinstalled")


def main():
    binary = Path(sys.argv[1]).resolve(strict=True)
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="wv-registry-") as folder, tempfile.TemporaryDirectory(dir="/dev/shm",prefix="wv-qa-") as volume:
        checkpoint=Path(volume)/"counter"
        checkpoint.mkdir()
        root = Path(folder)
        home = root/"authority"
        home.mkdir()
        for name in ("host", "client"):
            subprocess.run(["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", root/name], check=True)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1",0))
            port = sock.getsockname()[1]
        cfg = root/"sshd.conf"
        cfg.write_text(f"""Port {port}
ListenAddress 127.0.0.1
HostKey {root}/host
PidFile {root}/pid
AuthorizedKeysFile {root}/client.pub
StrictModes no
PasswordAuthentication no
KbdInteractiveAuthentication no
UsePAM no
DisableForwarding yes
PermitTTY no
ForceCommand {binary} serve {home} {root}/witness {checkpoint}
""")
        (root/"hosts").write_text(f"[127.0.0.1]:{port} "+(root/"host.pub").read_text())
        cmd = ["ssh", "-T", "-F", "/dev/null", "-o", "BatchMode=yes", "-o", "IdentitiesOnly=yes",
               "-o", "StrictHostKeyChecking=yes", "-o", f"UserKnownHostsFile={root}/hosts",
               "-o", "GlobalKnownHostsFile=/dev/null", "-i", root/"client", "-p", str(port),
               getpass.getuser()+"@127.0.0.1", "registry"]
        server = subprocess.Popen(["/usr/sbin/sshd", "-D", "-e", "-f",cfg], stderr=subprocess.DEVNULL)
        try:
            time.sleep(.25)
            assert server.poll() is None
            exercise(binary, home, cmd, checkpoint)
            for case, network in enumerate(["bitcoin","bitcoin","ethereum","base","arbitrum","tron","bitcoin"] if "--desktop" in sys.argv else []):
                server.terminate()
                server.wait(timeout=5)
                checkpoint.rename(Path(volume)/f"old{case}")
                checkpoint.mkdir()
                home.rename(root/f"first{case}")
                (root/"witness").rename(root/f"first-anchor{case}")
                home.mkdir()
                fingerprint = subprocess.check_output(["ssh-keygen","-lf",root/"host.pub","-E","sha256"],text=True).split()[1]
                server = subprocess.Popen(["/usr/sbin/sshd", "-D", "-e", "-f",cfg], stderr=subprocess.DEVNULL)
                time.sleep(.25)
                exercise(binary, home, cmd, checkpoint, dict(port=port, fingerprint=fingerprint, network=network,purpose="Change" if case==6 else "Transfer" if case else "Receive",
                    user=getpass.getuser(),key=str(root/"client")))
        finally:
            server.terminate()
            server.wait(timeout=5)


if __name__ == "__main__":
    main()
