using System.Diagnostics;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using MiPlay.Core.Audio;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Owns one platform capture for a multi-receiver MiPlay group. All
/// receivers share a TIME_OFFSET base and the RTP media start, while receivers on the
/// same channel route share one encoded AAC stream.
/// </summary>
public sealed class MiPlaySharedAudioSession : IAsyncDisposable
{
    private const int MaximumParticipantCount = AudioChannelRoutes.MaximumSharedRoutes;
    private readonly Lock gate = new();
    private readonly int startupParticipantCount;
    private readonly MiPlaySharedMediaCoordinator mediaCoordinator;
    private readonly MiPlaySharedAccessUnitBroadcast accessUnitBroadcast;
    private readonly MiPlaySharedSendCompletionCoordinator sendCoordinator;
    private readonly MiPlaySharedPlaybackControlCoordinator playbackControlCoordinator = new();
    private readonly MiPlayExplicitPlaybackGate explicitCapturePlaybackGate = new();
    private readonly MiPlayExplicitPlaybackGate explicitMediaPlaybackGate = new();
    private readonly SemaphoreSlim playbackTransitionGate = new(1, 1);
    private readonly MiPlaySharedOutputTimeline outputTimeline = new();
    private readonly MiPlaySharedTimeOffsetState timeOffsetState = new();
    private readonly IReadOnlyDictionary<AudioChannelRoute, MiPlaySharedRouteEncoder> routeEncoders;
    private readonly MiPlayCaptureDiscontinuityRecovery captureRecovery =
        new(PcmFrameFormat.MiPlayAac);
    private readonly IAsyncEnumerable<TheaterAudioBlock>? theaterAudio;
    private readonly IReadOnlyDictionary<AudioChannelRoute, TheaterStereoMix>? theaterMixes;
    private readonly MiPlayTheaterPlaybackReference.Publisher? theaterPlaybackPublisher;
    private CaptureHealth? theaterHealth;
    private long theaterDiscontinuities;
    private readonly CancellationTokenSource lifetime;
    private readonly bool disposeWhenEmpty;
    private readonly MiPlayEncoderOutputGate? prePlayGate;
    private int startupReadyArrivals;
    private int? basePlaybackDelayMicroseconds;
    private long prePlayDiscardedAccessUnits;
    private readonly Dictionary<int, SubscriberState> subscribers = [];
    private readonly Dictionary<AudioChannelRoute, SortedDictionary<long, MiPlayWfdAudioPacketizerSnapshot>>
        packetizerSnapshots = [];
    private TaskCompletionSource packetizerSnapshotChanged =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource openReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int nextSubscriberId;
    private int openArrivals;
    private Exception? startupFailure;
    private Task fanOutTask = Task.CompletedTask;
    private Task encodedFanOutTask = Task.CompletedTask;
    private int disposed;

    private MiPlaySharedAudioSession(
        int participantCount,
        IReadOnlyDictionary<AudioChannelRoute, MiPlaySharedRouteEncoder> routeEncoders,
        PcmFrameBuffer? sourceBuffer,
        SwitchableAudioCaptureSource? capture,
        CancellationTokenSource lifetime,
        bool drainBeforeMediaReady,
        bool disposeWhenEmpty,
        IAsyncEnumerable<TheaterAudioBlock>? theaterAudio = null,
        IReadOnlyDictionary<AudioChannelRoute, TheaterStereoMix>? theaterMixes = null,
        MiPlayTheaterPlaybackReference? playbackReference = null)
    {
        startupParticipantCount = participantCount;
        this.lifetime = lifetime;
        this.disposeWhenEmpty = disposeWhenEmpty;
        prePlayGate = drainBeforeMediaReady ? new MiPlayEncoderOutputGate() : null;
        mediaCoordinator = new MiPlaySharedMediaCoordinator(participantCount);
        accessUnitBroadcast = new MiPlaySharedAccessUnitBroadcast(MaximumParticipantCount);
        sendCoordinator = new MiPlaySharedSendCompletionCoordinator(MaximumParticipantCount);
        this.routeEncoders = routeEncoders;
        foreach (var route in routeEncoders.Keys)
        {
            packetizerSnapshots.Add(
                route,
                new SortedDictionary<long, MiPlayWfdAudioPacketizerSnapshot>
                {
                    [0] = MiPlayWfdAudioPacketizerSnapshot.Initial,
                });
        }
        SourceBuffer = sourceBuffer;
        Capture = capture;
        this.theaterAudio = theaterAudio;
        this.theaterMixes = theaterMixes;
        theaterPlaybackPublisher = playbackReference?.BeginSession();
        if (theaterAudio is not null) theaterHealth = new(DateTimeOffset.UtcNow, null, null, 0);
    }

    private PcmFrameBuffer? SourceBuffer { get; }
    private SwitchableAudioCaptureSource? Capture { get; }
    internal bool UsesTheaterAudio => theaterAudio is not null;
    internal bool HasTheaterRoute(AudioChannelRoute route) => UsesTheaterAudio && routeEncoders.ContainsKey(route);
    internal CaptureHealth CaptureHealth => Capture?.Health ?? Volatile.Read(ref theaterHealth)!;
    internal CaptureBufferHealth? CaptureBufferHealth => SourceBuffer is { } buffer
        ? new(buffer.BufferedMilliseconds, buffer.Overruns, buffer.Underruns)
        : null;
    internal bool IsAvailable { get { lock (gate) return disposed == 0 && startupFailure is null; } }
    internal long PrePlayDiscardedAccessUnits => Interlocked.Read(ref prePlayDiscardedAccessUnits);

