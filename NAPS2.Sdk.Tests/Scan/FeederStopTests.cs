using NAPS2.Scan;
using NAPS2.Serialization;
using Xunit;

namespace NAPS2.Sdk.Tests.Scan;

public class FeederStopTests
{
    [Fact]
    public void Clone_KeepsTheSameInstance()
    {
        var options = new ScanOptions { FeederStop = new FeederStop(), Dpi = 300 };

        var clone = options.Clone();

        Assert.Same(options.FeederStop, clone.FeederStop);
        Assert.Equal(300, clone.Dpi);
    }

    [Fact]
    public void Serialized_IsNotIncluded()
    {
        var xml = new ScanOptions { FeederStop = new FeederStop() }.ToXml();

        Assert.DoesNotContain("FeederStop", xml);
    }

    [Fact]
    public async Task Request_ReturnsTheFirstAnswer()
    {
        var feederStop = new FeederStop();
        Assert.False(feederStop.IsRequested);

        var request = feederStop.Request();
        Assert.True(feederStop.IsRequested);
        Assert.False(request.IsCompleted);
        feederStop.Answer(true, "ok");
        feederStop.Answer(false, "ended");

        Assert.Equal(new FeederStopResult(true, "ok"), await request);
    }

    [Fact]
    public async Task Request_AfterTheScanEnded()
    {
        var feederStop = new FeederStop();
        feederStop.Answer(false, "ended");

        Assert.False((await feederStop.Request()).Stopped);
    }
}
