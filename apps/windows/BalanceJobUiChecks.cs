using System.Text.Json.Nodes;
namespace WalletVault;
public partial class MainWindow
{
    private async Task CheckBalanceNetwork0333()
    {
        var source=records.First(k=>Network(k.Value)=="monero");var other=records.First(k=>Network(k.Value)=="solana");
        string extra=Guid.NewGuid().ToString();var clone=(JsonObject)source.Value.DeepClone();Header(clone)["vault_id"]=extra;records[extra]=clone;
        var ids=new[]{source.Key,extra,other.Key};var oldBalances=balances.ToArray();var oldTimes=balanceTimes.ToArray();var oldProviders=providers;
        var release=new TaskCompletionSource();int calls=0;
        async Task<JsonObject> Read(CancellationToken token,Action<JsonObject> progress){calls++;await release.Task.WaitAsync(token);return new(){["amount"]="1",["balance_complete"]=true};}
        async Task<JsonObject> Held(CancellationToken token,Action<JsonObject> progress){calls++;await Task.Delay(Timeout.Infinite,token);return new();}
        var jobs=new List<BalanceJob>();
        try{
            providers=new(){["monero"]=new(){ProviderId="custom",Endpoint="http://127.0.0.1:1"},["solana"]=new(){ProviderId="custom",Endpoint="http://127.0.0.1:1"}};
            jobs.Add(StartBalance(source.Key,providers["monero"],Read));jobs.Add(StartBalance(extra,providers["monero"],Read));jobs.Add(StartBalance(other.Key,providers["solana"],Held));
            var selected=RefreshNetworkBalances("monero");release.SetResult();await selected.WaitAsync(TimeSpan.FromSeconds(3));
            if(calls!=3||!jobs[2].Running||jobs.Take(2).Any(j=>j.Running)||balances[source.Key]!="1 XMR"||balances[extra]!="1 XMR")throw new InvalidOperationException("Network balance refresh duplicated jobs or waited for an unrelated network.");
            CancelReadOperations();await jobs[2].Task.WaitAsync(TimeSpan.FromSeconds(3));if(jobs[2].Running)throw new InvalidOperationException("Security cancellation did not stop a session read.");
        }finally{
            foreach(var job in jobs)if(job.Running)job.Cancel.Cancel();await Task.WhenAll(jobs.Select(j=>j.Task));records.Remove(extra);foreach(string id in ids)balanceJobs.Remove(id);providers=oldProviders;
            balances.Clear();foreach(var pair in oldBalances)balances[pair.Key]=pair.Value;balanceTimes.Clear();foreach(var pair in oldTimes)balanceTimes[pair.Key]=pair.Value;
        }
    }
}
