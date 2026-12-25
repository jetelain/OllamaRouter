using OllamaRouter.App.Bootstrap;

namespace OllamaRouter.Tests.App;

/// <summary>
/// Stream 3 (W2) — reproduces <see cref="FirstRunDetector.DefaultConfigFilePath"/> ignoring
/// <c>$OLLAMAROUTER_HOME</c> when resolving the wizard completion scaffold path.
/// Joins <c>ollamarouter-env</c> because it temporarily mutates <c>OLLAMAROUTER_HOME</c>.
/// </summary>
[Collection("ollamarouter-env")]
public sealed class Stream3FirstRunDetectorTests
{
    [Fact]
    public void Stream3_W2_DefaultConfigFilePath_HonorsOllamaRouterHome()
    {
        var tempHome = Directory.CreateTempSubdirectory("stream3-w2-home-").FullName;
        var previous = Environment.GetEnvironmentVariable(FirstRunDetector.HomeEnvironmentVariable);
        var wasSet = previous is not null;
        try
        {
            Environment.SetEnvironmentVariable(FirstRunDetector.HomeEnvironmentVariable, tempHome);

            var expected = Path.Combine(tempHome, FirstRunDetector.ConfigFileRelativePath);
            var actual = FirstRunDetector.DefaultConfigFilePath();

            Assert.Equal(expected, actual);
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                FirstRunDetector.HomeEnvironmentVariable,
                wasSet ? previous : null);
            try { Directory.Delete(tempHome, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public void Stream3_W2_TryWriteCompletionScaffold_CandidateList_FallsBackWhenPrimaryUnwritable()
    {
        var tempDir = Directory.CreateTempSubdirectory("stream3-w2-fallback-").FullName;
        try
        {
            // Regular file where parent directory is expected makes primary unwritable.
            var blocker = Path.Combine(tempDir, "blocker");
            File.WriteAllText(blocker, "not a directory");
            var primary = Path.Combine(blocker, FirstRunDetector.ConfigFileRelativePath);
            var fallback = Path.Combine(tempDir, "fallback", FirstRunDetector.ConfigFileRelativePath);

            Assert.True(FirstRunDetector.TryWriteCompletionScaffold([primary, fallback]));
            Assert.True(File.Exists(fallback));
            Assert.Equal("{}", File.ReadAllText(fallback));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }
}
