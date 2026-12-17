from pathlib import Path
import socket, tempfile, subprocess, os, time, json, urllib.request, argparse
work=Path(__file__).resolve().parents[1]
parser=argparse.ArgumentParser(description='Disposable offline fakechain cross-PC CLI/interoperability test')
parser.add_argument('--resources',type=Path,default=work/'local',help='Folder containing reviewed monero-regtest-tools, monero-official-build and monero-build-deps')
args=parser.parse_args();resources=args.resources.resolve()
(work/'local').mkdir(exist_ok=True)
for required in [resources/'monero-regtest-tools/monero-x86_64-linux-gnu-v0.18.5.4/monerod',resources/'monero-regtest-tools/monero-x86_64-linux-gnu-v0.18.5.4/monero-wallet-rpc',resources/'monero-official-build/WalletVault-Monero-Test',work/'target/debug/examples/monero_cross_pc_check',work/'target/debug/walletvault-cli']:
    if not required.is_file():raise SystemExit(f'Required disposable test tool missing: {required}')
with tempfile.TemporaryDirectory(prefix='wv-xmr-cross-pc-') as temporary:
    area=Path(temporary);(area/'wallets').mkdir()
    sockets=[]
    for _ in range(4):
        s=socket.socket();s.bind(('127.0.0.1',0));sockets.append(s)
    ports=[s.getsockname()[1] for s in sockets]
    for s in sockets:s.close()
    p2p,rpc,zmq,wrpc=ports
    binaries=resources/'monero-regtest-tools/monero-x86_64-linux-gnu-v0.18.5.4'
    services=(work/'local/cross-pc-services.log').open('w')
    commands=[ [str(binaries/'monerod'),'--regtest','--offline','--fixed-difficulty','1','--data-dir',str(area/'chain'),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(rpc),'--p2p-bind-port',str(p2p),'--zmq-rpc-bind-port',str(zmq),'--no-igd','--hide-my-port','--non-interactive'],[str(binaries/'monero-wallet-rpc'),'--wallet-dir',str(area/'wallets'),'--shared-ringdb-dir',str(area/'ringdb'),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(wrpc),'--daemon-address',f'127.0.0.1:{rpc}','--allow-mismatched-daemon-version','--disable-rpc-login','--log-file',str(area/'wallet.log')]]
    children=[]
    try:
        for command in commands:children.append(subprocess.Popen(command,stdout=services,stderr=services))
        for _ in range(100):
            try:
                req=urllib.request.Request(f'http://127.0.0.1:{wrpc}/json_rpc',data=b'{"jsonrpc":"2.0","id":"0","method":"get_version"}',headers={'Content-Type':'application/json'})
                json.load(urllib.request.urlopen(req,timeout=1));break
            except Exception:time.sleep(.2)
        for _ in range(100):
            try:
                req=urllib.request.Request(f'http://127.0.0.1:{rpc}/json_rpc',data=b'{"jsonrpc":"2.0","id":"0","method":"get_info"}',headers={'Content-Type':'application/json'})
                json.load(urllib.request.urlopen(req,timeout=1));break
            except Exception:time.sleep(.2)
        env=os.environ.copy();env.update(WV_XPC_DAEMON=f'http://127.0.0.1:{rpc}',WV_XPC_WALLET_RPC=f'http://127.0.0.1:{wrpc}/json_rpc',WV_MONERO_HELPER=str(resources/'monero-official-build/WalletVault-Monero-Test'),LD_LIBRARY_PATH=str(resources/'monero-build-deps/prefix/usr/lib/x86_64-linux-gnu'))
        with (work/'local/cross-pc.log').open('w') as output:
            result=subprocess.run([str(work/'target/debug/examples/monero_cross_pc_check')],env=env,stdout=output,stderr=output,timeout=900)
        print('CROSS_PC_REGTEST_EXIT',result.returncode)
    finally:
        for p in children:p.terminate()
        for p in children:
            try:p.wait(timeout=10)
            except subprocess.TimeoutExpired:p.kill();p.wait()
        services.close()
