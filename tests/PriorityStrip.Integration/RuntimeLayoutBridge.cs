// Reflection bridges use the supplied immutable runtime for layout-only helpers.
// The test links the actual current PriorityStripPanel.cs; it never starts MainWindow.
using System.Reflection;
using System.Windows;
namespace WalletVault;
internal enum StatusSeverity { Info, Healthy, Running, Warning, Error }
internal static class ProbeSource { internal static Assembly Assembly=null!; internal const BindingFlags Flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static; }
internal static class AssetIcons { internal static FrameworkElement Symbol(string glyph,double size)=>(FrameworkElement)ProbeSource.Assembly.GetType("WalletVault.AssetIcons")!.GetMethod("Symbol",ProbeSource.Flags)!.Invoke(null,[glyph,size])!; }
internal static class Ui { internal static string Get(string key)=>(string)ProbeSource.Assembly.GetType("WalletVault.Ui")!.GetMethod("Get",ProbeSource.Flags)!.Invoke(null,[key])!; }
internal static class TextScale { internal static double Factor=>(double)ProbeSource.Assembly.GetType("WalletVault.TextScale")!.GetProperty("Factor",ProbeSource.Flags)!.GetValue(null)!; }
internal static class FluentTheme { internal static bool Dark=>(bool)ProbeSource.Assembly.GetType("WalletVault.FluentTheme")!.GetProperty("Dark",ProbeSource.Flags)!.GetValue(null)!; }
