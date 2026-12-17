using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace WalletVault;

// A metadata reader may bypass the profile-operation gate, but it must never
// parse a buffer which a concurrent verified commit is replacing and erasing.
internal sealed class ProfileSnapshotBuffer : IDisposable
{
    private readonly object sync=new();
    private byte[] bytes=Encoding.UTF8.GetBytes("{\"files\":{}}");
    private bool disposed;
    internal JsonObject Read()
    {
        byte[] snapshot;
        lock(sync){if(disposed)throw new IOException("SFTP profile snapshot is closed.");snapshot=bytes.ToArray();}
        try{return JsonNode.Parse(snapshot)?.AsObject()??throw new InvalidDataException("Invalid SFTP profile snapshot.");}
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }
    internal void Replace(JsonObject value)
    {
        byte[] next=JsonSerializer.SerializeToUtf8Bytes(value);
        lock(sync){if(disposed){CryptographicOperations.ZeroMemory(next);throw new IOException("SFTP profile snapshot is closed.");}CryptographicOperations.ZeroMemory(bytes);bytes=next;}
    }
    public void Dispose(){lock(sync){if(disposed)return;disposed=true;CryptographicOperations.ZeroMemory(bytes);bytes=[];}}
}
