using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaRouter.Options;
using OllamaRouter.Security;
using OllamaRouter.Tests.TestHelpers;
using Pmad.LocalApi.Security;

namespace OllamaRouter.Tests.Security;

/// <summary>
/// Task #208 — startup-readiness tests for <see cref="DefaultKeyRotationHostedService"/>:
/// <see cref="DefaultKeyRotationHostedService.StartAsync"/> must AWAIT the initial key check so
/// <c>default-key.dat</c> exists and validates the moment StartAsync returns (no background-task
/// race — the web host only accepts requests after StartAsync completes), including the
/// staleness rotation of a stale seeded key. No real sleeps: the awaited startup tick is bounded
/// disk I/O; the periodic loop parks on a 5-minute delay and is cancelled by StopAsync.
/// </summary>
public sealed class DefaultKeyRotationHostedServiceTests : IAsyncLifetime
{
    private string _contentRoot = null!;

    public async Task InitializeAsync()
    {
        _contentRoot = Path.Combine(Path.GetTempPath(), $"ollamarouter-rotation-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_contentRoot);
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_contentRoot))
            {
                Directory.Delete(_contentRoot, recursive: true);
            }
        }
        catch
        {
            // Temp cleanup must never mask the test outcome.
        }

        await Task.CompletedTask;
    }

    private string DefaultKeyPath => Path.Combine(_contentRoot, "config", "default-key.dat");

    private ApiKeyStore CreateStore(IKeyProtector? protector = null)
        => new(Path.Combine(_contentRoot, "config"), protector ?? new PlainKeyProtector(), logger: null);

    /// <summary>Seeds a (protected) default key envelope with an explicit generatedAt (same shape as ApiKeyStoreTests.SeedDefaultKey).</summary>
    private static void SeedDefaultKey(string path, IKeyProtector protector, string key, DateTimeOffset generatedAt)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var envelope = new JsonObject
        {
            ["key"] = key,
            ["generatedAt"] = generatedAt.ToString("O")
        };
        File.WriteAllBytes(path, protector.Protect(System.Text.Encoding.UTF8.GetBytes(envelope.ToJsonString())));
    }

    /// <summary>
    /// T10 (AC 3): on a clean directory, <c>default-key.dat</c> exists and validates IMMEDIATELY
    /// after <c>StartAsync</c> returns — no background-task wait (the startup tick is awaited).
    /// </summary>
    [Fact]
    public async Task RotationHostedService_StartAsync_CreatesDefaultKey_BeforeReturning()
    {
        Assert.False(File.Exists(DefaultKeyPath), "sanity: the key file must not exist yet");

        var store = CreateStore();
        var service = new DefaultKeyRotationHostedService(
            store,
            new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions()),
            NullLogger<DefaultKeyRotationHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            // No wait, no polling: the awaited startup tick already created the key.
            Assert.True(File.Exists(DefaultKeyPath), "default-key.dat must exist the moment StartAsync returns");
            var key = store.GetDefaultKey();
            Assert.False(string.IsNullOrWhiteSpace(key));
            Assert.True(store.ValidateKey(key), "the freshly created default key must validate immediately");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    /// <summary>
    /// T11 (AC 3): a stale seeded key (25 h old at the 24 h default interval) is rotated WITHIN
    /// the same <c>StartAsync</c> await — the old key is dead and the new key validates when
    /// StartAsync returns.
    /// </summary>
    [Fact]
    public async Task RotationHostedService_StartAsync_RotatesStaleKey()
    {
        var protector = new PlainKeyProtector();
        var staleKey = ApiKeyCrypto.GenerateKey();
        SeedDefaultKey(DefaultKeyPath, protector, staleKey, DateTimeOffset.UtcNow.AddHours(-25)); // > 24 h default

        var store = CreateStore(protector);
        var service = new DefaultKeyRotationHostedService(
            store,
            new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions()), // 24 h default interval
            NullLogger<DefaultKeyRotationHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var newKey = store.GetDefaultKey();
            Assert.NotEqual(staleKey, newKey);
            Assert.True(store.ValidateKey(newKey), "the rotated key must validate");
            Assert.False(store.ValidateKey(staleKey), "the stale key must be dead immediately (no grace period)");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }
}
