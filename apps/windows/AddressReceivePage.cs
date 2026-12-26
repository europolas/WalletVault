using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace WalletVault;

public partial class MainWindow
{
    // Aggregate by immutable wallet and credential, never by display name. Count
    // the same address once, and withhold the total if any observation is stale.
    private void BitcoinAddresses(string id, Action back)
    {
        if (!Monitoring || !records.TryGetValue(id,out var file) || Network(file)!="bitcoin") return;
        var body=ProtectionPage("Bitcoin addresses",WalletNameOf(file)+" · Includes earlier addresses in this wallet",back);
        string wallet=Text(Header(file)["wallet_id"]), profile=Text(Header(file)["credential_id"]);
        var rows=records.Where(p=>Network(p.Value)=="bitcoin" && (p.Key==id ||
            (Guid.TryParse(wallet,out var w) && w!=Guid.Empty && Guid.TryParse(profile,out var c) && c!=Guid.Empty &&
            Text(Header(p.Value)["wallet_id"])==wallet && Text(Header(p.Value)["credential_id"])==profile)))
            .GroupBy(p=>Text(Record(p.Value)["address"]),StringComparer.Ordinal).ToList();
        var now=DateTimeOffset.UtcNow;
        var sum=System.Numerics.BigInteger.Zero;
        int missing=0;
        var list=new List<System.Windows.UIElement>();
        foreach(var group in rows)
        {
            var pair=group.First();
            string label="Balance unavailable";
            if(group.Count()==1 && group.Key.Length>0 && !recordsWithIntegrityErrors.Contains(pair.Key) &&
                verified.Contains(pair.Key) && balanceTimes.TryGetValue(pair.Key,out var at) && at<=now &&
                now-at<=BalanceAgeLimit && balances.GetValueOrDefault(pair.Key,"").Split(' ') is [var value,"BTC"] &&
                ExactUnits(value,8) is {} satoshis)
            {
                label=UnitAmount(satoshis,8)+" BTC";
                sum+=satoshis;
            }
            else missing++;
            list.Add(ProtectionCard(ProtectionColumns(ProtectionTitle(RecordNameOf(pair.Value)),T(label)),T(group.Key),
                ProtectionActions(ActionButton("Address history",()=>ProtectionHistory(pair.Key,()=>BitcoinAddresses(id,back))))));
        }
        body.Children.Add(ProtectionCard(ProtectionTitle(missing==0?"Total · "+UnitAmount(sum,8)+" BTC":"Total unavailable"),
            T(missing==0?$"Addresses · {rows.Count} · Last checked balances.":"Refresh balances and verify all addresses. A missing, stale or duplicate entry prevents a reliable total.","Caption")));
        foreach(var row in list)body.Children.Add(row);
    }

    private void OpenReceiveRegistry(string id, Action back, Guid? request = null)
    {
        if (!Monitoring || testing || previewRunning || !records.TryGetValue(id,out var file)) return;
        var body = ProtectionPage("Receive Bitcoin", RecordNameOf(file)+" · Bitcoin mainnet", back);
        var host = PageHost.Content;
        var epoch = storageEpoch;
        var scope = GuideScope;
        var remote = core.Remote;
        var revision = remote?.Settings.Revision;
        bool Current() => ReferenceEquals(host,PageHost.Content) && epoch==storageEpoch && Monitoring &&
            scope==GuideScope && core.Remote==remote && records.GetValueOrDefault(id)==file;
        void Reload() => OpenReceiveRegistry(id,back);
        void Retry() => OpenReceiveRegistry(id,back,request);
        void History() => ProtectionHistory(id, Reload);
        var wait = T(request.HasValue ? "Checking the receiving request…" : "Checking the address reserve…");
        body.Children.Add(ProtectionCard(wait));
        // Abandoning a request may leave it assigned. The registry inventory
        // exposes its ID for reopening and never recycles it.
        async Task Query(CancellationToken token)
        {
            try
            {
                var h = Header(file);
                var profile = Guid.Parse(Text(h["credential_id"]));
                var wallet = Guid.Parse(Text(h["wallet_id"]));
                var registry = AddressRegistryClient.Load(profile,wallet) ?? throw new InvalidDataException();
                bool Bound() => registry.Remote==(remote!=null) && registry.Mode==(standardProtection?"Standard":"Maximum") &&
                    (remote==null ? !core.RemoteRequired : revision==registry.Revision && revision==remote.Settings.Revision);
                if (!Bound() || monitorWriteFailed) throw new InvalidDataException();
                var result = remote == null ? await registry.Query(request,token)
                    : await remote.QueryRegistryAsync(registry,request,token);
                if (!Current()) return;
                if (token.IsCancellationRequested || monitorWriteFailed || !Bound() || AddressRegistryClient.Load(profile,wallet)!=registry) throw new InvalidDataException();
                if (request is Guid req)
                {
                    string address = Text(result["address"]);
                    var match=records.Single(pair=>Network(pair.Value)=="bitcoin" && Text(Record(pair.Value)["address"])==address);
                    if (recordsWithIntegrityErrors.Contains(match.Key) || !verified.Contains(match.Key) || !address.StartsWith("bc1q",StringComparison.Ordinal) || address.Length!=42 ||
                        Text(Header(match.Value)["credential_id"])!=profile.ToString() || Text(Header(match.Value)["wallet_id"])!=wallet.ToString() ||
                        Text(Header(match.Value)["vault_id"])!=Text(result["vault"]) ||
                        (ulong?)Header(match.Value)["revision"]!=(ulong?)result["key_revision"] ||
                        (uint?)Header(match.Value)["factor_epoch"]!=(uint?)result["epoch"]) throw new InvalidDataException();
                    ShowReceivingRequest(address,req,()=>ProtectionHistory(match.Key, Reload),Reload,()=>OpenReceiveRegistry(id,back,Guid.NewGuid()));
                    return;
                }
                var list = result["requests"]!.AsArray();
                var left = (int)result["ready"]!;
                var page = ProtectionPage("Address reserve",RecordNameOf(file)+" · Bitcoin",back);
                var next = ActionButton("New request",()=>OpenReceiveRegistry(id,back,Guid.NewGuid()),true);
                next.IsEnabled=left>0;
                page.Children.Add(ProtectionCard(ProtectionColumns(ProtectionTitle("Purpose"),ProtectionTitle("Ready"),ProtectionTitle("Issued")),
                    Rule(),ProtectionColumns(T("Receive"),T(left.ToString()),T(Text(result["used"]))),
                    T("Reopen a request to see the same address. New requests use a separate verified key.","Caption"),
                    ProtectionActions(next,ActionButton("Bitcoin addresses",()=>BitcoinAddresses(id,Reload)),ActionButton("Address history",History))));
                foreach (var pair in list.OrderByDescending(row=>(int)row![1]!))
                {
                    Guid handle=(Guid)pair![0]!;
                    page.Children.Add(ProtectionCard(ProtectionActions(ActionButton("Reopen request "+handle.ToString("D"),
                        ()=>OpenReceiveRegistry(id,back,handle)))));
                }
            }
            catch(Exception e) when (e is not OutOfMemoryException)
            {
                if (Current()) ShowReceiveUnavailable(Retry,History,back);
            }
        }
        _ = Query(CancellationToken.None);
    }

