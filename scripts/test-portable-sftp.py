#!/usr/bin/env python3
"""Real isolated OpenSSH transport; disposable synthetic archives only."""
import argparse, os, pathlib, socket, subprocess, tempfile, time
p=argparse.ArgumentParser();p.add_argument('--dotnet',default='dotnet');args=p.parse_args()
repo=pathlib.Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory(prefix='WalletVault-portable-sftp-') as folder:
 root=pathlib.Path(folder)
 for name in ['host','client']:
  subprocess.run(['ssh-keygen','-q','-t','rsa','-b','3072','-N','','-f',str(root/name)],check=True)
 fingerprint=subprocess.check_output(['ssh-keygen','-lf',str(root/'host.pub'),'-E','sha256'],text=True).split()[1]
 with socket.socket() as s:s.bind(('127.0.0.1',0));port=s.getsockname()[1]
 config=root/'sshd.conf';config.write_text(f'Port {port}\nListenAddress 127.0.0.1\nHostKey {root}/host\nPidFile {root}/pid\nAuthorizedKeysFile {root}/client.pub\nStrictModes no\nPasswordAuthentication no\nKbdInteractiveAuthentication no\nUsePAM no\nSubsystem sftp internal-sftp\n')
 with (root/'server.log').open('w') as log:
  server=subprocess.Popen(['/usr/sbin/sshd','-D','-e','-f',str(config)],stdout=log,stderr=log)
  try:
   time.sleep(.3)
   if server.poll() is not None:raise RuntimeError((root/'server.log').read_text())
   subprocess.run([args.dotnet,str(repo/'tests/SftpProfile.Integration/bin/Debug/net10.0/SftpProfile.Integration.dll'),'--portable-archives',str(root/'fixture'),str(port),fingerprint,str(root/'client')],check=True,timeout=90,cwd=repo)
  finally:server.terminate();server.wait(timeout=5)
