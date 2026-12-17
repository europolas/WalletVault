using WalletVault;
int checks=0;
void Check(bool condition,string text){if(!condition)throw new InvalidOperationException(text);checks++;Console.WriteLine("PASS "+text);}
using(var lines=new BoundedLineReader(new StringReader("abc\r\ndef\nlast"))){Check(await lines.ReadLineAsync(3)=="abc","exact-limit CRLF payload");Check(await lines.ReadLineAsync(3)=="def","buffered second line is retained");Check(await lines.ReadLineAsync(4)=="last","last line without LF");Check(await lines.ReadLineAsync(4)==null,"EOF distinguished from empty line");}
using(var lines=new BoundedLineReader(new StringReader("\n\r\n"))){Check(await lines.ReadLineAsync(1)==""&&await lines.ReadLineAsync(1)=="","empty LF and CRLF lines");}
using(var lines=new BoundedLineReader(new StringReader("abcd\n"))){bool rejected=false;try{await lines.ReadLineAsync(3);}catch(InvalidDataException){rejected=true;}Check(rejected,"oversized payload rejected before JSON parsing");}
using(var source=new EndlessReader())using(var lines=new BoundedLineReader(source)){bool rejected=false;try{await lines.ReadLineAsync(16384);}catch(InvalidDataException){rejected=true;}Check(rejected&&source.Characters<=16384+4096,"unterminated stream cannot allocate an unlimited greeting");}
using(var source=new BlockingReader())using(var lines=new BoundedLineReader(source))using(var cancel=new CancellationTokenSource(30)){bool cancelled=false;try{await lines.ReadLineAsync(16384,cancel.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled,"blocked IPC is cancellable");}
using(var source=new BlockingReader())using(var cancel=new CancellationTokenSource(30)){bool cancelled=false;try{await BoundedLineReader.DrainAsync(source,cancel.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled,"discard-only diagnostics drain is cancellable");}
using(var reader=new StringReader(new string('x',1024*1024))){await BoundedLineReader.DrainAsync(reader);Check(true,"large diagnostics are drained without collecting output");}
using(var source=new GatedReader("{\"profile\":\""+new string('x',4*1024*1024)+"\"}\n"))using(var lines=new BoundedLineReader(source)){
    var previous=SynchronizationContext.Current;var dispatcher=new QueuedDispatcher();SynchronizationContext.SetSynchronizationContext(dispatcher);
    try{
        var result=lines.ReadObjectAsync(5*1024*1024);
        try{Check(source.Started.Wait(TimeSpan.FromSeconds(5))&&!result.IsCompleted,"large IPC read returns while worker is blocked; caller remains usable");}
        finally{source.Release.Set();}
        Check(result.Wait(TimeSpan.FromSeconds(10))&&dispatcher.Posts==0&&!source.UsedCallerContext,"large buffered JSON completes without using the caller dispatcher");
        Check(result.Result!["profile"]!.GetValue<string>().Length==4*1024*1024,"large worker-parsed object retains its complete payload");
    }finally{source.Release.Set();SynchronizationContext.SetSynchronizationContext(previous);}
}
using(var lines=new BoundedLineReader(new StringReader("[]\n"))){bool rejected=false;try{await lines.ReadObjectAsync(1024);}catch(InvalidDataException){rejected=true;}Check(rejected,"non-object IPC frame is rejected");}
using(var lines=new BoundedLineReader(new StringReader("{\"p\":\""+new string('x',8192)+"\"}\n"))){bool rejected=false;try{await lines.ReadObjectAsync(1024);}catch(InvalidDataException){rejected=true;}Check(rejected,"worker parser preserves the pre-allocation frame bound");}
Console.WriteLine($"CORE_PIPE_PASS {checks}");
sealed class EndlessReader:TextReader{internal int Characters;public override ValueTask<int> ReadAsync(Memory<char> memory,CancellationToken cancellation=default){memory.Span.Fill('x');Characters+=memory.Length;return ValueTask.FromResult(memory.Length);}}
sealed class BlockingReader:TextReader{public override async ValueTask<int> ReadAsync(Memory<char> memory,CancellationToken cancellation=default){await Task.Delay(Timeout.Infinite,cancellation);return 0;}}
sealed class QueuedDispatcher:SynchronizationContext{internal int Posts;public override void Post(SendOrPostCallback callback,object? state)=>Interlocked.Increment(ref Posts);}
sealed class GatedReader(string text):TextReader{
    private readonly StringReader inner=new(text);private bool first=true;
    internal readonly ManualResetEventSlim Started=new(false),Release=new(false);internal bool UsedCallerContext;
    public override ValueTask<int> ReadAsync(Memory<char> memory,CancellationToken cancellation=default){UsedCallerContext|=SynchronizationContext.Current is QueuedDispatcher;if(first){first=false;Started.Set();if(!Release.Wait(TimeSpan.FromSeconds(10),cancellation))throw new TimeoutException("Worker was not released.");}return inner.ReadAsync(memory,cancellation);}
    protected override void Dispose(bool disposing){if(disposing){inner.Dispose();Started.Dispose();Release.Dispose();}base.Dispose(disposing);}
}
