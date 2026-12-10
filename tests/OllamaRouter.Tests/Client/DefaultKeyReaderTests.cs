using System.Runtime.Versioning;
using System.Security.Cryptography;
using OllamaRouter.Client;
using OllamaRouter.Security;
using Pmad.LocalApi.Security;

namespace OllamaRouter.Tests.Client;

/// <summary>
/// Unit tests for the local default-key reader (task #98): envelope unwrapping through
/// <see cref="IKeyProtector"/>, the fails-safe null contract (missing file / corrupt blob /
/// malformed envelope / failing protector — NEVER throws) and the resolution precedence
/// (explicit config directory → OLLAMAROUTER_HOME → platform default). Real DPAPI is never
/// touched in CI (a fake protector / PlainKeyProtector is injected; the one DPAPI round-trip
/// is Windows-only and skipped elsewhere).
/// </summary>
public sealed class DefaultKeyReaderTests : IDisposable
{
    private static readonly DateTimeOffset GeneratedAt = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempRoot;

    public DefaultKeyReaderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ollamarouter-client-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp-dir cleanup.
        }
    }

    /// <summary>Writes the exact <c>ApiKeyStore.PersistDefaultKey</c> envelope, wrapped by <paramref name="protector"/>.</summary>
    private static void WriteEnvelope(string configDirectory, string key, IKeyProtector protector)
    {
        Directory.CreateDirectory(configDirectory);
        var path = Path.Combine(configDirectory, "default-key.dat");
        var envelope = $"{{\"key\":\"{key}\",\"generatedAt\":\"{GeneratedAt:O}\"}}";
        File.WriteAllBytes(path, protector.Protect(System.Text.Encoding.UTF8.GetBytes(envelope)));
    }

    private static string MakeKey(string label) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(label)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void ValidEnvelope_PlainProtector_ReturnsExactRawKey()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        var key = MakeKey("default-key-1");
        WriteEnvelope(configDir, key, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, new PlainKeyProtector());

        Assert.Equal(key, reader.ReadDefaultKey());
    }

    [Fact]
    public void ValidEnvelope_MarkerProtector_UnwrapsAndReturnsExactKey()
    {
        var protector = new MarkerProtector();
        var configDir = Path.Combine(_tempRoot, "config");
        var key = MakeKey("default-key-2");
        WriteEnvelope(configDir, key, protector);

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, protector);

        Assert.Equal(key, reader.ReadDefaultKey());
    }

    [Fact]
    public void MissingFile_ReturnsNull()
    {
        // Task #208 (hermetic seam): an empty temp base directory keeps the real
        // <testbin>/config/default-key.dat pollution from HandleLeakTests out of the candidate list.
        var emptyBase = Path.Combine(_tempRoot, "missing-file-basedir");
        var reader = OllamaRouterDefaultKeyReader.Create(
            Path.Combine(_tempRoot, "does-not-exist"), new PlainKeyProtector(), _ => null, emptyBase);

        Assert.Null(reader.ReadDefaultKey());
    }

    [Fact]
    public void CorruptBlob_NonJson_ReturnsNull()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllBytes(Path.Combine(configDir, "default-key.dat"), new byte[] { 0x00, 0x01, 0x02, 0xFF });

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, new PlainKeyProtector());

        Assert.Null(reader.ReadDefaultKey());
    }

    [Fact]
    public void EnvelopeMissingKeyProperty_ReturnsNull()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "default-key.dat"),
            $"{{\"generatedAt\":\"{GeneratedAt:O}\"}}");

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, new PlainKeyProtector());

        Assert.Null(reader.ReadDefaultKey());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EnvelopeWithEmptyKey_ReturnsNull(string key)
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "default-key.dat"),
            $"{{\"key\":\"{key}\",\"generatedAt\":\"{GeneratedAt:O}\"}}");

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, new PlainKeyProtector());

        Assert.Null(reader.ReadDefaultKey());
    }

    [Fact]
    public void ProtectorThrowing_ReturnsNull()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllBytes(Path.Combine(configDir, "default-key.dat"), new byte[] { 1, 2, 3 });

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, new ThrowingProtector());

        Assert.Null(reader.ReadDefaultKey());
    }

    [Fact]
    public void KeyFileWrittenByOtherCandidate_ExplicitConfigDirectoryWins()
    {
        var explicitDir = Path.Combine(_tempRoot, "explicit");
        var homeDir = Path.Combine(_tempRoot, "home");
        var explicitKey = MakeKey("explicit-key");
        var homeKey = MakeKey("home-key");
        WriteEnvelope(explicitDir, explicitKey, new PlainKeyProtector());
        Directory.CreateDirectory(Path.Combine(homeDir, "config"));
        WriteEnvelope(homeDir, homeKey, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(explicitDir, new PlainKeyProtector(),
            name => name == "OLLAMAROUTER_HOME" ? homeDir : null);

        Assert.Equal(explicitKey, reader.ReadDefaultKey());
        Assert.Equal(Path.Combine(explicitDir, "default-key.dat"), reader.KeyFilePath);
    }

    [Fact]
    public void KeyFileInHome_EnvVarBeatsPlatformDefault()
    {
        var homeDir = Path.Combine(_tempRoot, "home");
        var homeKey = MakeKey("home-key");
        WriteEnvelope(Path.Combine(homeDir, "config"), homeKey, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(null, new PlainKeyProtector(),
            name => name == "OLLAMAROUTER_HOME" ? homeDir : null);

        Assert.Equal(homeKey, reader.ReadDefaultKey());
        Assert.Equal(Path.Combine(homeDir, "config", "default-key.dat"), reader.KeyFilePath);
    }

    [Fact]
    public void NoCandidatesExist_KeyFilePathIsFirstInPriorityOrder()
    {
        // Task #208 (hermetic seam): a temp base directory replaces AppContext.BaseDirectory so
        // the leftover <testbin>/config/default-key.dat (OllamaRouterDaemonLauncherHandleLeakTests
        // creates it intentionally) can never flip this test.
        var baseDir = Path.Combine(_tempRoot, "empty-basedir");
        Directory.CreateDirectory(baseDir);
        var missingPlatformKey = Path.Combine(_tempRoot, "empty-platform", "config", "default-key.dat");

        var reader = OllamaRouterDefaultKeyReader.Create(
            null,
            new PlainKeyProtector(),
            _ => null,
            baseDir,
            () => missingPlatformKey);

        // No explicit dir, no env var → the portable base-dir candidate is first.
        Assert.Equal(Path.Combine(baseDir, "config", "default-key.dat"), reader.KeyFilePath);
        Assert.Null(reader.ReadDefaultKey());
    }

    [Fact]
    public void PlatformDefault_Unix_HomeDotOllamarouterConfig()
    {
        var homeDir = Path.Combine(_tempRoot, "platform-home");
        var key = MakeKey("platform-key");
        WriteEnvelope(Path.Combine(homeDir, ".ollamarouter", "config"), key, new PlainKeyProtector());

        // The platform default derives from the user profile (HOME on Unix). Point it at the
        // temp dir for the duration of the assertion and restore it afterwards. Task #208:
        // the base-directory seam is an EMPTY temp dir so the platform candidate wins without
        // any <testbin> pollution interference.
        var baseDir = Path.Combine(_tempRoot, "empty-basedir-platform");
        Directory.CreateDirectory(baseDir);
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // The Unix layout assertion only applies off-Windows; on Windows the reader
                // resolves %LOCALAPPDATA%\OllamaRouter\config (not unit-testable safely).
                return;
            }

            Environment.SetEnvironmentVariable("HOME", homeDir);
            var reader = OllamaRouterDefaultKeyReader.Create(null, new PlainKeyProtector(), _ => null, baseDir);
            Assert.Equal(key, reader.ReadDefaultKey());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    // ------------------------------------------------------------------
    //  Task #208 — portable (side-by-side) base-directory discovery
    // ------------------------------------------------------------------

    /// <summary>T6 (AC 2): a portable install's <c>&lt;baseDir&gt;/config/default-key.dat</c> is
    /// discovered when no explicit dir or <c>$OLLAMAROUTER_HOME</c> is set.</summary>
    [Fact]
    public void PortableBaseDirectory_KeyDiscovered()
    {
        var baseDir = Path.Combine(_tempRoot, "portable");
        var key = MakeKey("portable-key");
        WriteEnvelope(Path.Combine(baseDir, "config"), key, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(null, new PlainKeyProtector(), _ => null, baseDir);

        Assert.Equal(key, reader.ReadDefaultKey());
        Assert.Equal(Path.Combine(baseDir, "config", "default-key.dat"), reader.KeyFilePath);
    }

    /// <summary>T7 (precedence pin): <c>$OLLAMAROUTER_HOME</c> beats the base-directory key.</summary>
    [Fact]
    public void EnvHomeBeatsBaseDirectory()
    {
        var homeDir = Path.Combine(_tempRoot, "home");
        var baseDir = Path.Combine(_tempRoot, "portable");
        var homeKey = MakeKey("home-key");
        var baseKey = MakeKey("base-key");
        WriteEnvelope(Path.Combine(homeDir, "config"), homeKey, new PlainKeyProtector());
        WriteEnvelope(Path.Combine(baseDir, "config"), baseKey, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(null, new PlainKeyProtector(),
            name => name == "OLLAMAROUTER_HOME" ? homeDir : null, baseDir);

        Assert.Equal(homeKey, reader.ReadDefaultKey());
        Assert.Equal(Path.Combine(homeDir, "config", "default-key.dat"), reader.KeyFilePath);
    }

    /// <summary>T8 (precedence pin): the base-directory key beats a stale platform-default key
    /// (the mixed-install scenario that <c>CreateForApp</c>'s trailing additionalCandidates
    /// would get wrong).</summary>
    [Fact]
    public void BaseDirectoryBeatsPlatformDefault_Unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The Unix profile layout only applies off-Windows (mirrors the test above).
        }

        var homeDir = Path.Combine(_tempRoot, "platform-home");
        var baseDir = Path.Combine(_tempRoot, "portable");
        var platformKey = MakeKey("platform-key");
        var baseKey = MakeKey("base-key");
        WriteEnvelope(Path.Combine(homeDir, ".ollamarouter", "config"), platformKey, new PlainKeyProtector());
        WriteEnvelope(Path.Combine(baseDir, "config"), baseKey, new PlainKeyProtector());

        var originalHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", homeDir);
            var reader = OllamaRouterDefaultKeyReader.Create(null, new PlainKeyProtector(), _ => null, baseDir);
            Assert.Equal(baseKey, reader.ReadDefaultKey());
            Assert.Equal(Path.Combine(baseDir, "config", "default-key.dat"), reader.KeyFilePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    /// <summary>T9 (precedence pin): an explicit config directory still wins over the
    /// base-directory key (guards the migrated explicit-directory contract).</summary>
    [Fact]
    public void ExplicitConfigDirectory_StillWins_OverBaseDirectory()
    {
        var explicitDir = Path.Combine(_tempRoot, "explicit");
        var baseDir = Path.Combine(_tempRoot, "portable");
        var explicitKey = MakeKey("explicit-key");
        var baseKey = MakeKey("base-key");
        WriteEnvelope(explicitDir, explicitKey, new PlainKeyProtector());
        WriteEnvelope(Path.Combine(baseDir, "config"), baseKey, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(explicitDir, new PlainKeyProtector(), _ => null, baseDir);

        Assert.Equal(explicitKey, reader.ReadDefaultKey());
        Assert.Equal(Path.Combine(explicitDir, "default-key.dat"), reader.KeyFilePath);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task PlatformDefault_Windows_DpapiRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Skipped off-Windows (DPAPI is Windows-only).
        }

        var configDir = Path.Combine(Path.GetTempPath(), "ollamarouter-client-tests",
            "dpapi-" + Guid.NewGuid().ToString("N"));
        var key = MakeKey("dpapi-key");
        var protector = new DpapiKeyProtector();
        WriteEnvelope(configDir, key, protector);
        try
        {
            var reader = OllamaRouterDefaultKeyReader.Create(configDir, protector);
            Assert.Equal(key, await Task.Run(reader.ReadDefaultKey));
        }
        finally
        {
            Directory.Delete(configDir, recursive: true);
        }
    }

    [Fact]
    public void RepeatedReads_ReReadFromDisk_NoCaching()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        var first = MakeKey("first-key");
        var second = MakeKey("second-key");
        WriteEnvelope(configDir, first, new PlainKeyProtector());

        var reader = OllamaRouterDefaultKeyReader.Create(configDir, new PlainKeyProtector());
        Assert.Equal(first, reader.ReadDefaultKey());

        // Simulate a default-key rotation on disk: the next read must observe the new key.
        WriteEnvelope(configDir, second, new PlainKeyProtector());
        Assert.Equal(second, reader.ReadDefaultKey());
    }

    [Fact]
    public void CreateDefault_DoesNotThrowAndResolvesAPath()
    {
        var reader = OllamaRouterDefaultKeyReader.Create();

        Assert.False(string.IsNullOrWhiteSpace(reader.KeyFilePath));
        // Must not throw whether or not the local default-key file exists.
        _ = reader.ReadDefaultKey();
    }

    /// <summary>Prefix/suffix marker transform: stands in for DPAPI wrapping in the CI (no real DPAPI).</summary>
    private sealed class MarkerProtector : IKeyProtector
    {
        private static readonly byte[] Marker = { 0xAB, 0xCD, 0xEF };

        public byte[] Protect(byte[] plaintext) => [.. Marker, .. plaintext];

        public byte[] Unprotect(byte[] protectedData)
        {
            if (protectedData.Length < Marker.Length ||
                !protectedData.AsSpan(0, Marker.Length).SequenceEqual(Marker))
            {
                throw new CryptographicException("bad marker");
            }

            return protectedData.AsSpan(Marker.Length).ToArray();
        }
    }

    /// <summary>Stands in for a DPAPI blob that cannot be unwrapped (wrong user / tampered).</summary>
    private sealed class ThrowingProtector : IKeyProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext;

        public byte[] Unprotect(byte[] protectedData) =>
            throw new CryptographicException("unwrappable");
    }
}
