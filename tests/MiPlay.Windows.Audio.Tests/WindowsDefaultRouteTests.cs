using MiPlay.Platform.Windows;
using NAudio.CoreAudioApi;

namespace MiPlay.Windows.Audio.Tests;

public sealed class WindowsDefaultRouteTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("MiPlay-default-route-");
    private readonly FakeDefaultRoute control = new();
    private WindowsDefaultRouteRecoveryJournal Journal => new(directory.FullName);

    [Fact]
    public void RouteIsSharedAcrossLeasesAndRestoresOnlyConsoleAndMedia()
    {
        var coordinator = new WindowsDefaultRouteCoordinator(control, Journal);
        var first = coordinator.Acquire("cable");
        using var second = coordinator.Acquire("CABLE");

        Assert.Equal("media", first.PreviousMultimediaEndpointId);
        Assert.True(first.IsCurrent);
        Assert.Equal("headset", control.GetDefault(Role.Communications));
        Assert.Null(new WindowsDefaultRouteCoordinator(control, Journal).GetAbandonedRoute());
        first.Dispose();
        first.Dispose();
        Assert.True(second.IsCurrent);
        Assert.False(first.IsCurrent);
        Assert.Equal("cable", control.GetDefault(Role.Console));

        second.Dispose();
        Assert.Equal("console", control.GetDefault(Role.Console));
        Assert.Equal("media", control.GetDefault(Role.Multimedia));
        Assert.Equal("headset", control.GetDefault(Role.Communications));
        Assert.Equal<(Role, string)>([(Role.Console, "cable"), (Role.Multimedia, "cable"),
            (Role.Multimedia, "media"), (Role.Console, "console")], control.Writes);
        Assert.Null(coordinator.GetAbandonedRoute());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureOnSecondRoleRollsBackAppliedDefaults(bool writesBeforeFailure)
    {
        control.FailedWrite = (Role.Multimedia, "cable");
        control.WritesBeforeFailure = writesBeforeFailure;
        var coordinator = new WindowsDefaultRouteCoordinator(control, Journal);

        Assert.Throws<IOException>(() => coordinator.Acquire("cable"));
        Assert.Equal("console", control.GetDefault(Role.Console));
        Assert.Equal("media", control.GetDefault(Role.Multimedia));
        Assert.Null(coordinator.GetAbandonedRoute());
    }

    [Fact]
    public void UserSwitchingAwayAndBackKeepsThatRoleButRestoresOtherRole()
    {
        var coordinator = new WindowsDefaultRouteCoordinator(control, Journal);
        using (var lease = coordinator.Acquire("cable"))
        {
            control.ChangeDevice(Role.Multimedia, "headset");
            control.ChangeDevice(Role.Multimedia, "cable");
            Assert.False(lease.IsCurrent);
            Assert.Throws<InvalidOperationException>(() => coordinator.Acquire("cable"));
        }

        Assert.Equal("cable", control.GetDefault(Role.Multimedia));
        Assert.Equal("console", control.GetDefault(Role.Console));
        Assert.Null(coordinator.GetAbandonedRoute());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbandonedRouteCanRestoreOnlyRolesStillOnCableOrKeepCurrentDefaults(bool restore)
    {
        var id = Guid.NewGuid();
        using (var record = Journal.Open()) record.Write(new(id, "cable", "console", "media"));
        control.ChangeDevice(Role.Console, "headset");
        control.ChangeDevice(Role.Multimedia, "cable");
        var coordinator = new WindowsDefaultRouteCoordinator(control, Journal);
        Assert.Equal(id, coordinator.GetAbandonedRoute()?.Id);
        Assert.Throws<InvalidOperationException>(() => coordinator.Acquire("cable"));
        Assert.Equal(id, coordinator.GetAbandonedRoute()?.Id);
        coordinator.ResolveAbandonedRoute(Guid.NewGuid(), restore);
        Assert.Equal(id, coordinator.GetAbandonedRoute()?.Id);

        coordinator.ResolveAbandonedRoute(id, restore);

        Assert.Equal("headset", control.GetDefault(Role.Console));
        Assert.Equal(restore ? "media" : "cable", control.GetDefault(Role.Multimedia));
        Assert.Null(coordinator.GetAbandonedRoute());
    }

    [Fact]
    public void RestoreRetainsOnlyPendingRoleWhenOriginalOutputIsOffline()
    {
        var coordinator = new WindowsDefaultRouteCoordinator(control, Journal);
        var lease = coordinator.Acquire("cable");
        control.UnavailableEndpoints.Add("media");

        Assert.Throws<AggregateException>(() => lease.Dispose());
        var pending = Assert.IsType<DefaultRouteSnapshot>(coordinator.GetAbandonedRoute());
        Assert.Null(pending.PreviousConsoleEndpointId);
        Assert.Equal("media", pending.PreviousMultimediaEndpointId);
        Assert.Equal("console", control.GetDefault(Role.Console));
        Assert.Equal("cable", control.GetDefault(Role.Multimedia));

        control.UnavailableEndpoints.Clear();
        coordinator.ResolveAbandonedRoute(pending.Id, restore: true);
        Assert.Equal("media", control.GetDefault(Role.Multimedia));
        Assert.Null(coordinator.GetAbandonedRoute());
    }

    [Fact]
    public void AlreadySelectedCableIsNotReplacedOnRelease()
    {
        control.ChangeDevice(Role.Multimedia, "cable");
        var coordinator = new WindowsDefaultRouteCoordinator(control, Journal);
        using (var lease = coordinator.Acquire("cable")) Assert.Null(lease.PreviousMultimediaEndpointId);
        Assert.Equal("cable", control.GetDefault(Role.Multimedia));
        Assert.All(control.Writes, write => Assert.Equal(Role.Console, write.Role));
    }

    public void Dispose()
    {
        foreach (var file in directory.EnumerateFiles()) file.Delete();
        directory.Delete();
    }

    private sealed class FakeDefaultRoute : IWindowsDefaultRouteControl
    {
        private readonly Dictionary<Role, string> current = new()
        {
            [Role.Console] = "console", [Role.Multimedia] = "media", [Role.Communications] = "headset",
        };
        private Action<Role, string?>? changed;
        public List<(Role Role, string EndpointId)> Writes { get; } = [];
        public HashSet<string> UnavailableEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);
        public (Role Role, string EndpointId)? FailedWrite { get; set; }
        public bool WritesBeforeFailure { get; set; }

        public string? GetDefault(Role role) => current.GetValueOrDefault(role);
        public bool IsActiveRenderEndpoint(string endpointId) => !UnavailableEndpoints.Contains(endpointId);

        public void SetDefault(string endpointId, Role role)
        {
            var fail = FailedWrite == (role, endpointId);
            Writes.Add((role, endpointId));
            if (!fail || WritesBeforeFailure) ChangeDevice(role, endpointId);
            if (fail) throw new IOException("Simulated endpoint change failure.");
        }

        public void ChangeDevice(Role role, string endpointId)
        {
            current[role] = endpointId;
            changed?.Invoke(role, endpointId);
        }

        public IDisposable Watch(Action<Role, string?> onChanged)
        {
            changed += onChanged;
            return new Subscription(() => changed -= onChanged);
        }

        private sealed class Subscription(Action unsubscribe) : IDisposable
        {
            public void Dispose() => unsubscribe();
        }
    }
}
