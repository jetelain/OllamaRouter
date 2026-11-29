using OllamaRouter.Endpoints.RouterApi.Models;

namespace OllamaRouter.Tests.Services.Catalog;

/// <summary>
/// Task #180: unit tests of the shared cloud-name convention
/// <see cref="CloudModelNaming"/> — the single source of truth the server's ollama.com
/// catalog service, the Setup Wizard Step 3 VM shim and (transitively) the OpenAPI surface
/// all depend on. The predicate theories MIRROR the pre-existing
/// <c>SetupWizardViewModelsTests.Step3_IsCloudModelName_RecognizesCloudTagConvention</c>
/// cases so both sides stay in lockstep (the VM test pins the delegation).
/// </summary>
public class CloudModelNamingTests
{
    // The predicate theories mirror the VM theory cases exactly.
    [Theory]
    [InlineData("glm-5.3-flash:cloud", true)]
    [InlineData("glm-4.6:cloud", true)]
    [InlineData("deepseek-v3.1:671b-cloud", true)]
    [InlineData("GLM-5.3-FLASH:CLOUD", true)] // OrdinalIgnoreCase
    [InlineData("llama3:8b", false)]
    [InlineData("qwen2.5:7b-instruct", false)]
    [InlineData("gemma2:2b", false)]
    [InlineData("nomodel", false)]            // no colon at all
    [InlineData("foo:", false)]               // empty tag
    public void IsCloudModelName_RecognizesCloudTagConvention(string name, bool expected)
        => Assert.Equal(expected, CloudModelNaming.IsCloudModelName(name));

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(":", false)]                  // empty name, empty tag
    [InlineData("cloud", false)]              // "cloud" WITHOUT a colon is not a cloud name
    [InlineData(":cloud", true)]                 // faithful to the VM convention (empty name + cloud tag)
    public void IsCloudModelName_NullBlankAndColonEdges(string? name, bool expected)
        => Assert.Equal(expected, CloudModelNaming.IsCloudModelName(name));

    [Theory]
    [InlineData("glm-5.3", "glm-5.3:cloud")]                          // untagged → ":cloud"
    [InlineData("deepseek-v4-pro:0813", "deepseek-v4-pro:0813-cloud")]// tagged → "-cloud"
    [InlineData("foo:", "foo:cloud")]                                 // trailing-colon edge (empty tag)
    [InlineData("glm-5.3-flash:cloud", "glm-5.3-flash:cloud")]        // already cloud — idempotent
    [InlineData("GLM-5.3-FLASH:CLOUD", "GLM-5.3-FLASH:CLOUD")]        // already cloud (case) — unchanged
    [InlineData("glm-5.3-flash:Cloud", "glm-5.3-flash:Cloud")]        // mixed-case cloud tag — unchanged
    [InlineData("  llama3:8b  ", "llama3:8b-cloud")]                  // trimmed first
    [InlineData("mistral:123b-cloud", "mistral:123b-cloud")]          // tag ENDS in -cloud — unchanged
    [InlineData("a:b:c", "a:b:c-cloud")]                              // last ':' wins (namespaced tags)
    public void ToCloudModelName_NormalizesToTheCloudConvention(string raw, string expected)
        => Assert.Equal(expected, CloudModelNaming.ToCloudModelName(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ToCloudModelName_NullOrBlankIsNull(string? raw)
        => Assert.Null(CloudModelNaming.ToCloudModelName(raw));

    [Fact]
    public void ToCloudModelName_EveryResultPassesIsCloudModelName()
    {
        // The contract the service + wizard rely on: normalized output is always a cloud name.
        var normalized = new[]
        {
            CloudModelNaming.ToCloudModelName("glm-5.3"),
            CloudModelNaming.ToCloudModelName("deepseek-v4-pro:0813"),
            CloudModelNaming.ToCloudModelName("foo:"),
            CloudModelNaming.ToCloudModelName("glm-5.3-flash:cloud"),
            CloudModelNaming.ToCloudModelName("GLM-5.3-FLASH:CLOUD"),
        };
        Assert.All(normalized, name =>
        {
            Assert.NotNull(name);
            Assert.True(CloudModelNaming.IsCloudModelName(name), $"'{name}' must pass the predicate");
        });
    }
}
