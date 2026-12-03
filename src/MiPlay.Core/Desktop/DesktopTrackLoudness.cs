using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;

namespace MiPlay.Desktop.Services;

public sealed record DesktopLoudnessOptions(bool Enabled = false, double TargetLufs = -18)
{
    internal DesktopLoudnessOptions Validated() =>
        this with { TargetLufs = double.IsFinite(TargetLufs) ? Math.Clamp(TargetLufs, -30, -10) : -18 };
}

public sealed record DesktopLoudnessStatus(double GainDb, double? LearnedLufs);

/// <summary>Measures the unmodified 48 kHz stereo feed and applies one fixed gain per track occurrence.</summary>
internal sealed class DesktopTrackLoudness
{
    private const double BoundarySeconds = 1.25;
    private const int SampleRate = 48_000;
    private const int MaximumSavedTracks = 256;
    private readonly string path;
    private readonly object gate = new();
    private readonly Dictionary<string, Measurement> learned = new(StringComparer.Ordinal);
    private DesktopLoudnessOptions options;
    private MiPlayMediaSnapshot? media;
    private string route = "", key = "";
    private StereoLoudnessMeter? meter;
    private Measurement? measurement;
    private double gainDb, gain = 1;
    private int framesSinceMetadata;
    private bool canLearn;
    private ulong? expectedFrameTime;
    private Task save = Task.CompletedTask;

