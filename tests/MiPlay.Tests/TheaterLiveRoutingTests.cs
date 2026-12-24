using System.Buffers.Binary;
using System.Text.Json;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;
using static MiPlay.Core.Audio.TheaterChannel;

namespace MiPlay.Tests;

public sealed class TheaterLiveRoutingTests
{
    private const int Fade = 1_440;
    private const long Origin = 10_000;
    private static readonly TheaterStereoMix Stereo = TheaterStereoMix.DefaultStereo;
    private static readonly TheaterStereoMix Swapped = new([FrontRight], [FrontLeft]);
    private static readonly IReadOnlyList<TheaterChannel> Layout = TheaterAudioBlock.Surround71Layout;

    private static TheaterStereoMix Live(string key, int side = 0) => Stereo with
    {
        LiveKey = key, DownmixSide = side, CinemaMix = Stereo with { DownmixSide = side },
    };

    [Fact]
    public void LiveRouteIdentitySurvivesSnapshotButDoesNotLeakIntoSavedSettings()
    {
        var left = Live("pair", -1).Snapshot();
        Assert.Equal("pair", left.LiveKey);
        Assert.True(left.Matches(Live("pair", -1) with { CinemaMix = Swapped with { DownmixSide = -1 } }));
        Assert.False(left.Matches(Live("pair", 1)));
        Assert.False(left.Matches(Live("other", -1)));
        Assert.False(left.Matches(left with { LiveKey = null }));
        Assert.DoesNotContain(nameof(TheaterStereoMix.LiveKey), JsonSerializer.Serialize(left));
    }

    [Fact]
    public async Task PreviewAndCancelReachLocalAndBothAacSidesAtIdenticalSamplesWithoutChangingAnotherGroup()
    {
        var stream = new Stream(new TheaterPlaybackScene(true, 0, TheaterSurroundMode.Original));
        var blocks = new List<TheaterAudioBlock> { stream.Next(257) };
        var selection = new List<TheaterChannel> { FrontRight };
        stream.Routing.Update("pair", new(selection, [FrontLeft]));
        selection.Clear();
        blocks.Add(stream.Next(533));
        blocks.Add(stream.Next(907));
        blocks.Add(stream.Next(351));
        stream.Routing.Update("pair", Stereo);
        blocks.Add(stream.Next(637));
        blocks.Add(stream.Next(1_411));

        // Read both consumers after the cancel, with boundaries deliberately crossing AAC packets.
        var local = new TheaterStereoMixer(Live("pair"), Layout);
        var other = new TheaterStereoMixer(Live("other"), Layout);
        var rendered = new List<(float Left, float Right)>();
        foreach (var block in blocks)
        {
            Assert.Equal(Origin + rendered.Count, block.FirstSample);
            for (var i = 0; i < block.FrameCount; i++)
            {
                Assert.Equal((.5f, -.25f), Read(other, block, i));
                var sample = Read(local, block, i);
                if (rendered.Count > 0)
                {
                    Assert.InRange(Math.Abs(sample.Left - rendered[^1].Left), 0, .001f);
                    Assert.InRange(Math.Abs(sample.Right - rendered[^1].Right), 0, .001f);
                }
                rendered.Add(sample);
            }
        }
        Assert.Equal((.5f, -.25f), rendered[257]);
        Assert.Equal((-.25f, .5f), rendered[257 + Fade]);
        Assert.Equal((-.25f, .5f), rendered[2_048]);
        Assert.Equal((.5f, -.25f), rendered[2_048 + Fade]);

        var left = AudioChannelRoutes.TheaterMixRoute(0);
        var right = AudioChannelRoutes.TheaterMixRoute(1);
        var mixes = new Dictionary<AudioChannelRoute, TheaterStereoMix>
        {
            [left] = Live("pair", -1).Snapshot(), [right] = Live("pair", 1).Snapshot(),
        };
        var index = 0;
        await foreach (var packet in MiPlayTheaterPcmProjection.ProjectAsync(Blocks(), [left, right], default, mixes))
        {
            Assert.Equal(Origin + index, packet.FirstSample);
            Assert.False(packet.Discontinuity);
            for (var i = 0; i < 1_024; i++, index++)
            {
                AssertMono(packet.Routes[left], i, rendered[index].Left);
                AssertMono(packet.Routes[right], i, rendered[index].Right);
            }
        }
        Assert.Equal(4_096, index);

        async IAsyncEnumerable<TheaterAudioBlock> Blocks()
        {
            await Task.Yield();
            foreach (var block in blocks) yield return block;
        }
    }

