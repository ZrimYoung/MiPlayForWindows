using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;

namespace MiPlay.Tests;

public sealed class DesktopSourceRoutingTests
{
    [Fact]
    public async Task FixedOutputSurvivesRestartAndNeverFollowsTheDefaultDevice()
    {
        using var fixture = new Fixture();
        await using (var controller = fixture.Create())
        {
            controller.SetFixedOutputDevice(new("fixed", "outdated name"));
            Assert.Equal("USB DAC", controller.Snapshot.FixedOutputDevice!.DisplayName);
        }
        await using var restored = fixture.Create();
        Assert.Equal("fixed", restored.Snapshot.FixedOutputDevice!.Id);
        await restored.RefreshAsync();
        await restored.SetSelectedAsync("speaker", true);
        var session = Assert.Single(fixture.Sessions);
        Assert.Equal(new CaptureSelection.SystemMix("fixed", "USB DAC"), session.Request!.Selection);
        fixture.Platform.DefaultId = "other";
        // The ordinary session monitor ticks once a second. Fixed capture must stay put.
        await Task.Delay(1150);
        Assert.Null(session.ReboundSelection);
        Assert.Equal(0, fixture.Platform.DefaultReads);
        Assert.Throws<InvalidOperationException>(() => restored.SetFixedOutputDevice(null));
        await restored.StopAllAsync();
        restored.SetFixedOutputDevice(null);
        Assert.Null(fixture.Store.Load().FixedOutputDevice);
    }

    [Fact]
    public async Task MissingFixedDeviceFailsInsteadOfSilentlyCapturingAnotherOutput()
    {
        using var fixture = new Fixture();
        await using var controller = fixture.Create();
        controller.SetFixedOutputDevice(new("fixed", "USB DAC"));
        fixture.Platform.Outputs = [];
        await controller.RefreshAsync();
        await controller.SetSelectedAsync("speaker", true);
        var card = Assert.Single(controller.Snapshot.Speakers);
        Assert.Equal("Error", card.State);
        Assert.Equal("Capture", card.Failure);
        Assert.Contains("输出设备已断开", card.Message);
        Assert.Null(Assert.Single(fixture.Sessions).Request);
        Assert.Equal(0, fixture.Platform.DefaultReads);
    }

