using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows.Audio.Tests;

public sealed class WindowsTheaterLocalOutputsTests
{
    private static readonly TheaterStereoMix Stereo = new([TheaterChannel.FrontLeft], [TheaterChannel.FrontRight]);

    [Fact]
    public void FansTheSameSampleTimelineToIndependentOutputsAndUpdatesControlsInPlace()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("speakers", Stereo, 120, 45);
        outputs.AddOrUpdate("headphones", Stereo, 350, 70);
        var block = Block(48_000, discontinuity: true);
        outputs.Push(block);

        Assert.Equal(2, created.Count);
        Assert.All(created, sink => Assert.Same(block, Assert.Single(sink.Blocks)));
        Assert.Equal((120, 45), (created[0].Delay, created[0].Volume));
        Assert.Equal((350, 70), (created[1].Delay, created[1].Volume));

        outputs.AddOrUpdate("SPEAKERS", new([TheaterChannel.FrontLeft], [TheaterChannel.FrontRight]), 160, 30);
        Assert.True(outputs.SetDelay("headphones", 420));
        Assert.True(outputs.SetVolume("headphones", 65));
        outputs.Push(Block(48_001));

        Assert.Equal(2, created.Count);
        Assert.All(created, sink => Assert.False(sink.Disposed));
        Assert.All(created, sink => Assert.Equal(new long[] { 48_000, 48_001 }, sink.Blocks.Select(item => item.FirstSample)));
        Assert.Equal((160, 30), (created[0].Delay, created[0].Volume));
        Assert.Equal((420, 65), (created[1].Delay, created[1].Volume));
        Assert.Equal(2, outputs.Keys.Count);
    }

    [Fact]
    public void AddingAndRemovingEndpointsDoesNotRestartTheRemainingSink()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("first", Stereo, 0, 100);
        outputs.Push(Block(0));
        outputs.AddOrUpdate("second", Stereo, 100, 50);
        outputs.Push(Block(1));
        Assert.True(outputs.Remove("FIRST"));
        Assert.False(outputs.Remove("first"));
        outputs.Push(Block(2));

        Assert.Equal(new long[] { 0, 1 }, created[0].Blocks.Select(block => block.FirstSample));
        Assert.True(created[0].Disposed);
        Assert.Equal(new long[] { 1, 2 }, created[1].Blocks.Select(block => block.FirstSample));
        Assert.False(created[1].Disposed);
        Assert.Equal("second", Assert.Single(outputs.ActiveEndpointIds));
    }

    [Fact]
    public void DeviceFailureLeavesOtherOutputsAndCaptureRunningAndCanBeRetried()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("unplugged", Stereo, 0, 100);
        outputs.AddOrUpdate("working", Stereo, 200, 80);
        created[0].FailPush = true;
        var reported = new List<string>();
        outputs.OutputFailed += (id, _) => { Assert.False(outputs.Contains(id)); reported.Add(id); };
        outputs.OutputFailed += (_, _) => throw new InvalidOperationException("a failing UI observer");
        outputs.Push(Block(500));
        outputs.Push(Block(501));

        Assert.Equal("unplugged", Assert.Single(reported));
        Assert.True(created[0].Disposed);
        Assert.Equal(new long[] { 500, 501 }, created[1].Blocks.Select(block => block.FirstSample));

        outputs.AddOrUpdate("unplugged", Stereo, 0, 100);
        outputs.Push(Block(502));
        Assert.Equal(502, Assert.Single(created[2].Blocks).FirstSample);
        Assert.Equal(3, created[1].Blocks.Count);
        Assert.Equal(2, outputs.Keys.Count);
    }

    [Fact]
    public void ReplacementFailureRetainsTheWorkingSink()
    {
        var old = new FakeSink(new("endpoint", Stereo, 0, 100));
        var creation = 0;
        using var outputs = new WindowsTheaterLocalOutputs(_ =>
            ++creation == 1 ? old : throw new InvalidOperationException("device activation failed"));
        outputs.AddOrUpdate("endpoint", Stereo, 0, 100);

        Assert.Throws<InvalidOperationException>(() => outputs.AddOrUpdate("endpoint",
            new([TheaterChannel.BackLeft], [TheaterChannel.BackRight]), 100, 50));
        outputs.Push(Block(1));

        Assert.False(old.Disposed);
        Assert.Single(old.Blocks);
        Assert.True(outputs.Contains("endpoint"));
    }

    [Fact]
    public void ChangedMixReplacesOnlyItsEndpointAndOwnsItsChannelLists()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        var channels = new List<TheaterChannel> { TheaterChannel.FrontLeft };
        outputs.AddOrUpdate("first", new(channels, [TheaterChannel.FrontRight]), 10, 70);
        channels[0] = TheaterChannel.BackLeft;
        Assert.Equal(TheaterChannel.FrontLeft, Assert.Single(created[0].Settings.Mix.Left));
        outputs.AddOrUpdate("second", Stereo, 30, 50);
        outputs.AddOrUpdate("first", new([TheaterChannel.BackLeft], [TheaterChannel.BackRight]), 10, 70);
        outputs.Push(Block(90));

        Assert.True(created[0].Disposed);
        Assert.False(created[1].Disposed);
        Assert.Empty(created[0].Blocks);
        Assert.Single(created[1].Blocks);
        Assert.Single(created[2].Blocks);
    }

    [Fact]
    public void DownmixAndStereoPairSideSurviveSettingsSnapshotAndTriggerRouteReplacement()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("endpoint", TheaterStereoMix.DefaultStereo, 0, 100);
        Assert.True(created[0].Settings.Mix.IsDownmix);
        var mixer = new TheaterStereoMixer(created[0].Settings.Mix,
            [TheaterChannel.FrontLeft, TheaterChannel.FrontRight, TheaterChannel.FrontCenter]);
        mixer.Mix([0, 0, .5f], out var left, out var right);
        Assert.True(left > 0);
        Assert.Equal(left, right);

        outputs.AddOrUpdate("endpoint", TheaterStereoMix.DefaultStereo with { DownmixSide = -1 }, 0, 100);
        Assert.True(created[0].Disposed);
        Assert.Equal(-1, created[1].Settings.Mix.DownmixSide);
        outputs.AddOrUpdate("endpoint", TheaterStereoMix.DefaultStereo with { IsDownmix = false, DownmixSide = -1 }, 0, 100);
        Assert.True(created[1].Disposed);
        Assert.False(created[2].Settings.Mix.IsDownmix);
    }

    [Fact]
    public void LocalMonitorKeepsExplicitCenterAndBassAssignmentsWhenTheStereoSidesAreSilent()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("endpoint", new(
            [TheaterChannel.FrontLeft, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency],
            [TheaterChannel.FrontRight, TheaterChannel.FrontCenter, TheaterChannel.LowFrequency]), 0, 100);
        outputs.Push(new(0, TheaterAudioBlock.Surround71Layout, [0, 0, .5f, .25f, 0, 0, 0, 0]));

        var sink = Assert.Single(created);
        var input = Assert.Single(sink.Blocks);
        Assert.False(sink.Settings.Mix.IsDownmix);
        var mixer = new TheaterStereoMixer(sink.Settings.Mix, input.Channels);
        mixer.Mix(input.InterleavedSamples, out var left, out var right);

        Assert.Equal(.5f * .70710678f + .25f * .5f, left, 6);
        Assert.Equal(left, right);
    }

    [Fact]
    public void LiveSceneChangeKeepsTheLocalSinkAndUsesItsFrozenMatrixOnTheSameTimeline()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        var cinemaLeft = new List<TheaterChannel> { TheaterChannel.FrontRight };
        outputs.AddOrUpdate("endpoint", Stereo with { CinemaMix = new(cinemaLeft, [TheaterChannel.FrontLeft]) }, 250, 40);
        cinemaLeft[0] = TheaterChannel.FrontCenter;
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original);
        var original = scene.Process(Block(50));
        outputs.Push(original);

        scene.RequestMode(true);
        outputs.AddOrUpdate("endpoint", Stereo with
        {
            CinemaMix = new([TheaterChannel.FrontRight], [TheaterChannel.FrontLeft]),
        }, 250, 40);
        var stereoFrame = Block(51);
        const int transitionFrames = TheaterAudioModeBlend.TransitionFrames + 1;
        var transition = scene.Process(stereoFrame with
        {
            InterleavedSamples = Enumerable.Range(0, transitionFrames)
                .SelectMany(_ => stereoFrame.InterleavedSamples).ToArray(),
        });
        outputs.Push(transition);

        var sink = Assert.Single(created);
        Assert.False(sink.Disposed);
        Assert.Equal((250, 40), (sink.Delay, sink.Volume));
        Assert.Equal(new long[] { 50, 51 }, sink.Blocks.Select(block => block.FirstSample));
        var mixer = new TheaterStereoMixer(sink.Settings.Mix, original.Channels);
        mixer.Mix(sink.Blocks[1], 0, out var startLeft, out var startRight);
        mixer.Mix(sink.Blocks[1], transitionFrames - 1, out var endLeft, out var endRight);
        Assert.Equal((.25f, -.5f), (startLeft, startRight));
        Assert.Equal((-.5f, .25f), (endLeft, endRight));
    }

    [Fact]
    public void ReconfigurationControlFailureRetiresOnlyTheFailedSink()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("first", Stereo, 0, 100);
        outputs.AddOrUpdate("second", Stereo, 10, 90);
        created[0].FailControl = true;
        var failures = new List<string>();
        outputs.OutputFailed += (id, _) => failures.Add(id);
        Assert.Throws<InvalidOperationException>(() => outputs.AddOrUpdate("first", Stereo, 50, 30));
        outputs.Push(Block(100));
        Assert.True(created[0].Disposed);
        Assert.False(outputs.Contains("first"));
        Assert.Equal("first", Assert.Single(failures));
        Assert.Single(created[1].Blocks);
    }

    [Fact]
    public void ControlsAreClampedAndFailureDisablesOnlyItsEndpoint()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("first", Stereo, -10, 110);
        outputs.AddOrUpdate("second", Stereo, 4_000, -10);
        Assert.Equal((0, 100), (created[0].Delay, created[0].Volume));
        Assert.Equal((2_000, 0), (created[1].Delay, created[1].Volume));
        outputs.SetDelay("first", 9_000);
        outputs.SetVolume("first", -4);
        Assert.Equal((2_000, 0), (created[0].Delay, created[0].Volume));

        created[0].FailControl = true;
        var failures = new List<string>();
        outputs.OutputFailed += (id, _) => failures.Add(id);
        Assert.False(outputs.SetVolume("first", 50));
        Assert.False(outputs.SetDelay("missing", 0));
        outputs.Push(Block(0));
        Assert.True(created[0].Disposed);
        Assert.Equal("first", Assert.Single(failures));
        Assert.Single(created[1].Blocks);
    }

    [Fact]
    public void InvalidSharedPcmDoesNotRetireAnyDevice()
    {
        var created = new List<FakeSink>();
        using var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("first", Stereo, 0, 100);
        Assert.Throws<ArgumentException>(() => outputs.Push(new(0, [], [])));
        Assert.Throws<ArgumentException>(() => outputs.Push(new(0, [TheaterChannel.FrontLeft, TheaterChannel.FrontRight], [0])));
        Assert.True(outputs.Contains("first"));
        Assert.False(created[0].Disposed);
        outputs.Push(Block(1));
        Assert.Single(created[0].Blocks);
    }

    [Fact]
    public void IdenticalCaptureAndPlaybackEndpointIsRejectedBeforeFactory()
    {
        var calls = 0;
        using var outputs = new WindowsTheaterLocalOutputs(settings => { calls++; return new FakeSink(settings); });
        Assert.Throws<InvalidOperationException>(() => outputs.AddOrUpdate("endpoint", Stereo, 0, 100, "ENDPOINT"));
        Assert.Equal(0, calls);
        Assert.Empty(outputs.Keys);
    }

    [Fact]
    public void DisposalContinuesPastAnUnpluggedDeviceAndCannotStartAnotherOutput()
    {
        var created = new List<FakeSink>();
        var outputs = new WindowsTheaterLocalOutputs(settings => Add(created, new(settings)));
        outputs.AddOrUpdate("first", Stereo, 0, 100);
        outputs.AddOrUpdate("second", Stereo, 0, 100);
        created[0].FailDispose = true;
        outputs.Dispose();
        outputs.Dispose();
        Assert.All(created, sink => Assert.Equal(1, sink.DisposeCalls));
        Assert.Empty(outputs.Keys);
        Assert.Throws<ObjectDisposedException>(() => outputs.AddOrUpdate("new", Stereo, 0, 100));
        Assert.Throws<ObjectDisposedException>(() => outputs.Push(Block(0)));
        Assert.Throws<ObjectDisposedException>(() => outputs.SetDelay("first", 10));
    }

    [Fact]
    public async Task RemovalWaitsForAnInFlightPushBeforeDisposingTheSink()
    {
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var sink = new FakeSink(new("endpoint", Stereo, 0, 100))
        {
            DuringPush = () => { entered.Set(); Assert.True(resume.Wait(TimeSpan.FromSeconds(5))); },
        };
        using var outputs = new WindowsTheaterLocalOutputs(_ => sink);
        outputs.AddOrUpdate("endpoint", Stereo, 0, 100);
        var push = Task.Run(() => outputs.Push(Block(1)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var removal = Task.Run(() => outputs.Remove("endpoint"));
        Assert.False(sink.Disposed);
        resume.Set();
        await Task.WhenAll(push, removal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await removal);
        Assert.Single(sink.Blocks);
        Assert.True(sink.Disposed);
    }

    private static TheaterAudioBlock Block(long firstSample, bool discontinuity = false) =>
        new(firstSample, [TheaterChannel.FrontLeft, TheaterChannel.FrontRight], [.25f, -.5f], discontinuity);

    private static FakeSink Add(List<FakeSink> created, FakeSink sink) { created.Add(sink); return sink; }

    private sealed class FakeSink(WindowsTheaterLocalOutputSettings settings) : IWindowsTheaterLocalOutput
    {
        public WindowsTheaterLocalOutputSettings Settings { get; } = settings;
        public int Delay { get; private set; } = settings.DelayMilliseconds;
        public int Volume { get; private set; } = settings.Volume;
        public List<TheaterAudioBlock> Blocks { get; } = [];
        public bool Disposed { get; private set; }
        public int DisposeCalls { get; private set; }
        public bool FailPush { get; set; }
        public bool FailControl { get; set; }
        public bool FailDispose { get; set; }
        public Action? DuringPush { get; init; }

        public void Push(TheaterAudioBlock block)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (FailPush) throw new IOException("endpoint disconnected");
            DuringPush?.Invoke();
            ObjectDisposedException.ThrowIf(Disposed, this);
            Blocks.Add(block);
        }
        public void SetDelay(int milliseconds)
        {
            if (FailControl) throw new IOException("endpoint disconnected");
            Delay = milliseconds;
        }
        public void SetVolume(int percent)
        {
            if (FailControl) throw new IOException("endpoint disconnected");
            Volume = percent;
        }
        public void Dispose()
        {
            DisposeCalls++;
            Disposed = true;
            if (FailDispose) throw new IOException("endpoint teardown failed");
        }
    }
}
