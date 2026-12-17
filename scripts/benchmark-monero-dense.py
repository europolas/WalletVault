#!/usr/bin/env python3
"""Build both helper versions before running. Synthetic private view material
stays in RAM/temporary directories and is never included in the JSON report.
Any optional Cake comparison must pass height/balance equality before timing
is accepted. This does not measure the Flutter UI, mobile hardware or mainnet.
"""
from pathlib import Path
import tempfile,subprocess,time,json,urllib.request,threading,http.server,os,socket,argparse,statistics
p=argparse.ArgumentParser(description='Dense valueless Monero scan/cache benchmark; never opens a real wallet.')
p.add_argument('--transactions',type=int,default=16);p.add_argument('--blocks',type=int,default=301);p.add_argument('--runs',type=int,default=3);p.add_argument('--latency',type=float,default=0)
p.add_argument('--tools',type=Path,default=Path('local/monero-regtest-tools/monero-x86_64-linux-gnu-v0.18.5.4'))
p.add_argument('--baseline',type=Path,default=Path('local/monero0340-baseline/WalletVault-Monero-Test'))
p.add_argument('--candidate',type=Path,default=Path('local/monero-official-build/WalletVault-Monero-Test'))
p.add_argument('--library-path',type=Path,default=Path('local/monero-build-deps/prefix/usr/lib/x86_64-linux-gnu'))
p.add_argument('--cake-backend-directory',type=Path)
p.add_argument('--report',type=Path,default=Path('local/monero-dense-benchmark.json'))
a=p.parse_args()
if not 1<=a.transactions<=64 or not 230<=a.blocks<=20000 or not 1<=a.runs<=10 or not 0<=a.latency<=5:p.error('Benchmark bounds exceeded')
root=Path(__file__).resolve().parents[1];os.chdir(root);binary=a.tools.resolve();children=[]
for executable in [binary/'monerod',binary/'monero-wallet-rpc',a.baseline,a.candidate]:
 if not executable.is_file():p.error('Prepare official regtest tools and both helper executables first')
area=tempfile.TemporaryDirectory(prefix='WalletVault-monero-dense-');d=Path(area.name);(d/'miner').mkdir();(d/'observer').mkdir()
def port():
 with socket.socket() as s:s.bind(('127.0.0.1',0));return s.getsockname()[1]
daemon,miner,observer,p2p,proxy=[port() for _ in range(5)]
log=(root/'local/monero-dense-services.log').open('w')
def rpc(port,method,params=None):
 request=urllib.request.Request(f'http://127.0.0.1:{port}/json_rpc',json.dumps({'jsonrpc':'2.0','id':'1','method':method,'params':params or {}}).encode(),headers={'Content-Type':'application/json'})
 with urllib.request.urlopen(request,timeout=180) as response:value=json.load(response)
 if 'error' in value:raise RuntimeError('Isolated RPC '+method+' rejected: '+str(value['error']))
 return value['result']
