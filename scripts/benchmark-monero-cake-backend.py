#!/usr/bin/env python3
"""Private stdin view-only fixture, disposable wallet files, public timing stdout.
Requires the independently pinned Cake monero_c C header beside its binary.
Never supply a real wallet to this synthetic comparison process.
"""
import ctypes as c,json,sys,time,tempfile,pathlib,hashlib
v=json.loads(sys.stdin.readline());assert v['height']>1 and v['balance']>0, 'A nonempty equal-wallet dataset is required';path=pathlib.Path(sys.argv[1]);lib=c.CDLL(str(path/'libmonero_wallet2_api_c.so'))
def f(name,restype,args):
 fn=getattr(lib,'MONERO_'+name);fn.restype=restype;fn.argtypes=args;return fn
ptr=c.c_void_p;txt=c.c_char_p;u64=c.c_uint64;u32=c.c_uint32;b=c.c_bool;integer=c.c_int
checksum=f('checksum_wallet2_api_c_h',txt,[])().decode();assert checksum==hashlib.sha256((path/'monero_wallet2_api_c.h').read_bytes()).hexdigest(), 'Cake C header/binary checksum mismatch'
f('WalletManagerFactory_setLogLevel',None,[integer])(0)
manager=f('WalletManagerFactory_getWalletManager',ptr,[])()
create=f('WalletManager_createWalletFromKeys',ptr,[ptr,txt,txt,txt,integer,u64,txt,txt,txt,u64])
status=f('Wallet_status',integer,[ptr]);error=f('Wallet_errorString',txt,[ptr]);height=f('Wallet_blockChainHeight',u64,[ptr]);balance=f('Wallet_balance',u64,[ptr,u32])
initialize=f('Wallet_init',b,[ptr,txt,u64,txt,txt,b,b,txt]);refresh=f('Wallet_refresh',b,[ptr]);stop=f('Wallet_stop',None,[ptr]);store=f('Wallet_store',b,[ptr,txt]);close=f('WalletManager_closeWallet',b,[ptr,ptr,b])
rows=[]
with tempfile.TemporaryDirectory(prefix='Cake-synthetic-dense-') as d:
 for n in range(v.get('runs',3)):
  start=time.monotonic();walletpath=str(pathlib.Path(d)/('wallet-'+str(n))).encode()
  wallet=create(manager,walletpath,b'Valueless synthetic comparison',b'English',0,0,v['address'].encode(),v['view'].encode(),b'',1)
  assert wallet and status(wallet)==0,(status(wallet),error(wallet).decode())
  f('Wallet_setSubaddressLookahead',None,[ptr,u32,u32])(wallet,1,20)
  f('Wallet_setTrustedDaemon',None,[ptr,b])(wallet,False)
  for index in range(16):f('Wallet_addSubaddress',None,[ptr,u32,txt])(wallet,0,b'synthetic subaddress')
  assert initialize(wallet,v['endpoint'].encode(),0,b'',b'',False,False,b''),error(wallet).decode()
  f('Wallet_setOffline',None,[ptr,b])(wallet,False)
  setup=time.monotonic();f('Wallet_startRefresh',None,[ptr])(wallet);ok=refresh(wallet)
  until=time.monotonic()+20
  while height(wallet)<v['height'] and time.monotonic()<until:time.sleep(.02)
  f('Wallet_pauseRefresh',None,[ptr])(wallet);scanned=time.monotonic()
  assert ok and status(wallet)==0,(status(wallet),error(wallet).decode())
  assert height(wallet)==v['height'] and balance(wallet,0)==v['balance'],{'height':height(wallet),'expected':v['height'],'balance':balance(wallet,0),'expected_balance':v['balance'],'connected':f('Wallet_connected',integer,[ptr])(wallet),'daemon_height':f('Wallet_daemonBlockChainHeight',u64,[ptr])(wallet),'daemon_target':f('Wallet_daemonBlockChainTargetHeight',u64,[ptr])(wallet)}
  assert store(wallet,b''),error(wallet).decode();persist=time.monotonic()
  rows.append({'setup_ms':round((setup-start)*1000),'refresh_ms':round((scanned-setup)*1000),'cache_persist_ms':round((persist-scanned)*1000),'total_ms':round((persist-start)*1000),'height':height(wallet),'stock_wallet_balance_equal':True})
  close(manager,wallet,False)
print('CAKE_SYNTHETIC_RESULT '+json.dumps({'header_checksum_verified':True,'runs':rows}),flush=True)
