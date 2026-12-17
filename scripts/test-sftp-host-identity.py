#!/usr/bin/env python3
"""Isolated OpenSSH / SSH.NET host identity regression; never edits system SSH.
Build tests/SftpProfile.Integration first. Pass --dotnet if it is not on PATH.
"""
import tempfile,pathlib,socket,subprocess,time,argparse,os
args=argparse.ArgumentParser();args.add_argument('--dotnet',default='dotnet');args.add_argument('--sshd',default='/usr/sbin/sshd');options=args.parse_args()
os.chdir(pathlib.Path(__file__).resolve().parents[1])
with tempfile.TemporaryDirectory(prefix='WalletVault-host-identity-') as d:
 r=pathlib.Path(d);key=r/'host';subprocess.run(['ssh-keygen','-q','-t','ed25519','-N','','-f',str(key)],check=True)
 fp=subprocess.check_output(['ssh-keygen','-lf',str(key)+'.pub','-E','sha256'],text=True).split()[1]
 with socket.socket() as s:s.bind(('127.0.0.1',0));port=s.getsockname()[1]
 conf=r/'sshd.conf';conf.write_text(f'Port {port}\nListenAddress 127.0.0.1\nHostKey {key}\nPidFile {r}/pid\nLogLevel DEBUG3\nPasswordAuthentication no\nKbdInteractiveAuthentication no\nUsePAM no\n')
 with (r/'log').open('w') as log:
  server=subprocess.Popen([options.sshd,'-D','-e','-f',str(conf)],stderr=log,stdout=log)
  try:
   time.sleep(.4)
   if server.poll() is not None:raise RuntimeError((r/'log').read_text())
   p=subprocess.run([options.dotnet,'tests/SftpProfile.Integration/bin/Debug/net10.0/SftpProfile.Integration.dll','--host-key-checks',str(port),fp],capture_output=True,text=True,timeout=55)
   print(p.stdout)
   if p.returncode:print(p.stderr)
   assert p.returncode==0
   text=(r/'log').read_text();assert 'userauth-request' not in text
   print('PASS isolated OpenSSH host observed no authentication request during probe or mismatch')
  finally:server.terminate();server.wait(timeout=5)
