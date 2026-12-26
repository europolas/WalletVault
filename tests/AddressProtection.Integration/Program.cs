using System.Text.Json;
using System.Text.Json.Nodes;
using WalletVault;
static void Check(bool value,string label)
{
    if(!value)throw new Exception(label);
    Console.WriteLine("PASS "+label);
}
const long now=1797800000;
const string btc="synthetic-address";
string tx=new('a',64);
var monitor=new AddressMonitor();
string Id(string n,string a=btc)=>AddressMonitor.Identity(n,a);
var key=Id("bitcoin");
Check(Id("ethereum","0xAA")==Id("base","0xaa") && Id("arbitrum","0xAA")==Id("base","0xaa"),"EVM network and case aliases");
Check(Id("tron")!=Id("ethereum") && Id("solana","Ab")!=Id("solana","ab"),"distinct address families and case");
var rolling=new AddressMonitor();
var multi=rolling.Get(Id("ethereum","0xAA"));
foreach (var chain in new[]{"ethereum","base","arbitrum"})
{
    multi.Add(new("Signer verified",chain,tx,now,"Confirmed",1));
    multi.Add(new("Receipt",chain,new string('b',64),now+1,"Confirmed",2));
}
for(int i=1;i<=50;i++)multi.Add(new("Submitted","ethereum",i.ToString("x64"),now+2+i,"Confirmed",i+2));
var saved=AddressMonitor.Decode(rolling.Encode()).Get(Id("base","0xaa"));
Check(saved.Events.Count==24 && saved.Events.Count(saved.AfterUse)==3,"24-event rollover retains independent receipt evidence");
saved.TrimTimeline(1);
Check(saved.Events.Count==3 && saved.Events.All(saved.AfterUse),"budget reduction keeps one receipt per chain");
var info=monitor.Get(key);
string Label()=>info.Indicator("bitcoin",now).Label;
Check(Label()=="Unknown","legacy profile defaults to unknown");
Check(info.Indicator("solana",now).Label=="Public by design" && info.Indicator("monero",now).Label=="Monero privacy","coverage exceptions");
JsonObject Result()=>new(){["entries"]=new JsonArray(),["next"]=null,["mainnet_verified"]=true,["network"]="bitcoin",["address"]=btc};
bool Observe(JsonObject r,bool first=true)=>monitor.Observe(key,"bitcoin",btc,r,first,now);
Check(Observe(Result()) && Label()=="Unknown","import cannot become green");
info.Generated=true;
Check(Observe(Result()) && Label()=="No exposure found","new key and checked page");
Check(info.Indicator("bitcoin",now+86400).Label=="Unknown" && info.Indicator("bitcoin",now-1).Label=="Unknown","expired check and clock rollback");
var missingPage=Result();missingPage.Remove("next");
Check(Observe(missingPage) && Label()=="Unknown","missing pagination metadata");
Check(Observe(Result(),false) && Label()=="Unknown","older pages alone are incomplete");
var history=Result();
history["next"]="token";
Check(Observe(history) && Label()=="Unknown","truncated provider history");
var sent=new JsonObject{["txid"]=tx,["direction"]="Sent",["state"]="Confirmed",["time"]=now};
history["entries"]!.AsArray().Add(sent);
history["next"]=null;
Check(Observe(history) && Label()=="Unknown","direction does not prove a signer");
sent["key_visible"]=true;
history["address"]="wrong";
Check(!Observe(history) && info.Evidence==null,"wrong address rejected");
history["address"]=btc;history["network"]="base";
Check(!Observe(history) && info.Evidence==null,"wrong network rejected");
history["network"]="bitcoin";history["mainnet_verified"]=false;
Check(!Observe(history) && info.Evidence==null,"regtest evidence rejected");
history["mainnet_verified"]=true;monitor.Enabled=false;
Check(!Observe(history) && info.Evidence==null,"monitor off");
monitor.Enabled=true;
info.Declared=now;
Check(Observe(Result()) && Label()=="Used elsewhere","manual report blocks green");
info.Add(new("Signed locally","bitcoin",tx,now,"Unconfirmed"));
Check(Label()=="Publication unknown" && info.Evidence==null,"local signature separate");
Check(Observe(history) && Label()=="Public key visible","verified witness");
Check(Observe(history) && info.Events.Count==2,"idempotent history");
Check(Observe(Result()) && Label()=="Public key visible","empty response retains evidence");
for(int i=1;i<100;i++)info.Add(new("Receipt","bitcoin",i.ToString("x64"),now+i,"Confirmed"));
Check(info.Events.Count==24 && info.Evidence?.Tx==tx,"bounded event list preserves evidence");
byte[] encoded=JsonSerializer.SerializeToUtf8Bytes(monitor);
Check(!System.Text.Encoding.UTF8.GetString(encoded).Contains(btc),"no raw address stored");
Check(AddressMonitor.Decode(encoded).Get(key).Evidence?.Tx==tx,"metadata round trip");
foreach(var data in new[]{"""{"Version":2,"Keys":{}}"""u8.ToArray(),"{}"u8.ToArray(),new byte[AddressMonitor.Budget+1]})
{
    try{AddressMonitor.Decode(data);throw new Exception("Invalid metadata accepted");}
    catch(InvalidDataException){}
}
Check(true,"invalid, future and oversized metadata blocked");
var t=Result();t["network"]="tron";
t["signers"]=new JsonArray(new JsonObject{["txid"]=tx,["time"]=now});
Check(monitor.Observe(Id("tron"),"tron",btc,t,true,now) && monitor.Get(Id("tron")).Evidence?.Tx==tx,"TRON verified signer only");
Check(!info.Add(new("Submitted","ethereum","invalid",now,"Accepted")),"malformed transaction ID");
var newer=Result();
newer["entries"]=new JsonArray(new JsonObject{["txid"]=new string('f',64),["direction"]="Received",["time"]=now+30,
    ["state"]="Confirmed",["inputs_checked"]=true,["amount"]="0.01",["sender"]="source"});
