using System.Text.Json.Nodes;
using WalletVault;
int passed=0;
void Check(bool value,string name){if(!value)throw new Exception(name);passed++;}
var cache=new HistoryReadCache();var entered=new TaskCompletionSource();var release=new TaskCompletionSource();int reads=0;
async Task<JsonObject> Slow(CancellationToken token){Interlocked.Increment(ref reads);entered.TrySetResult();await release.Task.WaitAsync(token);return new(){["entries"]=new JsonArray(),["marker"]="shared"};}
var first=cache.Read("key","sol",TimeSpan.Zero,Slow,CancellationToken.None);await entered.Task;
using var observer=new CancellationTokenSource();var second=cache.Read("key","sol",TimeSpan.Zero,Slow,observer.Token);observer.Cancel();try{await second;throw new Exception("Cancelled observer succeeded");}catch(OperationCanceledException){}
Check(reads==1&&!first.IsCompleted,"single flight and independent observer cancellation");
var fast=await cache.Read("fast","eth",TimeSpan.Zero,_=>Task.FromResult(new JsonObject{["marker"]="fast"}),CancellationToken.None);Check(fast["marker"]!.GetValue<string>()=="fast"&&!first.IsCompleted,"slow SOL does not block a different network");
release.SetResult();var value=await first;value["marker"]="changed";
var reused=await cache.Read("key","sol",TimeSpan.FromMinutes(2),Slow,CancellationToken.None);Check(reused["marker"]!.GetValue<string>()=="shared"&&reads==1,"fresh cache reuses an independent result");
int active=0,maximum=0;var laneEntered=new TaskCompletionSource();var laneRelease=new TaskCompletionSource();
async Task<JsonObject> Serialized(CancellationToken token){int n=Interlocked.Increment(ref active);maximum=Math.Max(maximum,n);laneEntered.TrySetResult();await laneRelease.Task.WaitAsync(token);Interlocked.Decrement(ref active);return new();}
var a=cache.Read("a","sol",TimeSpan.Zero,Serialized,CancellationToken.None);await laneEntered.Task;var b=cache.Read("b","sol",TimeSpan.Zero,Serialized,CancellationToken.None);await Task.Delay(30);Check(active==1,"same network/provider has one active history call");laneRelease.SetResult();await Task.WhenAll(a,b);Check(maximum==1,"same-source queue never overlaps");
var ignoredEntered=new TaskCompletionSource();var ignoredRelease=new TaskCompletionSource();
async Task<JsonObject> Ignore(CancellationToken token){ignoredEntered.SetResult();await ignoredRelease.Task;return new(){["marker"]="stale"};}
var stale=cache.Read("stale","eth",TimeSpan.Zero,Ignore,CancellationToken.None);await ignoredEntered.Task;cache.Clear();ignoredRelease.SetResult();try{await stale;throw new Exception("Late old-profile result succeeded");}catch(OperationCanceledException){}
var current=await cache.Read("stale","eth",TimeSpan.Zero,_=>Task.FromResult(new JsonObject{["marker"]="current"}),CancellationToken.None);Check(current["marker"]!.GetValue<string>()=="current","reset rejects an ignored-cancellation stale result");
var pendingEntered=new TaskCompletionSource();int queuedCalls=0;
async Task<JsonObject> Pending(CancellationToken token){pendingEntered.SetResult();await Task.Delay(Timeout.Infinite,token);return new();}
var owner=cache.Read("owner","same",TimeSpan.Zero,Pending,CancellationToken.None);await pendingEntered.Task;
var queued=cache.Read("queued","same",TimeSpan.Zero,_=>{queuedCalls++;return Task.FromResult(new JsonObject());},CancellationToken.None);
cache.CancelPending();foreach(var task in new[]{owner,queued})try{await task;throw new Exception("Paused source succeeded");}catch(OperationCanceledException){}
Check(queuedCalls==0,"pause cancels owned active and queued reads");
reused=await cache.Read("stale","eth",TimeSpan.FromMinutes(2),_=>throw new Exception("Completed cache was refetched"),CancellationToken.None);Check(reused["marker"]!.GetValue<string>()=="current","pause keeps completed cache");
var different=await cache.Read("provider-changed","sol",TimeSpan.FromMinutes(2),_=>Task.FromResult(new JsonObject{["marker"]="new provider"}),CancellationToken.None);Check(different["marker"]!.GetValue<string>()=="new provider","different provider identity cannot reuse another source");
var shortBudget=new HistoryReadCache(TimeSpan.FromMilliseconds(80));var budgetEntered=new TaskCompletionSource();var budgetRelease=new TaskCompletionSource();
async Task<JsonObject> IgnoresBudget(CancellationToken token){budgetEntered.SetResult();await budgetRelease.Task;return new();}
var expiring=shortBudget.Read("old","lane",TimeSpan.Zero,IgnoresBudget,CancellationToken.None);await budgetEntered.Task;
var afterQueue=shortBudget.Read("next","lane",TimeSpan.Zero,_=>Task.FromResult(new JsonObject{["ok"]=true}),CancellationToken.None);
await Task.Delay(180);Check(!afterQueue.IsCompleted,"queued job does not spend its active read deadline waiting");budgetRelease.SetResult();try{await expiring;throw new Exception("Read budget ignored");}catch(OperationCanceledException){}
Check((await afterQueue)["ok"]!.GetValue<bool>(),"next source receives its full deadline after the lane opens");
int pageCalls=0;Task<JsonObject> Page(CancellationToken token){pageCalls++;return Task.FromResult(new JsonObject());}
await cache.Read("page","pages",TimeSpan.Zero,Page,CancellationToken.None,retain:false);await cache.Read("page","pages",TimeSpan.FromMinutes(2),Page,CancellationToken.None,retain:false);Check(pageCalls==2,"pagination results do not accumulate in the head cache");
Console.WriteLine($"PASS {passed} history scheduling/cache checks");