class Proxy(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  req=urllib.request.Request(f'http://127.0.0.1:{daemon}'+self.path)
  with urllib.request.urlopen(req,timeout=180) as resp:result=resp.read();kind=resp.headers.get('Content-Type','application/octet-stream')
  self.send_response(200);self.send_header('Content-Type',kind);self.send_header('Content-Length',str(len(result)));self.end_headers();self.wfile.write(result)
 def do_POST(self):
  body=self.rfile.read(int(self.headers.get('Content-Length',0)))
  if 'getblocks' in self.path:time.sleep(a.latency)
  req=urllib.request.Request(f'http://127.0.0.1:{daemon}'+self.path,body,headers={'Content-Type':self.headers.get('Content-Type','application/octet-stream')})
  with urllib.request.urlopen(req,timeout=180) as resp:result=resp.read();kind=resp.headers.get('Content-Type','application/octet-stream')
  self.send_response(200);self.send_header('Content-Type',kind);self.send_header('Content-Length',str(len(result)));self.end_headers();self.wfile.write(result)
 def log_message(self,*_):pass
server=http.server.ThreadingHTTPServer(('127.0.0.1',proxy),Proxy);threading.Thread(target=server.serve_forever,daemon=True).start()
try:
 commands=[[str(binary/'monerod'),'--regtest','--offline','--fixed-difficulty','1','--db-sync-mode','safe','--data-dir',str(d/'chain'),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(daemon),'--p2p-bind-port',str(p2p),'--no-zmq','--no-igd','--hide-my-port','--non-interactive']]
 for name,prt in [('miner',miner),('observer',observer)]:
  commands.append([str(binary/'monero-wallet-rpc'),'--wallet-dir',str(d/name),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(prt),'--daemon-address',f'127.0.0.1:{daemon}','--allow-mismatched-daemon-version','--disable-rpc-login','--log-file',str(d/(name+'.log'))])
 for cmd in commands:
  children.append(subprocess.Popen(cmd,stdout=log,stderr=log))
 for prt in [daemon,miner,observer]:
  for _ in range(120):
   try:rpc(prt,'get_info' if prt==daemon else 'get_version');break
   except Exception:time.sleep(.25)
 for prt,name in [(miner,'miner'),(observer,'observer')]:rpc(prt,'create_wallet',{'filename':name,'password':'Valueless synthetic benchmark','language':'English'})
 mining=rpc(miner,'get_address')['address'];address=rpc(observer,'get_address')['address'];view=rpc(observer,'query_key',{'key_type':'view_key'})['key']
 destinations=[{'address':rpc(observer,'create_address',{'account_index':0})['address'],'amount':10000000} for _ in range(16)]
 rpc(daemon,'generateblocks',{'amount_of_blocks':150,'wallet_address':mining});rpc(miner,'refresh')
 print('Preparing dense synthetic transactions',flush=True)
 for n in range(a.transactions):
  rpc(miner,'transfer_split',{'destinations':destinations,'priority':1,'ring_size':16});rpc(daemon,'generateblocks',{'amount_of_blocks':1,'wallet_address':mining});rpc(miner,'refresh');print('Synthetic transaction',n+1,flush=True)
 height=rpc(daemon,'get_info')['height']
 while height<a.blocks:
  rpc(daemon,'generateblocks',{'amount_of_blocks':min(100,a.blocks-height),'wallet_address':mining});height=rpc(daemon,'get_info')['height']
 rpc(observer,'refresh');expected=rpc(observer,'get_balance')['balance'];assert expected==a.transactions*16*10000000
 request={'action':'scan','endpoint':f'http://127.0.0.1:{proxy}','address':address,'view':view,'password':'ab'*32,'restore_height':0,'saved_height':0,'budget_ms':90000,'subaddresses':[[0,n] for n in range(1,17)],'images':[],'regtest':True}
 env=os.environ.copy();env['LD_LIBRARY_PATH']=str(a.library_path.resolve())
 def scan(exe,request,interrupt=False):
  child=subprocess.Popen([str(exe)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=log,text=True,env=env);start=time.monotonic();assert json.loads(child.stdout.readline())['event']=='ready';child.stdin.write(json.dumps({k:v for k,v in request.items() if not k.startswith('_')})+'\n');child.stdin.flush();checkpoints=[];saved=request['saved_height'];cache=None;result=None
  try:
   for line in child.stdout:
    v=json.loads(line)
    if v.get('event')=='checkpoint':
     saved=v['scan_height'];checkpoints.append({'height':saved,'elapsed_ms':round((time.monotonic()-start)*1000),'outputs':len(v['outputs']),'cache_bytes':len(v['cache'])//2});cache={'keys':v['keys'],'cache':v['cache'],'saved_height':saved,'_outputs':v['outputs']};child.stdin.write('saved\n');child.stdin.flush()
     if interrupt:break
    elif v.get('ok')==True:result=v;break
    elif v.get('ok')==False:raise RuntimeError('Synthetic helper rejected benchmark')
   if not interrupt:
    assert result and result['scan_height']==height and int(result['raw'])==expected,(result,expected)
    child.stdin.close();assert child.wait(timeout=10)==0
   return {'elapsed_ms':round((time.monotonic()-start)*1000),'checkpoints':checkpoints,'complete':bool(result),'height':saved,'outputs':checkpoints[-1]['outputs'],'balance_equal_to_stock_wallet_rpc':not interrupt,'stats':{k:result[k] for k in result or {} if k.endswith('_ms') or k in ['refresh_calls','offset_derivations']}},cache
  finally:
   if child.poll() is None:child.kill();child.wait()
 # Pair independently derived stock-wallet key images with helper output
 # public keys; the helper has only view material and receives no spend key.
 initial,cache=scan(a.candidate.resolve(),request)
 incoming=rpc(observer,'incoming_transfers',{'transfer_type':'all'})['transfers']
 by_key={v['pubkey']:v['key_image'] for v in incoming}
 request['images']=[{'id':v['txid']+':'+str(v['index']),'image':by_key[v['key']]} for v in cache['_outputs']]
 assert len(request['images'])==a.transactions*16
 print('Stock key images matched',len(request['images']),flush=True)
 results={label:{'runs':[]} for label in ['baseline','current']}
 executables={'baseline':a.baseline.resolve(),'current':a.candidate.resolve()}
 order=[]
 for n in range(a.runs):
  for label in (['baseline','current'] if n%2==0 else ['current','baseline']):
   result,cache=scan(executables[label],request);results[label]['runs'].append(result);order.append(label);print(label,n+1,result['elapsed_ms'],flush=True)
 for label,exe in executables.items():
  results[label]['median_ms']=statistics.median(r['elapsed_ms'] for r in results[label]['runs'])
  interrupted,cache=scan(exe,request,True);resumed,_=scan(exe,{**request,**cache});assert resumed['height']==height
  results[label]['interrupted_after_saved_checkpoint']=interrupted
  results[label]['resume']=resumed
 results['run_order']=order
 if a.cake_backend_directory:
  cake_input={'address':address,'view':view,'endpoint':f'http://127.0.0.1:{proxy}','height':height,'balance':expected,'runs':a.runs}
  cake=subprocess.run(['python3',str(root/'scripts/benchmark-monero-cake-backend.py'),str(a.cake_backend_directory.resolve())],input=json.dumps(cake_input)+'\n',text=True,capture_output=True,timeout=120)
  if cake.returncode:
   results['cake_backend']={'status':'REJECTED','reason':'Backend did not complete the equal-wallet fixture; no comparative speed claim is valid.'}
   print('CAKE_COMPARISON_REJECTED',flush=True)
   (root/'local/monero-cake-diagnostic.log').write_text(cake.stderr)
  else:
   line=next(row for row in cake.stdout.splitlines() if row.startswith('CAKE_SYNTHETIC_RESULT '));results['cake_backend']=json.loads(line.split(' ',1)[1]);print('CAKE_COMPARISON_PASS',flush=True)
 report={'date':time.strftime('%Y-%m-%d',time.gmtime()),'scope':'Disposable isolated fakechain; actual pinned official wallet2; equal address/view/registered subaddresses and dense transactions; no real wallets, P2P or third-party RPC. Mainnet wallet throughput is not measured.','blocks':height,'transactions':a.transactions,'outputs':a.transactions*16,'artificial_getblocks_latency_seconds':a.latency,'stock_wallet_rpc_balance_equal':True,'upstream_commit':subprocess.check_output(['git','-C','local/monero-official-src','rev-parse','HEAD'],text=True).strip(),'upstream_clean':not subprocess.check_output(['git','-C','local/monero-official-src','status','--porcelain','--untracked-files=no']),**results}
 a.report.write_text(json.dumps(report,indent=2)+'\n');print('DENSE_BENCHMARK_PASS',flush=True)
finally:
 server.shutdown()
 for child in children:child.terminate()
 for child in children:
  try:child.wait(timeout=15)
  except subprocess.TimeoutExpired:child.kill();child.wait()
 log.close();area.cleanup()
