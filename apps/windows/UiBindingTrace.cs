using System.Diagnostics;
namespace WalletVault;

internal sealed class UiBindingTrace : TraceListener
{
    internal List<string> Errors { get; } = [];
    public override void Write(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            Errors.Add(message);
    }
    public override void WriteLine(string? message) => Write(message);
}
