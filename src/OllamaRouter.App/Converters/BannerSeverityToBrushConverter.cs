using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace OllamaRouter.App.Converters;

/// <summary>
/// Three-state status banner severity for NightCodeForge wizard steps.
/// </summary>
public enum BannerSeverity
{
    Info = 0,
    Success = 1,
    Error = 2,
}

/// <summary>
/// Maps a <see cref="BannerSeverity"/> (or legacy <see cref="bool"/> error flag) to semantic
/// NightCodeForge banner brushes for background, border, and foreground.
/// </summary>
public sealed class BannerSeverityToBrushConverter : IValueConverter
{
    /// <summary>Background brush converter (15% translucent semantic fill).</summary>
    public static readonly BannerSeverityToBrushConverter Background = new(
        info: new ImmutableSolidColorBrush(Color.Parse("#266366F1")),
        success: new ImmutableSolidColorBrush(Color.Parse("#2610B981")),
        error: new ImmutableSolidColorBrush(Color.Parse("#26EF4444")));

    /// <summary>Border brush converter (solid semantic accent).</summary>
    public static readonly BannerSeverityToBrushConverter Border = new(
        info: new ImmutableSolidColorBrush(Color.Parse("#6366F1")),
        success: new ImmutableSolidColorBrush(Color.Parse("#10B981")),
        error: new ImmutableSolidColorBrush(Color.Parse("#EF4444")));

    /// <summary>Foreground text brush converter (accessible light accent text).</summary>
    public static readonly BannerSeverityToBrushConverter Foreground = new(
        info: new ImmutableSolidColorBrush(Color.Parse("#A5B4FC")),
        success: new ImmutableSolidColorBrush(Color.Parse("#10B981")),
        error: new ImmutableSolidColorBrush(Color.Parse("#F87171")));

    private readonly IBrush _info;
    private readonly IBrush _success;
    private readonly IBrush _error;

    private BannerSeverityToBrushConverter(IBrush info, IBrush success, IBrush error)
    {
        _info = info;
        _success = success;
        _error = error;
    }

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        BannerSeverity.Info => _info,
        BannerSeverity.Success => _success,
        BannerSeverity.Error => _error,
        true => _error,
        false => _success,
        _ => _info,
    };

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
