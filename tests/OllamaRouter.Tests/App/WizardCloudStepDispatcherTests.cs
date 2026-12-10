using OllamaRouter.App.ViewModels.Wizard;
using OllamaRouter.Endpoints.RouterApi.ApiKeys;
using OllamaRouter.Endpoints.RouterApi.Config;
using OllamaRouter.Endpoints.RouterApi.Models;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Task #210 D7 (AC6) — the Step 3 refresh under an ACTIVE headless Avalonia dispatcher:
/// the <c>_applyingRemoteState</c> guard now covers the UI-bound <c>SelectedCloudModel</c>
/// re-seed inside the <see cref="AppUiThread.RunOnUiAsync"/>-marshaled action, so a refresh
/// dispatched through the UI thread still seeds the selection correctly (no deadlock — the
/// dispatch is awaited) and never triggers a spurious <c>PUT /api/router/config</c>.
/// Headless session (the <see cref="PreloadDialogLayoutTests"/> fixture pattern), exclusive
/// "Avalonia" xunit collection.
/// </summary>
[Collection("Avalonia")]
public sealed class WizardCloudStepDispatcherTests :
    IClassFixture<PreloadDialogLayoutTests.HeadlessSessionFixture>
{
    private readonly PreloadDialogLayoutTests.HeadlessSessionFixture _fixture;

    public WizardCloudStepDispatcherTests(PreloadDialogLayoutTests.HeadlessSessionFixture fixture) =>
        _fixture = fixture;

    [Fact]
    public async Task Step210_Refresh_UnderHeadlessDispatcher_StillSeedsSelection_NoPut()
    {
        var fake = new FakeRouterApiClient
        {
            ConfigResponse = new RouterConfigResponse(
                [],
                new RouterCloudConfigDto(true, "glm-5.3-flash:cloud", "Local", false),
                new RouterDynamicContextConfigDto(true, true, 10, 300),
                new RouterRecordingConfigDto(false, null),
                new RouterResilienceConfigDto(3, 4000),
                new RouterPricingConfigDto(null, null, null, "$", null, null, null),
                new ApiSecurityConfigDto(false, 24)),
            CloudModelsResponse = new RouterCloudModelsResponse(["glm-5.3-flash:cloud"], "live"),
        };
        var vm = new WizardCloudStepViewModel(() => fake);

        // Runs the refresh through the UI dispatcher (Application.Current active) — exercises
        // the RunOnUiAsync dispatch path without deadlocking (the dispatch is awaited).
        await _fixture.DispatchAsync(() => vm.RefreshAsync());

        Assert.Equal("glm-5.3-flash:cloud", vm.SelectedCloudModel);
        Assert.Empty(fake.UpdateConfigCalls);
        await vm.DisposeAsync();
    }
}
