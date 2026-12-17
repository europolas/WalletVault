using System.Text;
using System.Text.Json.Nodes;
namespace WalletVault;

// Bound private child-process IPC before constructing a complete line. A length
// check after StreamReader.ReadLineAsync has already allocated untrusted output.
internal sealed class BoundedLineReader(TextReader reader) : IDisposable
{
    private readonly char[] buffer=new char[4096];
    private int offset,count;
    // Even an already-buffered large frame must not assemble/parse on WPF's
    // dispatcher. Keep UI callbacks in CoreClient on its original context.
    internal Task<JsonObject?> ReadObjectAsync(int maximum,CancellationToken cancellation=default)=>Task.Run<JsonObject?>(async()=>{
        string? line=await ReadLineAsync(maximum,cancellation).ConfigureAwait(false);
        if(line is null)return null;
        cancellation.ThrowIfCancellationRequested();
        var result=JsonNode.Parse(line) as JsonObject??throw new InvalidDataException("Core response must contain a JSON object.");
        cancellation.ThrowIfCancellationRequested();
        return result;
    },cancellation);
    internal async ValueTask<string?> ReadLineAsync(int maximum,CancellationToken cancellation=default)
    {
        if(maximum is <1 or >128*1024*1024)throw new ArgumentOutOfRangeException(nameof(maximum));
        var line=new StringBuilder(Math.Min(maximum,4096));
        while(true){
            cancellation.ThrowIfCancellationRequested();
            if(offset==count){count=await reader.ReadAsync(buffer.AsMemory(),cancellation).ConfigureAwait(false);offset=0;if(count==0){if(line.Length==0)return null;return Finish();}}
            int end=Array.IndexOf(buffer,'\n',offset,count-offset);int length=(end<0?count:end)-offset;
            // One extra character permits CRLF at the exact payload limit.
            if(line.Length+length>maximum+1)throw new InvalidDataException("Core response exceeds the safe size limit.");
            line.Append(buffer,offset,length);offset+=length;
            if(end>=0){offset++;return Finish();}
        }
        string Finish(){if(line.Length>0&&line[^1]=='\r')line.Length--;if(line.Length>maximum)throw new InvalidDataException("Core response exceeds the safe size limit.");return line.ToString();}
    }
    internal static async Task DrainAsync(TextReader reader,CancellationToken cancellation=default)
    {
        char[] scratch=new char[4096];try{while(await reader.ReadAsync(scratch.AsMemory(),cancellation).ConfigureAwait(false)>0){} }finally{Array.Clear(scratch);}
    }
    public void Dispose()=>Array.Clear(buffer);
}