    internal DesktopTrackLoudness(string path, DesktopLoudnessOptions options)
    {
        this.path = path;
        this.options = options.Validated();
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length <= 128 * 1024)
                foreach (var (id, value) in JsonSerializer.Deserialize<Dictionary<string, Measurement>>(File.ReadAllText(path)) ?? [])
                    if (id.Length == 64 && value is { Lufs: >= -70 and <= 10, Peak: > 0 and <= 1 })
                        learned[id] = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        Trim();
    }

    internal bool Enabled => Volatile.Read(ref options).Enabled;

    internal DesktopLoudnessStatus Status
    {
        get { lock (gate) return new(options.Enabled ? gainDb : 0, measurement?.Lufs); }
    }

    internal void SetOptions(DesktopLoudnessOptions value)
    {
        lock (gate)
        {
            // Start a fresh occurrence after enabling. A mid-track start cannot teach a track.
            Volatile.Write(ref options, value.Validated());
            Reset(null, "");
        }
    }

    internal void Process(PcmFrameRead frame, MiPlayMediaSnapshot? current, string captureRoute)
    {
        lock (gate)
        {
            if (!options.Enabled) return;
            if (current is { } candidate && (string.IsNullOrWhiteSpace(candidate.Title) ||
                candidate.DurationMilliseconds is < 20_000 or > 7_200_000))
                current = null;
            if (current is null || media is null || route != captureRoute || !SameTrack(media, current))
            {
                Finish();
                Reset(current, captureRoute);
            }
            if (current is null || !current.Playing) { if (media != current) Finish(); media = current; return; }

            if (media is { } previous && current.PositionMilliseconds != previous.PositionMilliseconds)
            {
                var moved = current.PositionMilliseconds - previous.PositionMilliseconds;
                if (moved < -500 && current.PositionMilliseconds <= BoundarySeconds * 1000 &&
                    previous.PositionMilliseconds >= previous.DurationMilliseconds - BoundarySeconds * 1000)
                {
                    Finish();
                    Reset(current, captureRoute);
                }
                else if (moved < -500 || Math.Abs(moved - framesSinceMetadata * 1000d / SampleRate) > 2_500)
                    canLearn = false;
                framesSinceMetadata = 0;
            }
            media = current;
            if (current.PlaybackRate != 1) canLearn = false;

            var samples = MemoryMarshal.Cast<byte, short>(frame.Bytes.AsSpan());
            if (frame.CaptureDiscontinuity || frame.ReanchorPresentationTimeline ||
                (expectedFrameTime is { } expected &&
                    Math.Abs((long)frame.PresentationTimeMicroseconds - (long)expected) > 50_000))
                canLearn = false;
            expectedFrameTime = PcmPresentationTimestamp.AddBytes(frame.PresentationTimeMicroseconds,
                frame.Bytes.Length, PcmFrameFormat.MiPlayAac);
            framesSinceMetadata += samples.Length / 2;
            if (canLearn && meter is { } active && active.Seconds <= current.DurationMilliseconds / 1000d + BoundarySeconds)
                active.Add(samples);
            else if (canLearn)
                canLearn = false;

            if (gain != 1)
                for (var index = 0; index < samples.Length; index++)
                    samples[index] = (short)Math.Clamp(Math.Round(samples[index] * gain), short.MinValue, short.MaxValue);
        }
    }

    internal Task EndCapture()
    {
        lock (gate) { Finish(); Reset(null, ""); return save; }
    }

    private void Reset(MiPlayMediaSnapshot? current, string captureRoute)
    {
        media = current; route = captureRoute; framesSinceMetadata = 0; expectedFrameTime = null;
        key = current is null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{current.TrackId}\u001f{current.DurationMilliseconds}\u001f{captureRoute}\u001f48000-stereo")));
        measurement = learned.GetValueOrDefault(key);
        gainDb = measurement is { } saved ? CalculateGain(options.TargetLufs, saved.Lufs, saved.Peak) : 0;
        gain = Math.Pow(10, gainDb / 20);
        canLearn = current is { PositionMilliseconds: <= 1250, PlaybackRate: 1 } && measurement is null;
        meter = canLearn ? new() : null;
    }

    private void Finish()
    {
        if (!canLearn || media is not { } last || meter is not { } active) return;
        var duration = last.DurationMilliseconds / 1000d;
        if (last.PositionMilliseconds / 1000d < duration - BoundarySeconds ||
            Math.Abs(active.Seconds - duration) > Math.Clamp(duration * .005, .05, .5) ||
            active.Peak <= 0 || active.IntegratedLufs() is not (>= -70 and <= 10 and var loudness)) return;

        canLearn = false;
        learned[key] = new(loudness, active.Peak);
        Trim();
        var contents = learned.ToArray();
        save = save.ContinueWith(_ =>
        {
            try
            {
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(contents.ToDictionary()));
                File.Move(temporary, path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Trim()
    {
        while (learned.Count > MaximumSavedTracks) learned.Remove(learned.Keys.First());
    }

    internal static double CalculateGain(double target, double lufs, double peak) =>
        Math.Max(-24, Math.Min(Math.Clamp(target - lufs, -24, 18), -1 - 20 * Math.Log10(peak)));

    private static bool SameTrack(MiPlayMediaSnapshot left, MiPlayMediaSnapshot right) =>
        left.Title == right.Title && left.Artist == right.Artist && left.Album == right.Album &&
        left.Source == right.Source && left.DurationMilliseconds == right.DurationMilliseconds;

    public sealed record Measurement(double Lufs, double Peak);
}

/// <summary>BS.1770 integrated stereo loudness with 400 ms windows, 75% overlap and two gates.</summary>
internal sealed class StereoLoudnessMeter
{
    private const int HopFrames = 4_800;
    private static readonly double AbsoluteGate = Math.Pow(10, (-70 + .691) / 10);
    private readonly double[] hops = new double[4];
    private readonly List<double> windows = [];
    private Filter left, right;
    private long frames;
    private double energy;
    private int hopIndex;

    internal double Peak { get; private set; }
    internal double Seconds => frames / 48_000d;

    internal void Add(ReadOnlySpan<short> samples)
    {
        for (int index = 0; index < samples.Length; index += 2)
        {
            double l = samples[index] / 32768d, r = samples[index + 1] / 32768d;
            Peak = Math.Max(Peak, Math.Max(Math.Abs(l), Math.Abs(r)));
            l = left.Process(l); r = right.Process(r);
            energy += l * l + r * r;
            if (++frames % HopFrames != 0) continue;
            hops[hopIndex] = energy / HopFrames;
            hopIndex = (hopIndex + 1) % hops.Length;
            energy = 0;
            if (frames >= 4 * HopFrames) windows.Add((hops[0] + hops[1] + hops[2] + hops[3]) / 4);
        }
    }

    internal double? IntegratedLufs()
    {
        var absolute = windows.Where(power => power > AbsoluteGate).ToArray();
        if (absolute.Length == 0) return null;
        var threshold = Math.Max(AbsoluteGate, absolute.Average() / 10);
        return -.691 + 10 * Math.Log10(absolute.Where(power => power >= threshold).Average());
    }

    private struct Filter
    {
        private double shelf1, shelf2, highpass1, highpass2;
        internal double Process(double sample)
        {
            var shelf = 1.53512485958697 * sample + shelf1;
            shelf1 = -2.69169618940638 * sample + 1.69065929318241 * shelf + shelf2;
            shelf2 = 1.19839281085285 * sample - .73248077421585 * shelf;
            var result = shelf + highpass1;
            highpass1 = -2 * shelf + 1.99004745483398 * result + highpass2;
            highpass2 = shelf - .99007225036621 * result;
            return result;
        }
    }
}
