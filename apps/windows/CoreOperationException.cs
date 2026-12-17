namespace WalletVault;

internal sealed class CoreOperationException(string code,string message):InvalidOperationException(message)
{
    internal string Code {get;}=code;
}
