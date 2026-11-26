using System.Buffers.Binary;
using System.Numerics;
using NAudio.Wave;

namespace WindowsMultichannelCapture;

internal sealed record ProbeLayout(string Name, uint Mask)
{
    internal int Channels => BitOperations.PopCount(Mask);
    internal static ProbeLayout Parse(string name) => name switch
    {
        "stereo" => new(name, 0x0003),
        "5.1" => new(name, 0x003F),
        "5.1-side" => new(name, 0x060F),
        "7.1" => new(name, 0x063F),
        _ => throw new ArgumentException("--layout must be stereo, 5.1, 5.1-side or 7.1.")
    };
}

internal sealed record PcmFormat(
    int SampleRate, int Channels, int Bits, int ValidBits, int BlockAlign, uint? ChannelMask, string Encoding)
{
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid Float = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly string[] Positions =
        ["FL", "FR", "FC", "LFE", "BL", "BR", "FLC", "FRC", "BC", "SL", "SR", "TC", "TFL", "TFC", "TFR", "TBL", "TBC", "TBR"];

    public string? ChannelMaskHex => ChannelMask is { } mask ? $"0x{mask:X8}" : null;
    public bool SupportedPcm =>
        SampleRate is > 0 and <= 384_000 && Channels is > 0 and <= 32 && ValidBits > 0 && ValidBits <= Bits &&
        BlockAlign == Channels * (Bits / 8) &&
        ((Encoding == "pcm" && Bits is 16 or 24 or 32) || (Encoding == "float" && Bits == 32 && ValidBits == 32));

    internal uint? EffectiveMask => ChannelMask is > 0 ? ChannelMask : Channels switch { 1 => 0x4, 2 => 0x3, _ => null };

    internal static PcmFormat Describe(WaveFormat format)
    {
        if (format is WaveFormatExtensible extended)
        {
            // NAudio v2.3 exposes SubFormat and serializes the complete fmt
            // chunk, keeping the otherwise private mask and valid-bit fields.
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            format.Serialize(writer);
            var bytes = stream.ToArray();
            var validBits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22));
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24));
            return new(format.SampleRate, format.Channels, format.BitsPerSample, validBits,
                format.BlockAlign, mask, extended.SubFormat == Pcm ? "pcm" : extended.SubFormat == Float ? "float" : extended.SubFormat.ToString());
        }
        return new(format.SampleRate, format.Channels, format.BitsPerSample, format.BitsPerSample,
            format.BlockAlign, null, format.Encoding switch
            {
                WaveFormatEncoding.Pcm => "pcm",
                WaveFormatEncoding.IeeeFloat => "float",
                _ => format.Encoding.ToString()
            });
    }

    internal string Position(int channel)
    {
        if (EffectiveMask is not { } mask || BitOperations.PopCount(mask) != Channels) return $"channel-{channel + 1}";
        for (var bit = 0; bit < 32; bit++)
            if ((mask & (1u << bit)) != 0 && channel-- == 0)
                return bit < Positions.Length ? Positions[bit] : $"mask-bit-{bit}";
        throw new ArgumentOutOfRangeException(nameof(channel));
    }

    internal double ReadSample(ReadOnlySpan<byte> source) => Bits switch
    {
        16 => BinaryPrimitives.ReadInt16LittleEndian(source) / 32768d,
        24 => ((source[0] << 8 | source[1] << 16 | source[2] << 24) >> 8) / 8388608d,
        32 when Encoding == "float" => BinaryPrimitives.ReadSingleLittleEndian(source),
        32 => BinaryPrimitives.ReadInt32LittleEndian(source) / 2147483648d,
        _ => throw new NotSupportedException($"Cannot read {Bits}-bit samples.")
    };
}

internal sealed record ProbeSignal(WaveFormat WaveFormat, PcmFormat Format, byte[] Data, double[] Frequencies);
internal sealed record ChannelMeasurement(
    int Channel, string Position, double? PeakDbfs, double? RmsDbfs, int NonFiniteSamples, int ClippedSamples,
    double? ExpectedHz, double? DetectedHz, double? MarkerDbfs, double? StrongestLeakDbRelativeToMarker, bool? MarkerMatched);

