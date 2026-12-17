using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using OllamaRouter.Configuration;
using OllamaRouter.Options;
using OllamaRouter.Security;
using OllamaRouter.Tests.TestHelpers;
using Pmad.LocalApi.Security;

namespace OllamaRouter.Tests.Configuration;

/// <summary>
/// Task #110: the OS-keyring persistence path of <see cref="RouterConfigPersistence"/> —
/// marker + <c>SetPassword</c> when the store is available, <c>v1:</c> fallback when it is
/// not, <c>DeletePassword</c> on clear/removal, the keyring-first write ordering with rollback
/// on failure (a 500 never leaves memory, file AND keyring diverged), and the defensive
/// pass-throughs (non-OpenAI target, already-marker values). All tests run against the
/// in-memory <see cref="FakeCredentialStore"/> — the host OS credential manager is never
/// touched.
/// </summary>
public class RouterConfigPersistenceTests
{
    [Fact]
    public async Task PersistTargets_KeyringAvailable_StoresMarkerAndCallsSetPassword()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = true });

        var result = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("T", "sk-plain-secret"));

        Assert.True(result.Success, result.Error);
        var fileContent = File.ReadAllText(harness.Persistence.ConfigFilePath);
        var targetNode = FirstTargetNode(harness.Persistence);

        // The file holds ONLY the marker — never the plaintext, never a v1: envelope.
        Assert.Equal($"{TargetApiKeyUnwrapPostProcessor.KeyringPrefix}T", targetNode["ApiKey"]!.GetValue<string>());
        Assert.DoesNotContain("sk-plain-secret", fileContent);
        Assert.DoesNotContain(TargetApiKeyUnwrapPostProcessor.WrappedPrefix, fileContent);

        // The exact addressing triple + plaintext was written to the (fake) keyring.
        Assert.Single(harness.Store.SetCalls);
        Assert.Equal(
            (ICredentialStore.PackageId, ICredentialStore.OpenAiService, "T", "sk-plain-secret"),
            harness.Store.SetCalls[0]);
    }

    [Fact]
    public async Task PersistTargets_KeyringUnavailable_FallsBackToV1Envelope()
    {
        var store = new FakeCredentialStore { IsAvailable = false };
        await using var harness = await CreateHarnessAsync(store);

        var result = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("T", "sk-fallback"));

        Assert.True(result.Success, result.Error);
        var stored = FirstTargetNode(harness.Persistence)["ApiKey"]!.GetValue<string>();
        Assert.StartsWith(TargetApiKeyUnwrapPostProcessor.WrappedPrefix, stored);
        Assert.Empty(store.SetCalls); // the store was not even consulted for writes
    }

    [Fact]
    public async Task PersistTargets_KeyCleared_RemovesNodeAndDeletesCredential()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = true });

        var first = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("T", "sk-one"));
        Assert.True(first.Success, first.Error);
        Assert.Single(harness.Store.SetCalls);

        // Second persist with the key cleared (Setup API `apiKey: ""`) → node removed +
        // the credential deleted.
        var second = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("T", null));
        Assert.True(second.Success, second.Error);
        Assert.Null(FirstTargetNode(harness.Persistence)["ApiKey"]);
        Assert.Single(harness.Store.DeleteCalls);
        Assert.Equal(
            (ICredentialStore.PackageId, ICredentialStore.OpenAiService, "T"),
            harness.Store.DeleteCalls[0]);
    }

    [Fact]
    public async Task PersistTargets_TargetRemoved_DeletesCredential()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = true });

        var first = await harness.Persistence.PersistTargetsAsync(
            OpenAiTargets("A", "sk-a").Concat(OpenAiTargets("B", "sk-b")).ToList());
        Assert.True(first.Success, first.Error);
        Assert.Equal(2, harness.Store.SetCalls.Count);

        // Drop B from the list (DELETE /api/router/targets/B rides this path).
        var second = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("A", "sk-a"));
        Assert.True(second.Success, second.Error);
        Assert.Contains(harness.Store.DeleteCalls,
            c => c is (ICredentialStore.PackageId, ICredentialStore.OpenAiService, "B"));
        Assert.DoesNotContain(harness.Store.DeleteCalls,
            c => c is (ICredentialStore.PackageId, ICredentialStore.OpenAiService, "A"));
    }

    [Fact]
    public async Task PersistTargets_SetPasswordThrows_FailsRollsBackKeyringAndLeavesFileUntouched()
    {
        var store = new FakeCredentialStore
        {
            IsAvailable = true,
            SetPasswordFailFor = "sk-b-new"
        };
        // Two targets with EXISTING keyring values: the first set succeeds, the second throws
        // → the whole pass must fail, roll back the executed set (restore the prior value),
        // and leave file + memory untouched.
        store.Seed(ICredentialStore.PackageId, ICredentialStore.OpenAiService, "A", "sk-a-old");
        store.Seed(ICredentialStore.PackageId, ICredentialStore.OpenAiService, "B", "sk-b-old");
        await using var harness = await CreateHarnessAsync(store);
        var inMemoryTargets = new List<OllamaTargetOptions>(harness.Options.CurrentValue.Targets);

        var result = await harness.Persistence.PersistTargetsAsync(
            OpenAiTargets("A", "sk-a-new").Concat(OpenAiTargets("B", "sk-b-new")).ToList());

        Assert.False(result.Success);
        // The file was NOT written (no marker for a secret that never landed in the keyring).
        Assert.False(File.Exists(harness.Persistence.ConfigFilePath));
        // The in-memory options were NOT touched.
        Assert.Equal(inMemoryTargets, harness.Options.CurrentValue.Targets, new OllamaTargetOptionsComparer());
        // The rollback restored the prior value of the EXECUTED set (A); B's failed write left
        // its prior value in place.
        Assert.Contains(("A", "sk-a-new"), harness.Store.SetCalls.Select(c => (c.Username, c.Password)));
        Assert.Contains(("B", "sk-b-new"), harness.Store.SetCalls.Select(c => (c.Username, c.Password)));
        Assert.Contains(("A", "sk-a-old"), harness.Store.SetCalls.Select(c => (c.Username, c.Password)));
        Assert.Equal("sk-a-old", store.GetPassword(ICredentialStore.PackageId, ICredentialStore.OpenAiService, "A"));
        Assert.Equal("sk-b-old", store.GetPassword(ICredentialStore.PackageId, ICredentialStore.OpenAiService, "B"));
        Assert.Empty(store.DeleteCalls);
    }

    [Fact]
    public async Task PersistTargets_SetPasswordThrows_NoPriorValue_DeletesExecutedSetOnRollback()
    {
        var store = new FakeCredentialStore
        {
            IsAvailable = true,
            SetPasswordFailFor = "sk-b-new"
        };
        // No pre-seeded entries: the rollback of the executed set A (no prior value) must
        // DELETE it (not write it), restoring the prior "absent" state.
        await using var harness = await CreateHarnessAsync(store);

        var result = await harness.Persistence.PersistTargetsAsync(
            OpenAiTargets("A", "sk-a-new").Concat(OpenAiTargets("B", "sk-b-new")).ToList());

        Assert.False(result.Success);
        Assert.False(File.Exists(harness.Persistence.ConfigFilePath));
        Assert.Contains(harness.Store.DeleteCalls,
            c => c is (ICredentialStore.PackageId, ICredentialStore.OpenAiService, "A"));
        Assert.Null(store.GetPassword(ICredentialStore.PackageId, ICredentialStore.OpenAiService, "A"));
        Assert.Null(store.GetPassword(ICredentialStore.PackageId, ICredentialStore.OpenAiService, "B"));
    }

    [Fact]
    public async Task PersistTargets_NonOpenAiTargetWithKey_UsesV1FallbackEvenWhenKeyringAvailable()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = true });

        var result = await harness.Persistence.PersistTargetsAsync(
            new List<OllamaTargetOptions>
            {
                new() { Name = "Local", Url = "http://h:8000", Type = TargetType.Ollama, ApiKey = "sk-odd" }
            });

        // Defensive gate (D2): only OpenAI targets ride the keyring path.
        Assert.True(result.Success, result.Error);
        var stored = FirstTargetNode(harness.Persistence)["ApiKey"]!.GetValue<string>();
        Assert.StartsWith(TargetApiKeyUnwrapPostProcessor.WrappedPrefix, stored);
        Assert.Empty(harness.Store.SetCalls);
    }

    [Fact]
    public async Task PersistTargets_InMemoryValueAlreadyMarker_PersistedAsIs_NoSetPassword()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = true });

        // Defensive path: an in-memory snapshot already carries the marker (e.g. copied from
        // the disk state without a bind-time unwrap) — it is persisted AS-IS, never re-stored
        // into the keyring, never double-processed.
        var marker = $"{TargetApiKeyUnwrapPostProcessor.KeyringPrefix}T";
        var result = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("T", marker));

        Assert.True(result.Success, result.Error);
        Assert.Equal(marker, FirstTargetNode(harness.Persistence)["ApiKey"]!.GetValue<string>());
        Assert.Empty(harness.Store.SetCalls);
    }

    [Fact]
    public async Task PersistTargets_KeyringRoundTrip_MarkerUnwrapsViaPostProcessor()
    {
        var store = new FakeCredentialStore { IsAvailable = true };
        await using var harness = await CreateHarnessAsync(store);

        var plaintext = "sk-roundtrip-42";
        var result = await harness.Persistence.PersistTargetsAsync(OpenAiTargets("T", plaintext));
        Assert.True(result.Success, result.Error);

        var stored = FirstTargetNode(harness.Persistence)["ApiKey"]!.GetValue<string>();
        Assert.Equal($"{TargetApiKeyUnwrapPostProcessor.KeyringPrefix}T", stored);

        // End-to-end unit round trip: re-bind the persisted marker through the post-processor
        // with the SAME store → the plaintext is restored in memory.
        var rebind = new OllamaRouterOptions
        {
            Targets =
            [
                new OllamaTargetOptions { Name = "T", Url = "http://h:8000", Type = TargetType.OpenAI, ApiKey = stored }
            ]
        };
        new TargetApiKeyUnwrapPostProcessor(new PlainKeyProtector(), store).PostConfigure(null, rebind);
        Assert.Equal(plaintext, rebind.Targets[0].ApiKey);
    }

    // ------------------------------------------------------------------
    //  Task #143: SshUser / SshPort persistence (PowerWatts pattern: the key is present
    //  when set, REMOVED when null — a cleared field never lingers on disk)
    // ------------------------------------------------------------------

    private static List<OllamaTargetOptions> SshTargets(string name, string? sshUser, int? sshPort) =>
    [
        new()
        {
            Name = name,
            Url = $"http://192.168.1.{10 + name.Length}:11435",
            SshUser = sshUser,
            SshPort = sshPort
        }
    ];

    [Fact]
    public async Task PersistTargets_SshCredentials_WrittenToConfigJson_AndRemovedWhenNull()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore());

        // SET: the keys are written to config.json under the documented PascalCase names.
        var first = await harness.Persistence.PersistTargetsAsync(SshTargets("Gpu", "ops", 2222));
        Assert.True(first.Success, first.Error);
        var node = FirstTargetNode(harness.Persistence);
        Assert.Equal("ops", node["SshUser"]!.GetValue<string>());
        Assert.Equal(2222, node["SshPort"]!.GetValue<int>());

        // CLEARED (null): the keys are removed from disk — a cleared field never lingers.
        var second = await harness.Persistence.PersistTargetsAsync(SshTargets("Gpu", null, null));
        Assert.True(second.Success, second.Error);
        var cleared = FirstTargetNode(harness.Persistence);
        Assert.False(cleared.ContainsKey("SshUser"));
        Assert.False(cleared.ContainsKey("SshPort"));
    }

    [Fact]
    public async Task PersistTargets_UnrelatedMerge_PreservesSshCredentialsOnDisk()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore());

        // Seed: one ssh-probeable target + one bare target.
        var seeded = await harness.Persistence.PersistTargetsAsync(
            SshTargets("Gpu", "ops", 2222)
                .Concat(new List<OllamaTargetOptions>
                {
                    new() { Name = "Bare", Url = "http://192.168.1.20:11435" }
                }).ToList());
        Assert.True(seeded.Success, seeded.Error);

        // An unrelated merge (enabling "Bare") must PRESERVE Gpu's ssh credentials verbatim
        // (ApplyHeterogeneousTargetFields keeps untouched fields from the on-disk node).
        var merge = new List<OllamaTargetOptions>(harness.Options.CurrentValue.Targets);
        merge.Single(t => t.Name == "Bare").Enabled = true;
        var result = await harness.Persistence.PersistTargetsAsync(merge);
        Assert.True(result.Success, result.Error);

        var gpuNode = TargetNode(harness.Persistence, "Gpu");
        Assert.Equal("ops", gpuNode["SshUser"]!.GetValue<string>());
        Assert.Equal(2222, gpuNode["SshPort"]!.GetValue<int>());
        var bareNode = TargetNode(harness.Persistence, "Bare");
        Assert.True(bareNode["Enabled"]!.GetValue<bool>());
        Assert.False(bareNode.ContainsKey("SshUser"));
        Assert.False(bareNode.ContainsKey("SshPort"));
    }

    // ------------------------------------------------------------------
    //  Helpers
    // ------------------------------------------------------------------

    private static JsonObject TargetNode(IRouterConfigPersistence persistence, string name)
    {
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(persistence.ConfigFilePath))!;
        return ((JsonArray)root["OllamaRouter"]!["Targets"]!).OfType<JsonObject>()
            .Single(t => t!["Name"]!.GetValue<string>() == name);
    }

    private static List<OllamaTargetOptions> OpenAiTargets(string name, string? apiKey) =>
    [
        new()
        {
            Name = name,
            Url = $"http://{name}:8000",
            Type = TargetType.OpenAI,
            Provider = "test",
            ApiKey = apiKey
        }
    ];

    private static JsonObject FirstTargetNode(IRouterConfigPersistence persistence)
    {
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(persistence.ConfigFilePath))!;
        return (JsonObject)((JsonArray)root["OllamaRouter"]!["Targets"]!)[0]!;
    }

    private static async Task<Harness> CreateHarnessAsync(FakeCredentialStore store)
    {
        var contentRoot = Path.Combine(Path.GetTempPath(), "task110-keyring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(contentRoot);

        var options = new TestOptionsMonitor<OllamaRouterOptions>(new OllamaRouterOptions());
        var services = new ServiceCollection();
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(h => h.ContentRootPath).Returns(contentRoot);
        environment.SetupGet(h => h.ApplicationName).Returns("OllamaRouter.Tests");
        environment.SetupGet(h => h.EnvironmentName).Returns("Development");
        services.AddSingleton(environment.Object);
        var persistence = new RouterConfigPersistence(
            options,
            services.BuildServiceProvider(),
            logger: null,
            keyProtector: new PlainKeyProtector(),
            credentialStore: store);
        await Task.CompletedTask;
        return new Harness(persistence, options, store, contentRoot);
    }

    // ------------------------------------------------------------------
    //  PersistWalletPolicyAsync (task #200)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PersistWalletPolicy_Upsert_WritesModeledFieldsAndAppliesInMemory()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });

        var result = await harness.Persistence.PersistWalletPolicyAsync("nightcode", new AgentWalletPolicyOptions
        {
            GlobalLimitUsd = 10,
            WindowLimitUsd = 5,
            WindowDays = 7,
            Enforcement = WalletEnforcement.BlockCloud
        });

        Assert.True(result.Success, result.Error);

        // File: only the modeled non-null fields + the enum NAME are written.
        var node = WalletAgentNode(harness.Persistence, "nightcode");
        Assert.NotNull(node);
        Assert.Equal(10, node["GlobalLimitUsd"]!.GetValue<double>());
        Assert.Equal(5, node["WindowLimitUsd"]!.GetValue<double>());
        Assert.Equal(7, node["WindowDays"]!.GetValue<int>());
        Assert.Equal("BlockCloud", node["Enforcement"]!.GetValue<string>());

        // In-memory: reference-swapped dictionary, already normalized (enforcement kept).
        var policy = harness.Options.CurrentValue.Wallets.Agents["nightcode"];
        Assert.Equal(10, policy.GlobalLimitUsd);
        Assert.Equal(WalletEnforcement.BlockCloud, policy.Enforcement);
    }

    [Fact]
    public async Task PersistWalletPolicy_FullReplace_AbsentCapsAreOmittedFromTheFile()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });

        await harness.Persistence.PersistWalletPolicyAsync("nightcode", new AgentWalletPolicyOptions
        {
            GlobalLimitUsd = 10,
            WindowLimitUsd = 5,
            WindowDays = 7
        });

        // A second PUT without caps replaces the policy wholesale (absent = disabled).
        var second = await harness.Persistence.PersistWalletPolicyAsync("nightcode", new AgentWalletPolicyOptions());
        Assert.True(second.Success, second.Error);

        var node = WalletAgentNode(harness.Persistence, "nightcode")!;
        Assert.False(node.ContainsKey("GlobalLimitUsd"));
        Assert.False(node.ContainsKey("WindowLimitUsd"));
        Assert.False(node.ContainsKey("WindowDays"));
        Assert.Equal("Warn", node["Enforcement"]!.GetValue<string>());
        Assert.Null(harness.Options.CurrentValue.Wallets.Agents["nightcode"].GlobalLimitUsd);
    }

    [Fact]
    public async Task PersistWalletPolicy_PreservesSiblingKeysAndOtherAgents()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });

        await harness.Persistence.PersistWalletPolicyAsync("other", new AgentWalletPolicyOptions { GlobalLimitUsd = 1 });

        // A sibling Wallets key + an EstimatedOutputTokens value hand-added on disk must
        // survive every wallet write (key-wise merge).
        Directory.CreateDirectory(Path.GetDirectoryName(harness.Persistence.ConfigFilePath)!);
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(harness.Persistence.ConfigFilePath))!;
        ((JsonObject)root["OllamaRouter"]!["Wallets"]!)["EstimatedOutputTokens"] = 2048;
        File.WriteAllText(harness.Persistence.ConfigFilePath, root.ToJsonString());

        var result = await harness.Persistence.PersistWalletPolicyAsync("mine", new AgentWalletPolicyOptions { GlobalLimitUsd = 2 });
        Assert.True(result.Success, result.Error);

        root = (JsonObject)JsonNode.Parse(File.ReadAllText(harness.Persistence.ConfigFilePath))!;
        var wallets = (JsonObject)root["OllamaRouter"]!["Wallets"]!;
        Assert.Equal(2048, wallets["EstimatedOutputTokens"]!.GetValue<int>());
        Assert.NotNull(((JsonObject)wallets["Agents"]!)["other"]); // every other agent survives
        Assert.NotNull(wallets["Agents"]!["mine"]);
    }

    [Fact]
    public async Task PersistWalletPolicy_NullRemovesTheKey_Idempotently()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });
        await harness.Persistence.PersistWalletPolicyAsync("ghost", new AgentWalletPolicyOptions { GlobalLimitUsd = 3 });

        var remove = await harness.Persistence.PersistWalletPolicyAsync("ghost", null);
        Assert.True(remove.Success, remove.Error);
        Assert.Null(WalletAgentNode(harness.Persistence, "ghost"));
        Assert.False(harness.Options.CurrentValue.Wallets.Agents.ContainsKey("ghost"));

        // A second removal is an idempotent no-op.
        var again = await harness.Persistence.PersistWalletPolicyAsync("ghost", null);
        Assert.True(again.Success, again.Error);
    }

    [Fact]
    public async Task PersistWalletPolicy_WriteFailure_ReturnsFailureWithoutInMemoryChange()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });
        await harness.Persistence.PersistWalletPolicyAsync("kept", new AgentWalletPolicyOptions { GlobalLimitUsd = 1 });

        // SAVE-FAILURE recipe: a DIRECTORY at the config file path breaks the atomic write
        // (File.Move onto an existing directory fails).
        File.Delete(harness.Persistence.ConfigFilePath);
        Directory.CreateDirectory(harness.Persistence.ConfigFilePath);

        var result = await harness.Persistence.PersistWalletPolicyAsync("fresh", new AgentWalletPolicyOptions { GlobalLimitUsd = 9 });

        Assert.False(result.Success);
        // NO in-memory change (file-first ordering).
        Assert.False(harness.Options.CurrentValue.Wallets.Agents.ContainsKey("fresh"));
        Assert.True(harness.Options.CurrentValue.Wallets.Agents.ContainsKey("kept"));
    }

    [Fact]
    public async Task PersistWalletPolicy_CorruptFile_BlocksSaveWithActionableError()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });
        Directory.CreateDirectory(Path.GetDirectoryName(harness.Persistence.ConfigFilePath)!);
        File.WriteAllText(harness.Persistence.ConfigFilePath, "{ this is not json");

        var result = await harness.Persistence.PersistWalletPolicyAsync("nightcode", new AgentWalletPolicyOptions());

        Assert.False(result.Success);
        Assert.Contains("not valid JSON", result.Error);
        Assert.Empty(harness.Options.CurrentValue.Wallets.Agents);
    }

    [Fact]
    public async Task PersistWalletPolicy_BlankAgentKey_IsRejected()
    {
        await using var harness = await CreateHarnessAsync(new FakeCredentialStore { IsAvailable = false });

        var result = await harness.Persistence.PersistWalletPolicyAsync("   ", new AgentWalletPolicyOptions());

        Assert.False(result.Success);
    }

    private static JsonObject? WalletAgentNode(IRouterConfigPersistence persistence, string agentKey)
    {
        if (!File.Exists(persistence.ConfigFilePath))
        {
            return null;
        }

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(persistence.ConfigFilePath))!;
        return (root["OllamaRouter"] as JsonObject)?["Wallets"] is JsonObject wallets
            ? (wallets["Agents"] as JsonObject)?[agentKey] as JsonObject
            : null;
    }

    private sealed class OllamaTargetOptionsComparer : IEqualityComparer<OllamaTargetOptions>
    {
        public bool Equals(OllamaTargetOptions? x, OllamaTargetOptions? y) =>
            x is not null && y is not null &&
            x.Name == y.Name && x.Url == y.Url && x.Type == y.Type &&
            x.ApiKey == y.ApiKey && x.Provider == y.Provider && x.Enabled == y.Enabled;

        public int GetHashCode(OllamaTargetOptions obj) => obj.Name?.GetHashCode() ?? 0;
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(IRouterConfigPersistence persistence, TestOptionsMonitor<OllamaRouterOptions> options, FakeCredentialStore store, string contentRoot)
        {
            Persistence = persistence;
            Options = options;
            Store = store;
            ContentRoot = contentRoot;
        }

        public IRouterConfigPersistence Persistence { get; }

        public TestOptionsMonitor<OllamaRouterOptions> Options { get; }

        public FakeCredentialStore Store { get; }

        public string ContentRoot { get; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Directory.Exists(ContentRoot))
                {
                    Directory.Delete(ContentRoot, recursive: true);
                }
            }
            catch
            {
                // Temp cleanup must never mask the test outcome.
            }
            await Task.CompletedTask;
        }
    }
}
