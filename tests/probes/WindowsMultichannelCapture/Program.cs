using System.Globalization;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WindowsMultichannelCapture;

internal static class Program
{
    private const string Usage = """
        WindowsMultichannelCapture list
        WindowsMultichannelCapture synthetic --render ID --capture ID --layout stereo|5.1|5.1-side|7.1
            --wav PATH --report PATH [--sample-rate 48000] [--bits 16|24] [--seconds 3]
            [--capture-mode shared|exclusive]
        WindowsMultichannelCapture capture --capture ID --report PATH [--seconds 5]
            (--wav PATH | --metrics-only) [--exclusive-capture --layout stereo|5.1|5.1-side|7.1]
        WindowsMultichannelCapture self-test
        """;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [MTAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args.SequenceEqual(["--help"]))
            {
                Console.WriteLine(Usage);
                return 0;
            }

            if (args.SequenceEqual(["self-test"]))
            {
                PcmProbeSignal.SelfTest();
                ProbeOptions.SelfTest();
                Console.WriteLine("PCM format, WAV metadata, channel mapping, false-positive rejection and capture options passed.");
                return 0;
            }

            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Windows 11 x64 is required to open audio endpoints.");

            if (args.SequenceEqual(["list"]))
            {
                Console.WriteLine(JsonSerializer.Serialize(WasapiProbe.ListEndpoints(), Json));
                return 0;
            }

            return Run(ProbeOptions.Parse(args));
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ex.Message} (0x{ex.HResult:X8})");
            return 1;
        }
    }

    private static int Run(ProbeOptions options)
    {
        if (options.WavPath is { } wavPath) CheckOutputPath(wavPath);
        CheckOutputPath(options.ReportPath);
        if (string.Equals(options.WavPath, options.ReportPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("WAV and report paths must differ.");

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var report = new ProbeReport(options);
            var recording = WasapiProbe.Run(options, report, cancellation.Token);
            if (recording is { ByteCount: > 0 } && options.WavPath is { } recordingPath)
            {
                try
                {
                    using var stream = new FileStream(recordingPath, FileMode.CreateNew, FileAccess.Write);
                    using var wav = new WaveFileWriter(stream, recording.WaveFormat);
                    wav.Write(recording.Buffer, 0, recording.ByteCount);
                    report.WavPath = recordingPath;
                }
                catch (Exception ex) { report.Fail("write-wav", ex); }
            }

            using (var output = new FileStream(options.ReportPath, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(output, report, Json);
            Console.WriteLine($"{report.Verdict}. Report: {options.ReportPath}");
            if (report.Error is { } error) Console.Error.WriteLine($"{error.Stage}: {error.Message} ({error.HResult})");
            return report.Verdict switch { "passed" or "recorded" => 0, "cancelled" => 130, _ => 2 };
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static void CheckOutputPath(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new ArgumentException($"Output already exists: {path}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }
}

internal sealed record ProbeOptions(
    string Mode,
    string CaptureId,
    string? RenderId,
    ProbeLayout? Layout,
    int SampleRate,
    int Bits,
    int Seconds,
    bool ExclusiveCapture,
    string? WavPath,
    string ReportPath)
{
    internal static ProbeOptions Parse(string[] args)
    {
        var synthetic = args[0] == "synthetic";
        if (!synthetic && args[0] != "capture") throw new ArgumentException($"Unknown command: {args[0]}");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (key is "--metrics-only" or "--exclusive-capture")
            {
                if (!values.TryAdd(key, "")) throw new ArgumentException($"Duplicate option {key}.");
                continue;
            }
            if (!key.StartsWith("--", StringComparison.Ordinal) || i + 1 == args.Length ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new ArgumentException($"Expected a value for {key}.");
            if (!values.TryAdd(key, args[++i])) throw new ArgumentException($"Duplicate option {key}.");
        }

        string? Take(string key) => values.Remove(key, out var value) ? value : null;
        string Require(string key) => Take(key) ?? throw new ArgumentException($"Missing {key}.");
        int Number(string key, int fallback, int minimum, int maximum)
        {
            var raw = Take(key);
            if (raw is null) return fallback;
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                parsed < minimum || parsed > maximum)
                throw new ArgumentException($"{key} must be between {minimum} and {maximum}.");
            return parsed;
        }

        var capture = Require("--capture");
        var metricsOnly = !synthetic && values.Remove("--metrics-only");
        if (metricsOnly && values.ContainsKey("--wav")) throw new ArgumentException("Choose --metrics-only or --wav.");
        var wav = metricsOnly ? null : Path.GetFullPath(Require("--wav"));
        var report = Path.GetFullPath(Require("--report"));
        var seconds = Number("--seconds", synthetic ? 3 : 5, synthetic ? 2 : 1, synthetic ? 10 : 30);
        var render = synthetic ? Require("--render") : null;
        var captureMode = synthetic
            ? Take("--capture-mode") ?? "shared"
            : values.Remove("--exclusive-capture") ? "exclusive" : "shared";
        if (captureMode is not ("shared" or "exclusive")) throw new ArgumentException("--capture-mode must be shared or exclusive.");
        var layout = synthetic || captureMode == "exclusive" ? ProbeLayout.Parse(Require("--layout")) : null;
        var sampleRate = synthetic ? Number("--sample-rate", 48_000, 16_000, 192_000) : 48_000;
        var bits = synthetic ? Number("--bits", 16, 16, 24) : 16;
        if (bits is not (16 or 24)) throw new ArgumentException("--bits must be 16 or 24.");
        if (values.Count > 0) throw new ArgumentException($"Unrecognized option {values.Keys.First()} for {args[0]}.");
        return new(args[0], capture, render, layout, sampleRate, bits, seconds, captureMode == "exclusive", wav, report);
    }

    internal static void SelfTest()
    {
        var options = Parse(["capture", "--capture", "id", "--exclusive-capture", "--layout", "7.1",
            "--metrics-only", "--report", "unused.json"]);
        if (!(options.ExclusiveCapture && options.SampleRate == 48_000 && options.Bits == 16 &&
            options.Layout?.Mask == 0x063F && options.WavPath is null && options.RenderId is null))
            throw new InvalidOperationException("Self-test failed: metrics-only exclusive capture format.");

        string[] shared = ["capture", "--capture", "id", "--report", "unused.json", "--wav", "unused.wav"];
        options = Parse(shared);
        if (options.ExclusiveCapture || options.Layout is not null || options.WavPath is null)
            throw new InvalidOperationException("Self-test failed: shared capture defaults.");

        foreach (var invalid in new string[][] { ["--metrics-only"], ["--exclusive-capture"], ["--layout", "7.1"] })
        {
            try { Parse([..shared, ..invalid]); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException($"Self-test failed: rejected capture option {invalid[0]}.");
        }
    }
}
