using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Core.Audio;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class TheaterCastGroupTests
{
    [Fact]
    public async Task SuccessfulUnifiedPlaybackWritesBoundedSafeStreamingDiagnostics()
    {
        var directory = Directory.CreateTempSubdirectory("miplay-theater-streaming-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var receiver = Speaker("system-native", 11);
            var transport = new Transport();
            var timing = new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "private track", ProtocolEvidence: "private protocol")
            {
                MediaTrackGeneration = 2,
                MediaTrackObservedAtStopwatchTicks = 500,
                MaximumCaptureTimestampDeviationMilliseconds = 23.5,
                SharedOutputPtsCorrectionMicroseconds = 260,
                SharedOutputTransportAdvance90Khz = 510,
            };
            transport.ReportStreaming(timing);
            using var platform = new Output();
            await using (var group = new TheaterCastGroup(platform, new Discovery(receiver), () => transport,
                () => "fake", new EncoderFactory(), new DesktopStore(directory.FullName)))
            {
                await group.StartAsync(Input(), [new(receiver.Id, TheaterSpeakerRole.FrontCenter, 1150)],
                    [receiver], cancellationToken: timeout.Token);
                for (var count = 1; count < 100; count++)
                    transport.ReportStreaming(timing with { AccessUnits = count });
            }
            var lines = await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "diagnostics.jsonl"));
            var line = Assert.Single(lines);
            Assert.DoesNotContain("private", line);
            using var sample = JsonDocument.Parse(line);
            Assert.Equal("theater-audio", sample.RootElement.GetProperty("category").GetString());
            Assert.Equal("Casting", sample.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, sample.RootElement.GetProperty("MediaTrackGeneration").GetInt64());
            Assert.Equal(500, sample.RootElement.GetProperty("MediaTrackObservedAtStopwatchTicks").GetInt64());
            Assert.Equal(23.5, sample.RootElement.GetProperty("MaximumCaptureTimestampDeviationMilliseconds").GetDouble());
            Assert.Equal(260UL, sample.RootElement.GetProperty("SharedOutputPtsCorrectionMicroseconds").GetUInt64());
            Assert.Equal(510UL, sample.RootElement.GetProperty("SharedOutputTransportAdvance90Khz").GetUInt64());
            var message = sample.RootElement.GetProperty("message").GetString()!;
            Assert.Contains("speaker=system-native", message);
            Assert.Contains("epoch=1", message);
            Assert.Contains("delayMs=1150", message);
            Assert.Contains("sampleTicks=", message);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SelectedReceiversJoinAndLeaveReservedMixesWithoutRestartingSurvivors()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstSpeaker = Speaker("first", 11);
        var secondSpeaker = Speaker("second", 12);
        var transports = new List<Transport>();
        using var platform = new Output();
        await using var group = new TheaterCastGroup(platform, new Discovery(firstSpeaker, secondSpeaker), () =>
        {
            var transport = new Transport(); transports.Add(transport); return transport;
        }, () => "fake", new EncoderFactory());
        var stereo = TheaterStereoMix.DefaultStereo;
        var left = stereo with { DownmixSide = -1 };
        await group.StartAsync(Input(), [new(firstSpeaker.Id, TheaterSpeakerRole.FrontLeft, Mix: stereo)],
            [firstSpeaker, secondSpeaker], cancellationToken: timeout.Token, preparedMixes: [left]);
        Assert.Single(transports);
        var surviving = transports[0];

        await group.AddMemberAsync(new(secondSpeaker.Id, TheaterSpeakerRole.FrontLeft, Mix: left), secondSpeaker, timeout.Token);
        Assert.Equal(2, transports.Count);
        Assert.True(transports[1].IsLateJoin);
        Assert.Same(surviving.Request!.SharedAudioSession, transports[1].Request!.SharedAudioSession);
        Assert.Equal(DesktopCastState.Casting, group.Members[0].Status.State);
        await group.RemoveMemberAsync(secondSpeaker.Id, timeout.Token);
        Assert.Single(group.Members);
        Assert.Same(surviving.Request.SharedAudioSession, transports[0].Request!.SharedAudioSession);

        await group.AddMemberAsync(new(secondSpeaker.Id, TheaterSpeakerRole.FrontLeft, Mix: stereo), secondSpeaker, timeout.Token);
        Assert.Equal(3, transports.Count);
        Assert.Same(surviving.Request.SharedAudioSession, transports[2].Request!.SharedAudioSession);
        Assert.Equal(surviving.Request.ChannelRoute, transports[2].Request!.ChannelRoute);
        await Assert.ThrowsAsync<InvalidOperationException>(() => group.AddMemberAsync(
            new("third", TheaterSpeakerRole.FrontLeft, Mix: new([], [TheaterChannel.FrontCenter])), Speaker("third", 13), timeout.Token));
        Assert.Equal(2, group.Members.Count);
    }

    [Fact]
    public void DefaultDownmixPreservesStereoAndIncludesAllSurroundChannels()
    {
        var stereo = new TheaterStereoMixer(TheaterStereoMix.DefaultStereo,
            [TheaterChannel.FrontLeft, TheaterChannel.FrontRight]);
        stereo.Mix([.75f, -.5f], out var left, out var right);
        Assert.Equal(.75f, left); Assert.Equal(-.5f, right);
        foreach (var channel in TheaterAudioBlock.Surround71Layout)
        {
            var mix = new TheaterStereoMixer(TheaterStereoMix.DefaultStereo, [channel]);
            mix.Mix([.5f], out left, out right);
            Assert.True(Math.Abs(left) + Math.Abs(right) > .1f, channel.ToString());
        }
        var pairLeft = new TheaterStereoMixer(TheaterStereoMix.DefaultStereo with { DownmixSide = -1 },
            [TheaterChannel.FrontLeft, TheaterChannel.FrontRight]);
        pairLeft.Mix([.75f, -.5f], out left, out right);
        Assert.Equal(.75f, left); Assert.Equal(.75f, right);
        var hot = new TheaterStereoMixer(TheaterStereoMix.DefaultStereo, TheaterAudioBlock.Surround71Layout);
        hot.Mix(Enumerable.Repeat(1f, 8).ToArray(), out left, out right);
        Assert.InRange(left, 0, 1); Assert.InRange(right, 0, 1);
    }

    [Fact]
    public async Task ProjectsContinuousBlocksToDiscreteStereoRoutesWithCommonTiming()
    {
        var roles = new[] { AudioChannelRoute.TheaterFrontLeft, AudioChannelRoute.TheaterSurroundMono };
        await using var frames = MiPlayTheaterPcmProjection.ProjectAsync(Blocks(), roles, default).GetAsyncEnumerator();
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(50, frames.Current.FirstSample);
        var first = frames.Current.PresentationTimeMicroseconds;
        Assert.True(frames.Current.Discontinuity);
        var front = frames.Current.Routes[roles[0]];
        var rear = frames.Current.Routes[roles[1]];
        Assert.Equal(13_282, BinaryPrimitives.ReadInt16LittleEndian(front));
        Assert.Equal(BinaryPrimitives.ReadInt16LittleEndian(front), BinaryPrimitives.ReadInt16LittleEndian(front.AsSpan(2)));
        Assert.Equal(-4096, BinaryPrimitives.ReadInt16LittleEndian(rear));
        Assert.Equal(-4096, BinaryPrimitives.ReadInt16LittleEndian(rear.AsSpan(rear.Length - 2)));

        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(1074, frames.Current.FirstSample);
        Assert.Equal(21_333UL, frames.Current.PresentationTimeMicroseconds - first);
        Assert.False(frames.Current.Discontinuity);

        static async IAsyncEnumerable<TheaterAudioBlock> Blocks()
        {
            TheaterChannel[] channels = [TheaterChannel.BackRight, TheaterChannel.FrontCenter,
                TheaterChannel.FrontLeft, TheaterChannel.BackLeft];
            var block = new[] { -0.5f, 0.625f, 0.25f, 0.25f };
            yield return new(50, channels, Enumerable.Range(0, 480).SelectMany(_ => block).ToArray());
            await Task.Yield();
            yield return new(530, channels, Enumerable.Range(0, 1568).SelectMany(_ => block).ToArray(), Discontinuity: true);
        }
    }

    [Fact]
    public async Task CustomProjectionWeightsAssignedChannelsWithoutLeakingFrontsWhenTheLayoutChanges()
    {
        var route = AudioChannelRoutes.TheaterMixRoute(0);
        var mixes = new Dictionary<AudioChannelRoute, TheaterStereoMix>
        {
            [route] = new([TheaterChannel.FrontCenter, TheaterChannel.LowFrequency], [TheaterChannel.SideRight]),
        };
        await using var frames = MiPlayTheaterPcmProjection.ProjectAsync(Blocks(), [route], default, mixes).GetAsyncEnumerator();

        Assert.True(await frames.MoveNextAsync());
        var first = frames.Current.Routes[route];
        var expectedLeft = (short)MathF.Round((.5f * .70710678f + .25f * .5f) * 32_768f);
        Assert.Equal(expectedLeft, BinaryPrimitives.ReadInt16LittleEndian(first));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(first.AsSpan(2)));

        Assert.True(await frames.MoveNextAsync());
        Assert.All(frames.Current.Routes[route], sampleByte => Assert.Equal(0, sampleByte));
        Assert.False(await frames.MoveNextAsync());

        static async IAsyncEnumerable<TheaterAudioBlock> Blocks()
        {
            const int packetFrames = 1_024;
            var surround = new[] { .75f, -.5f, .5f, .25f, 0, 0, 0, 0 };
            yield return new(0, TheaterAudioBlock.Surround71Layout,
                Enumerable.Range(0, packetFrames).SelectMany(_ => surround).ToArray());
            await Task.Yield();
            var stereo = new[] { .75f, -.5f };
            yield return new(packetFrames, [TheaterChannel.FrontLeft, TheaterChannel.FrontRight],
                Enumerable.Range(0, packetFrames).SelectMany(_ => stereo).ToArray());
        }
    }

    [Fact]
    public async Task SingleSpeakerStartsThroughTheSharedBarriersAndSupportsLiveTiming()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiver = Speaker("center", 11);
        var transport = new Transport();
        using var platform = new Output();
        await using var group = new TheaterCastGroup(platform, new Discovery(receiver), () => transport,
            () => "fake", new EncoderFactory());
        await group.StartAsync(Input(), [new(receiver.Id, TheaterSpeakerRole.FrontCenter, 775, 44)],
            [receiver], cancellationToken: timeout.Token);

        Assert.Equal(DesktopCastState.Casting, Assert.Single(group.Members).Status.State);
        Assert.IsType<CaptureSelection.TheaterMix>(transport.Request!.Selection);
        Assert.Equal(AudioChannelRoute.TheaterFrontCenter, transport.Request.ChannelRoute);
        Assert.Equal(775_000, transport.Request.PlaybackDelayMicroseconds);
        Assert.Equal(44, transport.Volume);
        Assert.Equal<byte>([0, 32, 0, 32], transport.FirstPcm!);
        await group.SetDelayAsync(receiver.Id, 800, timeout.Token);
        await group.SetVolumeAsync(receiver.Id, 45, timeout.Token);
        Assert.Equal(800, transport.Delay);
        Assert.Equal(45, transport.Volume);
        await group.StopAsync();
        Assert.Empty(group.Members);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomDestinationKeepsIndependentLeftAndRightOrAnExplicitlySilentMix(bool silent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiver = Speaker("destination", 11);
        var transport = new Transport();
        using var platform = new Output();
        await using var group = new TheaterCastGroup(platform, new Discovery(receiver), () => transport,
            () => "fake", new EncoderFactory());
        List<TheaterChannel> left = silent ? [] : [TheaterChannel.FrontLeft];
        List<TheaterChannel> right = silent ? [] : [TheaterChannel.FrontRight];
        var started = group.StartAsync(Input(), [new(receiver.Id, TheaterSpeakerRole.FrontCenter, Mix: new(left, right))],
            [receiver], cancellationToken: timeout.Token);
        left.Add(TheaterChannel.FrontCenter);
        right.Clear();
        await started;

        Assert.Equal<byte>(silent ? [0, 0, 0, 0] : [0, 240, 0, 16], transport.FirstPcm!);
        Assert.True(transport.Request!.ChannelRoute.IsTheaterMix());
        var unknown = transport.Request with { ChannelRoute = AudioChannelRoutes.TheaterMixRoute(1) };
        Assert.Throws<ArgumentException>(unknown.Validate);
    }

    [Fact]
    public async Task RequiredOfflineRolePreventsOpeningAnEncoderOrReceiver()
    {
        var receiver = Speaker("left", 11);
        using var platform = new Output();
        await using var group = new TheaterCastGroup(platform, new Discovery(receiver),
            () => throw new InvalidOperationException("Unexpected receiver connection."),
            () => throw new InvalidOperationException("Unexpected encoder lookup."));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => group.StartAsync(Input(),
            [new(receiver.Id, TheaterSpeakerRole.FrontLeft), new("missing", TheaterSpeakerRole.FrontRight)], [receiver]));
        Assert.Contains(nameof(TheaterSpeakerRole.FrontRight), failure.Message);
        Assert.Empty(group.Members);
    }

    [Fact]
    public async Task StartupFailureNamesTheReceiverAndRecordsItsReason()
    {
        var directory = Directory.CreateTempSubdirectory("miplay-theater-");
        try
        {
            var receiver = Speaker("rear-pair-left", 11);
            var cause = new IOException("Receiver device-info response has an unexpected sequence.");
            using var platform = new Output();
            await using var group = new TheaterCastGroup(platform, new Discovery(receiver), () => throw cause,
                () => "fake", new EncoderFactory(), new DesktopStore(directory.FullName));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => group.StartAsync(Input(),
                [new(receiver.Id, TheaterSpeakerRole.FrontLeft)], [receiver]));

            Assert.Contains(receiver.Name, failure.Message);
            Assert.Same(cause, failure.InnerException);
            Assert.Empty(group.Members);
            var line = Assert.Single(await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "diagnostics.jsonl")));
            using var diagnostic = JsonDocument.Parse(line);
            Assert.Equal("theater-start", diagnostic.RootElement.GetProperty("category").GetString());
            Assert.Equal(failure.Message, diagnostic.RootElement.GetProperty("message").GetString());
            Assert.Equal("Error", diagnostic.RootElement.GetProperty("state").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedStartupMemberLeavesAHealthyMemberPlayingAndCanBeRetried(bool healthyFirst)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var healthySpeaker = Speaker("front", 11);
        var failedSpeaker = Speaker("rear", 12);
        var healthy = new Transport();
        var failed = new Transport(new IOException("Receiver rejected its first bootstrap."));
        var recovered = new Transport();
        var attempts = 0;
        var failedAttempt = healthyFirst ? 2 : 1;
        using var platform = new Output();
        await using var group = new TheaterCastGroup(platform, new Discovery(healthySpeaker, failedSpeaker), () =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == failedAttempt) return failed;
            return attempt <= 2 ? healthy : recovered;
        }, () => "fake", new EncoderFactory());
        TheaterSpeakerAssignment front = new(healthySpeaker.Id, TheaterSpeakerRole.FrontLeft,
            Mix: new([TheaterChannel.FrontLeft], []));
        TheaterSpeakerAssignment rear = new(failedSpeaker.Id, TheaterSpeakerRole.SurroundRight,
            Mix: new([], [TheaterChannel.FrontRight]));

        await group.StartAsync(Input(), healthyFirst ? [front, rear] : [rear, front], [healthySpeaker, failedSpeaker],
            cancellationToken: timeout.Token);

        Assert.Equal(DesktopCastState.Casting, Member(healthySpeaker).Status.State);
        Assert.Equal(DesktopCastState.Error, Member(failedSpeaker).Status.State);
        Assert.Equal<byte>([0, 240, 0, 0], healthy.FirstPcm!);

        await group.RetryMemberAsync(failedSpeaker.Id, timeout.Token);

        Assert.Equal(DesktopCastState.Casting, Member(healthySpeaker).Status.State);
        Assert.Equal(DesktopCastState.Casting, Member(failedSpeaker).Status.State);
        Assert.True(recovered.IsLateJoin);
        Assert.Same(healthy.Request!.SharedAudioSession, recovered.Request!.SharedAudioSession);
        Assert.NotEqual(healthy.Request.ChannelRoute, recovered.Request.ChannelRoute);
        Assert.Equal<byte>([0, 0, 0, 16], recovered.FirstPcm!);

        TheaterMemberStatus Member(Speaker speaker) =>
            Assert.Single(group.Members, member => member.Assignment.SpeakerId == speaker.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingMemberRejoinsByStableIdentityAtTheSharedTimeline(bool customPair)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var left = Speaker("left", 11);
        var right = Speaker("right", 12);
        var rightAfterRediscovery = Speaker("right", 13);
        var transports = Channel.CreateUnbounded<Transport>();
        using var platform = new Output();
        await using var group = new TheaterCastGroup(platform, new Discovery(rightAfterRediscovery, left), () =>
        {
            var transport = new Transport();
            transports.Writer.TryWrite(transport);
            return transport;
        }, () => "fake", new EncoderFactory());
        TheaterSpeakerAssignment[] targets = customPair
            ? [new(left.Id, TheaterSpeakerRole.FrontLeft, Mix: new([TheaterChannel.FrontLeft], [TheaterChannel.FrontLeft])),
               new(right.Id, TheaterSpeakerRole.FrontLeft, Mix: new([TheaterChannel.FrontRight], [TheaterChannel.FrontRight]))]
            : [new(left.Id, TheaterSpeakerRole.FrontLeft), new(right.Id, TheaterSpeakerRole.FrontRight)];
        await group.StartAsync(Input(), targets,
            [left, right], cancellationToken: timeout.Token);
        var first = await transports.Reader.ReadAsync(timeout.Token);
        var second = await transports.Reader.ReadAsync(timeout.Token);
        var disconnected = first.Request!.Renderer.Udn == right.Id ? first : second;
        var surviving = ReferenceEquals(disconnected, first) ? second : first;
        Assert.Same(disconnected.Request!.SharedAudioSession, surviving.Request!.SharedAudioSession);
        Assert.NotEqual(disconnected.Request.ChannelRoute, surviving.Request.ChannelRoute);
        if (customPair) Assert.Equal<byte>([0, 240, 0, 240], surviving.FirstPcm!);
        disconnected.Disconnect();
        var rejoined = await transports.Reader.ReadAsync(timeout.Token);
        await rejoined.Ready.Task.WaitAsync(timeout.Token);

        Assert.True(rejoined.IsLateJoin);
        Assert.Same(surviving.Request.SharedAudioSession, rejoined.Request!.SharedAudioSession);
        Assert.Equal(rightAfterRediscovery.Renderer.Address, rejoined.Request.Renderer.Address);
        Assert.Equal(disconnected.Request.ChannelRoute, rejoined.Request.ChannelRoute);
        Assert.Equal<byte>(customPair ? [0, 16, 0, 16] : [161, 22, 161, 22], rejoined.FirstPcm!);
    }

    private static async IAsyncEnumerable<TheaterAudioBlock> Input(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        TheaterChannel[] channels = [TheaterChannel.FrontCenter, TheaterChannel.FrontLeft, TheaterChannel.FrontRight];
        var samples = Enumerable.Range(0, 480).SelectMany(_ => new[] { .25f, -.125f, .125f }).ToArray();
        for (long first = 0; ; first += 480)
        {
            await Task.Delay(10, cancellationToken);
            yield return new(first, channels, samples);
        }
    }

    private static Speaker Speaker(string id, int host)
    {
        var address = IPAddress.Parse($"192.0.2.{host}");
        var uri = new Uri($"http://{address}:8899/");
        var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
        return new(id, id, "test", new(id, id, "", "", address, uri, endpoint, endpoint, endpoint, ""));
    }

    private sealed class Discovery(params Speaker[] speakers) : ISpeakerDiscovery
    {
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Speaker>>(speakers);
    }

    private sealed class Output : IDesktopAudioPlatform
    {
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() => throw new InvalidOperationException("Theater must use DSP input.");
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => throw new InvalidOperationException("Theater must use DSP input.");
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }

    private sealed class EncoderFactory : IAacEncoderFactory
    {
        public IAacEncoder Start(string executablePath, int bitRate) => new Encoder();
    }

    private sealed class Encoder : IAacEncoder
    {
        private readonly Channel<byte[]> output = Channel.CreateUnbounded<byte[]>();
        public ValueTask WritePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken) =>
            output.Writer.WriteAsync(pcm[..4].ToArray(), cancellationToken);
        public async ValueTask<byte[]?> ReadAccessUnitAsync(CancellationToken cancellationToken) =>
            await output.Reader.ReadAsync(cancellationToken);
        public ValueTask CompleteInputAsync(CancellationToken cancellationToken) => DisposeAsync();
        public ValueTask DisposeAsync() { output.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class Transport(Exception? startupFailure = null) : ICastSession
    {
        private MiPlaySharedAudioSession.MiPlaySharedAudioSubscription? subscription;
        private CancellationTokenSource? lifetime;
        private Task? pump;
        public MiPlaySystemAudioRequest? Request { get; private set; }
        public MiPlayCastDiagnostics Diagnostics { get; private set; } = new(MiPlayCastState.Streaming, "test");
        public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged;
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal byte[]? FirstPcm { get; private set; }
        internal bool IsLateJoin { get; private set; }
        internal int? Volume { get; private set; }
        internal int? Delay { get; private set; }

        public async Task StartAsync(MiPlaySystemAudioRequest request, CancellationToken cancellationToken)
        {
            request.Validate();
            Request = request;
            subscription = request.SharedAudioSession!.Subscribe(request.ChannelRoute, request.PlaybackDelayMicroseconds);
            IsLateJoin = subscription.IsLateJoin;
            try
            {
                if (startupFailure is not null) throw startupFailure;
                await subscription.SynchronizeOpenAsync(cancellationToken);
                await subscription.PrepareMediaStartupAsync(cancellationToken);
                var offset = await subscription.SynchronizeTimeOffsetAsync(2_000_000, cancellationToken);
                if (IsLateJoin) await subscription.PrepareLateJoinReplayAsync(cancellationToken);
                await subscription.SynchronizeMediaAsync(offset, cancellationToken);
                var startedAt = await subscription.SynchronizeAccessUnitRunwayAsync(cancellationToken);
                var first = await subscription.ReadIndexedAccessUnitAsync(cancellationToken);
                FirstPcm = first.AccessUnit.Bytes;
                lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                pump = PumpAsync(first, startedAt, lifetime.Token);
                Ready.TrySetResult();
            }
            catch (Exception exception) { Ready.TrySetException(exception); throw; }
        }

        private async Task PumpAsync(MiPlaySharedIndexedAccessUnit frame, long startedAt, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    if (frame.ParticipatesInSendBarrier)
                        await subscription!.WaitForSendTurnAsync(frame.AccessUnitIndex, cancellationToken);
                    subscription!.GetOutputTimestamp(frame.AccessUnitIndex, frame.ParticipatesInSendBarrier);
                    if (frame.ParticipatesInSendBarrier)
                        await subscription.SynchronizeSendCompletionAsync(frame.AccessUnitIndex, Stopwatch.GetTimestamp(),
                            0, startedAt, Stopwatch.Frequency, false, cancellationToken);
                    frame = await subscription.ReadIndexedAccessUnitAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        internal void Disconnect()
        {
            Diagnostics = new(MiPlayCastState.Error, "offline", LastError: "offline", FailureKind: MiPlayCastFailureKind.TransportStall);
            DiagnosticsChanged?.Invoke(this, Diagnostics);
        }

        internal void ReportStreaming(MiPlayCastDiagnostics diagnostic)
        {
            Diagnostics = diagnostic;
            DiagnosticsChanged?.Invoke(this, diagnostic);
        }

        public async Task StopAsync()
        {
            lifetime?.Cancel();
            if (pump is not null) await pump;
            if (subscription is not null) await subscription.DisposeAsync();
            lifetime?.Dispose();
            lifetime = null;
        }

        public Task SetVolumeAsync(int volume, CancellationToken cancellationToken) { Volume = volume; return Task.CompletedTask; }
        public Task SetDelayAsync(int milliseconds, CancellationToken cancellationToken) { Delay = milliseconds; return Task.CompletedTask; }
        public Task SetCaptureAsync(CaptureSelection selection, CancellationToken token) => throw new InvalidOperationException("Theater must keep its DSP input.");
        public ValueTask DisposeAsync() => new(StopAsync());
    }
}