    [Fact]
    public async Task IndependentRoutePersistsReachesTheRequestAndCannotOverrideOfficialPairs()
    {
        using var fixture = new Fixture();
        await using (var controller = fixture.Create())
        {
            await controller.RefreshAsync();
            await controller.SetChannelRouteAsync("speaker", AudioChannelRoute.LeftAsMono);
            await controller.SetSelectedAsync("speaker", true);
            Assert.Equal(AudioChannelRoute.LeftAsMono, Assert.Single(fixture.Sessions).Request!.ChannelRoute);
            await controller.SetChannelRouteAsync("speaker", AudioChannelRoute.RightAsMono);
            Assert.False(Assert.Single(controller.Snapshot.Speakers).Selected);
            Assert.True(Assert.Single(fixture.Sessions).Disposed);
        }
        await using var restored = fixture.Create();
        Assert.Equal(AudioChannelRoute.RightAsMono, Assert.Single(restored.Snapshot.Speakers).ChannelRoute);
        fixture.Discovery.Current = fixture.Discovery.Current with { Identity = new("Pair L", "", "pair", "Pair", "left", true) };
        await restored.RefreshAsync();
        Assert.Equal(AudioChannelRoute.Stereo, Assert.Single(restored.Snapshot.Speakers).ChannelRoute);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restored.SetChannelRouteAsync("speaker", AudioChannelRoute.LeftAsMono));
        await restored.SetSelectedAsync("speaker", true);
        Assert.Equal(AudioChannelRoute.Stereo, fixture.Sessions.Last().Request!.ChannelRoute);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => restored.SetChannelRouteAsync("speaker", AudioChannelRoute.TheaterSurroundMono));
    }

    [Fact]
    public async Task OneReceiverCanStartWithThreePreparedEncodersAndEachGetsItsOwnPcm()
    {
        using var source = new Platform();
        var factory = new EncoderFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var group = new DesktopCastGroup(source, factory, prepareChannelRoutes: () => true);
        var speaker = SpeakerAt();
        var request = new MiPlaySystemAudioRequest(speaker.Renderer,
            new CaptureSelection.SystemMix("fixed", "USB DAC"), "fake", ChannelRoute: AudioChannelRoute.LeftAsMono);
        await using var lease = await group.AcquireAsync(request, timeout.Token);
        await using var left = lease.Session.Subscribe(AudioChannelRoute.LeftAsMono);
        // Only one real receiver is present; prepared route count must not become a startup barrier.
        await left.SynchronizeOpenAsync(timeout.Token);
        await left.PrepareMediaStartupAsync(timeout.Token);
        await left.ReadIndexedAccessUnitAsync(timeout.Token);
        while (factory.Encoders.Count != 3 || factory.Encoders.Any(encoder => encoder.FirstAudiblePcm is null))
            await Task.Delay(5, timeout.Token);
        Assert.Equal(1, source.CaptureStarts);
        Assert.Equal(new short[] { 1000, -2000 }, Samples(factory.Encoders[0]));
        Assert.Equal(new short[] { 1000, 1000 }, Samples(factory.Encoders[1]));
        Assert.Equal(new short[] { -2000, -2000 }, Samples(factory.Encoders[2]));
        await using var right = lease.Session.Subscribe(AudioChannelRoute.RightAsMono);
        Assert.True(right.IsLateJoin);
    }

    private static short[] Samples(Encoder encoder) =>
        [BitConverter.ToInt16(encoder.FirstAudiblePcm!, 0), BitConverter.ToInt16(encoder.FirstAudiblePcm!, 2)];

    private static Speaker SpeakerAt()
    {
        var uri = new Uri("http://192.0.2.10:8899/");
        var endpoint = new UpnpServiceEndpoint("", uri, uri, uri);
        return new("speaker", "Speaker", "", new("speaker", "Speaker", "Xiaomi", "", IPAddress.Parse("192.0.2.10"), uri,
            endpoint, endpoint, endpoint, ""));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("miplay-source-routes-");
        public Platform Platform = new();
        public Discovery Discovery = new();
        public ConcurrentQueue<Session> Sessions = new();
        public DesktopStore Store => new(directory.FullName);
        public DesktopController Create() => new(Platform, Discovery, Store,
            () => { var session = new Session(); Sessions.Enqueue(session); return session; }, () => "fake");
        public void Dispose() => directory.Delete(true);
    }
    private sealed class Discovery : ISpeakerDiscovery
    {
        public Speaker Current = SpeakerAt();
        public Task<IReadOnlyList<Speaker>> SearchAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<Speaker>>([Current]);
    }
    private sealed class Session : ICastSession
    {
        public MiPlaySystemAudioRequest? Request;
        public CaptureSelection? ReboundSelection;
        public bool Disposed;
        public MiPlayCastDiagnostics Diagnostics => new(MiPlayCastState.Streaming, "");
        public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged { add { } remove { } }
        public Task StartAsync(MiPlaySystemAudioRequest request, CancellationToken token) { Request = request; return Task.CompletedTask; }
        public Task StopAsync() => Task.CompletedTask;
        public Task SetVolumeAsync(int volume, CancellationToken token) => Task.CompletedTask;
        public Task SetCaptureAsync(CaptureSelection selection, CancellationToken token) { ReboundSelection = selection; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    private sealed class Platform : IDesktopAudioPlatform
    {
        public string DefaultId = "default";
        public int DefaultReads, CaptureStarts;
        public IReadOnlyList<AudioSourceItem> Outputs = [new("fixed", "USB DAC")];
        public event EventHandler? Suspending { add { } remove { } }
        public AudioSourceItem GetDefaultOutputDevice() { Interlocked.Increment(ref DefaultReads); return new(DefaultId, DefaultId); }
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => Outputs;
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => new Capture(selection, () => Interlocked.Increment(ref CaptureStarts));
        public IMediaPacingClock CreateMediaClock() => new MonotonicMediaPacingClock();
        public void Dispose() { }
    }
    private sealed class Capture(CaptureSelection selection, Action started) : IAudioCaptureSource
    {
        private readonly CancellationTokenSource lifetime = new();
        private Task pump = Task.CompletedTask;
        public CaptureSelection Selection => selection;
        public bool IsRunning => !lifetime.IsCancellationRequested;
        public CaptureHealth Health => new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken token)
        {
            started();
            pump = Task.Run(async () =>
            {
                var pcm = new byte[destination.FrameByteCount];
                for (var offset = 0; offset < pcm.Length; offset += 4)
                {
                    BitConverter.TryWriteBytes(pcm.AsSpan(offset), (short)1000);
                    BitConverter.TryWriteBytes(pcm.AsSpan(offset + 2), (short)-2000);
                }
                try
                {
                    while (!lifetime.IsCancellationRequested)
                    {
                        destination.Write(pcm);
                        await Task.Delay(20, lifetime.Token);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            });
            return Task.CompletedTask;
        }
        public async Task StopAsync() { lifetime.Cancel(); await pump; }
        public async ValueTask DisposeAsync() { await StopAsync(); lifetime.Dispose(); }
    }
    private sealed class EncoderFactory : IAacEncoderFactory
    {
        public List<Encoder> Encoders = [];
        public IAacEncoder Start(string path, int bitrate) { var encoder = new Encoder(); Encoders.Add(encoder); return encoder; }
    }
    private sealed class Encoder : IAacEncoder
    {
        private readonly Channel<byte[]> output = Channel.CreateUnbounded<byte[]>();
        public byte[]? FirstAudiblePcm;
        public ValueTask WritePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken token)
        {
            var bytes = pcm.Span[..4].ToArray();
            if (bytes.Any(value => value != 0)) Interlocked.CompareExchange(ref FirstAudiblePcm, bytes, null);
            return output.Writer.WriteAsync(bytes, token);
        }
        public ValueTask CompleteInputAsync(CancellationToken token) { output.Writer.TryComplete(); return ValueTask.CompletedTask; }
        public async ValueTask<byte[]?> ReadAccessUnitAsync(CancellationToken token) => await output.Reader.ReadAsync(token);
        public ValueTask DisposeAsync() { output.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
