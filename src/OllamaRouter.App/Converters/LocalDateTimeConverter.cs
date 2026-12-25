using System.Globalization;
using Avalonia.Data.Converters;

namespace OllamaRouter.App.Converters;

/// <summary>
/// Converts a <see cref="DateTimeOffset"/> (or nullable) to local time formatted with the
/// converter parameter (default <c>"yyyy-MM-dd HH:mm"</c>). Returns <c>null</c> for
/// <c>null</c> input so <c>TargetNullValue</c> bindings render cleanly.
/// </summary>
public sealed class LocalDateTimeConverter : IValueConverter
{
    /// <summary>The shared instance (XAML <c>{x:Static}</c>).</summary>
    public static readonly LocalDateTimeConverter Instance = new();

    private LocalDateTimeConverter()
    {
    }

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var format = parameter as string;
        if (string.IsNullOrEmpty(format))
        {
            format = "yyyy-MM-dd HH:mm";
        }

        return value switch
        {
            DateTimeOffset dto => dto.ToLocalTime().ToString(format, CultureInfo.InvariantCulture),
            null => null,
            _ => value.ToString(),
        };
    }

    /// <inheritdoc />
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
