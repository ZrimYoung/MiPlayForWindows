using System.Runtime.InteropServices;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows.Audio.Tests;

public sealed class RecoveringWindowsCaptureTests
{
    private const int DeviceInvalidated = unchecked((int)0x88890004);
    private const int DeviceInUse = unchecked((int)0x8889000a);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private static readonly CaptureSelection Selection = new CaptureSelection.SystemMix("device", "测试设备");

    [Fact]
    public async Task WrappedInvalidationDisposesOldCaptureAndReopensWithSameDestination()
    {
        var first = new FakeCapture
        {
            Health = new CaptureHealth(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1),
                DateTimeOffset.UnixEpoch.AddSeconds(1), 13),
        };
        var replacement = new FakeCapture();
        var factory = new CaptureFactory(first, replacement);
        var oldDisposedWhenReopening = false;
        IAudioCaptureSource CreateCapture()
        {
            var next = factory.Create();
            if (ReferenceEquals(next, replacement)) oldDisposedWhenReopening = first.Disposed.Task.IsCompletedSuccessfully;
            return next;
        }
        var clock = new HeldTimeProvider();
        var destination = new PcmFrameBuffer();
        await using var source = new RecoveringWindowsCaptureSource(Selection, CreateCapture, clock, [TimeSpan.FromSeconds(1)]);
        var failures = ObserveFailure(source);
        await source.StartAsync(destination, CancellationToken.None);

        first.Fail(WrappedError(DeviceInvalidated));
        var timer = await clock.Armed.Task.WaitAsync(Timeout);
        try
        {
            Assert.True(source.IsRunning);
            Assert.Equal(first.Health.LastAudiblePacketAt, source.Health.LastAudiblePacketAt);
            Assert.Equal(first.Health.PacketCount, source.Health.PacketCount);
            Assert.Equal(0, failures.Count);
            Assert.Equal(1, factory.CreateCount);
        }
        finally { timer.Fire(); }