var repeat=new AddressMonitor();
var note=repeat.Get(key);
note.Add(new("Signer verified","bitcoin",tx,now,"Confirmed"));
repeat.Observe(key,"bitcoin",btc,newer,true,now+31,_=>true);
Check(!note.ReceivedAgain,"internal transfer excluded");
repeat.Observe(key,"bitcoin",btc,newer,true,now+31,_=>false);
Check(note.ReceivedAgain && note.Indicator("bitcoin",now+31).Label=="Received again","external receipt after use");
Check(note.Indicator("base",now+31).Label=="Public key visible","cross-network receipt remains scoped");
Check(!note.Add(new("Receipt","bitcoin",new string('f',64),now+30,"Confirmed")),"repeated receipt coalesced");

var scoped=new AddressMonitor();
var shared=scoped.Get(Id("base"));
shared.Add(new("Signer verified","ethereum",tx,now-200,"Failed"));
shared.Add(new("Signer verified","base",tx,now-100,"Confirmed",10));
shared.Add(new("Receipt","base",new string('b',64),0,"Confirmed",11));
Check(shared.Indicator("base",now).Label=="Received again" && shared.Indicator("ethereum",now).Label=="Public key visible","failed transaction and second network stay scoped");
for(int i=1;i<40;i++)shared.Add(new("Signed locally","ethereum",i.ToString("x64"),now-i,"Unconfirmed"));
var persisted=AddressMonitor.Decode(JsonSerializer.SerializeToUtf8Bytes(scoped)).Get(Id("base"));
Check(persisted.Proof("base")?.Tx==tx && persisted.Proof("ethereum")?.State=="Failed","each network keeps its proof past timeline eviction");
Check(persisted.Add(new("Signer verified","base",tx,now-90,"Confirmed",12)) && persisted.Proof("base")?.Block==12,"reorg updates block even if confirmation label unchanged");
Check(!persisted.Add(new("Signer verified","base",tx,now-90,"Confirmed",12)),"exact replay is idempotent");
var fresh=new AddressMonitor();
var f=fresh.Get(key);
f.Generated=true;
bool Fresh(JsonObject r)=>fresh.Observe(key,"bitcoin",btc,r,true,now);
Check(Fresh(Result()) && f.Indicator("bitcoin",now).Label=="No exposure found","complete synthetic empty page");
fresh.Enabled=false;fresh.Enabled=true;
Check(f.Indicator("bitcoin",now).Label=="Unknown","off interval invalidates cached coverage");
var broken=Result();broken["entries"]=null;
Check(Fresh(Result()) && !Fresh(broken) && f.Indicator("bitcoin",now).Label=="Unknown","malformed response invalidates earlier coverage");
var malformed=Result();malformed["history_limited"]="false";
Check(Fresh(malformed) && f.Indicator("bitcoin",now).Label=="Unknown","wrong type for pagination flag");
Check(!fresh.Observe(Id("bitcoin","other"),"bitcoin",btc,Result(),true,now),"wrong local identity");
foreach(var amount in new[]{"-1","1E7","0.0","9..2","1xyz"," 32"})
{
    var invalid=newer.DeepClone().AsObject();
    invalid["entries"]![0]!["amount"]=amount;
    fresh.Observe(key,"bitcoin",btc,invalid,true,now+31,_=>false);
    Check(f.Events.Count==0,"reject malformed or zero amount "+amount);
}
var legacy=JsonNode.Parse(encoded)!.AsObject();
legacy["Keys"]![key]!.AsObject().Remove("Proofs");
Check(AddressMonitor.Decode(JsonSerializer.SerializeToUtf8Bytes(legacy)).Get(key).Proof("bitcoin")?.Tx==tx,"old single proof migrates without losing evidence");
var damaged=JsonNode.Parse(encoded)!.AsObject();
damaged["Keys"]![key]!["Proofs"]!["bitcoin"]!["Network"]="base";
try{AddressMonitor.Decode(JsonSerializer.SerializeToUtf8Bytes(damaged));throw new Exception("inconsistent chain");}
catch(InvalidDataException){Check(true,"inconsistent proof rejected");}
var large = new AddressMonitor();
for(int i=0;i<512;i++)
{
    var k=large.Get(Id("bitcoin","large"+i));
    k.Evidence=k.Proofs["bitcoin"]=new("Signer verified","bitcoin",tx,now,"Confirmed",1);
    for(int j=24;j>=1;j--) k.Events.Add(new(j==1?"Receipt":"Signed locally","bitcoin",j.ToString("x64"),now+j,"Confirmed",j+1));
}
Check(JsonSerializer.SerializeToUtf8Bytes(large).Length>AddressMonitor.Budget,"large history exceeds budget before pruning");
var pruned=AddressMonitor.Decode(large.Encode());
Check(pruned.Keys.Count==512 && pruned.Keys.Values.All(k=>k.ReceivedAgain && k.Proof("bitcoin")?.Tx==tx && k.Events[0].At==now+24),"512 populated keys retain receipts, evidence and newest event");
foreach (var input in new[] {
    """{"Version":1,"Keys":{},"Reserve":{"Ready":true}}""",
    """{"Version":1,"Version":1,"Keys":{}}""",
    "{\"Version\":1,\"Keys\":{\""+key+"\":{\"Allocation\":true}}}",
    "{\"Version\":1,\"Keys\":{\""+key+"\":{},\""+key+"\":{}}}",
    "{\"Version\":1,\"Keys\":{"
})
{
    try { AddressMonitor.Decode(System.Text.Encoding.UTF8.GetBytes(input)); throw new Exception("Unsupported profile would be overwritten"); }
    catch (InvalidDataException) { Check(true,"unsupported or incomplete metadata blocked before save"); }
}

