namespace WalletVault;
public partial class MainWindow
{
    // A missing entry is unconfigured; an explicit disabled entry is intentional.
    // Run only after successful creation/import, with no key material in scope.
    private async Task EnsureNetworkProvider(string network)
    {
        if(network=="monero"){providers.TryAdd(network,ProviderCatalog.DefaultMonero());return;}
        if(testing||providers.ContainsKey(network)||sftpLocked)return;
        long epoch=storageEpoch;
        var remote=core.Remote;
        foreach(var preset in ProviderCatalog.ForNetwork(network).Where(p=>p.Kind=="public"&&p.Id!="monero_local")) {
            try {
                var connection=new ProviderConnection{ProviderId=preset.Id,Endpoint=preset.Endpoints[network]};
                connection.Validate(network);
                await ReadCore(new(){["action"]="probe_provider",["network"]=network,["endpoint"]=connection.Endpoint},CancellationToken.None,background:true);
                if(storageEpoch!=epoch||sftpLocked||!ReferenceEquals(core.Remote,remote)||providers.ContainsKey(network))return;
                var draft=providers.ToDictionary(k=>k.Key,v=>v.Value.Copy());draft[network]=connection;
                if(remote!=null)await remote.WriteDesktopAsync("desktop/providers.dpapi",ProviderSettingsStore.EncodeProtected(draft));
                else if(!core.RemoteRequired)ProviderSettingsStore.Save(providerFile,draft);else return;
                if(storageEpoch!=epoch||sftpLocked||!ReferenceEquals(core.Remote,remote))return;
                providers[network]=connection;
                return;
            } catch(OperationCanceledException){return;}
              catch(Exception e) when(e is not OutOfMemoryException) { /* No online dependency for a saved key. Try next supported public node. */ }
        }
    }
}
