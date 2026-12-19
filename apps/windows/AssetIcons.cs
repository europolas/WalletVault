using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace WalletVault;

/// <summary>Embedded currency logos and local network artwork; no remote images or wallet data enter the icon cache.</summary>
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
        // Resolve only exact resource names. No network lookups or filesystem paths.
        using var stream = typeof(AssetIcons).Assembly.GetManifestResourceStream(
            $"WalletVault.Currencies.{key.ToLowerInvariant()}.png");
        if (stream != null)
        {
            var logo = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            logo.Freeze();
            // Transparent cutouts in these marks need a light surface on dark cards.
            if (key is "ETH" or "BTC" or "USDC" or "XMR")
            {
                var art = new DrawingGroup();
                using (var context = art.Open())
                {
                    context.DrawEllipse(Brushes.White, null, new Point(32,32),31,31);
                    context.DrawImage(logo, key == "ETH" ? new Rect(6,6,52,52) : new Rect(0,0,64,64));
                }
                var icon = new DrawingImage(art);
                icon.Freeze();
                return Cache[key] = icon;
            }
            return Cache[key] = logo;
        }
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
                case "SHIELD":
                    dc.DrawGeometry(null, new Pen(B("#0078D4"), 5), Geometry.Parse("M32,5 L54,13 L52,34 Q49,49 32,60 Q15,49 12,34 L10,13 Z"));
                    Shape("M32,21 L40,31 L32,41 L24,31 Z", "#0078D4");
                    break;
                default:
                    dc.DrawEllipse(B("#087FFF"), null, new Point(32,32),31,31);
                    Shape("M32,12 L52,32 L32,52 L12,32 Z","#FFFFFF");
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
