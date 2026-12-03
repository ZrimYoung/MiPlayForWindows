using System.Collections.Concurrent;
using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class ReceiverRecoveryTests
{
    [Fact]
    public async Task SuccessfulRecoveryRestoresTheFullBudgetForALaterOutage()
    {
        using var platform = new Platform();
        var discovery = new Discovery { Speakers = [SpeakerAt("same", "192.0.2.9")] };
        var sessions = new ConcurrentQueue<Session>();
        var sequence = 0;
        await using var service = Create(platform, discovery, () => {
            var index = Interlocked.Increment(ref sequence);
            var session = new Session { StartupFailure = index is 2 or 3 or 5 or 6 ? new IOException("connection lost") : null };
            sessions.Enqueue(session); return session;
        }, TimeSpan.FromMilliseconds(15));
        await service.StartAsync(SpeakerAt("same"));
        sessions.First().Fail(MiPlayCastFailureKind.TransportStall);
        await Eventually(() => sessions.Count == 4 && service.Status.State == DesktopCastState.Casting);
        Assert.Equal(IPAddress.Parse("192.0.2.9"), sessions.Last().Request!.Renderer.Address);
        await Task.Delay(20);
        sessions.Last().Fail(MiPlayCastFailureKind.TransportStall);
        await Eventually(() => sessions.Count == 7 && service.Status.State == DesktopCastState.Casting);
        Assert.Equal(6, discovery.Calls);
        Assert.False(service.CanAwaitRediscovery);
        Assert.All(sessions.ToArray()[..^1], s => Assert.Equal(1, s.Disposes));
    }

    [Fact]
    public async Task RepeatedReadyThenCloseDoesNotRenewTheRetryBudget()
    {
        using var platform = new Platform();
        var discovery = new Discovery { Speakers = [SpeakerAt("same")] };
        var sessions = new ConcurrentQueue<Session>();
        await using var service = Create(platform, discovery, () => {
            var session = new Session(); sessions.Enqueue(session); return session;
        }, TimeSpan.FromHours(1));
        await service.StartAsync(SpeakerAt("same"));
        for (var i = 1; i <= 4; i++)
        {
            sessions.Last().Fail(MiPlayCastFailureKind.TransportStall);
            if (i < 4)
                await Eventually(() => sessions.Count == i + 1 && service.Status.State == DesktopCastState.Casting);
        }
        await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(4, sessions.Count); Assert.Equal(3, discovery.Calls);
        Assert.Equal(DesktopFailure.Offline, service.Status.Failure); Assert.True(service.CanAwaitRediscovery);
    }

    [Fact]
    public async Task ExhaustedEstablishedTransportCanWaitButExplicitStopRevokesEligibility()
    {
        using var platform = new Platform(); var discovery = new Discovery(); var session = new Session();
        await using var service = Create(platform, discovery, () => session);
        await service.StartAsync(SpeakerAt("same"));
        session.Fail(MiPlayCastFailureKind.TransportStall);
        await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(DesktopFailure.Offline, service.Status.Failure);
        Assert.True(service.CanAwaitRediscovery); Assert.Equal(3, discovery.Calls);
        await service.StopAsync();
        Assert.False(service.CanAwaitRediscovery); Assert.Equal(DesktopCastState.Idle, service.Status.State);
    }

    [Fact]
    public async Task InitialConnectionFailureNeverQualifiesForAutomaticRediscovery()
    {
        using var platform = new Platform(); var discovery = new Discovery();
        var session = new Session { StartupFailure = new IOException("connection refused") };
        await using var service = Create(platform, discovery, () => session);
        await Assert.ThrowsAsync<IOException>(() => service.StartAsync(SpeakerAt("same")));
        await service.WaitForCompletionAsync();
        Assert.False(service.CanAwaitRediscovery); Assert.Equal(0, discovery.Calls);
        Assert.Equal(1, session.Disposes);
    }

    [Fact]
    public async Task CancellingSelectionRevokesRediscoveryEvenAfterTheRetryTaskHasCompleted()
    {
        using var platform = new Platform(); var discovery = new Discovery(); var session = new Session();
        using var selection = new CancellationTokenSource();
        await using var service = Create(platform, discovery, () => session);
        await service.StartAsync(SpeakerAt("same"), selection.Token);
        session.Fail(MiPlayCastFailureKind.TransportStall); await service.WaitForCompletionAsync();
        Assert.True(service.CanAwaitRediscovery);
        selection.Cancel();
        Assert.False(service.CanAwaitRediscovery);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResumeAfterRediscoveryAsync(SpeakerAt("same")));
    }

    [Fact]
    public async Task BusyTerminalReasonSurvivesBothCleanupFailuresWithoutRetrying()
    {
        using var platform = new Platform(); var discovery = new Discovery();
        var session = new Session { CleanupFailure = true };
        await using var service = Create(platform, discovery, () => session);
        await service.StartAsync(SpeakerAt("same")); session.Fail(MiPlayCastFailureKind.ReceiverBusy);
        await service.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(DesktopFailure.Busy, service.Status.Failure);
        Assert.False(service.CanAwaitRediscovery); Assert.Equal(0, discovery.Calls);
        Assert.Equal(1, session.Stops); Assert.Equal(1, session.Disposes);
    }

    [Fact]
    public async Task CleanupFailuresDoNotPreventRecoveringALostTransport()
    {
        using var platform = new Platform(); var discovery = new Discovery { Speakers = [SpeakerAt("same")] };
        var first = new Session { CleanupFailure = true }; var resumed = new Session(); var created = 0;
        await using var service = Create(platform, discovery, () => Interlocked.Increment(ref created) == 1 ? first : resumed);
        await service.StartAsync(SpeakerAt("same")); first.Fail(MiPlayCastFailureKind.TransportStall);
        await Eventually(() => resumed.Request is not null && service.Status.State == DesktopCastState.Casting);
        Assert.Equal(1, first.Stops); Assert.Equal(1, first.Disposes); Assert.Equal(1, discovery.Calls);
    }

    [Fact]
    public async Task FailedReconnectWithoutTerminalEventRetainsActualAttemptDiagnosticsAndDuration()
    {
        using var platform = new Platform(); var discovery = new Discovery { Speakers = [SpeakerAt("same")] };
        var first = new Session(); var created = 0;
        await using var service = Create(platform, discovery, () => {
            if (Interlocked.Increment(ref created) == 1) return first;
            return new Session { StartupFailure = new IOException("connection refused"),
                StartupSnapshot = new(MiPlayCastState.Connecting, "connecting", AccessUnits: 73, RtpFrames: 81) };
        });
        await service.StartAsync(SpeakerAt("same")); first.Fail(MiPlayCastFailureKind.TransportStall);
        await service.WaitForCompletionAsync();
        var diagnostic = Assert.IsType<MiPlayCastDiagnostics>(service.Status.Diagnostics);
        Assert.Equal(MiPlayCastState.Error, diagnostic.State);
        Assert.Equal(MiPlayCastFailureKind.None, diagnostic.FailureKind);
        Assert.Equal(73, diagnostic.AccessUnits); Assert.Equal(81, diagnostic.RtpFrames);
        Assert.Null(diagnostic.ReceiverReportedBitrate); Assert.Null(diagnostic.ReceiverReportedLatencyMilliseconds);
        Assert.True(service.CastDurationSeconds >= 0); Assert.True(service.CanAwaitRediscovery);
    }

    [Fact]
    public async Task CapturedLateStreamingCallbackCannotReviveATerminalAttempt()
    {
        using var platform = new Platform(); var discovery = new Discovery(); var first = new Session();
        await using var service = Create(platform, discovery, () => first);
        await service.StartAsync(SpeakerAt("same"));
        var lateReport = first.CaptureReporter();
        first.Fail(MiPlayCastFailureKind.TransportStall); await service.WaitForCompletionAsync();
        var final = service.Status;
        lateReport(new(MiPlayCastState.Streaming, "late old report", AccessUnits: 123456));
        Assert.Same(final, service.Status); Assert.Equal(DesktopCastState.Error, service.Status.State);
        Assert.True(service.CanAwaitRediscovery);
    }

    [Fact]
    public async Task BusyNotificationTakesPrecedenceOverBootstrapWrapperAndCleanupFailure()
    {
        using var platform = new Platform(); var discovery = new Discovery();
        var session = new Session { StartupKind = MiPlayCastFailureKind.ReceiverBusy,
            StartupFailure = new MiPlayBootstrapClosedException("safety", new IOException("closed")), CleanupFailure = true };
        await using var service = Create(platform, discovery, () => session);
        await Assert.ThrowsAsync<MiPlayBootstrapClosedException>(() => service.StartAsync(SpeakerAt("same")));
        Assert.Equal(DesktopFailure.Busy, service.Status.Failure);
        Assert.False(service.CanAwaitRediscovery); Assert.Equal(0, discovery.Calls); Assert.Equal(1, session.Disposes);
    }

    [Fact]
    public async Task InitialBootstrapCloseRemainsCompatibilityFailure()
    {
        using var platform = new Platform(); var discovery = new Discovery();
        var session = new Session { StartupFailure = new MiPlayBootstrapClosedException("rtsp", new IOException("peer closed")) };
        await using var service = Create(platform, discovery, () => session);
        await Assert.ThrowsAsync<MiPlayBootstrapClosedException>(() => service.StartAsync(SpeakerAt("same")));
        Assert.Equal(DesktopFailure.Compatibility, service.Status.Failure);
        Assert.Equal(0, discovery.Calls); Assert.False(service.CanAwaitRediscovery);
    }

    [Fact]
    public async Task EstablishedReceiverCanRecoverFromABootstrapCloseDuringReboot()
    {
        using var platform = new Platform(); var discovery = new Discovery { Speakers = [SpeakerAt("same")] };
        var first = new Session(); var recovered = new Session(); var created = 0;
        await using var service = Create(platform, discovery, () => Interlocked.Increment(ref created) switch {
            1 => first, 2 => new Session { StartupFailure = new MiPlayBootstrapClosedException("rtsp", new IOException("peer closed")) },
            _ => recovered
        });
        await service.StartAsync(SpeakerAt("same")); first.Fail(MiPlayCastFailureKind.TransportStall);
        await Eventually(() => recovered.Request is not null && service.Status.State == DesktopCastState.Casting);
        Assert.Equal(3, created); Assert.Equal(2, discovery.Calls);
    }

    [Fact]
    public async Task ExplicitAuthenticationFailureDuringEstablishedBootstrapDoesNotRetry()
    {
        using var platform = new Platform(); var discovery = new Discovery { Speakers = [SpeakerAt("same")] };
        var first = new Session(); var created = 0;
        await using var service = Create(platform, discovery, () => Interlocked.Increment(ref created) == 1 ? first :
            new Session { StartupFailure = new MiPlayBootstrapClosedException("SafetyAuth", new IOException("authentication rejected")) });
        await service.StartAsync(SpeakerAt("same")); first.Fail(MiPlayCastFailureKind.TransportStall);
        await service.WaitForCompletionAsync();
        Assert.Equal(DesktopFailure.Authentication, service.Status.Failure);
        Assert.Equal(1, discovery.Calls); Assert.False(service.CanAwaitRediscovery);
    }

    [Fact]
    public async Task RecoveryRestoresPauseOnlyOnTheRecoveringReceiver()
    {
        using var platform = new Platform(); var discovery = new Discovery { Speakers = [SpeakerAt("same")] };
        var first = new Session(); var recovered = new Session(); var created = 0;
        await using var service = Create(platform, discovery, () => Interlocked.Increment(ref created) == 1 ? first : recovered);
        await service.StartAsync(SpeakerAt("same")); await service.SetPlaybackPausedAsync(true);
        first.Fail(MiPlayCastFailureKind.TransportStall);
        await Eventually(() => recovered.Request is not null && service.Status.State == DesktopCastState.Paused);
        Assert.Equal(1, first.BroadcastPauseWrites);
        Assert.Equal(0, recovered.BroadcastPauseWrites); Assert.Equal(1, recovered.LocalPauseRestores);
    }

    [Fact]
    public async Task RediscoveryResumePreservesElapsedSessionAndUsesOnlyProvidedStableReceiver()
    {
        using var platform = new Platform(); var discovery = new Discovery();
        var first = new Session(); var resumed = new Session(); var created = 0;
        await using var service = Create(platform, discovery, () => Interlocked.Increment(ref created) == 1 ? first : resumed);
        await service.StartAsync(SpeakerAt("same")); await Task.Delay(30);
        first.Fail(MiPlayCastFailureKind.TransportStall); await service.WaitForCompletionAsync();
        var ended = service.CastDurationSeconds;
        Assert.True(service.CanAwaitRediscovery);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResumeAfterRediscoveryAsync(SpeakerAt("other")));
        Assert.True(service.CanAwaitRediscovery);
        await service.ResumeAfterRediscoveryAsync(SpeakerAt("same", "192.0.2.99"));
        Assert.Equal(3, discovery.Calls); // The fresh, validated endpoint is used directly.
        Assert.True(service.CastDurationSeconds >= ended);
        Assert.Equal(IPAddress.Parse("192.0.2.99"), resumed.Request!.Renderer.Address);
        Assert.False(service.CanAwaitRediscovery);
    }

    [Theory]
    [InlineData(MiPlayCastFailureKind.CaptureFailed, "capture failed", DesktopFailure.Capture)]
    [InlineData(MiPlayCastFailureKind.None, "AAC encoder exited", DesktopFailure.Encoder)]
    [InlineData(MiPlayCastFailureKind.None, "SafetyAuth incompatible", DesktopFailure.Authentication)]
    public async Task NonTransportFailuresDoNotRetryOrArmRediscovery(MiPlayCastFailureKind kind, string text, DesktopFailure expected)
    {
        using var platform = new Platform(); var discovery = new Discovery(); var session = new Session();
        await using var service = Create(platform, discovery, () => session);
        await service.StartAsync(SpeakerAt("same")); session.Fail(kind, text);
        await service.WaitForCompletionAsync();
        Assert.Equal(expected, service.Status.Failure); Assert.False(service.CanAwaitRediscovery);
        Assert.Equal(0, discovery.Calls);
    }

    private static CastService Create(Platform platform, Discovery discovery, Func<ICastSession> create,
        TimeSpan? stablePeriod = null) =>
        new(platform, discovery, create, () => "fake", TimeSpan.Zero, stablePlaybackPeriod: stablePeriod ?? TimeSpan.Zero);
    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }
    private static Speaker SpeakerAt(string id, string address = "192.0.2.1")
    {
        var uri = new Uri("http://" + address + "/"); var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
        return new(id, id, "", new(id, id, "", "", IPAddress.Parse(address), uri, endpoint, endpoint, endpoint, ""));
    }
    private sealed class Discovery : ISpeakerDiscovery
    {
        public int Calls; public IReadOnlyList<Speaker> Speakers = [];
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken token)
        { Interlocked.Increment(ref Calls); token.ThrowIfCancellationRequested(); return Task.FromResult(Speakers); }
    }
    private sealed class Platform : IDesktopAudioPlatform
    {
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => new("default", "Default");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [GetDefaultOutputDevice()];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => throw new NotSupportedException();
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }
    private sealed class Session : ICastSession
    {
        public MiPlaySystemAudioRequest? Request;
        public Exception? StartupFailure; public MiPlayCastFailureKind StartupKind;
        public MiPlayCastDiagnostics? StartupSnapshot;
        public bool CleanupFailure; public int Stops, Disposes, BroadcastPauseWrites, LocalPauseRestores;
        public bool SupportsPlaybackControl => true;
        public bool ReceiverPaused { get; private set; }
        public MiPlayCastDiagnostics Diagnostics { get; private set; } = new(MiPlayCastState.Idle, "");
        public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged;
        public Task StartAsync(MiPlaySystemAudioRequest request, CancellationToken token)
        {
            Request = request;
            if (StartupFailure is not null)
            {
                if (StartupSnapshot is { } initial) Diagnostics = initial;
                if (StartupKind != MiPlayCastFailureKind.None) Fail(StartupKind);
                return Task.FromException(StartupFailure);
            }
            Publish(new(MiPlayCastState.Streaming, "", ReceiverPaused: ReceiverPaused));
            return Task.CompletedTask;
        }
        public void Fail(MiPlayCastFailureKind kind, string text = "connection lost") =>
            Publish(new(MiPlayCastState.Error, "", LastError: text, FailureKind: kind));
        private void Publish(MiPlayCastDiagnostics diagnostic)
        { Diagnostics = diagnostic; DiagnosticsChanged?.Invoke(this, diagnostic); }
        public Action<MiPlayCastDiagnostics> CaptureReporter()
        {
            var captured = DiagnosticsChanged;
            return diagnostic => captured?.Invoke(this, diagnostic);
        }
        public Task StopAsync()
        { Stops++; return CleanupFailure ? Task.FromException(new IOException("cleanup socket closed")) : Task.CompletedTask; }
        public Task SetVolumeAsync(int volume, CancellationToken token) => Task.CompletedTask;
        public Task SetCaptureAsync(CaptureSelection selection, CancellationToken token) => Task.CompletedTask;
        public Task SetPlaybackPausedAsync(bool paused, CancellationToken token)
        { BroadcastPauseWrites++; ReceiverPaused = paused; Publish(new(MiPlayCastState.Streaming, "", ReceiverPaused: paused)); return Task.CompletedTask; }
        public Task RestoreReceiverPauseAsync(bool paused, CancellationToken token)
        { LocalPauseRestores++; ReceiverPaused = paused; Publish(new(MiPlayCastState.Streaming, "", ReceiverPaused: paused)); return Task.CompletedTask; }
        public ValueTask DisposeAsync()
        { Disposes++; return CleanupFailure ? ValueTask.FromException(new IOException("dispose socket closed")) : ValueTask.CompletedTask; }
    }
}