    public static async Task<MiPlaySharedAudioSession> StartAsync(
        IAudioSourceCatalog audioSources,
        CaptureSelection selection,
        string ffmpegPath,
        int participantCount = 2,
        CancellationToken cancellationToken = default,
        IAacEncoderFactory? encoderFactory = null,
        bool drainBeforeMediaReady = false,
        bool disposeWhenEmpty = true,
        int audioBitRate = MiPlayProtocolConstants.AacBitRate,
        int? startupParticipantCount = null)
    {
        if (participantCount is < 1 or > 63)
        {
            throw new ArgumentOutOfRangeException(nameof(participantCount));
        }

        return await StartAsync(
            audioSources,
            selection,
            Enumerable.Repeat(AudioChannelRoute.Stereo, participantCount).ToArray(),
            ffmpegPath,
            cancellationToken, encoderFactory, drainBeforeMediaReady, disposeWhenEmpty, audioBitRate,
            startupParticipantCount).ConfigureAwait(false);
    }

    public static async Task<MiPlaySharedAudioSession> StartAsync(
        IAudioSourceCatalog audioSources,
        CaptureSelection selection,
        IReadOnlyList<AudioChannelRoute> participantRoutes,
        string ffmpegPath,
        CancellationToken cancellationToken = default,
        IAacEncoderFactory? encoderFactory = null,
        bool drainBeforeMediaReady = false,
        bool disposeWhenEmpty = true,
        int audioBitRate = MiPlayProtocolConstants.AacBitRate,
        int? startupParticipantCount = null)
    {
        MiPlayAudioQuality.Validate(audioBitRate);
        ArgumentNullException.ThrowIfNull(audioSources);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(participantRoutes);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        if (participantRoutes.Count is < 1 or > 63)
        {
            throw new ArgumentOutOfRangeException(nameof(participantRoutes));
        }
        if (startupParticipantCount is < 1 or > MaximumParticipantCount)
            throw new ArgumentOutOfRangeException(nameof(startupParticipantCount));
        if (participantRoutes.Any(route => !Enum.IsDefined(route) || route.IsTheater()))
        {
            throw new ArgumentOutOfRangeException(nameof(participantRoutes));
        }

        var sourceBuffer = new PcmFrameBuffer(
            AudioChannelRoute.Stereo,
            PcmFrameFormat.MiPlayAac);
        var capture = new SwitchableAudioCaptureSource(audioSources, selection);
        var routeEncoders = new Dictionary<AudioChannelRoute, MiPlaySharedRouteEncoder>();
        // Startup cancellation belongs to the joining receiver. Once started,
        // encoder lifetime belongs to the group, including after its founder leaves.
        var groupLifetime = new CancellationTokenSource();
        try
        {
            await capture.StartAsync(sourceBuffer, cancellationToken).ConfigureAwait(false);
            await sourceBuffer.PrepareForPlaybackAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            foreach (var route in participantRoutes.Distinct())
            {
                routeEncoders.Add(
                    route,
                    new MiPlaySharedRouteEncoder(
                        route,
                        ffmpegPath,
                        groupLifetime.Token,
                        encoderFactory, audioBitRate));
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new MiPlaySharedAudioSession(
                startupParticipantCount ?? participantRoutes.Count,
                routeEncoders,
                sourceBuffer,
                capture, groupLifetime, drainBeforeMediaReady, disposeWhenEmpty);
        }
        catch
        {
            groupLifetime.Cancel();
            foreach (var routeEncoder in routeEncoders.Values)
            {
                await routeEncoder.DisposeAsync().ConfigureAwait(false);
            }
            await capture.StopAsync().ConfigureAwait(false);
            await capture.DisposeAsync().ConfigureAwait(false);
            await sourceBuffer.DisposeAsync().ConfigureAwait(false);
            groupLifetime.Dispose();
            throw;
        }
    }

    internal static async Task<MiPlaySharedAudioSession> StartTheaterAsync(
        IAsyncEnumerable<TheaterAudioBlock> audio,
        IReadOnlyList<AudioChannelRoute> routes,
        string ffmpegPath,
        CancellationToken cancellationToken,
        IAacEncoderFactory? encoderFactory,
        int audioBitRate,
        IReadOnlyDictionary<AudioChannelRoute, TheaterStereoMix> mixes,
        MiPlayTheaterPlaybackReference? playbackReference = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(mixes);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        MiPlayAudioQuality.Validate(audioBitRate);
        if (routes.Count is < 1 or > MaximumParticipantCount || routes.Any(route => !route.IsTheater()))
            throw new ArgumentOutOfRangeException(nameof(routes));
        if (!new HashSet<AudioChannelRoute>(routes.Where(route => route.IsTheaterMix())).SetEquals(mixes.Keys))
            throw new ArgumentException("Each custom theater route needs exactly one stereo mix.", nameof(mixes));

        var lifetime = new CancellationTokenSource();
        var encoders = new Dictionary<AudioChannelRoute, MiPlaySharedRouteEncoder>();
        try
        {
            foreach (var route in routes.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                encoders.Add(route, new MiPlaySharedRouteEncoder(route, ffmpegPath,
                    lifetime.Token, encoderFactory, audioBitRate));
            }
            // Establish the shared media clock with one receiver. Others join that clock
            // after their own handshake and cannot cancel its startup barriers.
            return new(1, encoders, null, null, lifetime,
                drainBeforeMediaReady: true, disposeWhenEmpty: false, theaterAudio: audio, theaterMixes: mixes,
                playbackReference: playbackReference);
        }
        catch
        {
            lifetime.Cancel();
            foreach (var encoder in encoders.Values)
            {
                try { await encoder.DisposeAsync().ConfigureAwait(false); }
                catch { /* Preserve the original startup error. */ }
            }
            lifetime.Dispose();
            throw;
        }
    }

    internal MiPlaySharedAudioSubscription Subscribe(AudioChannelRoute route,
        int playbackDelayMicroseconds = MiPlayProtocolConstants.OtherNetworkPlaybackDelayMicroseconds)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (startupFailure is not null)
            {
                throw new InvalidOperationException("The shared MiPlay capture has failed.", startupFailure);
            }
            if (subscribers.Count >= MaximumParticipantCount)
            {
                throw new InvalidOperationException(
                    $"The shared MiPlay capture accepts at most {MaximumParticipantCount} receivers.");
            }

            if (!routeEncoders.ContainsKey(route))
            {
                throw new InvalidOperationException($"No shared AAC encoder was configured for {route}.");
            }
            // A member joining during the founder's handshake is also a late
            // joiner. It must not enroll in the founder's fixed-size barriers.
            var isLateJoin = nextSubscriberId >= startupParticipantCount;
            basePlaybackDelayMicroseconds ??= playbackDelayMicroseconds;
            MiPlaySharedBroadcastParticipant? accessUnitParticipant = null;
            MiPlaySharedSendParticipant? sendParticipant = null;
            if (!isLateJoin)
            {
                accessUnitParticipant = accessUnitBroadcast.Register(
                    route,
                    startAccessUnitIndex =>
                        sendParticipant = sendCoordinator.Register(startAccessUnitIndex));
            }
            var id = ++nextSubscriberId;
            var buffer = new PcmFrameBuffer(
                route.IsTheater() ? AudioChannelRoute.Stereo : route,
                PcmFrameFormat.MiPlayAac,
                maximumMilliseconds: PcmFrameBuffer.MaximumBufferMilliseconds,
                preserveFrameSequence: false);
            var state = new SubscriberState(
                id,
                route,
                buffer,
                accessUnitParticipant,
                sendParticipant,
                CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token),
                isLateJoin,
                new MiPlayReceiverTiming(basePlaybackDelayMicroseconds.Value, playbackDelayMicroseconds));
            subscribers.Add(id, state);
            if (!isLateJoin && nextSubscriberId == startupParticipantCount)
            {
                SourceBuffer?.TrimToLatest(1);
                fanOutTask = Task.Run(() => UsesTheaterAudio
                    ? RunTheaterFanOutAsync(lifetime.Token)
                    : RunFanOutAsync(lifetime.Token));
                encodedFanOutTask = Task.Run(() => RunEncodedFanOutAsync(lifetime.Token));
            }
            return new MiPlaySharedAudioSubscription(
                this,
                state);
        }
    }

    public async Task SetCaptureSelectionAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ThrowIfDisposed();
        if (Capture is null)
            throw new InvalidOperationException("影院模式的输入由共享 DSP 管理。");
        if (!Equals(Capture.Selection, selection))
        {
            await Capture.SwitchAsync(selection, cancellationToken).ConfigureAwait(false);
        }
    }

    internal LatencyProbePlayback ScheduleLatencyProbe()
    {
        ThrowIfDisposed();
        return (SourceBuffer ?? throw new InvalidOperationException("请通过影院音频源播放声道测试信号。"))
            .ScheduleLatencyProbe();
    }

    private async Task RunFanOutAsync(CancellationToken cancellationToken)
    {
        var capture = Capture!;
        var sourceBuffer = SourceBuffer!;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await explicitCapturePlaybackGate.WaitUntilResumedAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (capture.LastFailure is { } failure)
                    throw new global::MiPlay.Desktop.Services.AudioCaptureException("系统音频采集已中断。", failure);
                var frame = await sourceBuffer.ReadFrameWithTimingOrSilenceAsync(cancellationToken)
                    .ConfigureAwait(false);
                // The tablet keeps the encoder input frame count continuous during
                // capture recovery. Forward the complete zero frame to every route
                // instead of letting each receiver create a different gap.
                SubscriberState[] activeSubscribers;
                lock (gate)
                {
                    activeSubscribers = [.. subscribers.Values];
                }
                if (activeSubscribers.Length == 0 && disposeWhenEmpty)
                {
                    return;
                }
                var recovered = captureRecovery.Recover(frame);
                await FanOutFramePreservingSequenceAsync(
                    recovered,
                    routeEncoders.Values.Select(value => value.PcmBuffer).ToArray(),
                    cancellationToken).ConfigureAwait(false);
                foreach (var subscriber in activeSubscribers)
                {
                    try
                    {
                        // This queue feeds per-receiver signal diagnostics only.
                        // A receiver still handshaking must never block live AAC.
                        subscriber.PcmBuffer.Write(recovered.Bytes,
                            recovered.PresentationTimeMicroseconds,
                            recovered.ReanchorPresentationTimeline,
                            recovered.CaptureDiscontinuity);
                    }
                    catch (OperationCanceledException) when (subscriber.Lifetime.IsCancellationRequested)
                    {
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Fail(exception);
            throw;
        }
    }

    private async Task RunTheaterFanOutAsync(CancellationToken cancellationToken)
    {
        try
        {
            var projectionOriginPublisher = theaterPlaybackPublisher;
            await foreach (var frame in MiPlayTheaterPcmProjection.ProjectAsync(
                theaterAudio!, routeEncoders.Keys.ToArray(), cancellationToken, theaterMixes).ConfigureAwait(false))
            {
                await explicitCapturePlaybackGate.WaitUntilResumedAsync(cancellationToken).ConfigureAwait(false);
                projectionOriginPublisher?.SetProjectionOrigin(frame.FirstSample, frame.PresentationTimeMicroseconds);
                projectionOriginPublisher = null;
                if (frame.Discontinuity) Interlocked.Increment(ref theaterDiscontinuities);
                var health = CaptureHealth;
                var now = DateTimeOffset.UtcNow;
                var audible = frame.Routes.Values.Any(bytes => bytes.AsSpan().ContainsAnyExcept((byte)0));
                Volatile.Write(ref theaterHealth, health with
                {
                    LastPacketAt = now,
                    LastAudiblePacketAt = audible ? now : health.LastAudiblePacketAt,
                    PacketCount = health.PacketCount + 1,
                });

                SubscriberState[] activeSubscribers;
                lock (gate) activeSubscribers = [.. subscribers.Values];
                foreach (var pair in frame.Routes)
                {
                    await routeEncoders[pair.Key].PcmBuffer.WritePreservingSequenceAsync(
                        new(pair.Value, frame.PresentationTimeMicroseconds,
                            ReanchorPresentationTimeline: frame.Discontinuity), cancellationToken).ConfigureAwait(false);
                }
                foreach (var subscriber in activeSubscribers)
                {
                    subscriber.PcmBuffer.Write(frame.Routes[subscriber.Route], frame.PresentationTimeMicroseconds,
                        frame.Discontinuity);
                }
            }
            throw new EndOfStreamException("影院 DSP 音频输入已结束。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Fail(new global::MiPlay.Desktop.Services.AudioCaptureException("影院 DSP 音频输入已中断。", exception));
            throw;
        }
    }

    internal static void FanOutFrame(
        PcmFrameRead frame,
        IReadOnlyList<PcmFrameBuffer> destinations)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        foreach (var destination in destinations)
        {
            destination.Write(
                frame.Bytes,
                frame.PresentationTimeMicroseconds,
                frame.ReanchorPresentationTimeline);
        }
    }

    private async Task RunEncodedFanOutAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var routeAccessUnits = new Dictionary<AudioChannelRoute, MiPlayEncodedAccessUnit>();
                foreach (var pair in routeEncoders)
                {
                    routeAccessUnits.Add(
                        pair.Key,
                        await pair.Value.ReadAsync(cancellationToken).ConfigureAwait(false));
                }
                var presentationTimeMicroseconds = routeAccessUnits.Values
                    .Max(value => value.PresentationTimeMicroseconds);
                if (prePlayGate is not null &&
                    routeAccessUnits.Values.Any(value => !prePlayGate.ShouldPublish(value.PresentationTimeMicroseconds)))
                {
                    Interlocked.Increment(ref prePlayDiscardedAccessUnits);
                    continue;
                }
                var reanchorPresentationTimeline = routeAccessUnits.Values
                    .Select(value => value.ReanchorPresentationTimeline)
                    .Distinct()
                    .Single();

                var synchronizedRouteAccessUnits = routeAccessUnits.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value with
                    {
                        PresentationTimeMicroseconds = presentationTimeMicroseconds,
                        ReanchorPresentationTimeline = reanchorPresentationTimeline,
                    });
                await accessUnitBroadcast.PublishAsync(
                        synchronizedRouteAccessUnits,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Fail(exception);
            throw;
        }
    }

    internal static async Task FanOutFramePreservingSequenceAsync(
        PcmFrameRead frame,
        IReadOnlyList<PcmFrameBuffer> destinations,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        foreach (var destination in destinations)
        {
            await destination.WritePreservingSequenceAsync(frame, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task SynchronizeOpenAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (startupFailure is not null)
            {
                throw new InvalidOperationException("The shared MiPlay capture failed.", startupFailure);
            }
            openArrivals++;
            if (openArrivals > startupParticipantCount)
            {
                throw new InvalidOperationException("A receiver entered shared Open synchronization more than once.");
            }
            if (openArrivals == startupParticipantCount)
            {
                openReady.TrySetResult();
            }
        }
        await openReady.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PrepareMediaStartupAsync(
        SubscriberState subscriber,
        CancellationToken cancellationToken)
    {
        if (!subscriber.IsLateJoin)
        {
            lock (gate)
            {
                if (++startupReadyArrivals == startupParticipantCount)
                    prePlayGate?.TryArm(MiPlayWfdMediaClock.ConvertStopwatchTicksToMicroseconds(
                        Stopwatch.GetTimestamp(), Stopwatch.Frequency));
            }
            return;
        }

        // A late sender is not part of the original TIME_OFFSET/media/runway
        // barriers. Wait passively for those participants to finish before
        // reading retained output timestamps. Canceling this late sender must
        // not fail the already-starting shared group.
        await mediaCoordinator.WaitUntilMediaReadyAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task PrepareLateJoinReplayAsync(SubscriberState subscriber, CancellationToken cancellationToken)
    {
        // Snapshot only after the receiver finishes its handshake. Capturing
        // this window before RTSP readiness can leave it older than the retained
        // output timestamps by the time the first media packet is written.
        if (!subscriber.IsLateJoin) throw new InvalidOperationException("Only late members need replay.");
        lock (gate)
        {
            if (UsesTheaterAudio && !subscribers.Values.Any(member => member.AccessUnitParticipant is not null))
                throw new InvalidOperationException("所有影院音箱均已离线，请重新开启影院播放。");
        }
        // A published/prefetched AU may not have a final output timestamp yet.
        // Replay only completed sends, so it cannot advance the live clock.
        await sendCoordinator.WaitForCompletedFrameAsync(
            MiPlaySharedStartupAccessUnitBuffer.LateJoinRequiredAccessUnitCount - 1,
            cancellationToken).ConfigureAwait(false);
        var replay = await accessUnitBroadcast.SnapshotHistoryAsync(
                subscriber.Route,
                MiPlaySharedStartupAccessUnitBuffer.LateJoinRequiredAccessUnitCount,
                cancellationToken, () => sendCoordinator.LastCompletedIndex)
            .ConfigureAwait(false);
        lock (gate)
        {
            ThrowIfDisposed();
            if (!subscribers.ContainsKey(subscriber.Id))
            {
                throw new OperationCanceledException(
                    "The late MiPlay receiver left before its replay window was prepared.");
            }
            subscriber.SetReplay(replay);
        }
    }

    private ValueTask<MiPlaySharedIndexedAccessUnit> ReadIndexedAccessUnitAsync(
        SubscriberState subscriber,
        CancellationToken cancellationToken)
    {
        MiPlaySharedBroadcastParticipant participant;
        lock (gate)
        {
            if (subscriber.TryTakeReplay(out var replay))
            {
                return ValueTask.FromResult(replay);
            }
            if (subscriber.AccessUnitParticipant is null)
            {
                MiPlaySharedSendParticipant? sendParticipant = null;
                var accessUnitParticipant = accessUnitBroadcast.Register(
                    subscriber.Route,
                    startAccessUnitIndex =>
                        sendParticipant = sendCoordinator.Register(startAccessUnitIndex));
                subscriber.Activate(accessUnitParticipant, sendParticipant!.Value);
            }
            participant = subscriber.AccessUnitParticipant ??
                throw new InvalidOperationException("The MiPlay receiver did not join live media.");
        }
        return accessUnitBroadcast.ReadIndexedAsync(participant, cancellationToken);
    }

    private async Task<MiPlayWfdAudioPacketizer> CreatePacketizerAsync(
        AudioChannelRoute route,
        long accessUnitIndex,
        ulong initialProgramClockReference90Khz,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            Task waitTask;
            lock (gate)
            {
                if (packetizerSnapshots[route].TryGetValue(accessUnitIndex, out var snapshot))
                {
                    return new MiPlayWfdAudioPacketizer(
                        snapshot,
                        initialProgramClockReference90Khz);
                }
                waitTask = packetizerSnapshotChanged.Task;
            }
            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void RecordPacketizerSnapshot(
        AudioChannelRoute route,
        long nextAccessUnitIndex,
        MiPlayWfdAudioPacketizerSnapshot snapshot)
    {
        TaskCompletionSource changed;
        lock (gate)
        {
            var snapshots = packetizerSnapshots[route];
            if (snapshots.TryGetValue(nextAccessUnitIndex, out var existing))
            {
                if (existing != snapshot)
                {
                    throw new InvalidOperationException(
                        $"Shared MiPlay receivers on {route} disagreed about packetizer state at " +
                        $"access unit {nextAccessUnitIndex}.");
                }
                return;
            }
            snapshots.Add(nextAccessUnitIndex, snapshot);
            while (snapshots.Count > MiPlaySharedAccessUnitBroadcast.RetainedAccessUnitCount + 1)
            {
                snapshots.Remove(snapshots.Keys.First());
            }
            changed = packetizerSnapshotChanged;
            packetizerSnapshotChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    private void Fail(Exception exception)
    {
        lock (gate)
        {
            FailLocked(exception);
        }
    }

    private void RegisterPlaybackControl(
        SubscriberState subscriber,
        Func<MiPlaySharedPlaybackControlRequest, CancellationToken, Task> enqueue)
    {
        ArgumentNullException.ThrowIfNull(enqueue);
        lock (gate)
        {
            if (!subscribers.TryGetValue(subscriber.Id, out var current) ||
                !ReferenceEquals(current, subscriber))
            {
                throw new InvalidOperationException(
                    "The MiPlay receiver left before its playback control became ready.");
            }
            playbackControlCoordinator.Register(subscriber.Id, enqueue);
        }
    }

    private void UnregisterPlaybackControl(SubscriberState subscriber)
    {
        lock (gate)
        {
            if (subscribers.TryGetValue(subscriber.Id, out var current) &&
                ReferenceEquals(current, subscriber))
            {
                playbackControlCoordinator.Unregister(subscriber.Id);
            }
        }
    }

    private async Task BroadcastPlaybackControlAsync(
        MiPlaySharedPlaybackControlCommand command,
        CancellationToken cancellationToken,
        bool preserveMediaTimeline = false)
    {
        await playbackTransitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!preserveMediaTimeline)
            {
                switch (command)
                {
                    case MiPlaySharedPlaybackControlCommand.Pause:
                        // Capture stops before the receiver Pause fan-out, matching
                        // CaptureService.PauseMirror -> PauseCaptureAudio -> pause.
                        explicitCapturePlaybackGate.Pause();
                        explicitMediaPlaybackGate.Pause();
                        if (Capture is not null) await Capture.PauseAsync(cancellationToken).ConfigureAwait(false);
                        SourceBuffer?.TrimToLatest(0);
                        break;
                    case MiPlaySharedPlaybackControlCommand.Resume:
                        // Drop pre-Pause PCM, restart capture, and only then wake
                        // encoder input and send the receiver Resume pair.
                        SourceBuffer?.TrimToLatest(0);
                        if (Capture is not null) await Capture.ResumeAsync(cancellationToken).ConfigureAwait(false);
                        explicitCapturePlaybackGate.Resume();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(command));
                }
            }

            await playbackControlCoordinator.BroadcastAsync(
                    command,
                    cancellationToken,
                    preserveMediaTimeline)
                .ConfigureAwait(false);
            if (!preserveMediaTimeline &&
                command is MiPlaySharedPlaybackControlCommand.Resume)
            {
                // multiAudioSender remains in state 3 while capture restarts;
                // only state 2 accepts WritePacket after receiver Resume.
                explicitMediaPlaybackGate.Resume();
            }
        }
        finally
        {
            playbackTransitionGate.Release();
        }
    }

    private async ValueTask RemoveSubscriberAsync(int id)
    {
        SubscriberState? subscriber;
        var disposeSession = false;
        var failStartup = false;
        lock (gate)
        {
            if (subscribers.Remove(id, out subscriber))
            {
                if (!openReady.Task.IsCompletedSuccessfully || !mediaCoordinator.IsMediaReady)
                {
                    failStartup = !subscriber.IsLateJoin;
                }
                disposeSession = disposeWhenEmpty && subscribers.Count == 0;
            }
        }
        if (subscriber is not null)
        {
            playbackControlCoordinator.Unregister(subscriber.Id);
            subscriber.Lifetime.Cancel();
            if (subscriber.AccessUnitParticipant is { } accessUnitParticipant)
            {
                accessUnitBroadcast.Unregister(accessUnitParticipant);
            }
            if (subscriber.SendParticipant is { } sendParticipant)
            {
                sendCoordinator.Unregister(sendParticipant);
            }
        }
        if (failStartup)
        {
            Fail(new OperationCanceledException(
                "A receiver left before shared MiPlay media startup completed."));
        }
        if (subscriber is not null)
        {
            await subscriber.PcmBuffer.DisposeAsync().ConfigureAwait(false);
            subscriber.Lifetime.Dispose();
        }
        if (disposeSession)
        {
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    private void FailLocked(Exception exception)
    {
        if (startupFailure is not null)
        {
            return;
        }
        startupFailure = exception;
        mediaCoordinator.Fail(exception);
        accessUnitBroadcast.Fail(exception);
        sendCoordinator.Fail(exception);
        openReady.TrySetException(exception);
        packetizerSnapshotChanged.TrySetException(exception);
        foreach (var subscriber in subscribers.Values)
        {
            subscriber.Lifetime.Cancel();
            subscriber.PcmBuffer.Complete();
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        theaterPlaybackPublisher?.Dispose();
        lifetime.Cancel();
        var disposedException = new OperationCanceledException(
            "The shared MiPlay session was disposed.");
        mediaCoordinator.Fail(disposedException);
        accessUnitBroadcast.Fail(disposedException);
        sendCoordinator.Fail(disposedException);
        try
        {
            await Task.WhenAll(fanOutTask, encodedFanOutTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch
        {
            // The same capture failure was already surfaced to the subscribers.
        }

        SubscriberState[] activeSubscribers;
        lock (gate)
        {
            activeSubscribers = [.. subscribers.Values];
            subscribers.Clear();
        }
        foreach (var subscriber in activeSubscribers)
        {
            subscriber.Lifetime.Cancel();
            if (subscriber.AccessUnitParticipant is { } accessUnitParticipant)
            {
                accessUnitBroadcast.Unregister(accessUnitParticipant);
            }
            if (subscriber.SendParticipant is { } sendParticipant)
            {
                sendCoordinator.Unregister(sendParticipant);
            }
            await subscriber.PcmBuffer.DisposeAsync().ConfigureAwait(false);
            subscriber.Lifetime.Dispose();
        }
        try
        {
            // Dispose every encoder even if one already failed. Its failure is
            // delivered to the runners; it must not leave capture/muting alive.
            await Task.WhenAll(routeEncoders.Values.Select(async encoder =>
            {
                try { await encoder.DisposeAsync().ConfigureAwait(false); }
                catch { /* already surfaced through the shared pipeline */ }
            })).ConfigureAwait(false);
        }
        finally
        {
            try { if (Capture is not null) await Capture.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (SourceBuffer is not null) await SourceBuffer.DisposeAsync().ConfigureAwait(false);
                playbackTransitionGate.Dispose();
                lifetime.Dispose();
            }
        }
    }

    internal sealed class MiPlaySharedAudioSubscription : IAsyncDisposable
    {
        private readonly MiPlaySharedAudioSession owner;
        private readonly SubscriberState state;
        private int openSynchronized;
        private int disposed;

        internal MiPlaySharedAudioSubscription(
            MiPlaySharedAudioSession owner,
            SubscriberState state)
        {
            this.owner = owner;
            this.state = state;
        }

        internal PcmFrameBuffer PcmBuffer => state.PcmBuffer;
        internal int BufferedAccessUnits =>
            state.ReplayCount + (state.AccessUnitParticipant is { } participant
                ? owner.accessUnitBroadcast.BufferedCount(participant)
                : 0);
        internal long AccessUnitStarvationCount =>
            state.AccessUnitParticipant is { } participant
                ? owner.accessUnitBroadcast.StarvationCount(participant)
                : 0;
        internal bool IsLateJoin => state.IsLateJoin;
        internal long CaptureDiscontinuityCount => owner.captureRecovery.DiscontinuityCount +
            Interlocked.Read(ref owner.theaterDiscontinuities);
        internal long RecoverySilenceFrameCount => owner.captureRecovery.ReplacedSilenceFrameCount;
        internal int EncoderPendingInputFrames => owner.routeEncoders[state.Route].PendingInputFrames;
        internal int EncoderBufferedAccessUnits => owner.routeEncoders[state.Route].BufferedAccessUnits;
        internal long EncoderInputSilenceFrames => owner.routeEncoders[state.Route].PcmBuffer.Underruns;
        internal long PrePlayDiscardedAccessUnits => owner.PrePlayDiscardedAccessUnits;

        public Task SynchronizeOpenAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref openSynchronized, 1) != 0)
            {
                throw new InvalidOperationException("Open synchronization is single-use per receiver.");
            }
            return state.IsLateJoin
                ? Task.CompletedTask
                : owner.SynchronizeOpenAsync(cancellationToken);
        }

        internal Task PrepareMediaStartupAsync(CancellationToken cancellationToken) =>
            owner.PrepareMediaStartupAsync(state, cancellationToken);

        internal Task PrepareLateJoinReplayAsync(CancellationToken cancellationToken) =>
            owner.PrepareLateJoinReplayAsync(state, cancellationToken);

        internal long StartupAccessUnitIndex => state.ReplayStartAccessUnitIndex ?? 0;

        public async Task<ulong> SynchronizeTimeOffsetAsync(
            ulong candidate,
            CancellationToken cancellationToken)
        {
            if (state.IsLateJoin)
            {
                return state.Timing.ToReceiver(owner.timeOffsetState.GetCurrent());
            }

            var synchronized = await owner.mediaCoordinator.SynchronizeTimeOffsetAsync(
                    state.Id,
                    state.Timing.ToGroup(candidate),
                    cancellationToken)
                .ConfigureAwait(false);
            return state.Timing.ToReceiver(owner.timeOffsetState.Initialize(synchronized));
        }

        internal ulong PrepareRuntimeTimeOffsetUpdate(
            MiPlaySharedTimeOffsetUpdateKey key,
            ulong candidate) => state.Timing.ToReceiver(
                owner.timeOffsetState.PrepareRuntimeUpdate(key, state.Timing.ToGroup(candidate)));

        internal void CommitRuntimeTimeOffsetUpdate(
            MiPlaySharedTimeOffsetUpdateKey key,
            ulong value) => owner.timeOffsetState.CommitRuntimeUpdate(key, state.Timing.ToGroup(value));

        internal void RegisterPlaybackControl(
            Func<MiPlaySharedPlaybackControlRequest, CancellationToken, Task> enqueue) =>
            owner.RegisterPlaybackControl(state, enqueue);

        internal void UnregisterPlaybackControl() => owner.UnregisterPlaybackControl(state);

        internal Task BroadcastPlaybackControlAsync(
            MiPlaySharedPlaybackControlCommand command,
            CancellationToken cancellationToken) =>
            owner.BroadcastPlaybackControlAsync(command, cancellationToken);

        internal Task BroadcastReceiverPlaybackControlAsync(
            MiPlaySharedPlaybackControlCommand command,
            CancellationToken cancellationToken) =>
            owner.BroadcastPlaybackControlAsync(
                command,
                cancellationToken,
                preserveMediaTimeline: true);

        internal Task WaitUntilMediaResumedAsync(CancellationToken cancellationToken) =>
            owner.explicitMediaPlaybackGate.WaitUntilResumedAsync(cancellationToken);

        public Task<long> SynchronizeMediaAsync(
            ulong timeOffset,
            CancellationToken cancellationToken) =>
            state.IsLateJoin
                ? Task.FromResult(Stopwatch.GetTimestamp())
                : owner.mediaCoordinator.SynchronizeMediaAsync(
                    state.Id,
                    state.Timing.ToGroup(timeOffset),
                    cancellationToken);

        public Task<long> SynchronizeAccessUnitRunwayAsync(
            CancellationToken cancellationToken) =>
            state.IsLateJoin
                ? Task.FromResult(Stopwatch.GetTimestamp())
                : owner.mediaCoordinator.SynchronizeAccessUnitRunwayAsync(
                    state.Id,
                    cancellationToken);

        internal MiPlayOutputTimestamp GetOutputTimestamp(long accessUnitIndex, bool joiningLive = false)
        {
            if (!owner.mediaCoordinator.IsMediaReady)
            {
                throw new InvalidOperationException("The shared media session must be ready before output PTS starts.");
            }
            return owner.outputTimeline.GetTimestamp(
                accessUnitIndex,
                MiPlayWfdMediaClock.ConvertStopwatchTicksToMicroseconds(
                    Stopwatch.GetTimestamp(), Stopwatch.Frequency),
                allowForwardGap: state.IsLateJoin && joiningLive);
        }

        internal uint RecoverOutputAfterSend(long completedAccessUnitIndex, ulong completedMicroseconds) =>
            owner.outputTimeline.RecoverAfterSend(completedAccessUnitIndex, completedMicroseconds);

        internal long? GetTheaterPlaybackRevision() => owner.theaterPlaybackPublisher is null
            ? null
            : owner.timeOffsetState.GetCurrentWithRevision().Revision;

        internal void PublishTheaterPlaybackReference(long accessUnitIndex, ulong projectionMicroseconds,
            MiPlayOutputTimestamp outputTimestamp, long packetizationRevision, long publishedTimestamp)
        {
            if (owner.theaterPlaybackPublisher is not { } publisher) return;

            var (timeOffsetMicroseconds, timeOffsetRevision) = owner.timeOffsetState.GetCurrentWithRevision();
            if (packetizationRevision != timeOffsetRevision)
                return;

            publisher.Publish(accessUnitIndex, projectionMicroseconds, outputTimestamp, timeOffsetMicroseconds,
                timeOffsetRevision, publishedTimestamp);
        }

        public ValueTask<MiPlayEncodedAccessUnit> ReadAccessUnitAsync(
            CancellationToken cancellationToken) => ReadEncodedAsync(cancellationToken);

        private async ValueTask<MiPlayEncodedAccessUnit> ReadEncodedAsync(
            CancellationToken cancellationToken) =>
            (await ReadIndexedAccessUnitAsync(cancellationToken).ConfigureAwait(false)).AccessUnit;

        internal ValueTask<MiPlaySharedIndexedAccessUnit> ReadIndexedAccessUnitAsync(
            CancellationToken cancellationToken) =>
            owner.ReadIndexedAccessUnitAsync(state, cancellationToken);

        internal Task<MiPlayWfdAudioPacketizer> CreatePacketizerAsync(
            long accessUnitIndex,
            ulong initialProgramClockReference90Khz,
            CancellationToken cancellationToken) =>
            owner.CreatePacketizerAsync(
                state.Route,
                accessUnitIndex,
                initialProgramClockReference90Khz,
                cancellationToken);

        internal void RecordPacketizerSnapshot(
            long nextAccessUnitIndex,
            MiPlayWfdAudioPacketizerSnapshot snapshot) =>
            owner.RecordPacketizerSnapshot(state.Route, nextAccessUnitIndex, snapshot);

        internal Task<long?> WaitForSendTurnAsync(long accessUnitIndex, CancellationToken cancellationToken) =>
            state.SendParticipant is { } participant
                ? owner.sendCoordinator.WaitForTurnAsync(participant, accessUnitIndex, cancellationToken)
                : throw new InvalidOperationException("The receiver has not joined live media.");

        public Task<MiPlaySharedSendCompletion> SynchronizeSendCompletionAsync(
            long accessUnitIndex,
            long mediaWriteCompletedAt,
            double sendGapMilliseconds,
            long mediaStartedAt,
            long stopwatchFrequency,
            bool captureTimelineReanchored,
            CancellationToken cancellationToken) =>
            state.SendParticipant is { } participant
                ? owner.sendCoordinator.SynchronizeAsync(
                participant,
                accessUnitIndex,
                mediaWriteCompletedAt,
                sendGapMilliseconds,
                mediaStartedAt,
                stopwatchFrequency,
                captureTimelineReanchored,
                cancellationToken)
                : throw new InvalidOperationException(
                    "A late MiPlay receiver cannot enter the send barrier before joining live media.");

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                await owner.RemoveSubscriberAsync(state.Id).ConfigureAwait(false);
            }
        }
    }

    internal sealed class SubscriberState(
        int id,
        AudioChannelRoute route,
        PcmFrameBuffer pcmBuffer,
        MiPlaySharedBroadcastParticipant? accessUnitParticipant,
        MiPlaySharedSendParticipant? sendParticipant,
        CancellationTokenSource lifetime,
        bool isLateJoin,
        MiPlayReceiverTiming timing)
    {
        private readonly Queue<MiPlaySharedIndexedAccessUnit> replay = [];
        public int Id { get; } = id;
        public AudioChannelRoute Route { get; } = route;
        public PcmFrameBuffer PcmBuffer { get; } = pcmBuffer;
        public MiPlaySharedBroadcastParticipant? AccessUnitParticipant { get; private set; } =
            accessUnitParticipant;
        public MiPlaySharedSendParticipant? SendParticipant { get; private set; } = sendParticipant;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public bool IsLateJoin { get; } = isLateJoin;
        public MiPlayReceiverTiming Timing { get; } = timing;
        public long? ReplayStartAccessUnitIndex { get; private set; }
        public int ReplayCount => replay.Count;

        public void SetReplay(IReadOnlyList<MiPlaySharedIndexedAccessUnit> accessUnits)
        {
            if (!IsLateJoin || replay.Count != 0 || ReplayStartAccessUnitIndex is not null)
            {
                throw new InvalidOperationException("The late MiPlay replay window is single-use.");
            }
            ReplayStartAccessUnitIndex = accessUnits[0].AccessUnitIndex;
            foreach (var accessUnit in accessUnits)
            {
                replay.Enqueue(accessUnit);
            }
        }

        public bool TryTakeReplay(out MiPlaySharedIndexedAccessUnit accessUnit) =>
            replay.TryDequeue(out accessUnit);

        public void Activate(
            MiPlaySharedBroadcastParticipant accessUnitParticipant,
            MiPlaySharedSendParticipant sendParticipant)
        {
            if (AccessUnitParticipant is not null || SendParticipant is not null)
            {
                throw new InvalidOperationException("The MiPlay receiver already joined live media.");
            }
            AccessUnitParticipant = accessUnitParticipant;
            SendParticipant = sendParticipant;
        }
    }
}
