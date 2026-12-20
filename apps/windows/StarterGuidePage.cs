using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
namespace WalletVault;

public partial class MainWindow
{
    private int starterSelection=1;
    private readonly HashSet<string> starterExpanded=["Protect your app"];
    private Window? fullGuideWindow;
    private Grid? starterWorkspace;
    private void ShowStarterGuide()
    {
        LoadGuideEvidence();Header("Starter guide","Learn WalletVault step by step. Your progress updates automatically.");BackButton.Visibility=Visibility.Collapsed;
        var full=ActionButton("Full guide",ShowFullGuide);full.Tag="page_action";var bookLabel=new StackPanel{Orientation=Orientation.Horizontal};bookLabel.Children.Add(AssetIcons.Symbol("BOOK",16));var bookText=T("Full guide","Caption");bookText.Margin=new Thickness(6,0,0,0);bookText.VerticalAlignment=VerticalAlignment.Center;bookLabel.Children.Add(bookText);full.Content=bookLabel;full.HorizontalAlignment=HorizontalAlignment.Left;full.VerticalAlignment=VerticalAlignment.Center;full.Margin=new Thickness(12,0,0,0);full.MinHeight=24;full.Padding=new Thickness(8,2,8,2);DockPanel.SetDock(full,Dock.Left);PageTitleRow.Children.Add(full);
        var root=new Grid();root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        int essentialTotal=StarterGuideContent.Steps.Count(s=>!s.Optional),optionalTotal=StarterGuideContent.Steps.Count(s=>s.Optional);
        var progress=new StackPanel{Margin=VerticalBlockPanel.After};var counters=new StackPanel{Orientation=Orientation.Horizontal};var essential=T("",null);essential.FontWeight=FontWeights.SemiBold;var optional=T(optionalTotal+" optional tests");counters.Children.Add(essential);var divider=new Border{Width=1,Height=16,Margin=new Thickness(24,0,24,0)};divider.SetResourceReference(Border.BackgroundProperty,"StrokeBrush");counters.Children.Add(divider);counters.Children.Add(optional);progress.Children.Add(counters);
        var bar=new ProgressBar{Minimum=0,Maximum=essentialTotal,Height=8,Margin=new Thickness(0,10,0,0)};AutomationProperties.SetName(bar,"Essential starter steps completed");progress.Children.Add(bar);root.Children.Add(progress);
        var panes=new Grid();starterWorkspace=panes;panes.ColumnDefinitions.Add(new(){Width=new GridLength(4.25,GridUnitType.Star)});panes.ColumnDefinitions.Add(new(){Width=new GridLength(12)});panes.ColumnDefinitions.Add(new(){Width=new GridLength(5.75,GridUnitType.Star)});Grid.SetRow(panes,1);root.Children.Add(panes);
        var padding=(Thickness)FindResource("StandardCardPadding");
        var list=new StackPanel();var scroll=new ScrollViewer{Content=list,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};AutomationProperties.SetName(scroll,"Starter checklist");var listCard=Card(scroll,0);listCard.Margin=new Thickness(0);panes.Children.Add(listCard);
        var reader=new StackPanel{Margin=padding};var readerScroll=new ScrollViewer{Content=reader,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};AutomationProperties.SetName(readerScroll,"Selected step instructions");var readerCard=Card(readerScroll,0);readerCard.Margin=new Thickness(0);Grid.SetColumn(readerCard,2);panes.Children.Add(readerCard);ContentHost.Content=root;
        string Summary(string chapter)=>chapter switch{"Protect your app"=>"Password, offline phone, recovery words and app lock.","Keys and backups"=>"Create and verify a key, learn the table, copy address, save and check a full backup.","Receive and providers"=>"Public QR, provider connection, balances, display currency and saved recipients.","Address book practice"=>"Create a recipient, make a real confirmed payment, edit and delete a test recipient.","Payments and history"=>"Cancel a draft, inspect history, explore settings and Help.","Optional wallet tests"=>"Test-key import, real receive/send, Monero scan and explicit key export.","Recovery and offline files"=>"Server backups, offline payment files and the separate Monero exchange workflow.",_=>"Test-record management, isolated restore, SFTP, credential maintenance and replacement phone."};
        void Render()
        {
            if(!ReferenceEquals(ContentHost.Content,root))return;int count=StarterGuideContent.Steps.Count(s=>!s.Optional&&guideEvidence.Completed.ContainsKey(s.Id));essential.Text=$"{count} of {essentialTotal} essential steps";bar.Value=count;optional.Text=StarterGuideContent.Steps.Count(s=>s.Optional&&guideEvidence.Completed.ContainsKey(s.Id)) is int optionalDone&&optionalDone>0?$"{optionalDone} of {optionalTotal} optional tests":optionalTotal+" optional tests";
            list.Children.Clear();reader.Children.Clear();int chapterNumber=0;
            foreach(var chapter in StarterGuideContent.Steps.GroupBy(s=>s.Chapter)){
                chapterNumber++;string name=chapter.Key;
                var heading=new Grid();
                heading.ColumnDefinitions.Add(new());
                heading.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                var caption=new StackPanel{Margin=new Thickness(0,0,8,0)};
                var title=T(chapterNumber+". "+name);title.FontWeight=FontWeights.SemiBold;
                caption.Children.Add(title);caption.Children.Add(T(Summary(name),"Caption"));heading.Children.Add(caption);
                var total=T($"{chapter.Count(s=>guideEvidence.Completed.ContainsKey(s.Id))}/{chapter.Count()}");
                total.VerticalAlignment=VerticalAlignment.Top;Grid.SetColumn(total,1);heading.Children.Add(total);
                var entries=new StackPanel();
                var section=new Expander{Header=heading,Content=entries,IsExpanded=starterExpanded.Contains(name)};
                AutomationProperties.SetName(section,name);
                section.Expanded+=(sender,e)=>{if(ReferenceEquals(e.Source,section))starterExpanded.Add(name);};
                section.Collapsed+=(sender,e)=>{if(ReferenceEquals(e.Source,section))starterExpanded.Remove(name);};
                list.Children.Add(section);
                foreach(var step in chapter){
                    var row=new Grid{Margin=new Thickness(8,0,8,0)};row.ColumnDefinitions.Add(new(){Width=new GridLength(28)});row.ColumnDefinitions.Add(new());var check=new CheckBox{IsChecked=guideEvidence.Completed.ContainsKey(step.Id),IsHitTestVisible=false,Focusable=false,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,4,0,0)};AutomationProperties.SetName(check,step.Title);AutomationProperties.SetItemStatus(check,check.IsChecked==true?"Completed automatically":"Not completed");row.Children.Add(check);
                    var labels=new StackPanel{Margin=new Thickness(8,0,0,0)};var label=T(step.Id+". "+step.Title);label.FontWeight=FontWeights.SemiBold;labels.Children.Add(label);labels.Children.Add(T(step.Description,"Caption"));Grid.SetColumn(labels,1);row.Children.Add(labels);
                    var button=new Button{Content=row,MinWidth=0,Padding=new Thickness(2,6,2,6),BorderThickness=new Thickness(0),HorizontalContentAlignment=HorizontalAlignment.Stretch};button.SetResourceReference(Control.BackgroundProperty,starterSelection==step.Id?"SelectedBrush":"CardBrush");AutomationProperties.SetName(button,step.Title);button.Click+=(_,_)=>{starterSelection=step.Id;Render();readerScroll.ScrollToTop();};entries.Children.Add(button);
                }
                if(chapterNumber<StarterGuideContent.Steps.Select(s=>s.Chapter).Distinct().Count()){var line=new Border{Height=1,Margin=new Thickness(2,0,2,0)};line.SetResourceReference(Border.BackgroundProperty,"StrokeBrush");list.Children.Add(line);}
            }
            var selected=StarterGuideContent.Steps.Single(s=>s.Id==starterSelection);var headingText=T(selected.Id+". "+selected.Title,"Title");AutomationProperties.SetHeadingLevel(headingText,AutomationHeadingLevel.Level2);reader.Children.Add(headingText);var desc=T(selected.Description);desc.Margin=new Thickness(0,8,0,VerticalBlockPanel.Gap);reader.Children.Add(desc);
            for(int i=0;i<selected.Instructions.Length;i++){var text=T((i+1)+".  "+selected.Instructions[i]);text.Margin=VerticalBlockPanel.After;reader.Children.Add(text);}
            if(selected.Id==1){var note=T("Never enter your phone PIN on the PC.");var noteRow=new StackPanel{Orientation=Orientation.Horizontal};var info=AssetIcons.Symbol("\uE946",16);info.Margin=new Thickness(0,0,12,0);noteRow.Children.Add(info);noteRow.Children.Add(note);var surface=Card(noteRow,12);surface.SetResourceReference(Border.BackgroundProperty,"CanvasBrush");surface.BorderThickness=new Thickness(0);reader.Children.Add(surface);}
            if(selected.Id is 20 or 21 or 30){var money=T("Real cryptocurrency on mainnet is required. A confirmed matching transaction ID and a positive transferred amount are needed; testnet, simulation, QR, drafts and Submitted/Pending do not count.");money.Margin=VerticalBlockPanel.After;reader.Children.Add(money);}
            var evidence=T("");evidence.Inlines.Add(new Bold(new Run("Automatic check: ")));evidence.Inlines.Add(new Run(guideEvidence.Completed.TryGetValue(selected.Id,out var reason)?reason:selected.Proof));evidence.Margin=VerticalBlockPanel.After;reader.Children.Add(evidence);
            var actions=new WrapPanel();var open=AsyncButton(StarterActionLabel(selected.Id),()=>OpenStarterAction(selected.Id),true);Compact(open);open.Margin=new Thickness(0,0,12,8);actions.Children.Add(open);var how=new TextBlock{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,0,8)};var link=new Hyperlink(new Run("How automatic checks work"));link.Click+=(_,_)=>_ = ShowErrorPrompt("Automatic checklist","Items are checked only after their actual completion evidence is observed. Navigation by itself does not complete a task. QR generation is not a payment, a structure check is not a restore, and a phone request delivered is not a phone completion. Real receive/send tasks require confirmed mainnet transfers. Progress is saved in the active profile; this is a learning checklist, not a security audit.");how.Inlines.Add(link);actions.Children.Add(how);reader.Children.Add(actions);
            if(selected.Id<StarterGuideContent.Steps.Length){var line=new Border{Height=1,Margin=new Thickness(0,4,0,VerticalBlockPanel.Gap)};line.SetResourceReference(Border.BackgroundProperty,"StrokeBrush");reader.Children.Add(line);var next=T("");next.Inlines.Add(new Bold(new Run("Next: ")));next.Inlines.Add(new Run(StarterGuideContent.Steps.Single(s=>s.Id==selected.Id+1).Title));reader.Children.Add(next);}
        }
        refreshStarterGuide=Render;Render();
    }
    private static string StarterActionLabel(int id)=>id switch{1=>"Open PC password",2=>"Connect phone",3=>"Show recovery phrase",4=>"Open application lock",5=>"Create key",6=>"Open key verification",7 or 8=>"Open Wallets",9 or 10 or 25=>"Open Backups",11=>"Open Receive crypto",12=>"Open network providers",13 or 22=>"Open balances",14=>"Open display currency",15=>"Open Address book",16 or 21=>"Open Send Crypto",17 or 20=>"Open Transactions",18=>"Open App theme",19=>"Open Add key",23=>"Open key export",24=>"Open record settings",26=>"Open profile location",27=>"Open password change",28=>"Open Change phone",29=>"Create a recipient",30=>"Send from Address book",31=>"Edit a recipient",32=>"Delete a recipient",33=>"Create a server backup",34=>"Inspect payment file",35=>"Open Send Crypto",36=>"Open Monero exchange",_=>"Open step"};
    private async Task OpenStarterAction(int id)
    {
        bool ChooseKey(){if(records.Count==0){_ = ShowErrorPrompt("Create a key first","Complete initial protection setup and create your first key before trying this step.");return false;}selectedId??=records.Keys.First();if(!records.ContainsKey(selectedId))selectedId=records.Keys.First();return true;}
        switch(id){
            case 1:Navigate("phone");ShowSecurityWorkspace("password");break;
            case 2:Navigate("phone");ShowSecurityWorkspace("pairing");break;
            case 3:Navigate("phone");ShowSecurityWorkspace("phrase");break;
            case 4:Navigate("phone");ShowSecurityWorkspace("lock");break;
            case 5:Navigate("create");break;
            case 6:if(ChooseKey())await VerifyRecord();break;
            case 7:case 8:case 13:case 22:Navigate("wallets");break;
            case 9:case 10:case 25:Navigate("backups");break;
            case 11:if(ChooseKey())ShowReceiveCrypto();break;
            case 12:Navigate("providers");break;
            case 14:Navigate("fiat");break;
            case 15:Navigate("address_book");break;
            case 16:case 21:if(ChooseKey()){Navigate("send");await navigationTask;}break;
            case 17:case 20:Navigate("history");await navigationTask;break;
            case 18:Navigate("appearance");break;
            case 19:Navigate("import");break;
            case 23:if(ChooseKey())ShowPrivateKeyAccess();break;
            case 24:Navigate("wallets");break;
            case 26:Navigate("phone");ShowSecurityWorkspace("storage");break;
            case 27:Navigate("phone");ShowSecurityWorkspace("password");break;
            case 28:Navigate("phone");ShowSecurityWorkspace("replace");break;
            case 29:case 30:case 31:case 32:Navigate("address_book");break;
            case 33:CreatePortableBackup();break;
            case 34:ShowOfflineTransferFiles();break;
            case 35:if(ChooseKey())await SendCrypto();break;
            case 36:ShowMoneroExchange();break;
        }
    }
    private void ShowFullGuide()
    {
        if(fullGuideWindow is {} existing){existing.Activate();return;}
        var window=new Window{Title="WalletVault — Full starter guide",Owner=this,Width=900,Height=720,MinWidth=620,MinHeight=420,WindowStartupLocation=WindowStartupLocation.CenterOwner,UseLayoutRounding=true,SnapsToDevicePixels=true};
        window.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/WalletVault;component/FluentStyles.xaml",UriKind.Relative)});FluentTheme.Apply(window,FluentTheme.Dark,false);window.SetResourceReference(Window.BackgroundProperty,"CanvasBrush");window.SetResourceReference(Window.ForegroundProperty,"TextBrush");
        TrackWindowScale(window);
        var document=new FlowDocument{FontFamily=new FontFamily(FluentTheme.FontFamilyName),FontSize=14*TextScale.Factor,PagePadding=new Thickness(24),ColumnWidth=1000};
        Paragraph Para(string value,bool strong=false,double gap=10){var p=new Paragraph(new Run(value)){Margin=new Thickness(0,0,0,gap)};if(strong)p.FontWeight=FontWeights.SemiBold;return p;}
        var documentTitle=Para("WalletVault — Full starter guide",true,16);documentTitle.FontSize=24*TextScale.Factor;document.Blocks.Add(documentTitle);document.Blocks.Add(Para("Follow the essential steps first, then choose optional practice. One common PC password protects all your wallet records; the offline phone supplies a separate protection factor and authorizes protected operations. The PC signs transactions. This guide remains open while you use the app."));
        foreach(var chapter in StarterGuideContent.Steps.GroupBy(s=>s.Chapter)){
            var heading=Para(chapter.Key,true,14);heading.FontSize=20*TextScale.Factor;heading.Margin=new Thickness(0,20,0,14);document.Blocks.Add(heading);
            foreach(var step in chapter){document.Blocks.Add(Para(step.Id+". "+step.Title+(step.Optional?" (optional)":""),true,6));document.Blocks.Add(Para(step.Description));for(int i=0;i<step.Instructions.Length;i++)document.Blocks.Add(Para((i+1)+". "+step.Instructions[i],false,6));document.Blocks.Add(Para("Automatic completion: "+step.Proof,false,18));}
        }
        document.Blocks.Add(Para("What completion means",true));document.Blocks.Add(Para("A QR is a public payment request, not receipt of funds. Submitted is not Confirmed. A backup structure check cannot prove decryption or restoration. Phone utility delivery alone cannot prove a PIN change or display of recovery words; an authenticated result is needed. Paper storage and independent address comparison cannot be proved automatically. Only confirmed real mainnet transfers with positive actual asset amounts complete receive/send steps. No guide action automatically transfers money or performs a destructive recovery. Unsupported phone receipts remain pending. An SFTP working snapshot and a PC-bound .wvsbackup do not replace independent portable .wvbackup recovery. Checklist completion is not an independent security audit."));
        document.SetResourceReference(FlowDocument.ForegroundProperty,"TextBrush");var viewer=new FlowDocumentScrollViewer{Document=document,IsToolBarVisible=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};AutomationProperties.SetName(viewer,"Full English starter guide");window.Content=viewer;window.Closed+=(_,_)=>fullGuideWindow=null;fullGuideWindow=window;window.Show();
    }
}
