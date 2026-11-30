namespace MiPlay.Core.Audio;

public enum TrackLoudnessKind { Automatic, Stereo, Multichannel }

public sealed record TrackLoudnessOptions(bool Enabled = false, double TargetLufs = -18,
    double StereoPresetDb = 0, double MultichannelPresetDb = 6);

/// <param name="Key">Stable recording AND capture-route identity. No playback-position or artwork revision.</param>
public sealed record TrackLoudnessTrack(string Key, string Title, double PositionSeconds, double DurationSeconds, bool Playing);
public sealed record TrackLoudnessOverride(string TrackKey, TrackLoudnessKind Kind = TrackLoudnessKind.Automatic, double? ManualGainDb = null);
public sealed record TrackLoudnessMeasurement(string TrackKey, string LayoutKey, double IntegratedLufs,
    double SamplePeak, double DurationSeconds, double CapturedSeconds);
public sealed record TrackLoudnessState(TrackLoudnessOptions Options,
    TrackLoudnessOverride[] Overrides, TrackLoudnessMeasurement[] Measurements);
public sealed record TrackLoudnessSnapshot(string? TrackKey, string Title, TrackLoudnessKind Kind, int RawChannelCount,
    bool Enabled, double GainDb, bool HasLearned, double? MeasuredLufs, double? LearnedLufs,
    long ClippedSamples, double LearningSeconds, bool CanLearn, string GainSource);