var walletId = Guid.NewGuid();
string scope = AddressMonitor.RoleScope(walletId, "ethereum");
var pair = new WalletRoles(Id("ethereum","vault"),Id("ethereum","everyday"),true);
var assigned = new AddressMonitor();
assigned.Roles.Add(scope,pair);
Check(pair.Valid && AddressMonitor.Decode(assigned.Encode()).Roles[scope]==pair,"independent wallet roles round trip");
Check(scope!=AddressMonitor.RoleScope(walletId,"base") && scope!=AddressMonitor.RoleScope(Guid.NewGuid(),"ethereum"),"roles never cross wallet or chain boundaries");
Check(pair.Role(pair.Vault)=="Vault" && pair.Role(pair.Spending)=="Spending" && pair.Role(key)=="","only the exact identities have roles");
foreach (var policy in new[]{"Monitor","Ask","Prepare"})
{
    assigned.Roles[scope]=pair with {AfterPayment=policy};
    Check(AddressMonitor.Decode(assigned.Encode()).Roles[scope].AfterPayment==policy,"review preference "+policy);
}
assigned.Roles[scope]=pair with {AfterPayment="Send"};
try{AddressMonitor.Decode(assigned.Encode());throw new Exception("automatic send accepted");}
catch(InvalidDataException){Check(true,"unknown payment policy rejected");}
assigned.Roles[scope]=pair with {Spending=pair.Vault};
try{AddressMonitor.Decode(assigned.Encode());throw new Exception("same address accepted for both roles");}
catch(InvalidDataException){Check(true,"duplicate role addresses rejected");}
var capped=pair with {AfterPayment="Prepare", FeeBasisPoints=50, FeeCents=250};
assigned.Roles[scope]=capped;
Check(capped.Valid && AddressMonitor.Decode(assigned.Encode()).Roles[scope]==capped,"per-network percentage and USD limit survive restart");
Check((capped with {MinimumCents=1}).Valid && !(capped with {MinimumCents=0}).Valid &&
      !(capped with {MinimumCents=100000001}).Valid && !(capped with {MinimumCents=5,AfterPayment="Ask"}).Valid &&
      !(capped with {FeeBasisPoints=0}).Valid && !(capped with {FeeCents=-1}).Valid &&
      !(capped with {FeeBasisPoints=10001}).Valid && !(capped with {FeeCents=null}).Valid,"invalid or incomplete fee caps rejected");
