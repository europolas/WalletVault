using System.Windows;
using System.Windows.Controls;
namespace WalletVault;

public partial class ManualResponseInput : UserControl
{
    private bool formatting;
    private bool pairing;
    private bool shortCode;
    public bool ShortCode
    {
        get => shortCode;
        set
        {
            shortCode = value;
            if (EncodingChoice == null) return;
            EncodingChoice.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            CodeBox.MinHeight = value ? 48 : 96;
            CodeBox.MaxLength = value ? 64 : 4096;
            Reformat();
        }
    }
    public int PayloadLength { get; set; } = 0;
    private int ExpectedPayload => PayloadLength > 0 ? PayloadLength : Pairing ? 48 : 80;
    private int ExpectedWords => ((ExpectedPayload + 7) * 8 + 10) / 11;
    public bool Pairing
    {
        get => pairing; set
        {
            pairing = value;
            if (EntryStatus != null)
                Reformat();
        }
    }
    public ManualResponseInput()
    {
        InitializeComponent();
        CodeBox.TextChanged += (_, _) => Reformat();
        EncodingChoice.SelectionChanged += (_, _) => { CodeBox.Clear(); Reformat(); };
        Reformat();
    }
    private void Reformat()
    {
        if (formatting)
            return;
        EntryError.Visibility = Visibility.Collapsed;
        if (ShortCode)
        {
            formatting = true;
            try
            {
                int ordinal = ManualResponseCode.ShortBody(CodeBox.Text[..CodeBox.CaretIndex]).Length;
                string body = ManualResponseCode.ShortBody(CodeBox.Text);
                string grouped = ManualResponseCode.Group(body);
                if (CodeBox.Text != grouped)
                {
                    CodeBox.Text = grouped;
                    CodeBox.CaretIndex = Math.Min(grouped.Length, ordinal + Math.Max(0, (ordinal - 1) / 4));
                }
                EntryRules.Text = "Phone response · 3 groups of 4 · A–Z and 2–7";
                EntryStatus.Text = $"{body.Length} of 12 characters · {Math.Min(body.Length / 4, 3)} of 3 complete groups.";
            }
            finally { formatting = false; }
            return;
        }
        if (EncodingChoice.SelectedIndex == 0)
        {
            EntryRules.Text = "Do not type WV3C — Windows adds this grey phone label automatically. Enter only the groups after it. Use letters A–Z and digits 2–7. Digits 0 (zero), 1 (one), 8 and 9 are never used. O and I are letters. Do not guess or replace characters. Spaces are added automatically.";
            formatting = true;
            try
            {
                string before = CodeBox.Text[..CodeBox.CaretIndex];
                int ordinal = ManualResponseCode.Body(before).Length;
                string body = ManualResponseCode.Body(CodeBox.Text);
                string grouped = ManualResponseCode.Group(body);
                if (CodeBox.Text != grouped)
                {
                    CodeBox.Text = grouped;
                    CodeBox.CaretIndex = Math.Min(grouped.Length, ordinal + Math.Max(0, (ordinal - 1) / 4));
                }
                int expected = ((ExpectedPayload + 7) * 8 + 4) / 5;
                EntryStatus.Text = $"{body.Length} of {expected} characters · {Math.Min(body.Length / 4, expected / 4)} of {expected / 4} complete groups (excluding WV3C).";
            }
            finally { formatting = false; }
        }
        else
        {
            EntryRules.Text = "Do not type WV3W — Windows adds the format label automatically. Enter every response word in order. These words are not a wallet seed phrase.";
            EntryStatus.Text = "Enter every word in order. Prefix WV3W is added automatically. This is a response, not a wallet seed phrase.";
        }
    }
    public bool TryGetResponse(out string value)
    {
        value = "";
        string? error;
        if (ShortCode)
        {
            string body = ManualResponseCode.ShortBody(CodeBox.Text);
            error = ManualResponseCode.ValidateShort(body);
            if (error == null) { value = body; return true; }
            EntryError.Text = error;
            EntryError.Visibility = Visibility.Visible;
            CodeBox.Focus();
            return false;
        }
        if (EncodingChoice.SelectedIndex == 0)
        {
            string body = ManualResponseCode.Body(CodeBox.Text);
            error = ManualResponseCode.Validate(body, ExpectedPayload);
            if (error == null)
                value = "WV3C " + ManualResponseCode.Group(body);
        }
        else
        {
            string body = CodeBox.Text.Trim();
            if (body.StartsWith("WV3W", StringComparison.OrdinalIgnoreCase))
                body = body[4..].Trim();
            int count = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            error = count == ExpectedWords ? null : $"Enter all {ExpectedWords} response words in the order shown on the phone.";
            if (error == null)
                value = "WV3W " + body;
        }
        if (error == null)
            return true;
        EntryError.Text = error;
        EntryError.Visibility = Visibility.Visible;
        CodeBox.Focus();
        return false;
    }
    public void Clear()
    {
        CodeBox.Clear();
        EntryError.Text = EntryStatus.Text = "";
    }
}

internal static class ManualResponseCode
{
    // A valid 12-character code can itself start WV3C. Never strip its bytes.
    internal static string ShortBody(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
    internal static string? ValidateShort(string text)
    {
        if (text.Any(c => !"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".Contains(c))) return "Use A–Z and 2–7 only. Do not substitute digits 0, 1, 8 or 9.";
        return text.Length == 12 ? null : $"Enter all 12 characters shown on the phone ({text.Length} entered). There is no prefix to skip.";
    }
    internal static string Body(string text)
    {
        text = text.TrimStart();
        if (text.StartsWith("WV3C", StringComparison.OrdinalIgnoreCase))
            text = text[4..];
        return string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
    }
    internal static string Group(string body) => string.Join(" ", body.Chunk(4).Select(c => new string(c)));
    internal static string? Validate(string body, int payloadLength)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        int expected = ((payloadLength + 7) * 8 + 4) / 5;
        if (body.Any(c => !alphabet.Contains(c)))
            return "Use letters A–Z and digits 2–7 only. Digits 0, 1, 8 and 9 are not used. Check the phone; no characters were replaced automatically.";
        if (body.Length != expected)
            return $"Incomplete response: {body.Length} of {expected} characters. Enter every group shown on the phone.";
        var bytes = new List<byte>();
        uint buffer = 0;
        int bits = 0;
        foreach (char c in body)
        {
            buffer = (buffer << 5) | (uint)alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
            }
            buffer &= (1u << bits) - 1;
        }
        if (buffer != 0 || bytes.Count != payloadLength + 7 || bytes[0] != 3 || bytes[1] != (payloadLength & 255) || bytes[2] != (payloadLength >> 8))
            return "The response format does not match this step. Use the response for the QR currently shown.";
        uint crc = 0xffffffff;
        for (int i = 0; i < bytes.Count - 4; i++)
        {
            crc ^= bytes[i];
            for (int j = 0; j < 8; j++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        crc = ~crc;
        for (int i = 0; i < 4; i++)
            if (bytes[bytes.Count - 4 + i] != (byte)(crc >> (8 * i)))
                return "A typing error was detected (checksum mismatch). Compare all groups with the phone and correct them. This QR session is still active.";
        return null; // Only transcription validation. Cryptographic authentication remains in Rust.
    }
}
