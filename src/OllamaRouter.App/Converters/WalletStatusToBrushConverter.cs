using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace OllamaRouter.App.Converters;

/// <summary>
/// Maps a Virtual Wallet wire status string (task #204/#200: <c>ok</c> / <c>warn</c> /
/// <c>blocked</c> / <c>unlimited</c>) to the status-badge brush: success green for OK, amber
/// for WARN, crimson for BLOCKED and gray for Unlimited (the NightCodeForge semantic token
/// values — same palette as <see cref="DaemonStatusToBrushConverter"/>). Unknown / null
/// values degrade to gray (nothing is alarming).
/// </summary>
public sealed class WalletStatusToBrushConverter : IValueConverter
{
    public static readonly WalletStatusToBrushConverter Instance = new();

    // NightCodeForge semantic tokens (values per Themes/NightCodeForgeTheme.axaml):
    // Success #10B981 · Warning #F59E0B · Danger (crimson) #EF4444 · neutral gray #6B7280.
    private static readonly IBrush GreenBrush = new ImmutableSolidColorBrush(Color.Parse("#10B981"));
    private static readonly IBrush AmberBrush = new ImmutableSolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush CrimsonBrush = new ImmutableSolidColorBrush(Color.Parse("#EF4444"));
    private static readonly IBrush GrayBrush = new ImmutableSolidColorBrush(Color.Parse("#6B7280"));

    private WalletStatusToBrushConverter()
    {
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string status ? status switch
        {
            "ok" => GreenBrush,
            "warn" => AmberBrush,
            "blocked" => CrimsonBrush,
            _ => GrayBrush, // unlimited / unknown
        } : GrayBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
