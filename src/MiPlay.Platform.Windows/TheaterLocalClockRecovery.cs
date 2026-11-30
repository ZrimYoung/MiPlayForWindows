using MiPlay.Core.Audio;

namespace MiPlay.Platform.Windows;

/// <summary>
/// Follows the capture clock without chasing individual capture/render callbacks.
/// All calls are made while the owning audio buffer is locked.
/// </summary>
internal sealed class TheaterLocalClockRecovery
{
    private const int WindowFrames = TheaterAudioBlock.SampleRate;
    private const double MaximumPpm = 1_000;
    private const double MaximumStepPpm = 5;
    private const double DeadbandFrames = 24; // Half a millisecond at 48 kHz.
    private int windowFrames;
    private int lowWater = int.MaxValue;
    private double? target;
    private double integralPpm;

    internal double CorrectionPpm { get; private set; }
    internal double ReadRate => 1 + CorrectionPpm / 1_000_000;

    internal void Observe(int bufferedFrames, int renderedFrames)
    {
        if (renderedFrames <= 0) return;
        lowWater = Math.Min(lowWater, bufferedFrames);
        windowFrames += renderedFrames;
        if (windowFrames < WindowFrames) return;

        if (target is null) target = lowWater;
        else
        {
            var error = lowWater - target.Value;
            error = Math.CopySign(Math.Max(0, Math.Abs(error) - DeadbandFrames), error);
            // A slow PI loop estimates the persistent clock difference. The
            // bounded slew changes speed by at most 0.0005% per second.
            integralPpm = Math.Clamp(integralPpm + error * .01, -MaximumPpm, MaximumPpm);
            var desired = Math.Clamp(integralPpm + error * .6, -MaximumPpm, MaximumPpm);
            CorrectionPpm += Math.Clamp(desired - CorrectionPpm, -MaximumStepPpm, MaximumStepPpm);
        }
        RestartWindow();
    }

    internal void ChangeDelay(int difference)
    {
        if (target is { } established) target = Math.Max(0, established + difference);
        RestartWindow();
    }

    internal void RestartWindow()
    {
        windowFrames = 0;
        lowWater = int.MaxValue;
    }

    internal void Reset()
    {
        target = null;
        integralPpm = CorrectionPpm = 0;
        RestartWindow();
    }
}
