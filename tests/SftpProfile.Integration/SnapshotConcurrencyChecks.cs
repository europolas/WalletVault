using System.Text.Json.Nodes;
using WalletVault;
internal static class SnapshotConcurrencyChecks
{
    internal static async Task Run()
    {
        ProfileFormatChecks.Run();
        using var buffer=new ProfileSnapshotBuffer();
        JsonObject Value(int revision)=>new(){["files"]=new JsonObject{["desktop/public-fixture"]=new string((char)('a'+revision%26),256*1024)},["revision"]=revision};
        buffer.Replace(Value(0));using var start=new Barrier(5);int reads=0,writes=0;
        var readers=Enumerable.Range(0,4).Select(_=>Task.Run(()=>{start.SignalAndWait();for(int i=0;i<120;i++){var value=buffer.Read();int revision=value["revision"]!.GetValue<int>();string text=value["files"]!["desktop/public-fixture"]!.GetValue<string>();if(text.Length!=256*1024||text.Any(c=>c!='a'+revision%26))throw new InvalidOperationException("Snapshot reader observed a torn or zeroed commit buffer.");Interlocked.Increment(ref reads);}})).ToArray();
        var writer=Task.Run(async()=>{start.SignalAndWait();for(int i=1;i<=240;i++){buffer.Replace(Value(i));Interlocked.Increment(ref writes);await Task.Yield();}});
        await Task.WhenAll(readers.Append(writer));
        if(reads!=480||writes!=240)throw new InvalidOperationException("Concurrent snapshot stress did not finish.");
        var independent=buffer.Read();independent["files"]!["desktop/public-fixture"]="changed outside buffer";if(buffer.Read()["files"]!["desktop/public-fixture"]!.GetValue<string>()=="changed outside buffer")throw new InvalidOperationException("A reader mutated the authoritative snapshot.");
        buffer.Dispose();bool rejected=false;try{buffer.Read();}catch(IOException){rejected=true;}if(!rejected)throw new InvalidOperationException("Closed profile snapshot remained readable.");
        rejected=false;try{buffer.Replace(Value(1));}catch(IOException){rejected=true;}if(!rejected)throw new InvalidOperationException("Closed profile accepted a late commit.");
        Console.WriteLine($"SNAPSHOT_CONCURRENCY_PASS readers={reads} writes={writes} independent-copy=true closed-rejected=true");
    }
}