internal static class PcmProbeSignal
{
    private const double SignalAmplitude = 0.06309573444801933; // −24 dBFS
    private const double MinimumMarkerDbfs = -45;
    private const double MaximumLeakDb = -30;

    internal static WaveFormat CreateWaveFormat(ProbeLayout layout, int rate, int bits) =>
        new WaveFormatExtensible(rate, bits, layout.Channels, (int)layout.Mask);

    internal static ProbeSignal Create(ProbeLayout layout, int rate, int bits, int seconds)
    {
        var wave = CreateWaveFormat(layout, rate, bits);
        var format = PcmFormat.Describe(wave);
        var frequencies = Enumerable.Range(0, layout.Channels).Select(index => Frequency(format.Position(index))).ToArray();
        var frames = checked(rate * seconds);
        var output = new byte[checked(frames * format.BlockAlign)];
        var steps = frequencies.Select(value => 2 * Math.PI * value / rate).ToArray();
        var rampFrames = Math.Max(1, rate / 100);
        for (var frame = 0; frame < frames; frame++)
        {
            var ramp = Math.Min(1, Math.Min(frame, frames - 1 - frame) / (double)rampFrames);
            for (var channel = 0; channel < layout.Channels; channel++)
            {
                var value = SignalAmplitude * ramp * Math.Sin(steps[channel] * frame);
                var offset = frame * format.BlockAlign + channel * (bits / 8);
                if (bits == 16) BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(offset), (short)Math.Round(value * short.MaxValue));
                else
                {
                    var sample = (int)Math.Round(value * 8_388_607);
                    output[offset] = (byte)sample;
                    output[offset + 1] = (byte)(sample >> 8);
                    output[offset + 2] = (byte)(sample >> 16);
                }
            }
        }
        return new(wave, format, output, frequencies);
    }

    internal static ChannelMeasurement[] Evaluate(ReadOnlySpan<byte> pcm, PcmFormat format, ProbeSignal? signal)
    {
        var measured = new ChannelMeasurement[format.Channels];
        var frameCount = pcm.Length / format.BlockAlign;
        var frequencies = signal?.Frequencies ?? [];
        var coefficients = frequencies.Select(f => 2 * Math.Cos(2 * Math.PI * f / format.SampleRate)).ToArray();
        var expectedPositions = signal is null ? [] :
            Enumerable.Range(0, signal.Format.Channels).Select(signal.Format.Position).ToArray();
        for (var channel = 0; channel < measured.Length; channel++)
        {
            var first = new double[frequencies.Length];
            var second = new double[frequencies.Length];
            double peak = 0, sumSquares = 0;
            int nonFinite = 0, clipped = 0;
            for (var pos = channel * (format.Bits / 8); pos < pcm.Length; pos += format.BlockAlign)
            {
                var sample = format.ReadSample(pcm[pos..]);
                if (!double.IsFinite(sample)) { nonFinite++; continue; }
                var abs = Math.Abs(sample);
                peak = Math.Max(peak, abs);
                sumSquares += sample * sample;
                if (abs >= 1) clipped++;
                for (var i = 0; i < frequencies.Length; i++)
                {
                    var value = sample + coefficients[i] * first[i] - second[i];
                    second[i] = first[i];
                    first[i] = value;
                }
            }

            var position = format.Position(channel);
            double? expectedHz = null, detectedHz = null, markerDbfs = null, leakage = null;
            bool? matched = null;
            if (signal is not null)
            {
                var expected = Array.IndexOf(expectedPositions, position);
                var amplitudes = Enumerable.Range(0, frequencies.Length).Select(i =>
                    2 * Math.Sqrt(Math.Max(0, first[i] * first[i] + second[i] * second[i] - coefficients[i] * first[i] * second[i])) /
                    Math.Max(1, frameCount)).ToArray();
                var detected = Array.IndexOf(amplitudes, amplitudes.Max());
                if (amplitudes[detected] > 0) detectedHz = frequencies[detected];
                matched = false;
                if (expected >= 0)
                {
                    expectedHz = frequencies[expected];
                    markerDbfs = Db(amplitudes[expected]);
                    var strongestLeak = amplitudes.Where((_, i) => i != expected).DefaultIfEmpty(0).Max();
                    if (amplitudes[expected] > 0) leakage = Db(strongestLeak / amplitudes[expected]);
                    matched = markerDbfs >= MinimumMarkerDbfs && detected == expected &&
                        (leakage is null || leakage <= MaximumLeakDb) && clipped == 0 && nonFinite == 0;
                }
            }
            measured[channel] = new(channel + 1, position, Db(peak), Db(Math.Sqrt(sumSquares / Math.Max(1, frameCount))),
                nonFinite, clipped, expectedHz, detectedHz, markerDbfs, leakage, matched);
        }
        return measured;
    }

    private static double? Db(double value) => value > 0 ? 20 * Math.Log10(value) : null;

    private static double Frequency(string position) => position switch
    {
        "FL" => 311, "FR" => 431, "FC" => 587, "LFE" => 73, "BL" => 739, "BR" => 907, "SL" => 1061, "SR" => 1213,
        _ => throw new ArgumentException($"No probe frequency for {position}.")
    };

    internal static void SelfTest()
    {
        foreach (var layoutName in new[] { "stereo", "5.1", "5.1-side", "7.1" })
        foreach (var bits in new[] { 16, 24 })
        {
            var layout = ProbeLayout.Parse(layoutName);
            var signal = Create(layout, 48_000, bits, 1);
            Check(signal.Format.ChannelMask == layout.Mask && signal.Format.Channels == layout.Channels, "format metadata");
            Check(Evaluate(signal.Data, signal.Format, signal).All(row => row.MarkerMatched == true), "expected independent tones");

            using var output = new MemoryStream();
            using (var wave = new WaveFileWriter(output, signal.WaveFormat)) wave.Write(signal.Data, 0, signal.Data.Length);
            var written = output.ToArray();
            using var read = new WaveFileReader(new MemoryStream(written));
            // Read the fmt chunk directly because WaveFileReader can flatten
            // an extensible format in its managed WaveFormat property.
            Check(written.AsSpan(12, 4).SequenceEqual("fmt "u8) &&
                BinaryPrimitives.ReadUInt16LittleEndian(written.AsSpan(20)) == 0xFFFE &&
                BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(40)) == layout.Mask &&
                read.WaveFormat.Channels == layout.Channels && read.Length == signal.Data.Length,
                "WAV channel mask and length");

            var swapped = (byte[])signal.Data.Clone();
            var sampleBytes = bits / 8;
            for (var offset = 0; offset < swapped.Length; offset += signal.Format.BlockAlign)
                for (var i = 0; i < sampleBytes; i++)
                    (swapped[offset + i], swapped[offset + sampleBytes + i]) = (swapped[offset + sampleBytes + i], swapped[offset + i]);
            Check(Evaluate(swapped, signal.Format, signal).Take(2).All(row => row.MarkerMatched == false), "swapped channels detected");

            var repeated = (byte[])signal.Data.Clone();
            for (var offset = 0; offset < repeated.Length; offset += signal.Format.BlockAlign)
                repeated.AsSpan(offset, sampleBytes).CopyTo(repeated.AsSpan(offset + sampleBytes, sampleBytes));
            Check(Evaluate(repeated, signal.Format, signal)[1].MarkerMatched == false, "duplicate channel detected");
            Check(Evaluate(new byte[signal.Format.BlockAlign * 100], signal.Format, signal).All(row => row.MarkerMatched == false), "silence rejected");
        }
    }

    private static void Check(bool condition, string assertion)
    {
        if (!condition) throw new InvalidOperationException($"Self-test failed: {assertion}.");
    }
}
