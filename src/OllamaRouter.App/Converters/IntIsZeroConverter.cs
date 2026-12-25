using System.Globalization;
using Avalonia.Data.Converters;

namespace OllamaRouter.App.Converters;

/// <summary>
/// Returns <c>true</c> when an integer count is <c>0</c> (used for empty-state visibility
/// bound to collection <c>Count</c>).
/// </summary>
public sealed class IntIsZeroConverter : IValueConverter
{
    /// <summary>The shared instance (XAML <c>{x:Static}</c>).</summary>
    public static readonly IntIsZeroConverter Instance = new();

    private IntIsZeroConverter()
    {
    }

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count && count == 0;

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
