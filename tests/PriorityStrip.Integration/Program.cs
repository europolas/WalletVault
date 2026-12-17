using System.Reflection;
using System.IO;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
class Program
{
 const BindingFlags All=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
 [STAThread] static int Main(string[] args)
 {
  var rows=new List<object>();int failed=0;
  if(args.Length!=2||!Directory.Exists(args[0])||File.Exists(args[1])){Console.Error.WriteLine("Use an immutable runtime app directory and a new result JSON path.");return 2;}
  try {
   string runtime=args[0];AssemblyLoadContext.Default.Resolving+=(_,name)=>File.Exists(Path.Combine(runtime,name.Name+".dll"))?AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(runtime,name.Name+".dll")):null;
   var app=new Application();app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.xaml")});
   var assembly=Assembly.LoadFrom(Path.Combine(runtime,"WalletVault.dll"));WalletVault.ProbeSource.Assembly=assembly;
   if(!Enum.GetNames(typeof(WalletVault.StatusSeverity)).SequenceEqual(Enum.GetNames(assembly.GetType("WalletVault.StatusSeverity")!)))throw new InvalidOperationException("Runtime severity schema differs from the component test bridge.");app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/WalletVault;component/FluentStyles.xaml")});
   var shell=new Grid();var window=new Window{Content=shell,Width=2000,Height=900,UseLayoutRounding=true,SnapsToDevicePixels=true};
   assembly.GetType("WalletVault.FluentTheme")!.GetMethod("Initialize",All)!.Invoke(null,[window,true]);
   var panelType=typeof(WalletVault.PriorityStripPanel);var buttonType=typeof(WalletVault.AdaptiveStatusButton);var severityType=typeof(WalletVault.StatusSeverity);
   var probe=(Panel)Activator.CreateInstance(panelType,true)!;probe.HorizontalAlignment=HorizontalAlignment.Left;probe.VerticalAlignment=VerticalAlignment.Bottom;shell.Children.Add(probe);
   var values=new[]{("profile","Profile storage error","Storage error","Error","Error"),("phone","Phone not paired","Not paired","","Warning"),("tpm","TPM unavailable","TPM unavailable","","Error"),("monero-node","XMR 99.9% #3541870","XMR 99.9%","99%","Running"),("sol-rpc","SOL failing","SOL failing","","Error"),("backups","Backup failed","Backup failed","","Error"),("verified","Verified 0/15","0/15","0/15","Info"),("auto-lock","Locks in 0:48","0:48","0:48","Warning"),("overflow","••• 1","••• 1","••• 1","Info"),("chip","Backup check failed: incomplete file","Backup check failed","Failed","Error"),("activity","Activity","Activity","","Info")};
   foreach(double factor in new[]{1d,1.25,1.5,2}) {
    assembly.GetType("WalletVault.TextScale")!.GetMethod("Apply",All)!.Invoke(null,[window,factor]);probe.Children.Clear();
    foreach(var (key,full,shortValue,min,severity) in values) {
     var button=(Button)Activator.CreateInstance(buttonType,All,null,[key,"\uE9D9"],null)!;button.FontFamily=window.FontFamily;
     buttonType.GetMethod("Update",All)!.Invoke(button,[full,shortValue,min,full,Enum.Parse(severityType,severity),key=="monero-node"?99.9:null,key=="chip"?"Details":key=="activity"?"Ctrl+L":""]);if(key=="activity")buttonType.GetMethod("SetBadge",All)!.Invoke(button,[500]);probe.Children.Add(button);
    }
    foreach(double width in new[]{1896d,1512,1256,1176,1076,976,936}) {
     probe.Width=width;probe.Measure(new Size(width,30));probe.Arrange(new Rect(0,0,width,30));
     for(int settle=0;settle<3;settle++){window.Dispatcher.Invoke(()=>{probe.UpdateLayout();},DispatcherPriority.ContextIdle);probe.Measure(new Size(width,30));probe.Arrange(new Rect(0,0,width,30));}
     var children=new List<object>();double measured=0,estimated=0,maxRight=0;bool valid=true;
     foreach(Button button in probe.Children) {
      int level=(int)buttonType.GetProperty("Level",All)!.GetValue(button)!;string key=(string)buttonType.GetField("Key",All)!.GetValue(button)!;double estimate=(double)buttonType.GetMethod("WidthAt",All)!.Invoke(button,[level,null,(bool)buttonType.GetField("denseSpacing",All)!.GetValue(button)!])!;var p=button.TranslatePoint(new Point(),probe);
      measured+=button.DesiredSize.Width;estimated+=estimate;if(button.Visibility==Visibility.Visible)maxRight=Math.Max(maxRight,p.X+button.ActualWidth);
      var label=(TextBlock)buttonType.GetField("label",All)!.GetValue(button)!;double labelNatural=(double)buttonType.GetMethod("LabelWidthAt",All)!.Invoke(button,[level])!;
      bool alert=(bool)buttonType.GetProperty("Alert",All)!.GetValue(button)!;
      bool required=key is "profile" or "phone" or "monero-node" or "auto-lock" or "chip" or "activity";
      if((alert||required)&&button.Visibility!=Visibility.Visible)valid=false;
      if(button.Visibility==Visibility.Visible&&(p.X<-.5||p.X+button.ActualWidth>width+.5))valid=false;
      if((key is "monero-node" or "auto-lock")&&label.ActualWidth+.5<labelNatural)valid=false;
      if(key=="chip"&&level==2&&label.ActualWidth+.5<labelNatural)valid=false;
      children.Add(new{key,level,label=label.Text,labelWidth=label.ActualWidth,labelNatural,labelMax=label.MaxWidth.ToString("R"),labelMin=label.MinWidth,labelDesired=label.DesiredSize.Width,trimming=label.TextTrimming.ToString(),minimumLabelTruncated=key=="chip"&&level==2&&label.ActualWidth+.5<labelNatural,padding=button.Padding.ToString(),visible=button.Visibility.ToString(),estimate,desired=button.DesiredSize.Width,actual=button.ActualWidth,x=p.X,right=p.X+button.ActualWidth,render=button.RenderSize.Width});
     }
     if(!valid)failed++;
     rows.Add(new{valid,factor,width,probe_actual=probe.ActualWidth,probe_render=probe.RenderSize.Width,probe_desired=probe.DesiredSize.Width,measured,estimated,maxRight,overflow=maxRight-width,children});
    }
   }
   File.WriteAllText(args[1],JsonSerializer.Serialize(new{ok=failed==0,passed=rows.Count-failed,failed,activity_badge=500,activity_hint="Ctrl+L",layout_rounding=true,runtime_dll_sha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(runtime,"WalletVault.dll")))).ToLowerInvariant(),rows},new JsonSerializerOptions{WriteIndented=true}));window.Close();app.Shutdown();return failed==0?0:1;
  }catch(Exception e){File.WriteAllText(args[1],JsonSerializer.Serialize(new{ok=false,error=e.ToString(),rows},new JsonSerializerOptions{WriteIndented=true}));return 1;}
 }
}
