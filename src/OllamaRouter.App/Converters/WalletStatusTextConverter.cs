using System.Globalization;
using Avalonia.Data.Converters;

namespace OllamaRouter.App.Converters;

/// <summary>
/// Maps a Virtual Wallet wire status string (task #204/#200: <c>ok</c> / <c>warn</c> /
/// <c>blocked</c> / <c>unlimited</c>) to its display label (<c>OK</c> / <c>WARN</c> /
/// <c>BLOCKED</c> / <c>Unlimited</c>). Unknown / null values render as the raw value (or
/// <c>-</c> when null/empty) — the label never throws.
/// </summary>
public sealed class WalletStatusTextConverter : IValueConverter
{
    public static readonly WalletStatusTextConverter Instance = new();

    private WalletStatusTextConverter()
    {
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string status && status.Length > 0 ? status switch
        {
            "ok" => "OK",
            "warn" => "WARN",
            "blocked" => "BLOCKED",
            "unlimited" => "Unlimited",
            _ => status,
        } : "-";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
