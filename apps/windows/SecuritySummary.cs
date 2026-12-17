using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WalletVault;

public partial class MainWindow
{
    private VerticalBlockPanel BuildSecuritySummary()
    {
        var summary = new VerticalBlockPanel();
        Grid.SetIsSharedSizeScope(summary, true);
        string current = FreshProfile ? "Not set up" : standardProtection ? "Standard" : "Maximum";
        string description = FreshProfile ? "Choose how to approve access to your wallet keys." : standardProtection
            ? "Registered second factor and payment safeguards. Phone approval is not used."
            : "PC password, TPM and separate Android approval.";
        var mode = SecurityRow("pc-mode", "\uE83D", current, description, description, "Switch mode",
            masterPasswordConfigured || FreshProfile, FreshProfile ? null : "Current", true, positiveState: !standardProtection);
        var protectionRows = mode;
        if (!standardProtection && paired)
        {
            string delay=MaximumDelayDescription;
            var delayRow=SecurityRow("pc-maximum-delay","\uE823","Delay leaving Maximum",delay,delay,
                "Configure delay",masterPasswordConfigured,textButton:true);
            delayRow.MinHeight=46;
            if(standardSwitchScheduled)
            {
                string deadline=StandardSwitchDeadline();
                var switchRow=SecurityRow("pc-mode-cancel","\uE823","Switch scheduled",deadline,deadline,
                    "Cancel scheduled switch",masterPasswordConfigured,textButton:true);
                switchRow.MinHeight=46;
                protectionRows=SecurityRows(mode,delayRow,switchRow);
            }
            else protectionRows=SecurityRows(mode,delayRow);
        }
        var protection = SecuritySection("Protection mode", protectionRows);
        summary.Children.Add(protection);
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new());
        columns.ColumnDefinitions.Add(new() { Width = new(16) });
        columns.ColumnDefinitions.Add(new());
        summary.Children.Add(columns);

        bool phoneReady = masterPasswordConfigured && paired;
        UpdateStatusSnapshots();
        StatusSeverity? StorageSeverity()=>statusSegments.Count==0?null:Segment("profile").Severity;
        StatusSeverity? PhoneSeverity()=>statusSegments.Count==0?null:Segment("phone").Severity;
        var pc = SecurityRows(
            SecurityRow("password", "\uE8D7", "PC password", "Unlocks this profile on this PC.",
                "Unlocks this profile", "Change password", true, masterPasswordConfigured ? "Set" : "Not set",
                setupPending: !masterPasswordConfigured),
            SecurityRow("storage", "\uE8B7", "Profile location", "Where the encrypted profile is stored.",
                "Where the profile is stored", "Move profile", true, core.RemoteRequired ? "SFTP" : "Local", severity:StorageSeverity(), model:statusSegments.Count==0?null:Segment("profile")),
            SecurityRow("lock", "\uE72E", "Application lock", "Locks the app when idle; set the auto-lock time.",
                "Auto-lock when idle", "Lock settings", masterPasswordConfigured, masterPasswordConfigured && AppLockEnabled ? "On" : "Off"));
        columns.Children.Add(SecuritySection("PC", pc, shadeUnavailable: true));

        var phone = SecurityRows(
            SecurityRow("pairing", "\uE71B", "Pairing type", "How the offline phone connects to this PC.",
                "How the phone connects", "Change pairing", masterPasswordConfigured,
                paired || PhoneMethodChosen ? (FluentTheme.UseUsbFiles ? "USB" : "QR") : "Not set", severity:PhoneSeverity(), model:statusSegments.Count==0?null:Segment("phone")),
            SecurityRow("pin", "PIN", "PIN code", "Unlocks the phone app.",
                "Unlocks the phone", "Change phone PIN", phoneReady, paired && !phoneSetupMissing ? "Set" : "Not set"),
            SecurityRow("replace", "\uE8EB", "Paired phone", "Pair a different offline phone with this profile.",
                "Pair a different phone", "Change phone", phoneReady, phoneSetupMissing&&paired?"Re-pair needed":null));
        var phoneSection = SecuritySection("Phone", phone, shadeUnavailable: true);
        phoneSection.IsEnabled = !standardProtection;
        if (standardProtection) phoneSection.Opacity = .48;
        Grid.SetColumn(phoneSection, 2);
        columns.Children.Add(phoneSection);