    [Fact]
    public void EditingCinemaInStandardModeKeepsTheTrimmedDownmixUntilModeChange()
    {
        var scene = new TheaterPlaybackScene(false, 0, TheaterSurroundMode.Original, -6);
        var stream = new Stream(scene);
        var mixer = new TheaterStereoMixer(Live("desk"), Layout);
        var gain = (float)Math.Pow(10, -6d / 20);
        var expected = (.5f * gain, -.25f * gain);
        Assert.Equal(expected, Read(mixer, stream.Next(257), 0));
        stream.Routing.Update("desk", Swapped);
        var standard = stream.Next(Fade + 1);
        for (var i = 0; i < standard.FrameCount; i++) Assert.Equal(expected, Read(mixer, standard, i));
        scene.RequestMode(true);
        var transition = stream.Next(TheaterAudioModeBlend.TransitionFrames + 1);
        Assert.Equal(expected, Read(mixer, transition, 0));
        Assert.Equal((-.25f, .5f), Read(mixer, transition, transition.FrameCount - 1));
    }

    [Fact]
    public void CinemaWithoutSceneSupportsAnEmptyDraftAndLastEditWinsDuringFade()
    {
        var stream = new Stream();
        var mixer = new TheaterStereoMixer(Stereo with { LiveKey = "desk" }, Layout);
        Assert.Equal((.5f, -.25f), Read(mixer, stream.Next(64), 0));
        stream.Routing.Update("desk", new([], []));
        var muted = stream.Next(Fade + 1);
        Assert.Equal((.5f, -.25f), Read(mixer, muted, 0));
        Assert.Equal((0f, 0f), Read(mixer, muted, Fade));
        stream.Routing.Update("desk", Swapped);
        var preview = stream.Next(720);
        // Consume every frame in order, just like the PCM projection and local renderer.
        var last = Read(mixer, preview, 0);
        Assert.Equal((0f, 0f), last);
        for (var i = 1; i < preview.FrameCount; i++) last = Read(mixer, preview, i);
        Assert.InRange(last.Left, -.126f, -.124f);
        stream.Routing.Update("desk", new([FrontLeft], []));
        stream.Routing.Update("desk", Stereo);
        var next = stream.Next(720 + Fade);
        for (var i = 0; i < next.FrameCount; i++)
        {
            var frame = Read(mixer, next, i);
            Assert.InRange(Math.Abs(frame.Left - last.Left), 0, .001f);
            Assert.InRange(Math.Abs(frame.Right - last.Right), 0, .001f);
            if (i == 720) Assert.Equal((-.25f, .5f), frame);
            last = frame;
        }
        Assert.Equal((.5f, -.25f), Read(mixer, stream.Next(1), 0));
    }

    private static (float Left, float Right) Read(TheaterStereoMixer mixer, TheaterAudioBlock block, int frame)
    {
        mixer.Mix(block, frame, out var left, out var right);
        return (left, right);
    }

    private static void AssertMono(byte[] pcm, int frame, float expected)
    {
        var sample = (short)MathF.Round(expected * 32_768);
        Assert.Equal(sample, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(frame * 4)));
        Assert.Equal(sample, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(frame * 4 + 2)));
    }

    private sealed class Stream(TheaterPlaybackScene? scene = null)
    {
        private long first = Origin;
        public TheaterLiveRouting Routing { get; } = new();

        public TheaterAudioBlock Next(int count)
        {
            var samples = new float[count * Layout.Count];
            for (var i = 0; i < samples.Length; i += Layout.Count)
            {
                samples[i] = .5f;
                samples[i + 1] = -.25f;
            }
            var block = new TheaterAudioBlock(first, Layout, samples);
            first += count;
            return Routing.Apply(scene?.Process(block) ?? block);
        }
    }
}
