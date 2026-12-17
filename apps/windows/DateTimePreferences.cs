using System.Globalization;
using System.Text.Json;
namespace WalletVault;
internal sealed record DisplayFormat(string Id,string Label);
internal static partial class FluentTheme
{
    internal static CultureInfo RegionalCulture {get;private set;}=(CultureInfo)CultureInfo.CurrentCulture.Clone();
    internal static void CaptureRegionalCulture()=>RegionalCulture=(CultureInfo)CultureInfo.CurrentCulture.Clone();
    internal static string DateFormat {get;private set;}="system";
    internal static string TimeFormat {get;private set;}="system";
    internal static readonly DisplayFormat[] DateFormats=[new("system","Windows regional settings"),new("yyyy-MM-dd","YYYY-MM-DD"),new("dd/MM/yyyy","DD/MM/YYYY"),new("dd.MM.yyyy","DD.MM.YYYY"),new("MM/dd/yyyy","MM/DD/YYYY"),new("dd MMM yyyy","DD MMM YYYY")];
    internal static readonly DisplayFormat[] TimeFormats=[new("system","Windows regional settings"),new("HH:mm","24-hour · HH:mm"),new("HH:mm:ss","24-hour · HH:mm:ss"),new("h:mm tt","12-hour · h:mm AM/PM"),new("h:mm:ss tt","12-hour · h:mm:ss AM/PM")];
    internal static void SetDateTimeFormats(string date,string time){DateFormat=DateFormats.Any(f=>f.Id==date)?date:"system";TimeFormat=TimeFormats.Any(f=>f.Id==time)?time:"system";}
    internal static void ReadDateTimeFormats(JsonElement root)=>SetDateTimeFormats(root.TryGetProperty("date_format",out var d)&&d.ValueKind==JsonValueKind.String?d.GetString()??"system":"system",root.TryGetProperty("time_format",out var t)&&t.ValueKind==JsonValueKind.String?t.GetString()??"system":"system");
    internal static string FormatTimestamp(long unix)=>unix>0?FormatDateTime(DateTimeOffset.FromUnixTimeSeconds(unix)):"—";
    internal static string FormatTime(DateTimeOffset value)=>value.ToLocalTime().ToString(TimeFormat=="system"?RegionalCulture.DateTimeFormat.LongTimePattern:TimeFormat,TimeFormat=="system"?RegionalCulture:CultureInfo.InvariantCulture);
    internal static string FormatDate(DateTimeOffset value)=>value.ToLocalTime().ToString(DateFormat=="system"?RegionalCulture.DateTimeFormat.ShortDatePattern:DateFormat,DateFormat=="system"?RegionalCulture:CultureInfo.InvariantCulture);
    internal static string FormatDateTime(DateTimeOffset value)=>FormatDate(value)+" "+FormatTime(value);
}
