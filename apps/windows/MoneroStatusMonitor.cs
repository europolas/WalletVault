namespace WalletVault;

public partial class MainWindow
{
    private readonly CancellationTokenSource activityStatusLifetime=new();
    private bool activityClosed,moneroStatusReading,moneroStatusDelayed;
    private DateTimeOffset? moneroStatusFailureSince;
    private int activityStatusTicks;
    private async Task PollOwnedMoneroStatus(Func<CancellationToken,Task>? readForTest=null)
    {
        if(readForTest!=null&&!testing)throw new InvalidOperationException("Synthetic node status requires the isolated fixture.");
        var node=moneroNode;
        if(activityClosed||offlineSigning||moneroStatusReading||readForTest==null&&node is not {Running:true})return;
        moneroStatusReading=true;
        using var token=CancellationTokenSource.CreateLinkedTokenSource(activityStatusLifetime.Token);token.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            // Only the already-running owned loopback daemon; never starts a
            // process, opens a wallet or sends an address/view key/provider key.
            if(readForTest!=null)await readForTest(token.Token);else await node!.Info(token.Token);
            moneroStatusDelayed=false;moneroStatusFailureSince=null;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {if(!activityClosed){moneroStatusFailureSince??=DateTimeOffset.UtcNow;moneroStatusDelayed=DateTimeOffset.UtcNow-moneroStatusFailureSince.Value>TimeSpan.FromSeconds(30);}}
        finally{moneroStatusReading=false;if(!activityClosed)QueueActivityRefresh();}
    }
}
