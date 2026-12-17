namespace WalletVault;

internal static class UsbTargetPicker
{
    internal static void SetTargets(this AccessibleComboBox picker, UsbTarget[] targets)
    {
        // Preserve the selected instance while polling so the transfer is not restarted.
        foreach (var old in picker.Items.Cast<UsbTarget>().ToArray())
            if (!targets.Contains(old)) picker.Items.Remove(old);
        foreach (var target in targets)
            if (!picker.Items.Contains(target)) picker.Items.Add(target);
        picker.IsEnabled = picker.HasItems;
    }
}
