using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows.Audio.Tests;

/// <summary>All endpoint and capture objects in this suite are fakes; no audio device is opened.</summary>
public sealed class EndpointMuteTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbandonedRecordCanRestoreOrKeepTheCurrentEndpointMute(bool restoreSound)
    {
        var directory = Directory.CreateTempSubdirectory("MiPlay-mute-");
        try
        {
            var speaker = new FakeEndpoint(true);
            var journal = new EndpointMuteRecoveryJournal(directory.FullName);
            var coordinator = new EndpointMuteCoordinator(_ => speaker.Open(), journal);

            using (var interrupted = journal.Open("speaker"))
            {
                interrupted.Arm();
                Assert.Empty(coordinator.GetAbandonedEndpoints());
            }

            Assert.Equal(new[] { "speaker" }, coordinator.GetAbandonedEndpoints());
            coordinator.ResolveAbandonedMute("speaker", restoreSound);
            Assert.Equal(!restoreSound, speaker.Muted);
            Assert.Empty(coordinator.GetAbandonedEndpoints());
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void UserMuteDuringCaptureDisarmsRecoveryBeforeTheLeaseEnds()
    {
        var directory = Directory.CreateTempSubdirectory("MiPlay-mute-");
        try
        {
            var device = new FakeEndpoint();
            var journal = new EndpointMuteRecoveryJournal(directory.FullName);
            var coordinator = new EndpointMuteCoordinator(_ => device.Open(), journal);
            using (coordinator.Acquire("speaker"))
            {
                Assert.Single(directory.EnumerateFiles("*.mute"));
                device.SetExternally(false);
                device.SetExternally(true);
                Assert.Empty(directory.EnumerateFiles("*.mute"));
            }
            Assert.True(device.Muted);
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinalLeaseRestoresOriginalMuteWithoutChangingAnOriginallyMutedDevice(bool original)
    {
        var device = new FakeEndpoint(original);
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        using (coordinator.Acquire("speaker")) Assert.True(device.Muted);
        Assert.Equal(original, device.Muted);
        Assert.Equal(original ? [] : new[] { true, false }, device.Writes.Select(w => w.Muted).ToArray());
        Assert.Equal(1, device.OpenCount); Assert.Equal(1, device.CloseCount);
    }

    [Fact]
    public void OverlappingCaptureReplacementsDoNotRestoreBeforeLastLease()
    {
        var device = new FakeEndpoint();
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        var first = coordinator.Acquire("speaker");
        var replacement = coordinator.Acquire("SPEAKER");
        first.Dispose(); first.Dispose();
        Assert.True(device.Muted); Assert.Equal(1, device.OpenCount);
        replacement.Dispose();
        Assert.False(device.Muted); Assert.Equal(new[] { true, false }, device.Writes.Select(w => w.Muted));
    }

    [Fact]
    public void ExternalUnmuteThenRemuteRemainsOwnedByTheUser()
    {
        var device = new FakeEndpoint();
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        using (coordinator.Acquire("speaker"))
        {
            device.SetExternally(false);
            device.SetExternally(true);
        }
        Assert.True(device.Muted);
        Assert.Single(device.Writes); // No automatic unmute overrides the user's later mute.
    }

    [Fact]
    public void ExternalUnmuteIsNotOverriddenByAnotherSubscription()
    {
        var device = new FakeEndpoint();
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        using (coordinator.Acquire("speaker"))
        {
            device.SetExternally(false);
            using (coordinator.Acquire("speaker")) Assert.False(device.Muted);
        }
        Assert.False(device.Muted); Assert.Single(device.Writes);
    }

    [Fact]
    public void ExternalVolumeOnlyNotificationDoesNotLoseMuteRestoration()
    {
        var device = new FakeEndpoint();
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        using (coordinator.Acquire("speaker")) device.NotifyVolumeOnly();
        Assert.False(device.Muted);
        Assert.Equal(2, device.Writes.Count);
        Assert.All(device.Writes, write => Assert.NotEqual(Guid.Empty, write.Context));
        Assert.Equal(device.Writes[0].Context, device.Writes[1].Context);
    }

    [Fact]
    public void AlreadyMutedEndpointDoesNotUndoUserUnmute()
    {
        var device = new FakeEndpoint(true);
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        using (coordinator.Acquire("speaker")) device.SetExternally(false);
        Assert.False(device.Muted); Assert.Empty(device.Writes);
    }

    [Fact]
    public void FailedMuteRollsBackPartialChangeAndDoesNotLeaveAPooledLease()
    {
        var device = new FakeEndpoint { FailAfterMuting = true };
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        Assert.Throws<InvalidOperationException>(() => coordinator.Acquire("speaker"));
        Assert.False(device.Muted); Assert.Equal(1, device.CloseCount);
        device.FailAfterMuting = false;
        using (coordinator.Acquire("speaker")) Assert.True(device.Muted);
        Assert.False(device.Muted); Assert.Equal(2, device.OpenCount); Assert.Equal(2, device.CloseCount);
    }

    [Fact]
    public void InitialStateReadFailureDisposesControlWithoutWritingMute()
    {
        var device = new FakeEndpoint { FailReading = true };
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        Assert.Throws<InvalidOperationException>(() => coordinator.Acquire("speaker"));
        Assert.Empty(device.Writes); Assert.Equal(1, device.CloseCount);
    }

    [Fact]
    public void SeparateEndpointsRestoreIndependently()
    {
        var a = new FakeEndpoint(); var b = new FakeEndpoint();
        var coordinator = new EndpointMuteCoordinator(id => (id == "a" ? a : b).Open());
        var first = coordinator.Acquire("a"); var second = coordinator.Acquire("b");
        first.Dispose(); Assert.False(a.Muted); Assert.True(b.Muted);
        second.Dispose(); Assert.False(b.Muted);
    }

    [Fact]
    public async Task CaptureStartsBeforeMuteAndNormalStopRestores()
    {
        var device = new FakeEndpoint(); var capture = new FakeCapture();
        var coordinator = new EndpointMuteCoordinator(_ => { Assert.True(capture.IsRunning); return device.Open(); });
        await using var source = new WindowsMutedCaptureSource(Selection, capture, coordinator);
        await using var pcm = new PcmFrameBuffer();
        await source.StartAsync(pcm, default);
        Assert.True(source.IsRunning); Assert.True(device.Muted); Assert.Equal(Selection, source.Selection);
        await source.StopAsync();
        Assert.False(source.IsRunning); Assert.False(device.Muted); Assert.Equal(1, capture.StopCount);
    }

    [Fact]
    public async Task MuteFailureStopsCaptureAndRestoresPartialChange()
    {
        var device = new FakeEndpoint { FailAfterMuting = true }; var capture = new FakeCapture();
        await using var source = Source(device, capture);
        await using var pcm = new PcmFrameBuffer();
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.StartAsync(pcm, default));
        Assert.False(capture.IsRunning); Assert.Equal(1, capture.StopCount); Assert.False(device.Muted);
    }

    [Fact]
    public async Task CaptureStartFailureNeverAttemptsToMute()
    {
        var capture = new FakeCapture { FailStarting = true }; var opens = 0;
        await using var source = new WindowsMutedCaptureSource(Selection, capture,
            new EndpointMuteCoordinator(_ => { opens++; throw new Exception("Unexpected mute"); }));
        await using var pcm = new PcmFrameBuffer();
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.StartAsync(pcm, default));
        Assert.Equal(0, opens); Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task CaptureFailureRestoresBeforeNotifyingTheOwner()
    {
        var device = new FakeEndpoint(); var capture = new FakeCapture();
        await using var source = Source(device, capture);
        await using var pcm = new PcmFrameBuffer();
        var notified = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.CaptureFailed += (_, error) =>
        {
            Assert.False(device.Muted); Assert.False(capture.IsRunning); notified.TrySetResult(error);
        };
        await source.StartAsync(pcm, default);
        var error = new IOException("synthetic capture failure"); capture.Fail(error);
        Assert.Same(error, await notified.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CancellationReleasesMuteEvenIfCaptureDoesNotRaiseFailure()
    {
        var device = new FakeEndpoint(); var capture = new FakeCapture();
        await using var source = Source(device, capture);
        await using var pcm = new PcmFrameBuffer(); using var cancellation = new CancellationTokenSource();
        await source.StartAsync(pcm, cancellation.Token);
        cancellation.Cancel();
        await Eventually(() => !device.Muted);
        Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task StopFailureStillRestoresMute()
    {
        var device = new FakeEndpoint(); var capture = new FakeCapture { FailStopping = true };
        await using var source = Source(device, capture);
        await using var pcm = new PcmFrameBuffer();
        await source.StartAsync(pcm, default);
        await Assert.ThrowsAsync<IOException>(source.StopAsync);
        Assert.False(device.Muted);
    }

    [Fact]
    public async Task SynchronousFailureDuringStartDoesNotLeaveMuteBehind()
    {
        var device = new FakeEndpoint(); var capture = new FakeCapture { RaiseFailureOnStart = true };
        await using var source = Source(device, capture);
        await using var pcm = new PcmFrameBuffer();
        await Assert.ThrowsAsync<IOException>(() => source.StartAsync(pcm, default));
        Assert.False(device.Muted); Assert.Equal(0, device.OpenCount); Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task SharedHubRetainsMuteUntilLastSpeakerStops()
    {
        var device = new FakeEndpoint(); var physical = new FakeCapture();
        var coordinator = new EndpointMuteCoordinator(_ => device.Open());
        using var platform = new FakePlatform(selection => new WindowsMutedCaptureSource(selection, physical, coordinator));
        await using var hub = new SharedDesktopAudioPlatform(platform);
        await hub.SetMutedAsync(true);
        await using var first = hub.CreateCapture(Selection);
        await using var second = hub.CreateCapture(Selection);
        await using var firstPcm = new PcmFrameBuffer(); await using var secondPcm = new PcmFrameBuffer();
        await first.StartAsync(firstPcm, default); await second.StartAsync(secondPcm, default);
        Assert.Equal(1, physical.StartCount); Assert.True(device.Muted);
        await first.StopAsync(); Assert.True(device.Muted); Assert.True(physical.IsRunning);
        await second.StopAsync(); Assert.False(device.Muted); Assert.False(physical.IsRunning);
    }

    private static readonly CaptureSelection.SystemMix Selection = new("speaker", "Synthetic endpoint", true);
    private static WindowsMutedCaptureSource Source(FakeEndpoint endpoint, FakeCapture capture) =>
        new(Selection, capture, new EndpointMuteCoordinator(_ => endpoint.Open()));
    private static async Task Eventually(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeEndpoint(bool muted = false)
    {
        private volatile bool isMuted = muted;
        private event Action<EndpointMuteNotification>? Changed;
        public bool Muted => isMuted;
        public bool FailReading, FailAfterMuting;
        public int OpenCount, CloseCount;
        public List<(bool Muted, Guid Context)> Writes { get; } = [];
        public IEndpointMuteControl Open() { OpenCount++; return new Control(this); }
        public void SetExternally(bool value)
        {
            var changed = value != isMuted; isMuted = value;
            if (changed) Changed?.Invoke(new(value, Guid.NewGuid()));
        }
        public void NotifyVolumeOnly() => Changed?.Invoke(new(isMuted, Guid.NewGuid()));

        private sealed class Control(FakeEndpoint endpoint) : IEndpointMuteControl
        {
            private bool disposed;
            public bool Muted => endpoint.FailReading ? throw new InvalidOperationException("synthetic read failure") : endpoint.Muted;
            public event Action<EndpointMuteNotification>? Changed
            {
                add => endpoint.Changed += value;
                remove => endpoint.Changed -= value;
            }
            public void SetMute(bool value, Guid context)
            {
                endpoint.Writes.Add((value, context));
                var changed = endpoint.isMuted != value; endpoint.isMuted = value;
                if (changed) endpoint.Changed?.Invoke(new(value, context));
                if (value && endpoint.FailAfterMuting) throw new InvalidOperationException("synthetic mute failure");
            }
            public void Dispose() { if (!disposed) { disposed = true; endpoint.CloseCount++; } }
        }
    }

    private sealed class FakeCapture : IAudioCaptureSource
    {
        public CaptureSelection Selection => EndpointMuteTests.Selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed;
        public int StartCount, StopCount;
        public bool FailStarting, FailStopping, RaiseFailureOnStart;
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            StartCount++;
            if (FailStarting) throw new InvalidOperationException("synthetic start failure");
            IsRunning = true;
            if (RaiseFailureOnStart) Fail(new IOException("synthetic early failure"));
            return Task.CompletedTask;
        }
        public Task StopAsync()
        {
            StopCount++; IsRunning = false;
            if (FailStopping) throw new IOException("synthetic stop failure");
            return Task.CompletedTask;
        }
        public void Fail(Exception exception) => CaptureFailed?.Invoke(this, exception);
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }

    private sealed class FakePlatform(Func<CaptureSelection.SystemMix, IAudioCaptureSource> create) : IDesktopAudioPlatform
    {
        public bool SupportsLocalMute => true;
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => new("speaker", "Synthetic endpoint");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [GetDefaultOutputDevice()];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => create((CaptureSelection.SystemMix)selection);
        public IMediaPacingClock CreateMediaClock() => throw new InvalidOperationException("No media clock should be opened by this test");
        public void Dispose() { }
    }
}
