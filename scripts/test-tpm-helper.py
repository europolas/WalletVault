#!/usr/bin/env python3
"""TPM adapter library on an OWNED disposable simulator, never a system TPM.

Private broker traffic carries synthetic keys and must not be printed/logged.
The production helper excludes cmd/wv-tpm-lab and has no TCP fallback.
"""
import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--tools', type=Path, required=True)
    parser.add_argument('--helper', type=Path, required=True)
    parser.add_argument('--core', type=Path, required=True)
    parser.add_argument('--result', type=Path, required=True)
    args = parser.parse_args()
    tools, helper, core = args.tools.resolve(), args.helper.resolve(), args.core.resolve()
    env = os.environ.copy()
    env['LD_LIBRARY_PATH'] = str(tools/'lib/x86_64-linux-gnu')+':'+str(tools/'lib/x86_64-linux-gnu/swtpm')
    report = {'scope':'native_adapter_library_on_owned_simulator','physical_tpm_tested':False,
              'windows_cng_parent_tested':False,'funds_broadcast':False}
    for mode in ['selftest', 'core']:
        with tempfile.TemporaryDirectory(prefix='wv-native-tpm-test-') as temporary:
            directory = Path(temporary)
            with socket.socket() as reservation:
                reservation.bind(('127.0.0.1',0)); port = reservation.getsockname()[1]
            emulator = subprocess.Popen([str(tools/'bin/swtpm'),'socket','--tpm2','--tpmstate',f'dir={directory}',
                '--server',f'type=tcp,bindaddr=127.0.0.1,port={port}', '--ctrl',f'type=tcp,bindaddr=127.0.0.1,port={port+1}',
                '--flags','not-need-init','--seccomp','action=none'],env=env,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE)
            child = broker = None
            try:
                for _ in range(100):
                    if emulator.poll() is not None: raise RuntimeError('Owned simulator did not start')
                    try:
                        with socket.create_connection(('127.0.0.1',port), timeout=.1): break
                    except OSError: time.sleep(.02)
                env['TPM2TOOLS_TCTI']=f'swtpm:host=127.0.0.1,port={port}'
                for command in [['startup','-c'],['dictionarylockout','--setup-parameters','--max-tries','32','--recovery-time','600','--lockout-recovery-time','600']]:
                    r=subprocess.run([str(tools/'bin/tpm2'),*command],env=env,capture_output=True,timeout=30)
                    if r.returncode: raise RuntimeError('Owned simulator initialization failed')
                if mode == 'selftest':
                    r=subprocess.run([str(helper),f'127.0.0.1:{port}','--selftest'],capture_output=True,text=True,timeout=60)
                    if r.returncode: raise RuntimeError('Adapter self-test failed: '+r.stderr[-500:]+' '+r.stdout[-500:])
                    value=json.loads(r.stdout); assert value['passed'] and value['dictionary_attack_after']['counter']==1
                    report['synthetic_selftest']=value
                else:
                    broker=subprocess.Popen([str(helper),f'127.0.0.1:{port}'],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True)
                    child=subprocess.Popen([str(core)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True)
                    completed=False
                    for _ in range(16):
                        line=child.stdout.readline(24001)
                        if not line or len(line)>24000: raise RuntimeError('Core broker failed')
                        packet=json.loads(line)
                        if packet.get('operation')=='complete':
                            report['core_flow']=packet;completed=True;break
                        # Never print line/reply or any decoded secret.
                        broker.stdin.write(line);broker.stdin.flush()
                        reply=broker.stdout.readline(24001)
                        if not reply or len(reply)>24000: raise RuntimeError('TPM adapter failed: '+broker.stderr.read()[-500:])
                        child.stdin.write(reply);child.stdin.flush()
                    assert completed
                    child.stdin.close();assert child.wait(timeout=30)==0
                    broker.stdin.close();assert broker.wait(timeout=30)==0
                    assert report['core_flow']['code_characters']==12
                    assert report['core_flow']['outbound_qr_frames']==1
                    assert 0 < report['core_flow']['outbound_qr_binary_bytes'] <= 2953
                    assert report['core_flow']['local_solana_signature_verified']
                    assert report['core_flow']['wrong_reply_rejected_by_tpm']
                    assert report['core_flow']['old_reply_rejected_by_tpm_on_new_request']
                report[mode+'_passed']=True
            finally:
                for process in [child,broker,emulator]:
                    if process is not None:
                        if process.poll() is None:
                            process.terminate()
                            try: process.wait(timeout=5)
                            except subprocess.TimeoutExpired: process.kill();process.wait(timeout=5)
                        for stream in [process.stdin,process.stdout,process.stderr]:
                            if stream is not None and not stream.closed: stream.close()
    report['passed']=True
    args.result.write_text(json.dumps(report,indent=2)+'\n')
    print(json.dumps(report,indent=2))


if __name__=='__main__': main()
