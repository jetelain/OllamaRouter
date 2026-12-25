using System.Globalization;
using Avalonia.Data.Converters;

namespace OllamaRouter.App.Converters;

/// <summary>
/// Maps a resident-process <c>Stale</c> boolean flag to a clean status label:
/// <c>false</c> → <c>"Fresh"</c>, <c>true</c> → <c>"Stale"</c>.
/// </summary>
public sealed class StaleToStatusTextConverter : IValueConverter
{
    /// <summary>The shared instance (XAML <c>{x:Static}</c>).</summary>
    public static readonly StaleToStatusTextConverter Instance = new();

    private StaleToStatusTextConverter()
    {
    }

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            true => "Stale",
            false => "Fresh",
            _ => "-",
        };

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
