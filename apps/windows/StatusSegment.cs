using System.Collections.ObjectModel;
using System.ComponentModel;
namespace WalletVault;

internal enum StatusSeverity { Info, Healthy, Running, Warning, Error }
internal sealed record StatusFact(string Name,string Value);
internal sealed class StatusSegment : INotifyPropertyChanged
{
    internal StatusSegment(string key,string name,string glyph){Key=key;Name=name;IconGlyph=glyph;}
    public string Key {get;}
    public string Name {get;}
    public string IconGlyph {get;}
    public string FullText {get;private set;}="Not checked";
    public string ShortText {get;private set;}="Not checked";
    public string IconText {get;private set;}="";
    public string Detail {get;private set;}="Not checked";
    public StatusSeverity Severity {get;private set;}
    public double? Percentage {get;private set;}
    public ObservableCollection<StatusFact> Facts {get;}=[];
    public string OverflowValue=>Key switch
    {
        "tpm"=>Facts.FirstOrDefault(fact=>fact.Name=="Device")?.Value switch
        {
            "TPM 2.0 reported"=>FullText=="TPM ready"?"Ready":"Setup needed",
            "TPM 2.0 not reported"=>"Unavailable",
            _=>"Checking"
        },
        "monero-node"=>Facts.FirstOrDefault(fact=>fact.Name=="State")?.Value??FullText,
        "backups"=>Severity is StatusSeverity.Warning or StatusSeverity.Error ? FullText : FullText.Replace("Backup ", "",StringComparison.Ordinal),
        "auto-lock" or "verified"=>ShortText,
        _=>FullText
    };
    public bool NeedsAttention=>Severity is StatusSeverity.Warning or StatusSeverity.Error;
    public string AccessibleText=>Name+", "+FullText;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Update(string full,string shortText,string iconText,string detail,StatusSeverity severity,double? percent=null,params StatusFact[] facts)
    {
        if(FullText==full&&ShortText==shortText&&IconText==iconText&&Detail==detail&&Severity==severity&&Percentage==percent&&Facts.SequenceEqual(facts))return;
        FullText=full;ShortText=shortText;IconText=iconText;Detail=detail;Severity=severity;Percentage=percent;
        Facts.Clear();foreach(var fact in facts)Facts.Add(fact);
        PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(null));
    }
}
