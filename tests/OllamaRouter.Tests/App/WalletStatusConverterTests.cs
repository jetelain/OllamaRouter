using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using OllamaRouter.App.Converters;

namespace OllamaRouter.Tests.App;

/// <summary>
/// <see cref="WalletStatusToBrushConverter"/> + <see cref="WalletStatusTextConverter"/> unit
/// tests (task #204): the four wallet wire statuses pin the exact NightCodeForge semantic
/// brushes (OK green #10B981, WARN amber #F59E0B, BLOCKED crimson #EF4444, Unlimited gray
/// #6B7280) and their display labels; unknown/null input degrades to gray / "-".
/// Plain unit tests — no Avalonia session.
/// </summary>
public sealed class WalletStatusConverterTests
{
    private static readonly WalletStatusToBrushConverter BrushConverter = WalletStatusToBrushConverter.Instance;
    private static readonly WalletStatusTextConverter TextConverter = WalletStatusTextConverter.Instance;

    [Theory]
    [InlineData("ok", "#10B981", "OK")]
    [InlineData("warn", "#F59E0B", "WARN")]
    [InlineData("blocked", "#EF4444", "BLOCKED")]
    [InlineData("unlimited", "#6B7280", "Unlimited")]
    public void Convert_MapsEveryWalletStatusToItsSemanticBrushAndLabel(string status, string expectedHex, string expectedLabel)
    {
        var brush = AssertBrush(BrushConverter.Convert(status, typeof(IBrush), null, CultureInfo.InvariantCulture), expectedHex);
        Assert.True(brush is ImmutableSolidColorBrush,
            "shared static converter brushes must be ImmutableSolidColorBrush (mutable shared brushes corrupt parallel headless sessions)");
        Assert.Equal(expectedLabel, TextConverter.Convert(status, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(null, "-")]
    [InlineData("", "-")]
    [InlineData(42, "-")]
    [InlineData("not-a-status", "not-a-status")] // unknown wire values surface verbatim
    public void Convert_NonKnownStatus_FallsBackToGrayBrushAndDashOrVerbatim(object? value, string expectedLabel)
    {
        AssertBrush(BrushConverter.Convert(value, typeof(IBrush), null, CultureInfo.InvariantCulture), "#6B7280");
        Assert.Equal(expectedLabel, TextConverter.Convert(value, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ConvertBack_ThrowsNotSupportedException()
    {
        Assert.Throws<NotSupportedException>(() =>
            BrushConverter.ConvertBack(null, typeof(IBrush), null, CultureInfo.InvariantCulture));
        Assert.Throws<NotSupportedException>(() =>
            TextConverter.ConvertBack(null, typeof(string), null, CultureInfo.InvariantCulture));
    }

    private static ISolidColorBrush AssertBrush(object? value, string expectedHex)
    {
        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(value);
        Assert.Equal(Color.Parse(expectedHex), brush.Color);
        return brush;
    }
}
