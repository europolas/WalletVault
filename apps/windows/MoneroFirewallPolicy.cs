using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace WalletVault;

// Read Windows' current firewall policy. WalletVault never edits system rules.
internal static class MoneroFirewallPolicy
{
    internal static bool MayNotify(string executable, int rpcPort, int p2pPort)
    {
        object? policy = null;
        object? rules = null;
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!;
            policy = Activator.CreateInstance(policyType)!;
            dynamic firewall = policy;
            int active = firewall.CurrentProfileTypes;
            int notifying = 0;
            foreach (int profile in new[] { 1, 2, 4 })
                if ((active & profile) != 0 && firewall.FirewallEnabled[profile] &&
                    !firewall.NotificationsDisabled[profile])
                    notifying |= profile;

            if ((active & ~7) != 0 || active == 0) return true;
            if (notifying == 0) return false;

            rules = firewall.Rules;
            foreach (dynamic rule in (System.Collections.IEnumerable)rules)
            {
                try
                {
                    bool enabled = rule.Enabled;
                    int direction = rule.Direction;
                    int profiles = rule.Profiles;
                    if (!enabled || direction != 1 || (profiles & notifying) == 0) continue;
                    string? program = rule.ApplicationName;
                    if (string.IsNullOrWhiteSpace(program) ||
                        !string.Equals(Environment.ExpandEnvironmentVariables(program), executable, StringComparison.OrdinalIgnoreCase))
                        continue;
                    int protocol = rule.Protocol;
                    string? service = rule.ServiceName;
                    string? interfaceTypes = rule.InterfaceTypes;
                    object? interfaces = rule.Interfaces;
                    if (protocol is not (6 or 256) || !string.IsNullOrEmpty(service) ||
                        interfaceTypes != "All" || interfaces is Array { Length: >0 } ||
                        !CoversLoopback((string?)rule.LocalAddresses) || !CoversLoopback((string?)rule.RemoteAddresses) ||
                        (protocol == 6 && (!CoversBothPorts((string?)rule.LocalPorts, rpcPort, p2pPort) ||
                            (string?)rule.RemotePorts != "*")))
                        continue;
                    // Both an explicit permit and an explicit block make
                    // Windows decide without asking the current user.
                    notifying &= ~profiles;
                    if (notifying == 0) return false;
                }
                finally { Release(rule); }
            }
        }
        catch (Exception error) when (error is COMException or InvalidCastException or
            InvalidOperationException or UnauthorizedAccessException or RuntimeBinderException)
        {
            // Unknown/effectively unreadable policy must never make background
            // startup the first time Windows sees the executable.
        }
        finally
        {
            Release(rules);
            Release(policy);
        }
        return true;
    }

    private static bool CoversLoopback(string? addresses) =>
        addresses?.Split(',').Any(value => value.Trim() is "*" or "127.0.0.1" or "127.0.0.1/255.255.255.255" or "127.0.0.1/32") == true;

    private static bool CoversBothPorts(string? ports, int rpc, int p2p)
    {
        var values = ports?.Split(',', StringSplitOptions.TrimEntries) ?? [];
        return values.Contains("*") || (values.Contains(rpc.ToString()) && values.Contains(p2p.ToString()));
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
}
