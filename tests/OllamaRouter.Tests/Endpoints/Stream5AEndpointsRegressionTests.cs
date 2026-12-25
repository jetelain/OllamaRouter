using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OllamaRouter.Configuration;
using OllamaRouter.Endpoints;
using OllamaRouter.Extensions;
using OllamaRouter.Options;
using OllamaRouter.Serialization;
using OllamaRouter.Services.Catalog;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;
using OllamaRouter.Tests.TestHelpers;

namespace OllamaRouter.Tests.Endpoints;

public sealed class Stream5AEndpointsRegressionTests
{
    // C9: Posting non-boolean values ("true", null, 1) to POST /targets currently throws
    // InvalidOperationException in TargetsUpdateRequest.AsFlags() (HTTP 500) instead of
    // returning 400 Bad Request.
    [Theory]
    [InlineData("""{"Local": "true"}""")]
    [InlineData("""{"Local": null}""")]
    [InlineData("""{"Local": 1}""")]
    public async Task Stream5A_C9_PostTargets_NonBooleanValue_ReturnsBadRequest(string jsonBody)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(opt =>
        {
            opt.SerializerOptions.TypeInfoResolverChain.Insert(0, OllamaRouterJsonSerializerContext.Default);
        });

        var targetAvailability = new Mock<ITargetAvailabilityService>();
        builder.Services.AddSingleton(new Mock<IActivityMonitorService>().Object);
        builder.Services.AddSingleton(new Mock<IActivityStatisticsService>().Object);
        builder.Services.AddSingleton(targetAvailability.Object);
        builder.Services.AddSingleton(new Mock<IOllamaModelCatalogClient>().Object);
        builder.Services.AddSingleton(new Mock<IModelCatalogCacheService>().Object);
        builder.Services.AddSingleton<IOptionsMonitor<OllamaRouterOptions>>(
            new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions
            {
                Targets = [new OllamaTargetOptions { Name = "Local", Url = "http://127.0.0.1:11435" }]
            }));

        var app = builder.Build();
        app.MapOllamaMonitorEndpoints();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/targets", content);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            targetAvailability.Verify(t => t.Update(It.IsAny<IReadOnlyDictionary<string, bool>>()), Times.Never);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // C10: Updating an existing OpenAI target (with a stored ApiKey) to type "ollama" with
    // apiKey omitted (null) currently retains the old ApiKey on the Ollama target instead of
    // clearing it to null.
    [Fact]
    public async Task Stream5A_C10_PutTarget_OpenAiToOllamaWithApiKeyOmitted_ClearsApiKey()
    {
        var contentRoot = Path.Combine(Path.GetTempPath(), $"ollamarouter-stream5a-c10-{Guid.NewGuid():N}");
        Directory.CreateDirectory(contentRoot);

        var options = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions
                {
                    Name = "OpenRouter",
                    Url = "https://openrouter.ai/api/v1",
                    Type = TargetType.OpenAI,
                    ApiKey = "sk-old",
                    Provider = "openrouter",
                    MaxParallel = 2
                }
            ]
        };

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = contentRoot
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(opt =>
        {
            opt.SerializerOptions.TypeInfoResolverChain.Insert(0, OllamaRouterJsonSerializerContext.Default);
        });

        var optionsMonitor = new TestOptionsMonitor<OllamaRouterOptions>(options);
        builder.Services.AddSingleton<IOptionsMonitor<OllamaRouterOptions>>(optionsMonitor);
        builder.Services.AddSingleton<IRouterConfigPersistence>(sp => new RouterConfigPersistence(
            sp.GetRequiredService<IOptionsMonitor<OllamaRouterOptions>>(),
            sp,
            null));

        var app = builder.Build();
        app.MapOllamaRouterApiEndpoints();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var request = new HttpRequestMessage(HttpMethod.Put, "/api/router/targets/OpenRouter")
            {
                Content = new StringContent("""{"type":"ollama"}""", Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            var targetDto = body["target"]!.AsObject();
            Assert.Equal("ollama", targetDto["type"]!.GetValue<string>());
            Assert.False(targetDto["apiKeyConfigured"]!.GetValue<bool>());

            var live = optionsMonitor.CurrentValue.Targets.Single(t => t.Name == "OpenRouter");
            Assert.Equal(TargetType.Ollama, live.Type);
            Assert.Null(live.ApiKey);

            var configPath = Path.Combine(contentRoot, "config", "config.json");
            var persisted = JsonNode.Parse(File.ReadAllText(configPath))!["OllamaRouter"]!["Targets"]![0]!.AsObject();
            Assert.False(persisted.ContainsKey("ApiKey"), $"Persisted config must not retain ApiKey: {persisted}");
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            try
            {
                if (Directory.Exists(contentRoot))
                {
                    Directory.Delete(contentRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
