using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace PhoneLink.Windows.Converters;

public sealed class UnixMsToTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long ms && ms > 0)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
            if (dt.Date == DateTime.Today) return dt.ToString("HH:mm");
            if (dt.Date == DateTime.Today.AddDays(-1)) return "Вчера";
            return dt.ToString("dd.MM");
        }
        return "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class CallDurationConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long sec && sec > 0)
        {
            if (sec < 60) return $"{sec}с";
            return $"{sec / 60}м {sec % 60:D2}с";
        }
        return "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class InitialsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string s = (value as string)?.Trim() ?? "";
        if (string.IsNullOrEmpty(s)) return "?";
        string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        return char.ToUpperInvariant(s[0]).ToString();
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class AvatarBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush[] Palette =
    [
        CreateFrozen("#2563EB"),
        CreateFrozen("#7C3AED"),
        CreateFrozen("#0891B2"),
        CreateFrozen("#059669"),
        CreateFrozen("#D97706"),
        CreateFrozen("#DB2777"),
        CreateFrozen("#4F46E5")
    ];

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string s = (value as string) ?? "";
        int hash = 0;
        foreach (char c in s) hash = (hash * 31 + c) & 0x7FFFFFFF;
        return Palette[hash % Palette.Length];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class CallTypeColorConverter : IValueConverter
{
    private static readonly SolidColorBrush Incoming = CreateFrozen("#22C55E");
    private static readonly SolidColorBrush Outgoing = CreateFrozen("#60A5FA");
    private static readonly SolidColorBrush Missed = CreateFrozen("#EF4444");

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string t = (value as string)?.ToLowerInvariant() ?? "";
        if (t.Contains("пропущ") || t.Contains("missed") || t.Contains("отклон")) return Missed;
        if (t.Contains("исход") || t.Contains("outgoing")) return Outgoing;
        return Incoming;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class FileSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long bytes && bytes > 0)
        {
            if (bytes < 1024) return $"{bytes} Б";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} КБ";
            return $"{bytes / (1024.0 * 1024.0):F1} МБ";
        }
        return "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
