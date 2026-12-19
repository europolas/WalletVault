namespace WalletVault;

public partial class MainWindow
{
    private static string UserFacingFailure(string message, string? action = null)
    {
        if (message.StartsWith("Invalid input: ", StringComparison.Ordinal)) message = message[15..];
        if (message == "provider response too large")
        {
            var failure = ActivityError.FromCode("RPC_RESPONSE_TOO_LARGE", "rpc");
            return failure.Message + " " + failure.Fix;
        }
        if (message.Contains("Native TPM 2.0 storage is not available", StringComparison.OrdinalIgnoreCase))
            return "A usable native TPM 2.0 is required. Check TPM availability in Windows Security or your device firmware. Setup stopped before contacting the phone; there is no software TPM fallback.";
        if (message.Contains("PC password is incorrect", StringComparison.OrdinalIgnoreCase))
            return WizardFlowPage.PcPasswordRejected;
        if (message.Contains("EVM address checksum", StringComparison.OrdinalIgnoreCase))
            return "The Ethereum-compatible address checksum does not match. Check the complete recipient address.";
        if (action == "check_backup")
        {
            if (message.Contains("NotFound", StringComparison.OrdinalIgnoreCase)) return "The backup file was not found. Choose an existing backup file.";
            if (message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) || message.Contains("Invalid or unsupported document", StringComparison.OrdinalIgnoreCase))
                return "The file is not a supported WalletVault full backup, or its structure is invalid or incomplete. Choose an intact .wvbackup file.";
        }
        bool phone = action is "sign_transfer" or "verify" or "verify_batch" or "export" or "pair" or "pair_qr_hybrid" or "phone_maintenance" or "check_pairing_type" or "change_vault_password" or "monero_refresh" or "monero_cross_pc" or "restore_full" or "app_reset";
        if (phone && FluentTheme.UseUsbFiles && message.Contains("USB response", StringComparison.OrdinalIgnoreCase))
            return "The USB response could not be authenticated. Create a new request and use its matching phone response. No approval was granted.";
        if (phone && message.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase))
            return "The phone response could not be authenticated. Check that it belongs to this request. Create a new request and use its new response; no approval was granted.";
        if (phone && (message.Contains("checksum", StringComparison.OrdinalIgnoreCase) || message.Contains("response", StringComparison.OrdinalIgnoreCase) && message.Contains("Invalid", StringComparison.OrdinalIgnoreCase)))
            return "The phone response is incomplete or mistyped. Create a new request and enter its complete response. No approval was granted.";
        if (message.Contains("expired", StringComparison.OrdinalIgnoreCase))
            return "The request expired. Create a new request; the previous response is no longer accepted.";
        return message;
    }
}