        var recovery = SecuritySection("Recovery", standardProtection
            ? SecurityRow("pc-recovery", "\uE8D7", "Recovery codes", "Generate ten new single-use recovery codes.",
                "Generate new recovery codes", "New recovery codes", true, textButton:true)
            : SecurityRow("phrase", "\uE8D7", "Recovery phrase",
            "Shown only on the paired phone. Never share it.", "Shown only on the paired phone",
            "Show recovery phrase", phoneReady, textButton: true), recovery: true);
        summary.Children.Add(recovery);
        if (standardProtection)
        {
            var safeguards = SecuritySection("Standard settings", SecurityRows(
                SecurityRow("pc-factors", "\uE8D7", "Second factor", "Manage authenticator apps or security keys.",
                    "Manage second factors", "Manage second factors", true, "Set"),
                SecurityRow("pc-payments", "\uE72E", "Payment safeguards", "Manage daily limits and delayed payments.",
                    "Limits and waiting periods", "Manage payment safeguards", true)));
            summary.Children.Add(safeguards);
        }
        return summary;
    }

    private Grid SecuritySection(string title, UIElement rows, bool recovery = false, bool shadeUnavailable = false)
    {
        var section = new Grid();
        section.RowDefinitions.Add(new() { Height = GridLength.Auto });
        section.RowDefinitions.Add(new());
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 0, 0, 8) };
        if (recovery)
        {
            var warning = AssetIcons.Glyph("\uE7BA", 12);
            warning.Margin = new(0, 0, 6, 0);
            warning.SetResourceReference(TextBlock.ForegroundProperty, "SecurityRecoveryTextBrush");
            heading.Children.Add(warning);
        }
        var label = T(title, "Caption");
        label.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
        if (recovery) label.SetResourceReference(TextBlock.ForegroundProperty, "SecurityRecoveryTextBrush");
        heading.Children.Add(label);
        section.Children.Add(heading);
        var card = Card(rows, 0);
        card.Margin = new(0);
        AutomationProperties.SetName(card, title + " summary");
        if (shadeUnavailable && rows is FrameworkElement surface)
            surface.SizeChanged += (_, _) => surface.Clip = new RectangleGeometry(new Rect(surface.RenderSize), 7, 7);
        if (recovery)
        {
            card.SetResourceReference(Border.BorderBrushProperty, "SecurityRecoveryStrokeBrush");
            card.SetResourceReference(Border.BackgroundProperty, "SecurityRecoverySurfaceBrush");
        }
        Grid.SetRow(card, 1);
        section.Children.Add(card);
        return section;
    }

    private static Grid SecurityRows(params Grid[] rows)
    {
        var group = new Grid();
        foreach (var row in rows)
        {
            Grid.SetRow(row, group.RowDefinitions.Count);
            group.RowDefinitions.Add(new());
            group.Children.Add(row);
        }
        for (int i = 0; i < rows.Length - 1; i++)
        {
            var line = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Bottom };
            line.SetResourceReference(Border.BackgroundProperty, "StrokeBrush");
            Grid.SetRow(line, i);
            group.Children.Add(line);
        }
        return group;
    }

    private Grid SecurityRow(string id, string glyph, string title, string description, string compactDescription,
        string action, bool enabled, string? state = null, bool textButton = false, bool? positiveState = null, StatusSeverity? severity = null, StatusSegment? model = null, bool setupPending = false)
    {
        var row = new Grid { MinHeight = 56, Margin = new(12, 0, 12, 0) };
        row.ColumnDefinitions.Add(new() { Width = new(20) });
        row.ColumnDefinitions.Add(new() { Width = new(12) });
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = new(12) });
        row.ColumnDefinitions.Add(textButton
            ? new() { Width = GridLength.Auto, SharedSizeGroup = "SecurityTextActions" }
            : new() { Width = new(32) });
        row.Children.Add(AssetIcons.Symbol(glyph, 20));

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, action is "Cancel scheduled switch" or "Configure delay" ? 4 : 8, 0, action is "Cancel scheduled switch" or "Configure delay" ? 4 : 8) };
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        var name = T(title);
        name.FontWeight = FontWeights.SemiBold;
        name.TextWrapping = TextWrapping.NoWrap;
        line.Children.Add(name);
        if (state != null) line.Children.Add(SecurityStatusChip(state,positiveState,severity,model));
        labels.Children.Add(new Viewbox { Child = line, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });

        var detail = T(description, "Caption");
        detail.TextWrapping = TextWrapping.NoWrap;
        AutomationProperties.SetName(detail, description);
        var detailBox = new Viewbox { Child = detail, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
        labels.Children.Add(detailBox);
        labels.SizeChanged += (_, _) =>
        {
            var full = new FormattedText(description, System.Globalization.CultureInfo.CurrentUICulture,
                detail.FlowDirection, new Typeface(detail.FontFamily, detail.FontStyle, detail.FontWeight, detail.FontStretch),
                detail.FontSize, Brushes.Transparent, VisualTreeHelper.GetDpi(detail).PixelsPerDip);
            detail.Text = full.WidthIncludingTrailingWhitespace <= labels.ActualWidth ? description : compactDescription;
        };
        Grid.SetColumn(labels, 2);
        row.Children.Add(labels);

        var button = new Button
        {
            MinHeight = 32, Padding = textButton ? new(16, 4, 16, 4) : new(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = enabled, ToolTip = action
        };
        if (textButton)
        {
            button.SetResourceReference(StyleProperty, "ActionSecondary");
            var caption = T(action);
            caption.TextWrapping = TextWrapping.NoWrap;
            button.Content = caption;
        }
        else
        {
            button.Height = 32;
            var gear = AssetIcons.Glyph(AssetIcons.SettingsCog, 16);
            gear.SetResourceReference(TextBlock.ForegroundProperty, "SecurityGearBrush");
            button.Content = gear;
        }
        ToolTipService.SetShowOnDisabled(button, true);
        AutomationProperties.SetName(button, action);
        button.Click += (_, _) => { if (CanNavigate) ShowSecurityWorkspace(id); };
        Grid.SetColumn(button, 4);
        row.Children.Add(button);
        if (id is not ("password" or "storage" or "lock" or "pairing" or "pin" or "replace")) return row;

        var surface = new Grid();
        surface.Children.Add(row);
        void PaintAvailability()
        {
            bool unavailable=setupPending || !button.IsEnabled;
            row.Opacity=unavailable?.5:1;
            if (unavailable)
                surface.SetResourceReference(Panel.BackgroundProperty, "LoginDisabledButtonBrush");
            else
                surface.ClearValue(Panel.BackgroundProperty);
        }
        button.IsEnabledChanged += (_, _) => PaintAvailability();
        PaintAvailability();
        return surface;
    }

    private Border SecurityStatusChip(string state, bool? positiveState, StatusSeverity? severity=null, StatusSegment? model=null)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 6, Height = 6, Margin = new(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        line.Children.Add(dot);
        var text = T(state, "Caption");
        text.TextWrapping = TextWrapping.NoWrap;
        text.FontWeight = FontWeights.SemiBold;
        text.VerticalAlignment=VerticalAlignment.Center;
        line.Children.Add(text);
        var chip = new Border
        {
            Child = line, CornerRadius = new(10), MinHeight = 20, Padding = new(7, 0, 7, 0),
            Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
        };
        void Paint()
        {
            var current=model?.Severity??severity;
            bool positive=current==StatusSeverity.Healthy || (current==null&&(positiveState??(state is "Set" or "On")));
            string color=current switch
            {
                StatusSeverity.Error=>"ErrorBrush",
                StatusSeverity.Warning or StatusSeverity.Running=>"WarningBrush",
                _=>positive?"SuccessBrush":"SecurityChipTextBrush"
            };
            dot.SetResourceReference(Shape.FillProperty,color);
            text.SetResourceReference(TextBlock.ForegroundProperty,color);
            chip.SetResourceReference(Border.BackgroundProperty,positive?"SecurityPositiveChipBrush":"SecurityNeutralChipBrush");
        }
        Paint();
        if(model!=null)
        {
            System.ComponentModel.PropertyChangedEventHandler changed=(_,_)=>Paint();
            chip.Loaded+=(_,_)=>{model.PropertyChanged+=changed;Paint();};
            chip.Unloaded+=(_,_)=>model.PropertyChanged-=changed;
        }
        return chip;
    }
}
