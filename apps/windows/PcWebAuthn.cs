using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WalletVault;

internal static class PcWebAuthn
{
    private const uint UserVerificationRequired = 1;
    private const uint PlatformOrSecurityKey = 0;
    private const string CredentialType = "public-key";

    internal static async Task<JsonObject?> InvokeAsync(IntPtr window, JsonObject request, bool register, CancellationToken token)
    {
        if (ApiVersion() < 3)
            throw new InvalidOperationException("This version of Windows does not support cancellable Windows Hello or security-key requests.");
        string server = request["rp"]!.GetValue<string>();
        string challenge = request["challenge"]!.GetValue<string>();
        if (server != "walletvault.dev" || challenge.Length != 43 || challenge.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidDataException("Invalid Windows security-key request.");
        var ids = request["credential_ids"]!.AsArray().Select(i => Convert.FromBase64String(i!.GetValue<string>())).ToArray();
        if (ids.Length > 2 || ids.Any(id => id.Length is <1 or >1024)) throw new InvalidDataException("Invalid security-key allow list.");
        uint timeout = (uint)Math.Clamp(request["remaining_ms"]?.GetValue<long>() ?? 60000, 1, 120000);

        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            int result = GetCancellationId(out Guid cancellationId);
            Marshal.ThrowExceptionForHR(result);
            using var registration = token.Register(() => { CancelOperation(ref cancellationId); });
            using var memory = new NativeMemory();
            IntPtr cancel = memory.Structure(cancellationId);
            var input = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = register ? "webauthn.create" : "webauthn.get",
                challenge, origin = "https://walletvault.dev", crossOrigin = false,
            });
            var client = new ClientData { Version=1, Length=(uint)input.Length, Data=memory.Bytes(input), Hash=memory.Text("SHA-256") };
            var credentials = memory.Credentials(ids);
            if (register)
            {
                var rp = new Rp { Version=1, Id=memory.Text(server), Name=memory.Text("WalletVault") };
                byte[] userId = Convert.FromBase64String(request["user_id"]!.GetValue<string>());
                if (userId.Length != 16) throw new InvalidDataException("Invalid security-key account identifier.");
                var user = new User { Version=1, Length=16, Identifier=memory.Bytes(userId),
                    Name=memory.Text("WalletVault " + Convert.ToHexString(userId)[..8]), DisplayName=memory.Text("WalletVault") };
                var algorithms = new Parameters { Count=1, Pointer=memory.Structure(new Algorithm
                    { Version=1, Type=memory.Text(CredentialType), Cose=-7 }) };
                var options = new MakeOptions { Version=2, Timeout=timeout,
                    Credentials=credentials, Attachment=PlatformOrSecurityKey,
                    Verification=UserVerificationRequired, Attestation=1, Cancellation=cancel };
                result = MakeCredential(window, ref rp, ref user, ref algorithms, ref client, ref options, out IntPtr attestation);
                if (result != 0) return Failure(result, token);
                try
                {
                    var value = Marshal.PtrToStructure<Attestation>(attestation);
                    return new JsonObject { ["id"]=Read(value.Id, value.IdLength,1024),
                        ["authenticator_data"]=Read(value.Data, value.Length,4096) };
                }
                finally { FreeAttestation(attestation); }
            }
            else
            {
                if (ids.Length == 0) throw new InvalidOperationException("This profile has no registered security keys.");
                var options = new GetOptions { Version=3, Timeout=timeout, Credentials=credentials,
                    Attachment=PlatformOrSecurityKey, Verification=UserVerificationRequired, Cancellation=cancel };
                result = GetAssertion(window, server, ref client, ref options, out IntPtr assertion);
                if (result != 0) return Failure(result, token);
                try
                {
                    var value = Marshal.PtrToStructure<Assertion>(assertion);
                    return new JsonObject { ["id"]=Read(value.Credential.Id, value.Credential.Length,1024),
                        ["authenticator_data"]=Read(value.Data, value.Length,4096),
                        ["signature"]=Read(value.Signature, value.SignatureLength,128),
                        ["client_data"]=Convert.ToBase64String(input) };
                }
                finally { FreeAssertion(assertion); }
            }
        }, token);
    }

    private static JsonObject? Failure(int result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? name = Marshal.PtrToStringUni(GetErrorName(result));
        if (name == "NotAllowedError" || result is unchecked((int)0x800704C7) or unchecked((int)0x80090036)) return null;
        throw new InvalidOperationException(name == "ConstraintError"
            ? "The security key does not support the required user verification."
            : "Windows Hello or the security key could not complete this request.");
    }
    private static string Read(IntPtr pointer, uint length, int max)
    {
        if (length == 0 || length > max || pointer == IntPtr.Zero) throw new InvalidDataException("Invalid response from Windows security.");
        var bytes = new byte[length];
        Marshal.Copy(pointer, bytes, 0, (int)length);
        return Convert.ToBase64String(bytes);
    }

    private sealed class NativeMemory : IDisposable
    {
        private readonly List<IntPtr> allocations = [];
        private IntPtr Allocate(int length)
        {
            IntPtr pointer = Marshal.AllocHGlobal(length);
            allocations.Add(pointer);
            return pointer;
        }
        internal IntPtr Structure<T>(T value) where T : struct
        {
            var pointer = Allocate(Marshal.SizeOf<T>());
            Marshal.StructureToPtr(value, pointer, false);
            return pointer;
        }
        internal IntPtr Bytes(byte[] data)
        {
            IntPtr pointer = Allocate(data.Length);
            Marshal.Copy(data, 0, pointer, data.Length);
            return pointer;
        }
        internal IntPtr Text(string text) => Bytes(System.Text.Encoding.Unicode.GetBytes(text + "\0"));
        internal Parameters Credentials(byte[][] ids)
        {
            if (ids.Length == 0) return new Parameters();
            int size = Marshal.SizeOf<Credential>();
            IntPtr pointer = Allocate(ids.Length * size);
            IntPtr label = Text(CredentialType);
            for (int i = 0; i < ids.Length; i++)
                Marshal.StructureToPtr(new Credential { Version=1, Length=(uint)ids[i].Length, Id=Bytes(ids[i]), Type=label }, pointer+i*size, false);
            return new Parameters { Count=(uint)ids.Length, Pointer=pointer };
        }
        public void Dispose()
        {
            foreach (IntPtr pointer in allocations) Marshal.FreeHGlobal(pointer);
            allocations.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rp { internal uint Version; internal IntPtr Id, Name, Icon; }
    [StructLayout(LayoutKind.Sequential)] private struct User { internal uint Version, Length; internal IntPtr Identifier, Name, Icon, DisplayName; }
    [StructLayout(LayoutKind.Sequential)] private struct ClientData { internal uint Version, Length; internal IntPtr Data, Hash; }
    [StructLayout(LayoutKind.Sequential)] private struct Algorithm { internal uint Version; internal IntPtr Type; internal int Cose; }
    [StructLayout(LayoutKind.Sequential)] private struct Credential { internal uint Version, Length; internal IntPtr Id, Type; }
    [StructLayout(LayoutKind.Sequential)] private struct Parameters { internal uint Count; internal IntPtr Pointer; }
    [StructLayout(LayoutKind.Sequential)] private struct MakeOptions
    {
        internal uint Version, Timeout;
        internal Parameters Credentials, Extensions;
        internal uint Attachment, Resident, Verification, Attestation, Flags;
        internal IntPtr Cancellation;
    }
    [StructLayout(LayoutKind.Sequential)] private struct GetOptions
    {
        internal uint Version, Timeout;
        internal Parameters Credentials, Extensions;
        internal uint Attachment, Verification, Flags;
        internal IntPtr U2fApp, U2fUsed, Cancellation;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Attestation
    {
        internal uint Version;
        internal IntPtr Format;
        internal uint Length;
        internal IntPtr Data;
        internal uint AttestationLength;
        internal IntPtr AttestationData;
        internal uint DecodeType;
        internal IntPtr Decoded;
        internal uint ObjectLength;
        internal IntPtr Object;
        internal uint IdLength;
        internal IntPtr Id;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Assertion
    {
        internal uint Version, Length;
        internal IntPtr Data;
        internal uint SignatureLength;
        internal IntPtr Signature;
        internal Credential Credential;
    }

    [DllImport("webauthn.dll", EntryPoint="WebAuthNGetApiVersionNumber")] private static extern uint ApiVersion();
    [DllImport("webauthn.dll", EntryPoint="WebAuthNGetCancellationId")] private static extern int GetCancellationId(out Guid id);
    [DllImport("webauthn.dll", EntryPoint="WebAuthNCancelCurrentOperation")] private static extern int CancelOperation(ref Guid id);
    [DllImport("webauthn.dll", EntryPoint="WebAuthNGetErrorName")] private static extern IntPtr GetErrorName(int result);
    [DllImport("webauthn.dll", EntryPoint="WebAuthNAuthenticatorMakeCredential")]
    private static extern int MakeCredential(IntPtr window, ref Rp rp, ref User user, ref Parameters algorithms, ref ClientData client, ref MakeOptions options, out IntPtr result);
    [DllImport("webauthn.dll", EntryPoint="WebAuthNAuthenticatorGetAssertion", CharSet=CharSet.Unicode)]
    private static extern int GetAssertion(IntPtr window, string rp, ref ClientData client, ref GetOptions options, out IntPtr result);
    [DllImport("webauthn.dll", EntryPoint="WebAuthNFreeCredentialAttestation")] private static extern void FreeAttestation(IntPtr answer);
    [DllImport("webauthn.dll", EntryPoint="WebAuthNFreeAssertion")] private static extern void FreeAssertion(IntPtr answer);
}
