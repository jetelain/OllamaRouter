using OllamaRouter.App.ViewModels;
using OllamaRouter.Endpoints.RouterApi.Config;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 4 regression tests for Settings form serialization and numeric validators
/// (bugs A8 and A21).
/// </summary>
public sealed class Stream4SettingsAndValidatorRegressionTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A8_SettingsCloudForm_Build_BlankFieldsEmitEmptyStringToClear(string blank)
    {
        var form = new SettingsCloudForm();
        form.Populate(new RouterCloudConfigDto(
            Enabled: true,
            DefaultModel: "glm-5:cloud",
            PreferredRelayTarget: "Remote",
            OverflowConfigured: true));

        form.DefaultModel = blank;
        form.PreferredRelayTarget = blank;

        var request = form.Build();

        // Wire semantics: "" clears the persisted field; null means "no change".
        Assert.Equal(string.Empty, request.DefaultModel);
        Assert.Equal(string.Empty, request.PreferredRelayTarget);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void A21_SettingsPricingForm_Build_RejectsNonFinitePromptRate(string raw)
    {
        var form = new SettingsPricingForm
        {
            PromptPricePerMillion = raw,
        };

        var (_, error) = form.Build();

        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void A21_SettingsPricingForm_Build_RejectsNonFiniteElectricityRate(string raw)
    {
        var form = new SettingsPricingForm
        {
            ElectricityPricePerKwh = raw,
        };

        var (_, error) = form.Build();

        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void A21_TargetFieldValidator_ValidatePowerWatts_RejectsNonFiniteValues(string raw)
    {
        var valid = TargetFieldValidator.ValidatePowerWatts(raw, out var error);

        Assert.False(valid);
        Assert.NotNull(error);
    }
}