/// <summary>
/// Applies one linked gain to every source channel. Streaming measurements NEVER change that gain.
/// A near-complete uninterrupted first play teaches subsequent plays; there is no compressor or AGC.
/// Metadata updates, persistence and Process may be called from separate threads.
/// </summary>
public sealed class TrackLoudnessProcessor
{
    private const double MinimumTrackSeconds = 20;
    private const double MaximumTrackSeconds = 7200;
    private const double BoundaryTolerance = 1.25;
    private const double SeekTolerance = 2.5;
    private const int MaximumSavedTracks = 256;
    private const double HeadroomDb = -1;
    private readonly object gate = new();
    private readonly Dictionary<string, TrackLoudnessOverride> overrides = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Track, string Layout), TrackLoudnessMeasurement> measurements = [];
    private TrackLoudnessOptions options = new();
    private TrackLoudnessOptions activeOptions = new();
    private TrackLoudnessTrack? track;
    private TrackLoudnessMeter? meter;
    private TheaterChannel[] layout = [];
    private string layoutKey = "";
    private TrackLoudnessMeasurement? learned;
    private double gainDb, gain = 1;
    private bool gainLocked, learnValid;
    private long nextSample = -1, clippedSamples, revision, framesAtMetadata;
    private double firstPosition;
    private string gainSource = "disabled";

    public long Revision { get { lock (gate) return revision; } }

    public TrackLoudnessSnapshot Current
    {
        get
        {
            lock (gate)
                return new(track?.Key, track?.Title ?? "", CurrentOverride.Kind, layout.Length, options.Enabled,
                    gainDb, track is not null && measurements.ContainsKey((track.Key, layoutKey)), meter?.IntegratedLufs,
                    track is not null && measurements.TryGetValue((track.Key, layoutKey), out var saved) ? saved.IntegratedLufs : null,
                    clippedSamples, meter?.Seconds ?? 0, learnValid && meter is not null, gainSource);
        }
    }

    public void SetOptions(TrackLoudnessOptions value)
    {
        lock (gate)
        {
            value = Normalize(value);
            if (options == value) return;
            var enabledChanged = value.Enabled != options.Enabled;
            options = value;
            revision++;
            // Target and presets are a next-track preference. Only an explicit enable switch affects this play.
            if (enabledChanged) { activeOptions = activeOptions with { Enabled = value.Enabled }; ResolveGain(); }
        }
    }

    public void UpdateTrack(TrackLoudnessTrack? value)
    {
        lock (gate)
        {
            if (value is not null && (string.IsNullOrWhiteSpace(value.Key) || value.Key.Length > 512 || !double.IsFinite(value.PositionSeconds) ||
                !double.IsFinite(value.DurationSeconds))) value = null;
            if (track?.Key != value?.Key)
            {
                FinishOccurrence();
                StartOccurrence(value);
                return;
            }
            if (value is null) return;
            var delta = value.PositionSeconds - track!.PositionSeconds;
            if (delta < -BoundaryTolerance)
            {
                if (value.PositionSeconds >= 0 && value.PositionSeconds <= CompletionTolerance(value.DurationSeconds))
                {
                    FinishOccurrence();
                    StartOccurrence(value);
                    return;
                }
                learnValid = false;
            }
            if (meter is not null && track.Playing && value.Playing)
            {
                var capturedDelta = (meter.Frames - framesAtMetadata) / (double)TheaterAudioBlock.SampleRate;
                if (Math.Abs(delta - capturedDelta) > SeekTolerance) learnValid = false;
            }
            track = value;
            framesAtMetadata = meter?.Frames ?? 0;
        }
    }

    /// <summary>Explicit user change, immediately reselects the fixed preset for this play.</summary>
    public void SetTrackKind(TrackLoudnessKind kind)
    {
        lock (gate)
        {
            if (track is null || !Enum.IsDefined(kind) || CurrentOverride.Kind == kind) return;
            SaveOverride(CurrentOverride with { Kind = kind });
            if (gainLocked)
            {
                // A fixed 7.1 endpoint may carry stereo OR Dolby material. Never reuse a differently tagged pass.
                learnValid = false;
                layoutKey = MakeLayoutKey(layout, kind);
                learned = measurements.GetValueOrDefault((track.Key, layoutKey));
            }
            ResolveGain();
        }
    }

    /// <summary>Explicit absolute single-track gain; null restores learned/preset automatic gain.</summary>
    public void SetManualGain(double? decibels)
    {
        lock (gate)
        {
            if (track is null || decibels is { } db && !double.IsFinite(db)) return;
            SaveOverride(CurrentOverride with { ManualGainDb = decibels is { } value ? Math.Clamp(value, -24, 18) : null });
            ResolveGain();
        }
    }

    /// <summary>Call on raw 48 kHz floating-point PCM, BEFORE surround generation and routing.</summary>
    public TheaterAudioBlock Process(TheaterAudioBlock input)
    {
        lock (gate)
        {
            if (input.Channels.Count is < 1 or > 9 || input.InterleavedSamples.Length % input.Channels.Count != 0 ||
                !ValidLayout(input.Channels))
                throw new ArgumentException("Invalid source PCM layout.", nameof(input));
            if (!gainLocked) LockSource(input);
            else if (!layout.SequenceEqual(input.Channels))
            {
                // No mid-song preset jump when the endpoint format changes. Such a mixed-layout pass is not learnable.
                learnValid = false;
            }
            if (track?.Playing == true && meter is not null && layout.SequenceEqual(input.Channels))
            {
                // WASAPI may mark the initial packet as a discontinuity: there is no earlier captured audio to lose.
                if (input.Discontinuity && meter.Frames > 0 || nextSample >= 0 && input.FirstSample != nextSample) learnValid = false;
                meter.Add(input);
            }
            nextSample = input.FirstSample + input.FrameCount;
            // Disabled means a strict PCM bypass; the downstream format converter retains its existing sanitization policy.
            if (!activeOptions.Enabled) return input;
            var source = input.InterleavedSamples;
            if (gain == 1 && IsNormalised(source)) return input;
            var output = new float[source.Length];
            for (var index = 0; index < source.Length; index++)
            {
                var value = source[index];
                if (!float.IsFinite(value)) { output[index] = 0; clippedSamples++; continue; }
                var amplified = value * gain;
                if (amplified > 1 || amplified < -1) clippedSamples++;
                output[index] = (float)Math.Clamp(amplified, -1, 1);
            }
            return input with { InterleavedSamples = output };
        }
    }

    /// <summary>Stops an occurrence; partial plays never replace a previous complete measurement.</summary>
    public void EndSession()
    {
        lock (gate) { FinishOccurrence(); StartOccurrence(null); }
    }

    /// <summary>
    /// A temporary system-media outage must not turn the same ongoing song into a fresh preset play.
    /// Retain the locked gain and invalidate this measurement because the missing timeline cannot prove full coverage.
    /// </summary>
    public void SuspendTrack()
    {
        lock (gate)
        {
            learnValid = false;
            if (track is not null) track = track with { Playing = false };
        }
    }

    /// <summary>Clears this recording's learned formats for subsequent plays without changing the current gain.</summary>
    public void ForgetTrackLearning()
    {
        lock (gate)
        {
            if (track is null) return;
            var keys = measurements.Keys.Where(key => key.Track == track.Key).ToArray();
            if (keys.Length == 0) return;
            foreach (var key in keys) measurements.Remove(key);
            learned = null;
            revision++;
        }
    }

    public TrackLoudnessState ExportState()
    {
        lock (gate) return new(options, overrides.Values.ToArray(), measurements.Values.ToArray());
    }

    public void RestoreState(TrackLoudnessState state)
    {
        lock (gate)
        {
            options = Normalize(state.Options ?? new());
            overrides.Clear();
            measurements.Clear();
            foreach (var entry in (state.Overrides ?? []).TakeLast(MaximumSavedTracks))
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.TrackKey) && entry.TrackKey.Length <= 512 && Enum.IsDefined(entry.Kind) &&
                    (entry.ManualGainDb is null || double.IsFinite(entry.ManualGainDb.Value)))
                    overrides[entry.TrackKey] = entry with { ManualGainDb = entry.ManualGainDb is { } db ? Math.Clamp(db, -24, 18) : null };
            foreach (var entry in (state.Measurements ?? []).TakeLast(MaximumSavedTracks))
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.TrackKey) && entry.TrackKey.Length <= 512 &&
                    !string.IsNullOrWhiteSpace(entry.LayoutKey) && entry.LayoutKey.Length <= 64 &&
                    double.IsFinite(entry.IntegratedLufs) && entry.IntegratedLufs is >= -70 and <= 20 &&
                    double.IsFinite(entry.SamplePeak) && entry.SamplePeak is > 0 and <= 16 &&
                    double.IsFinite(entry.DurationSeconds) && entry.DurationSeconds is >= MinimumTrackSeconds and <= MaximumTrackSeconds &&
                    double.IsFinite(entry.CapturedSeconds) && Math.Abs(entry.CapturedSeconds - entry.DurationSeconds) <= CompletionTolerance(entry.DurationSeconds))
                    measurements[(entry.TrackKey, entry.LayoutKey)] = entry;
            revision++;
            activeOptions = options;
            if (track is null) { gainDb = 0; gain = 1; gainSource = "disabled"; }
        }
    }

    private TrackLoudnessOverride CurrentOverride => track is null ? new("") : overrides.GetValueOrDefault(track.Key) ?? new(track.Key);

    private void SaveOverride(TrackLoudnessOverride value)
    {
        if (CurrentOverride == value) return;
        if (value.Kind == TrackLoudnessKind.Automatic && value.ManualGainDb is null) overrides.Remove(value.TrackKey);
        else overrides[value.TrackKey] = value;
        Trim(overrides);
        revision++;
    }

    private void StartOccurrence(TrackLoudnessTrack? value)
    {
        track = value;
        activeOptions = options;
        meter = null;
        layout = [];
        layoutKey = "";
        learned = null;
        gainLocked = false;
        learnValid = true;
        nextSample = -1;
        framesAtMetadata = clippedSamples = 0;
        firstPosition = value?.PositionSeconds ?? 0;
        gain = 1;
        gainDb = 0;
        gainSource = "disabled";
    }

    private void LockSource(TheaterAudioBlock input)
    {
        gainLocked = true;
        layout = input.Channels.ToArray();
        layoutKey = MakeLayoutKey(layout, CurrentOverride.Kind);
        if (track is null) activeOptions = options;
        if (track is not null)
        {
            firstPosition = track.PositionSeconds;
            // GSMTC can report its first position after a coarse poll. This timestamp allowance does NOT
            // relax FinishOccurrence's separate requirement to have captured essentially the entire PCM duration.
            learnValid = learnValid && firstPosition >= 0 && firstPosition <= BoundaryTolerance &&
                track.DurationSeconds is >= MinimumTrackSeconds and <= MaximumTrackSeconds;
            meter = new(layout);
            learned = measurements.GetValueOrDefault((track.Key, layoutKey));
        }
        ResolveGain();
    }

    private void ResolveGain()
    {
        if (!activeOptions.Enabled) { gainDb = 0; gainSource = "disabled"; }
        else if (track is not null && CurrentOverride.ManualGainDb is { } manual) { gainDb = manual; gainSource = "manual"; }
        else if (learned is { } measurement)
        {
            var requested = Math.Clamp(activeOptions.TargetLufs - measurement.IntegratedLufs, -24, 18);
            // This ceiling is computed ONCE from the previous complete play; never rides current peaks.
            var peakCeiling = HeadroomDb - 20 * Math.Log10(measurement.SamplePeak);
            gainDb = Math.Clamp(Math.Min(requested, peakCeiling), -24, 18);
            gainSource = "learned";
        }
        else
        {
            var kind = CurrentOverride.Kind;
            var multichannel = kind == TrackLoudnessKind.Multichannel || kind == TrackLoudnessKind.Automatic && layout.Length > 2;
            gainDb = multichannel ? activeOptions.MultichannelPresetDb : activeOptions.StereoPresetDb;
            gainSource = "preset";
        }
        gain = Math.Pow(10, gainDb / 20);
    }

    private void FinishOccurrence()
    {
        if (track is null || meter is null || !learnValid || meter.HasInvalidSamples || meter.CapacityExceeded ||
            track.DurationSeconds is < MinimumTrackSeconds or > MaximumTrackSeconds ||
            track.PositionSeconds < track.DurationSeconds - BoundaryTolerance ||
            Math.Abs(meter.Seconds - track.DurationSeconds) > CompletionTolerance(track.DurationSeconds) ||
            meter.IntegratedLufs is not { } loudness || !double.IsFinite(loudness) || loudness is < -70 or > 20 ||
            meter.SamplePeak is <= 0 or > 16) return;
        measurements[(track.Key, layoutKey)] = new(track.Key, layoutKey, loudness, meter.SamplePeak,
            track.DurationSeconds, meter.Seconds);
        Trim(measurements);
        revision++;
    }

    private static TrackLoudnessOptions Normalize(TrackLoudnessOptions value) => value with
    {
        TargetLufs = double.IsFinite(value.TargetLufs) ? Math.Clamp(value.TargetLufs, -30, -10) : -18,
        StereoPresetDb = double.IsFinite(value.StereoPresetDb) ? Math.Clamp(value.StereoPresetDb, -24, 18) : 0,
        MultichannelPresetDb = double.IsFinite(value.MultichannelPresetDb) ? Math.Clamp(value.MultichannelPresetDb, -24, 18) : 6,
    };

    // At most half a second, and only 0.5% of short tracks, may be unobserved at the boundaries.
    private static double CompletionTolerance(double duration) => Math.Clamp(duration * .005, .05, .5);

    private static string MakeLayoutKey(IReadOnlyList<TheaterChannel> channels, TrackLoudnessKind kind) =>
        string.Join(",", channels.Select(channel => (int)channel)) + ":" + (int)kind;

    private static bool ValidLayout(IReadOnlyList<TheaterChannel> channels)
    {
        for (var index = 0; index < channels.Count; index++)
        {
            if (!Enum.IsDefined(channels[index])) return false;
            for (var previous = 0; previous < index; previous++)
                if (channels[index] == channels[previous]) return false;
        }
        return true;
    }

    private static bool IsNormalised(float[] samples)
    {
        foreach (var sample in samples)
            if (!float.IsFinite(sample) || sample is < -1 or > 1) return false;
        return true;
    }

    private static void Trim<TKey, TValue>(Dictionary<TKey, TValue> entries) where TKey : notnull
    {
        while (entries.Count > MaximumSavedTracks) entries.Remove(entries.Keys.First());
    }
}
