using System.Collections.Concurrent;
using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class RediscoveryRecoveryTests
{
    [Fact]
    public async Task ContinuousAdvertisementsAndOneMissedScanDoNotRepeatConnectionAttempts()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); await EnterWaiting(c, f);
        var healthy = f.Last("b");
        Assert.True(Card(c, "a").Selected); Assert.Equal("WaitingForDevice", Card(c, "a").State);
        Assert.Equal(4, f.Count("a"));
        for (var i = 0; i < 3; i++) { f.Advance(1); await c.RefreshAsync(); }
        f.Discovery.Speakers = [SpeakerAt("b")]; f.Advance(1); await c.RefreshAsync();
        f.Discovery.Speakers = [SpeakerAt("a"), SpeakerAt("b")]; f.Advance(1); await c.RefreshAsync();
        await Task.Delay(30);
        Assert.Equal(4, f.Count("a")); Assert.Equal("WaitingForDevice", Card(c, "a").State);
        Assert.Same(healthy, f.Last("b")); Assert.False(healthy.Stopped); Assert.False(healthy.Disposed);
        Assert.True(c.Snapshot.CanControlPlayback);
    }

    [Fact]
    public async Task GenuineAbsenceThenStableIdentityAtNewAddressRejoinsOnceAndKeepsPreferences()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); await c.SetVolumeAsync("a", 37); await c.SetDelayAsync("a", 420);
        await Task.Delay(20);
        await EnterWaiting(c, f);
        var duration = Card(c, "a").Diagnostics!.CastDurationSeconds;
        var healthy = f.Last("b");
        await ConfirmAbsence(c, f);
        // A different stable ID at the old address must never become the target.
        f.Discovery.Speakers = [SpeakerAt("other"), SpeakerAt("b")]; await c.RefreshAsync();
        Assert.Equal(0, f.Count("other")); Assert.Equal(4, f.Count("a"));
        f.FailAStarts = false;
        f.Discovery.Speakers = [SpeakerAt("a", "192.0.2.99"), SpeakerAt("b")]; await c.RefreshAsync();
        await Eventually(() => Card(c, "a").State == "Casting" && f.Count("a") == 5);
        var recovered = f.Last("a");
        Assert.Equal(IPAddress.Parse("192.0.2.99"), recovered.Request!.Renderer.Address);
        Assert.Equal(420000, recovered.Request.PlaybackDelayMicroseconds);
        Assert.Equal(37, recovered.Volume);
        Assert.True(Card(c, "a").Diagnostics!.CastDurationSeconds >= duration);
        await c.RefreshAsync(); await Task.Delay(30); Assert.Equal(5, f.Count("a"));
        Assert.Same(healthy, f.Last("b")); Assert.False(healthy.Stopped); Assert.False(healthy.Disposed);
    }

    [Theory]
    [InlineData("stopAll")]
    [InlineData("deselect")]
    [InlineData("lastHealthyStop")]
    [InlineData("sleep")]
    public async Task StoppingIntentCancelsWaitingBeforeLateRediscovery(string action)
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); await EnterWaiting(c, f); await ConfirmAbsence(c, f);
        switch (action)
        {
            case "stopAll": await c.StopAllAsync(); break;
            case "deselect": await c.SetSelectedAsync("a", false); break;
            case "lastHealthyStop": await c.SetSelectedAsync("b", false); break;
            case "sleep": f.Platform.Sleep(); await Eventually(() => !Card(c, "a").Selected && !Card(c, "b").Selected); break;
        }
        Assert.False(Card(c, "a").Selected);
        f.FailAStarts = false; f.Discovery.Speakers = [SpeakerAt("a", "192.0.2.99"), SpeakerAt("b")];
        await c.RefreshAsync(); await Task.Delay(30);
        Assert.Equal(4, f.Count("a")); Assert.False(Card(c, "a").Selected);
    }

    [Fact]
    public async Task WaitingIntentIsNotRestoredAfterApplicationRestart()
    {
        using var f = new Fixture();
        await using (var first = f.Create())
        {
            await StartTwo(first); await EnterWaiting(first, f);
        }
        var count = f.Sessions.Count;
        await using var restarted = f.Create(); await restarted.RefreshAsync();
        Assert.All(restarted.Snapshot.Speakers, s => Assert.False(s.Selected));
        Assert.Equal(count, f.Sessions.Count);
    }

    [Fact]
    public async Task HealthyPauseControlsRemainAvailableAndRediscoveredMemberWaitsForResume()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); await EnterWaiting(c, f);
        Assert.True(c.Snapshot.CanControlPlayback);
        await c.SetPlaybackPausedAsync(true);
        Assert.True(c.Snapshot.PlaybackPaused); Assert.Equal("Paused", Card(c, "b").State);
        await ConfirmAbsence(c, f);
        f.FailAStarts = false; f.Discovery.Speakers = [SpeakerAt("a", "192.0.2.99"), SpeakerAt("b")];
        await c.RefreshAsync(); await Task.Delay(30);
        Assert.Equal(4, f.Count("a")); Assert.Equal("WaitingForDevice", Card(c, "a").State);
        Assert.Contains("继续投放", Card(c, "a").Message);
        await c.SetPlaybackPausedAsync(false); await c.RefreshAsync();
        await Eventually(() => Card(c, "a").State == "Casting" && f.Count("a") == 5);
        Assert.Equal("Casting", Card(c, "b").State); Assert.False(f.Last("a").ReceiverPaused);
        Assert.Equal(2, f.Last("b").PlaybackWrites);
    }

    [Fact]
    public async Task StereoTopologyChangeCancelsOldPairRecoveryWithoutStoppingIndependentSpeaker()
    {
        using var f = new Fixture();
        f.Discovery.Speakers = [SpeakerAt("a", channel: "left"), SpeakerAt("b", channel: "right"), SpeakerAt("c")];
        await using var c = f.Create(); await c.RefreshAsync();
        await c.SetGroupSelectedAsync("pair", true); await c.SetSelectedAsync("c", true);
        await EnterWaiting(c, f);
        f.Discovery.Speakers = [SpeakerAt("b", channel: "right"), SpeakerAt("c")];
        await c.RefreshAsync(); f.Advance(6); await c.RefreshAsync();
        f.FailAStarts = false;
        f.Discovery.Speakers = [SpeakerAt("a", "192.0.2.99", "left", "different-pair"),
            SpeakerAt("b", channel: "right"), SpeakerAt("c")];
        await c.RefreshAsync();
        await Eventually(() => !Card(c, "a").Selected && !Card(c, "b").Selected && f.Last("b").Stopped);
        Assert.Equal(4, f.Count("a")); Assert.False(f.Last("c").Stopped);
        Assert.Equal("Casting", Card(c, "c").State);
    }

    [Fact]
    public async Task BusyIsTerminalAndNeverArmsDiscoveryRecovery()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); f.Last("a").Fail(MiPlayCastFailureKind.ReceiverBusy);
        await Eventually(() => Card(c, "a").State == "Error");
        Assert.Equal("Busy", Card(c, "a").Failure); Assert.False(Card(c, "a").Selected);
        await ConfirmAbsence(c, f); f.Discovery.Speakers = [SpeakerAt("a"), SpeakerAt("b")];
        await c.RefreshAsync(); await Task.Delay(30);
        Assert.Equal(1, f.Count("a")); Assert.False(f.Last("b").Stopped);
    }

    [Fact]
    public async Task RepeatedFailedRediscoveryRequiresAnotherRealAbsenceBeforeTryingAgain()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); await EnterWaiting(c, f); await ConfirmAbsence(c, f);
        f.Discovery.Speakers = [SpeakerAt("a", "192.0.2.99"), SpeakerAt("b")]; await c.RefreshAsync();
        await Eventually(() => f.Count("a") == 7 && Card(c, "a").State == "WaitingForDevice");
        for (var i = 0; i < 3; i++) { f.Advance(2); await c.RefreshAsync(); }
        await Task.Delay(30);
        Assert.Equal(7, f.Count("a")); Assert.False(f.Last("b").Stopped);
    }

    [Fact]
    public async Task StopCancelsInFlightRediscoveredJoinAndDoesNotResurrectAfterLateCompletion()
    {
        using var f = new Fixture(); await using var c = f.Create();
        await StartTwo(c); await EnterWaiting(c, f); await ConfirmAbsence(c, f);
        f.FailAStarts = false; f.BlockAStart = 1;
        f.Discovery.Speakers = [SpeakerAt("a", "192.0.2.99"), SpeakerAt("b")]; await c.RefreshAsync();
        await f.BlockEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await c.StopAllAsync().WaitAsync(TimeSpan.FromSeconds(2));
        f.BlockRelease.TrySetResult(); await Task.Delay(30);
        Assert.All(c.Snapshot.Speakers, s => Assert.False(s.Selected));
        Assert.Equal(5, f.Count("a")); Assert.All(f.Sessions, s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task LastRemainingFailedReceiverDoesNotWaitForAutomaticSoloRestart()
    {
        using var f = new Fixture(); await using var c = f.Create(); await c.RefreshAsync();
        await c.SetSelectedAsync("a", true); f.FailAStarts = true; f.Last("a").Fail();
        await Eventually(() => Card(c, "a").State == "Error");
        Assert.False(Card(c, "a").Selected); Assert.Equal(4, f.Count("a"));
    }

    private static async Task StartTwo(DesktopController c)
    {
        await c.RefreshAsync(); await c.SetSelectedAsync("a", true); await c.SetSelectedAsync("b", true);
    }
    private static async Task EnterWaiting(DesktopController c, Fixture f)
    {
        f.FailAStarts = true; f.Last("a").Fail();
        await Eventually(() => Card(c, "a").State == "WaitingForDevice");
        Assert.Equal(4, f.Count("a"));
    }
    private static async Task ConfirmAbsence(DesktopController c, Fixture f)
    {
        f.Discovery.Speakers = [SpeakerAt("b")];
        await c.RefreshAsync(); f.Advance(6); await c.RefreshAsync();
    }
    private static SpeakerCard Card(DesktopController c, string id) => c.Snapshot.Speakers.Single(s => s.Id == id);
    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }
    private static Speaker SpeakerAt(string id, string address = "192.0.2.1", string? channel = null, string group = "pair")
    {
        var uri = new Uri($"http://{address}/"); var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
        return new(id, id, "", new(id, id, "", "", IPAddress.Parse(address), uri, endpoint, endpoint, endpoint, ""),
            channel is null ? null : new(id, "", group, "Stereo", channel, channel == "left"));
    }
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("miplay-rediscovery-");
        private long ticks = DateTimeOffset.UtcNow.UtcTicks;
        public readonly Platform Platform = new();
        public readonly Discovery Discovery = new();
        public readonly ConcurrentQueue<Session> Sessions = new();
        public bool FailAStarts;
        public int BlockAStart;
        public readonly TaskCompletionSource BlockEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource BlockRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Advance(int seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
        public int Count(string id) => Sessions.Count(s => s.Request?.Renderer.Udn == id);
        public Session Last(string id) => Sessions.Last(s => s.Request?.Renderer.Udn == id);
        public DesktopController Create() => new(Platform, Discovery, new(directory.FullName),
            () => new Session(this), () => "unused", offlineAfter: TimeSpan.FromSeconds(5),
            now: () => new DateTimeOffset(Interlocked.Read(ref ticks), TimeSpan.Zero), retryDelay: TimeSpan.Zero);
        public void Dispose() => directory.Delete(true);
    }
    private sealed class Discovery : ISpeakerDiscovery
    {
        public IReadOnlyList<Speaker> Speakers = [SpeakerAt("a"), SpeakerAt("b")];
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken token) => Task.FromResult(Speakers);
    }
    private sealed class Platform : IDesktopAudioPlatform
    {
        public event EventHandler? Suspending;
        public void Sleep() => Suspending?.Invoke(this, EventArgs.Empty);
        public AudioSourceItem GetDefaultOutputDevice() => new("default", "Default");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [GetDefaultOutputDevice()];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => throw new NotSupportedException();
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }
    private sealed class Session(Fixture fixture) : ICastSession
    {
        public MiPlaySystemAudioRequest? Request;
        public bool Stopped, Disposed;
        public int? Volume = 50;
        public int PlaybackWrites;
        public int? ReceiverVolume => Volume;
        public bool SupportsPlaybackControl => true;
        public bool ReceiverPaused { get; private set; }
        public MiPlayCastDiagnostics Diagnostics { get; private set; } = new(MiPlayCastState.Idle, "idle");
        public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged;
        public async Task StartAsync(MiPlaySystemAudioRequest request, CancellationToken token)
        {
            Request = request; fixture.Sessions.Enqueue(this);
            if (request.Renderer.Udn == "a")
            {
                if (fixture.FailAStarts) throw new IOException("receiver is offline");
                if (Interlocked.Exchange(ref fixture.BlockAStart, 0) != 0)
                {
                    fixture.BlockEntered.TrySetResult(); await fixture.BlockRelease.Task.WaitAsync(token);
                }
            }
            Report(new(MiPlayCastState.Streaming, "streaming", ReceiverPaused: ReceiverPaused));
        }
        public void Fail(MiPlayCastFailureKind kind = MiPlayCastFailureKind.TransportStall) =>
            Report(new(MiPlayCastState.Error, "failed", LastError: "receiver disconnected", FailureKind: kind));
        private void Report(MiPlayCastDiagnostics diagnostic) { Diagnostics = diagnostic; DiagnosticsChanged?.Invoke(this, diagnostic); }
        public Task StopAsync() { Stopped = true; return Task.CompletedTask; }
        public Task SetVolumeAsync(int value, CancellationToken token) { Volume = value; return Task.CompletedTask; }
        public Task SetCaptureAsync(CaptureSelection selection, CancellationToken token) => Task.CompletedTask;
        public Task SetDelayAsync(int milliseconds, CancellationToken token) => Task.CompletedTask;
        public Task SetPlaybackPausedAsync(bool paused, CancellationToken token)
        {
            PlaybackWrites++; ReceiverPaused = paused;
            Report(new(MiPlayCastState.Streaming, "streaming", ReceiverPaused: paused));
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
