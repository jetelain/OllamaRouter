using Moq;
using OllamaRouter.Options;
using OllamaRouter.Services.Monitoring;
using OllamaRouter.Services.Routing;

namespace OllamaRouter.Tests.Services.Routing;

/// <summary>
/// Unit coverage for the shared routability predicate (<see cref="TargetRoutability"/>): the
/// config gates (Enabled + non-blank URL), the task #215 admin-availability gate
/// (<see cref="ITargetAvailabilityService.IsEnabled"/> with its null-tolerant posture), and the
/// online / 10 s startup-grace liveness branches.
/// </summary>
public class TargetRoutabilityTests
{
    private static OllamaTargetOptions Target(string name = "Desktop", string? url = "http://127.0.0.1:11434", bool enabled = true) => new()
    {
        Name = name,
        Url = url,
        Enabled = enabled
    };

    private static Mock<ITargetLivenessService> Liveness(
        bool online,
        TargetLivenessState? entryState = null,
        DateTimeOffset? serviceStart = null)
    {
        var liveness = new Mock<ITargetLivenessService>();
        liveness.Setup(l => l.IsOnline(It.IsAny<RoutingTarget>())).Returns(online);
        liveness.SetupGet(l => l.ServiceStartTimeUtc).Returns(serviceStart ?? DateTimeOffset.MinValue);
        liveness.Setup(l => l.GetEntries()).Returns(() =>
            entryState is { } state
                ? new Dictionary<RoutingTarget, TargetLivenessEntry>
                {
                    [new RoutingTarget("Desktop")] = new TargetLivenessEntry(new RoutingTarget("Desktop"), state, null, DateTimeOffset.UtcNow)
                }
                : new Dictionary<RoutingTarget, TargetLivenessEntry>());
        return liveness;
    }

    private static Mock<ITargetAvailabilityService> Availability(bool enabled)
    {
        var availability = new Mock<ITargetAvailabilityService>();
        availability.Setup(a => a.IsEnabled(It.IsAny<RoutingTarget>())).Returns(enabled);
        return availability;
    }

    [Fact]
    public void IsRoutable_AdminDisabled_ReturnsFalse()
    {
        // Task #215 core fix: an admin-disabled target (the /monitor + targets.json toggle)
        // is NOT routable even though the config enables it and the node is online.
        var target = Target();

        var routable = TargetRoutability.IsRoutable(target, Availability(false).Object, Liveness(online: true).Object);

        Assert.False(routable);
    }

    [Fact]
    public void IsRoutable_NullAvailability_SkipsAdminCheck()
    {
        // D1 fail-open posture: a null availability service skips the admin gate entirely —
        // the predicate reduces to the config + liveness checks.
        var target = Target();

        var routable = TargetRoutability.IsRoutable(target, null, Liveness(online: true).Object);

        Assert.True(routable);
    }

    [Fact]
    public void IsRoutable_ConfigDisabledOrBlankUrl_ReturnsFalse()
    {
        // Pre-existing config gates pinned (regression guard for the gate order): the
        // availability/liveness checks are never reached when the config disqualifies the target.
        Assert.False(TargetRoutability.IsRoutable(Target(enabled: false), Availability(true).Object, Liveness(online: true).Object));
        Assert.False(TargetRoutability.IsRoutable(Target(url: "  "), Availability(true).Object, Liveness(online: true).Object));
        Assert.False(TargetRoutability.IsRoutable(Target(url: null), Availability(true).Object, Liveness(online: true).Object));
    }

    [Fact]
    public void IsRoutable_AdminEnabledAndOnline_ReturnsTrue()
    {
        var routable = TargetRoutability.IsRoutable(Target(), Availability(true).Object, Liveness(online: true).Object);

        Assert.True(routable);
    }

    [Fact]
    public void IsRoutable_OfflineOutsideGrace_ReturnsFalse()
    {
        // Service started long ago: no grace window, and the node is offline.
        var liveness = Liveness(online: false, serviceStart: DateTimeOffset.UtcNow.AddMinutes(-1));

        var routable = TargetRoutability.IsRoutable(Target(), Availability(true).Object, liveness.Object);

        Assert.False(routable);
    }

    [Fact]
    public void IsRoutable_UnknownWithinGrace_ReturnsTrue()
    {
        // 10 s startup grace window: an unresolved (Unknown) probe state is tolerated.
        var liveness = Liveness(online: false, entryState: TargetLivenessState.Unknown, serviceStart: DateTimeOffset.UtcNow.AddSeconds(-1));

        var routable = TargetRoutability.IsRoutable(Target(), Availability(true).Object, liveness.Object);

        Assert.True(routable);
    }

    [Fact]
    public void IsRoutable_OfflineWithinGraceWithoutUnknownEntry_ReturnsFalse()
    {
        // Grace window alone is not enough: the entry must be present AND Unknown.
        var liveness = Liveness(online: false, entryState: null, serviceStart: DateTimeOffset.UtcNow.AddSeconds(-1));

        var routable = TargetRoutability.IsRoutable(Target(), Availability(true).Object, liveness.Object);

        Assert.False(routable);
    }
}