    private void ShowReceiveUnavailable(Action retry,Action history,Action back)
    {
        var body=ProtectionPage("Receive Bitcoin","Bitcoin mainnet",back);
        var title=ProtectionTitle("A new address could not be verified");
        title.SetResourceReference(ForegroundProperty,"WarningBrush");
        body.Children.Add(ProtectionCard(title,T("Check the registry connection, current profile and verified wallet addresses. No address was shown.")));
        body.Children.Add(ProtectionCard(ProtectionColumns(T("Request"),T("Confirmation unavailable")),
            T("Retry the same request to check whether it was assigned. Your previous addresses stay available.","Caption"),
            ProtectionActions(ActionButton("Retry",retry,true),ActionButton("Address history",history),ActionButton("Cancel",back))));
    }

    private void ShowReceivingRequest(string address,Guid request,Action history,Action back,Action next)
    {
        var demo=CanRehearseProtection;
        var body=ProtectionPage("Receive Bitcoin",demo?"Synthetic preview · Do not send funds":"Bitcoin mainnet",back);
        ProtectionHeader("Address history",history);
        var header=new DockPanel();
        var badge=ProtectionTitle(demo?"Preview only":"Verified address");
        badge.SetResourceReference(ForegroundProperty,demo?"WarningBrush":"SuccessBrush");
        DockPanel.SetDock(badge,Dock.Right);
        header.Children.Add(badge);
        var title=ProtectionTitle("Receiving request "+request.ToString("N")[..8]);
        title.ToolTip=request.ToString();
        header.Children.Add(title);
        var qr=new PixelQrImage { Source=QrImage(address),Width=152,Height=152,UseLayoutRounding=true,SnapsToDevicePixels=true };
        RenderOptions.SetBitmapScalingMode(qr,BitmapScalingMode.NearestNeighbor);
        AutomationProperties.SetName(qr,"Receiving address QR code");
        var tile=new Border { Background=Brushes.White,Child=qr,CornerRadius=new(4),Margin=new(0,0,12,0) };
        var row=new DockPanel();
        DockPanel.SetDock(tile,Dock.Left);
        row.Children.Add(tile);
        var info=new VerticalBlockPanel {VerticalAlignment=VerticalAlignment.Center};
        info.Children.Add(ProtectionTitle("Bitcoin address"));
        info.Children.Add(T("Single-use receiving address","Caption"));
        info.Children.Add(T(address));
        var copy=ActionButton("Copy address",()=>{if(!demo && Monitoring)CopyPublicAddress(address);});
        copy.IsEnabled=!demo;
        info.Children.Add(ProtectionActions(copy,ActionButton("New request",next)));
        row.Children.Add(info);
        body.Children.Add(ProtectionCard(header,row,Rule(),T(demo?"This QR code contains test text only.":"Only send BTC on Bitcoin mainnet. Reopening this request keeps the same address.","Caption")));
    }
}
