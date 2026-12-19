using System.Windows;
namespace WalletVault;

/// <summary>Windows text-size setting is separate from per-monitor DPI.</summary>
internal static class TextScale
{
    internal static double Factor { get; private set; } = 1;
    internal static double TableFactor {get;private set;}=1;
    internal static double NavigationSize=>FluentTheme.NavigationFontSize*Math.Min(SystemFactor*FluentTheme.TextScalePercent/100d,1.15);
    internal static double SystemFactor {get;private set;}=1;
    internal static void Apply(Window window, double factor)
    {
        SystemFactor=double.IsFinite(factor)?Math.Clamp(factor,1,2.25):1;
        Factor=Math.Clamp(SystemFactor*FluentTheme.TextScalePercent/100d*FluentTheme.BaseFontSize/14d,12d/14d,2.25);
        TableFactor=Math.Clamp(SystemFactor*FluentTheme.TextScalePercent/100d*FluentTheme.TableBaseFontSize/14d,12d/14d,2.25);
        window.Resources["TableFontSize"]=14*TableFactor;
        window.Resources["TableFontFamily"]=new System.Windows.Media.FontFamily(FluentTheme.TableFontFamilyName);
        window.Resources["BodyFontSize"] = 14 * Factor;
        window.Resources["TableFilterWidth"] = Math.Max(170d, Math.Ceiling(84 * Factor));
        window.Resources["CaptionFontSize"] = 12 * Factor;
        window.Resources["SubtitleFontSize"] = 18 * (1 + (Factor - 1) * .75);
        window.Resources["UnlockCaptionFontSize"] = 12 * Factor;
        window.Resources["UnlockTitleFontSize"] = 20 * (1 + (Factor - 1) * .75);
        double titleSize = 24 * (1 + (Factor - 1) * .5);
        window.Resources["TitleFontSize"] = titleSize;
        // A wrapping title must never enlarge the square navigation button.
        var line = new System.Windows.Controls.TextBlock
        {
            Text = "Ag", FontFamily = window.FontFamily, FontWeight = FontWeights.SemiBold, FontSize = titleSize
        };
        line.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        window.Resources["HeaderLineHeight"] = line.DesiredSize.Height;
        window.Resources["BrandFontSize"] = 24 * (1 + (Factor - 1) * .5);
    }
}