        Assert.Same(destination, await replacement.Started.Task.WaitAsync(Timeout));
        Assert.True(oldDisposedWhenReopening);
        Assert.True(source.IsRunning);
        Assert.Equal(0, failures.Count);
    }

    [Fact]
    public async Task InvalidatedEndpointRetryBudgetExhaustionReportsTerminalFailureOnce()
    {
        var initial = new FakeCapture();
        var retryOne = new FakeCapture(WrappedError(DeviceInvalidated));
        var lastError = WrappedError(DeviceInvalidated);
        var retryTwo = new FakeCapture(lastError);
        var factory = new CaptureFactory(initial, retryOne, retryTwo);
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create,
            retryDelays: [TimeSpan.Zero, TimeSpan.Zero]);
        var failures = ObserveFailure(source);
        await source.StartAsync(new PcmFrameBuffer(), CancellationToken.None);

        initial.Fail(WrappedError(DeviceInvalidated));
        initial.Fail(WrappedError(DeviceInvalidated));

        var firstFailure = await failures.First.Task.WaitAsync(Timeout);
        Assert.Equal(DeviceInvalidated, firstFailure.GetBaseException().HResult);
        Assert.Equal(3, factory.CreateCount);
        Assert.Equal(1, failures.Count);
        Assert.True(retryOne.Disposed.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task BusyEndpointIsRetriedOnlyWithinInvalidationEpisodeBudget()
    {
        var initial = new FakeCapture();
        var factory = new CaptureFactory(initial, new FakeCapture(WrappedError(DeviceInUse)), new FakeCapture(WrappedError(DeviceInUse)));
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create,
            retryDelays: [TimeSpan.Zero, TimeSpan.Zero]);
        var failures = ObserveFailure(source);
        await source.StartAsync(new PcmFrameBuffer(), CancellationToken.None);

        initial.Fail(WrappedError(DeviceInvalidated));

        var failure = await failures.First.Task.WaitAsync(Timeout);
        Assert.Equal(DeviceInUse, failure.GetBaseException().HResult);
        Assert.Equal(3, factory.CreateCount);
        Assert.Equal(1, failures.Count);
    }

    [Fact]
    public async Task InvalidationDuringInitialStartCanReopenWithoutPublishingAnError()
    {
        var invalid = new FakeCapture(WrappedError(DeviceInvalidated));
        var replacement = new FakeCapture();
        var factory = new CaptureFactory(invalid, replacement);
        var destination = new PcmFrameBuffer();
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create, retryDelays: [TimeSpan.Zero]);
        var failures = ObserveFailure(source);

        await source.StartAsync(destination, CancellationToken.None).WaitAsync(Timeout);

        Assert.True(invalid.Disposed.Task.IsCompletedSuccessfully);
        Assert.Same(destination, await replacement.Started.Task.WaitAsync(Timeout));
        Assert.True(source.IsRunning);
        Assert.Equal(2, factory.CreateCount);
        Assert.Equal(0, failures.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonInvalidationDoesNotStartRecovery(bool deviceInUse)
    {
        var initial = new FakeCapture();
        var factory = new CaptureFactory(initial);
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create, retryDelays: [TimeSpan.Zero]);
        var failures = ObserveFailure(source);
        await source.StartAsync(new PcmFrameBuffer(), CancellationToken.None);

        var error = deviceInUse ? WrappedError(DeviceInUse) : new IOException("ordinary capture failure");
        initial.Fail(error);

        Assert.Same(error.GetBaseException(), (await failures.First.Task.WaitAsync(Timeout)).GetBaseException());
        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(1, failures.Count);
    }

    [Fact]
    public async Task OrdinaryStartupFailureRemainsStartResultAndIsNotRetried()
    {
        var error = new IOException("ordinary startup failure");
        var initial = new FakeCapture(error);
        var factory = new CaptureFactory(initial);
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create, retryDelays: [TimeSpan.Zero]);
        var failures = ObserveFailure(source);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => source.StartAsync(new PcmFrameBuffer(), CancellationToken.None));

        Assert.Same(error, failure.GetBaseException());
        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(0, failures.Count);
        Assert.False(source.IsRunning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingDuringBackoffDoesNotReopenOrReportFailure(bool dispose)
    {
        var initial = new FakeCapture();
        var factory = new CaptureFactory(initial);
        var clock = new HeldTimeProvider();
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create, clock, [TimeSpan.FromMinutes(1)]);
        var failures = ObserveFailure(source);
        await source.StartAsync(new PcmFrameBuffer(), CancellationToken.None);

        initial.Fail(WrappedError(DeviceInvalidated));
        var timer = await clock.Armed.Task.WaitAsync(Timeout);
        try
        {
            var close = dispose ? source.DisposeAsync().AsTask() : source.StopAsync();
            await close.WaitAsync(Timeout);
        }
        finally { timer.Fire(); }

        initial.Fail(WrappedError(DeviceInvalidated));
        Assert.False(source.IsRunning);
        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(0, failures.Count);
    }

    [Fact]
    public async Task StoppingCancelsAnInFlightReplacementWithoutAnotherAttempt()
    {
        var initial = new FakeCapture();
        var allowStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new FakeCapture(waitBeforeStart: token => allowStart.Task.WaitAsync(token));
        var factory = new CaptureFactory(initial, replacement);
        await using var source = new RecoveringWindowsCaptureSource(Selection, factory.Create,
            retryDelays: [TimeSpan.Zero, TimeSpan.Zero]);
        var failures = ObserveFailure(source);
        await source.StartAsync(new PcmFrameBuffer(), CancellationToken.None);

        initial.Fail(WrappedError(DeviceInvalidated));
        try
        {
            await replacement.EnteringStart.Task.WaitAsync(Timeout);
            await source.StopAsync().WaitAsync(Timeout);
        }
        finally { allowStart.TrySetResult(); }

        Assert.True(replacement.Disposed.Task.IsCompletedSuccessfully);
        Assert.False(replacement.Started.Task.IsCompleted);
        Assert.False(source.IsRunning);
        Assert.Equal(2, factory.CreateCount);
        Assert.Equal(0, failures.Count);
    }

    [Fact]
    public async Task MutedEndpointStaysMutedAcrossRecoveryAndRestoresAfterStop()
    {
        var selection = new CaptureSelection.SystemMix("device", "测试设备", MuteLocalOutput: true);
        var initial = new FakeCapture();
        var replacement = new FakeCapture();
        var factory = new CaptureFactory(initial, replacement);
        var mute = new FakeMuteControl();
        var inner = new RecoveringWindowsCaptureSource(selection, factory.Create, retryDelays: [TimeSpan.Zero]);
        await using var source = new WindowsMutedCaptureSource(selection, inner, new EndpointMuteCoordinator(_ => mute));
        var failures = ObserveFailure(source);
        var destination = new PcmFrameBuffer();
        await source.StartAsync(destination, CancellationToken.None);

        initial.Fail(WrappedError(DeviceInvalidated));
        Assert.Same(destination, await replacement.Started.Task.WaitAsync(Timeout));

        Assert.True(mute.Muted);
        Assert.Equal([true], mute.Writes);
        Assert.True(source.IsRunning);
        await source.StopAsync().WaitAsync(Timeout);

        Assert.False(mute.Muted);
        Assert.Equal([true, false], mute.Writes);
        Assert.Equal(0, failures.Count);
    }

    private static CaptureFailureObservation ObserveFailure(IAudioCaptureSource source)
    {
        var observation = new CaptureFailureObservation();
        source.CaptureFailed += (_, error) => observation.Add(error);
        return observation;
    }

    private static IOException WrappedError(int hresult) => new("wrapped WASAPI error", new COMException("WASAPI error", hresult));

    private sealed class CaptureFailureObservation
    {
        private int count;
        internal int Count => Volatile.Read(ref count);
        internal TaskCompletionSource<Exception> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Add(Exception error)
        {
            Interlocked.Increment(ref count);
            First.TrySetResult(error);
        }
    }

    private sealed class CaptureFactory(params FakeCapture[] captures)
    {
        private int createCount;
        internal int CreateCount => Volatile.Read(ref createCount);

        internal IAudioCaptureSource Create()
        {
            var index = Interlocked.Increment(ref createCount) - 1;
            if (index >= captures.Length) throw new InvalidOperationException("capture reopened unexpectedly");
            return captures[index];
        }
    }

    private sealed class FakeCapture(Exception? startFailure = null, Func<CancellationToken, Task>? waitBeforeStart = null)
        : IAudioCaptureSource
    {
        public CaptureSelection Selection => RecoveringWindowsCaptureTests.Selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; init; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed;
        internal TaskCompletionSource EnteringStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<PcmFrameBuffer> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnteringStart.TrySetResult();
            if (waitBeforeStart is not null) await waitBeforeStart(cancellationToken);
            if (startFailure is not null) throw startFailure;
            IsRunning = true;
            Started.TrySetResult(destination);
        }

        public Task StopAsync()
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsRunning = false;
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        internal void Fail(Exception error)
        {
            IsRunning = false;
            CaptureFailed?.Invoke(this, error);
        }
    }

    private sealed class HeldTimeProvider : TimeProvider
    {
        internal TaskCompletionSource<HeldTimer> Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new HeldTimer(callback, state);
            Armed.TrySetResult(timer);
            return timer;
        }

        internal sealed class HeldTimer(TimerCallback callback, object? state) : ITimer
        {
            private int closed;

            internal void Fire()
            {
                if (Interlocked.Exchange(ref closed, 1) == 0) callback(state);
            }

            public void Dispose() => Interlocked.Exchange(ref closed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => Volatile.Read(ref closed) == 0;
        }
    }

    private sealed class FakeMuteControl : IEndpointMuteControl
    {
        public bool Muted { get; private set; }
        public event Action<EndpointMuteNotification>? Changed;
        internal List<bool> Writes { get; } = [];

        public void SetMute(bool muted, Guid eventContext)
        {
            Muted = muted;
            Writes.Add(muted);
            Changed?.Invoke(new(muted, eventContext));
        }

        public void Dispose() { }
    }
}
