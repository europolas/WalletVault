using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;

/// <summary>Local vector artwork; no remote images or wallet data enter the icon cache.</summary>
internal static class AssetIcons
{
    internal const string SettingsCog = "\uE713";
    private static readonly Dictionary<string, ImageSource> Cache = [];
    internal static string Name(string symbol) => symbol.ToUpperInvariant() switch
    {
        "BTC" => "Bitcoin",
        "ETH" => "Ethereum",
        "SOL" => "Solana",
        "XMR" => "Monero",
        "TRX" => "Tron",
        "USDC" => "USD Coin",
        "USDT" => "Tether",
        _ => symbol
    };
    internal static Image Image(string symbol, double size) => new() { Source = Source(symbol), Width = size, Height = size, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    internal static TextBlock Glyph(string text, double size = 20)
    {
        // Keep the font's natural line box. A line forced to one em clips glyphs at fractional DPI.
        var icon = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "SymbolThemeFontFamily");
        return icon;
    }

    internal static FrameworkElement Symbol(string glyph, double size = 24) => Glyph(glyph switch
    {
        "DRIVE" => "\uEDA2",
        "SERVER" => "\uE965",
        "BOOK" => "\uE736",
        "EYE" => "\uE890",
        "PC" => "\uE977",
        "PIN" => "\uEF3E",
        "DISPLAY_CURRENCY" => "\uE8EF",
        "OFFLINE_MONERO" => "\uF384",
        _ => glyph
    }, size);

    internal static FrameworkElement Ring(double size = 24)
    {
        var ring = new System.Windows.Shapes.Ellipse { Width = size, Height = size, StrokeThickness = 1.2, StrokeDashArray = new DoubleCollection { 2, 2 }, StrokeDashCap = PenLineCap.Round, VerticalAlignment = VerticalAlignment.Center };
        ring.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "SecondaryTextBrush");
        return ring;
    }
    private static ImageSource Source(string symbol)
    {
        string key = symbol.ToUpperInvariant();
        if (Cache.TryGetValue(key, out var cached))
            return cached;
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 64, 64));
            static SolidColorBrush B(string color) => (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
            void Shape(string path, string color) => dc.DrawGeometry(B(color), null, Geometry.Parse(path));
            switch (key)
            {
                case "BASE":
                    dc.DrawEllipse(B("#0052FF"), null, new Point(32,32),31,31);
                    dc.DrawRectangle(Brushes.White,null,new Rect(3,29,37,6));
                    break;
                case "ARBITRUM":
                    Shape("M32,1 L59,16 L59,48 L32,63 L5,48 L5,16 Z","#9BAAB5");
                    Shape("M32,7 L54,19 L54,45 L32,57 L10,45 L10,19 Z","#213147");
                    Shape("M29,15 L40,15 L23,47 L12,41 Z M43,20 L52,25 L39,50 L30,55 Z","#FFFFFF");
                    Shape("M39,31 L45,20 L54,43 L47,48 Z M30,48 L36,36 L43,52 L35,56 Z","#28A0F0");
                    break;
                case "ETH":
                    Shape("M32,1 L14,33 L32,44 Z", "#8C9AF6");
                    Shape("M32,1 L50,33 L32,44 Z", "#6272DC");
                    Shape("M14,33 L32,22 L32,44 Z", "#6272DC");
                    Shape("M50,33 L32,22 L32,44 Z", "#343BA3");
                    Shape("M14,38 L32,63 L32,49 Z", "#8C9AF6");
                    Shape("M50,38 L32,63 L32,49 Z", "#6272DC");
                    break;
                case "SOL":
                    var gradient = new LinearGradientBrush { StartPoint = new Point(0, 64), EndPoint = new Point(64, 0), MappingMode = BrushMappingMode.Absolute, GradientStops = new GradientStopCollection { new(B("#D800FF").Color, 0), new(B("#933BFF").Color, .35), new(B("#20B8FF").Color, .55), new(B("#00EACD").Color, .75), new(B("#14F195").Color, 1) } };
                    foreach (string path in new[] { "M16,7 L62,7 L48,20 L2,20 Z", "M2,26 L48,26 L62,39 L16,39 Z", "M16,45 L62,45 L48,58 L2,58 Z" })
                        dc.DrawGeometry(gradient, null, Geometry.Parse(path));
                    break;
                case "XMR":
                    dc.DrawEllipse(B("#FF6600"), null, new Point(32, 32), 31, 31);
                    Shape("M1,36 L15,36 L15,16 L32,33 L49,16 L49,36 L63,36 A31,31 0 0 1 1,36", "#4C4C4C");
                    Shape("M6,38 L19,38 L19,26 L32,39 L45,26 L45,38 L58,38 L58,44 L39,44 L39,40 L32,47 L25,40 L25,44 L6,44 Z", "#FFFFFF");
                    break;
                case "TRX":
                    var pen = new Pen(B("#EF0027"), 3) { LineJoin = PenLineJoin.Round };
                    dc.DrawGeometry(null, pen, Geometry.Parse("M4,5 L60,19 L24,60 Z M4,5 L22,26 L60,19 M22,26 L24,60 M22,26 L45,15"));
                    break;
                case "SHIELD":
                    dc.DrawGeometry(null, new Pen(B("#0078D4"), 5), Geometry.Parse("M32,5 L54,13 L52,34 Q49,49 32,60 Q15,49 12,34 L10,13 Z"));
                    Shape("M32,21 L40,31 L32,41 L24,31 Z", "#0078D4");
                    break;
                default:
                    dc.DrawEllipse(B(key == "BTC" ? "#F7931A" : key == "USDT" ? "#26A17B" : "#087FFF"), null, new Point(32, 32), 31, 31);
                    string letter = key == "BTC" ? "₿" : key == "USDC" ? "$" : key == "USDT" ? "₮" : "¤";
                    var text = new FormattedText(letter, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Symbol"), 44, Brushes.White, 1);
                    if (key == "BTC")
                        dc.PushTransform(new RotateTransform(14, 32, 32));
                    dc.DrawText(text, new Point((64 - text.Width) / 2, (64 - text.Height) / 2 - 1));
                    if (key == "BTC")
                        dc.Pop();
                    if (key == "USDC")
                        dc.DrawGeometry(null, new Pen(Brushes.White, 2), Geometry.Parse("M20,10 C1,18 1,47 20,54 M44,10 C63,18 63,47 44,54"));
                    break;
            }
        }
        drawing.Freeze();
        var source = new DrawingImage(drawing);
        source.Freeze();
        Cache[key] = source;
        return source;
    }
}
