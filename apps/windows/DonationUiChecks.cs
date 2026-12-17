using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WalletVault;

public partial class MainWindow
{
    private async Task RunDonationLayoutChecks()
    {
        string directory = AppContext.BaseDirectory;
        var measurements = new List<object>();
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (!SizingWindowRect(handle, out var original))
                throw new InvalidOperationException("No Donate test window bounds.");
            foreach (int dpi in new[] { 96, 120, 144, 168 })
            {
                var bounds = original;
                bounds.Right = bounds.Left + (int)Math.Ceiling(960 * dpi / 96d);
                bounds.Bottom = bounds.Top + (int)Math.Ceiling(610 * dpi / 96d);
                SendDpiChange(handle, 0x02E0, (IntPtr)(dpi | dpi << 16), ref bounds);
                if (!SetQaWindowBounds(handle, IntPtr.Zero, bounds.Left, bounds.Top,
                    bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x0014))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

                foreach (string theme in new[] { "light", "dark" })
                {
                    FluentTheme.SetMode(this, theme, false);
                    var dialog = CreateDonationDialog();
                    var modal = ShowDonation(dialog);
                    try
                    {
                        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
                        var scale = VisualTreeHelper.GetDpi(dialog);
                        if (scale.PixelsPerInchY != dpi ||
                            Math.Abs(dialog.ActualWidth - 480) * scale.DpiScaleX > 0.51 ||
                            Math.Abs(dialog.ActualHeight - 550) * scale.DpiScaleY > 0.51)
                            throw new InvalidOperationException($"Donate {theme} at {dpi} DPI measured {dialog.ActualWidth} × {dialog.ActualHeight} DIP at {scale.PixelsPerInchY} DPI.");
                        var tabs = new List<string>();
                        for (int step = 0; step < 4; step++)
                        {
                            if (Keyboard.FocusedElement is not FrameworkElement focused ||
                                !focused.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) ||
                                Keyboard.FocusedElement is not FrameworkElement next)
                                throw new InvalidOperationException("Donate keyboard focus could not advance.");
                            tabs.Add(System.Windows.Automation.AutomationProperties.GetAutomationId(next));
                        }
                        if (!tabs.Contains("CopyDonationAddress") || !tabs.Contains("CloseDonationDialog"))
                            throw new InvalidOperationException("Donate keyboard cycle: " + string.Join(", ", tabs));
                        var bitmap = new RenderTargetBitmap((int)Math.Round(dialog.ActualWidth * scale.DpiScaleX),
                            (int)Math.Round(dialog.ActualHeight * scale.DpiScaleY), scale.PixelsPerInchX,
                            scale.PixelsPerInchY, PixelFormats.Pbgra32);
                        bitmap.Render(dialog);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using (var output = File.Create(Path.Combine(directory, $"donate-{theme}-{dpi}.png")))
                            encoder.Save(output);
                        measurements.Add(new { theme, dpi, width = bitmap.PixelWidth, height = bitmap.PixelHeight, tabs });
                    }
                    finally
                    {
                        closeFormDialog?.Invoke();
                        await modal;
                    }
                }
            }
            File.WriteAllText(Path.Combine(directory, "donate-layout.json"), JsonSerializer.Serialize(measurements));
            Application.Current.Shutdown();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            File.WriteAllText(Path.Combine(directory, "donate-layout.error"), error.Message);
            Application.Current.Shutdown(1);
        }
    }
}
