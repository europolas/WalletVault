using System.Text.Json.Nodes;
namespace WalletVault;

// One bounded public-history read per source/key, shared by startup, the page
// and notification polling. A caller can stop waiting without cancelling a
// different observer; profile/protection boundaries cancel the owned job.
internal sealed class HistoryReadCache
{
    private sealed class Entry
    {
        internal readonly CancellationTokenSource Cancel=new();
        internal readonly TaskCompletionSource<JsonObject> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal JsonObject? Result;
        internal long Saved;
        internal Entry(){_ = Completion.Task.ContinueWith(static task=>{_ = task.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);}
    }
    private readonly object sync=new();
    private readonly TimeSpan timeout;
    internal HistoryReadCache(TimeSpan? timeout=null){this.timeout=timeout??TimeSpan.FromMinutes(3);}
    private readonly Dictionary<string,Entry> entries=[];
    private readonly Dictionary<string,SemaphoreSlim> lanes=[];
    internal Task<JsonObject> Read(string key,string lane,TimeSpan maximumAge,Func<CancellationToken,Task<JsonObject>> read,CancellationToken caller,bool retain=true)
    {
        caller.ThrowIfCancellationRequested();Entry entry;SemaphoreSlim gate;bool start=false;
        lock(sync){
            if(entries.TryGetValue(key,out var old)&&!old.Completion.Task.IsCompleted)entry=old;
            else if(old?.Result is {} cached&&maximumAge>TimeSpan.Zero&&Environment.TickCount64-old.Saved<maximumAge.TotalMilliseconds)return Task.FromResult((JsonObject)cached.DeepClone());
            else{entry=new();entries[key]=entry;start=true;}
            if(!lanes.TryGetValue(lane,out gate!))lanes[lane]=gate=new(1,1);
        }
        if(start)_=Execute(key,entry,gate,read,retain);
        return Observe(entry.Completion.Task,caller);
    }
    private static async Task<JsonObject> Observe(Task<JsonObject> task,CancellationToken caller)=>(JsonObject)(await task.WaitAsync(caller)).DeepClone();
    private async Task Execute(string key,Entry entry,SemaphoreSlim gate,Func<CancellationToken,Task<JsonObject>> read,bool retain)
    {
        bool held=false;
        try{
            await gate.WaitAsync(entry.Cancel.Token);held=true;entry.Cancel.CancelAfter(timeout);
            var result=await read(entry.Cancel.Token);entry.Cancel.Token.ThrowIfCancellationRequested();
            lock(sync){if(!entries.TryGetValue(key,out var current)||!ReferenceEquals(current,entry))throw new OperationCanceledException();if(retain){entry.Result=(JsonObject)result.DeepClone();entry.Saved=Environment.TickCount64;}}
            entry.Completion.TrySetResult(result);
        }catch(OperationCanceledException){entry.Completion.TrySetCanceled();}
        catch(Exception e)when(e is not OutOfMemoryException){entry.Completion.TrySetException(e);}
        finally{if(held)gate.Release();entry.Cancel.Dispose();lock(sync){if(entry.Result==null&&entries.TryGetValue(key,out var current)&&ReferenceEquals(current,entry))entries.Remove(key);}}
    }
    internal void CancelPending()
    {
        lock(sync)foreach(var entry in entries.Values)if(!entry.Completion.Task.IsCompleted)entry.Cancel.Cancel();
    }
    internal void Clear(){lock(sync){foreach(var entry in entries.Values)if(!entry.Completion.Task.IsCompleted)entry.Cancel.Cancel();entries.Clear();}}
}
