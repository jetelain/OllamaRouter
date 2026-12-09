
using OllamaRouter.Services.Hardware;
namespace OllamaRouter.Tests.Services.Hardware;

public class RocmSmiVramProviderTests
{
    private const string Args = "--showmeminfo vram --json";

    [Fact]
    public void GetFreeVramMB_ParsesVramFreeFromJsonFixture()
    {
        // 11790300 KB → 11514 MB (11790300 / 1024)
        var json = "{\"card0\":{\"vram_total\":\"23580599\",\"vram_used\":\"11790299\",\"vram_free\":\"11790300\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(11790300 / 1024, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_UsesTotalMinusUsed_WhenVramFreeAbsent()
    {
        // (23580599 - 11790299) = 11790300 KB → 11514 MB
        var json = "{\"card0\":{\"vram_total\":\"23580599\",\"vram_used\":\"11790299\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal((23580599 - 11790299) / 1024, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_SumsFreeAcrossCards()
    {
        var json = "{\"card0\":{\"vram_free\":\"1048576\"},\"card1\":{\"vram_free\":\"2097152\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal((1048576 + 2097152) / 1024, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ReturnsZero_WhenFailedToStart()
    {
        var runner = new FakeProcessRunner().FailsToStart("rocm-smi", Args);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ReturnsZero_WhenNonZeroExit()
    {
        var runner = new FakeProcessRunner().Fails("rocm-smi", Args, 1);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ReturnsZero_WhenMalformedJson()
    {
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, "not json at all {");

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ReturnsZero_WhenEmptyJsonObject()
    {
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, "{}");

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ReturnsZero_WhenComputedValueNegative_Clamped()
    {
        // used > total → clamped to 0 per card
        var json = "{\"card0\":{\"vram_total\":\"100\",\"vram_used\":\"200\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_HandlesNumericJsonValues()
    {
        // values may come as JSON numbers rather than strings
        var json = "{\"card0\":{\"vram_free\":1048576}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(1024, provider.GetFreeVramMB());
    }

    // ------------------------------------------------------------------
    //  Modern rocm-smi schema (task #212): "VRAM Total Memory (B)" /
    //  "VRAM Total Used Memory (B)" byte strings
    // ------------------------------------------------------------------

    [Fact]
    public void GetFreeVramMB_ParsesModernSchema_TotalMinusUsed()
    {
        // (25769803776 - 12884901888) bytes = 12288 MB
        var json = "{\"card0\":{\"VRAM Total Memory (B)\":\"25769803776\",\"VRAM Total Used Memory (B)\":\"12884901888\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal((25769803776L - 12884901888L) / 1024 / 1024, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ModernSchema_UsedAbsent_TreatsAllAsFree()
    {
        // 25769803776 bytes = 24576 MB; an absent used field is treated as 0 (all free).
        var json = "{\"card0\":{\"VRAM Total Memory (B)\":\"25769803776\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(24576, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_SumsModernAcrossCards()
    {
        // card0: 1073741824 B = 1024 MB; card1: 2147483648 B = 2048 MB → 3072 MB total.
        var json = "{\"card0\":{\"VRAM Total Memory (B)\":\"1073741824\"},\"card1\":{\"VRAM Total Memory (B)\":\"2147483648\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(3072, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ModernSchema_UsedExceedsTotal_ClampedToZero()
    {
        // used > total → clamped to 0 per card (never negative, never fabricated).
        var json = "{\"card0\":{\"VRAM Total Memory (B)\":\"1048576\",\"VRAM Total Used Memory (B)\":\"2097152\"}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(0, provider.GetFreeVramMB());
    }

    [Fact]
    public void GetFreeVramMB_ModernSchema_AcceptsBareJsonNumbers()
    {
        // Lenient number-or-string parity with the legacy schema: 1073741824 B = 1024 MB.
        var json = "{\"card0\":{\"VRAM Total Memory (B)\":1073741824}}";
        var runner = new FakeProcessRunner().Succeeds("rocm-smi", Args, json);

        var provider = new RocmSmiVramProvider(runner);

        Assert.Equal(1024, provider.GetFreeVramMB());
    }
}
