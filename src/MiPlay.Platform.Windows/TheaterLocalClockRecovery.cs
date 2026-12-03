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
    private const double ReferenceDeadbandFrames = 48;
    private const int LowWaterGuardFrames = TheaterAudioBlock.SampleRate / 40;
    private const int HighWaterGuardFrames = TheaterAudioBlock.SampleRate / 10;
    private int windowFrames;
    private int lowWater = int.MaxValue;
    private double? target;
    private double integralPpm;
    private double referenceIntegralPpm;
    private bool bufferGuard;

    internal double CorrectionPpm { get; private set; }
    internal double ReadRate => 1 + CorrectionPpm / 1_000_000;
    internal bool FollowingReference { get; private set; }

    internal void Observe(int bufferedFrames, int renderedFrames, double? referencePhaseFrames = null)
    {
        if (renderedFrames <= 0) return;
        lowWater = Math.Min(lowWater, bufferedFrames);
        windowFrames += renderedFrames;
        if (windowFrames < WindowFrames) return;

        if (target is null) target = lowWater;
        else
        {
            var error = lowWater - target.Value;
            var lowMargin = Math.Min(LowWaterGuardFrames, target.Value / 2);
            var guardScale = bufferGuard ? .5 : 1;
            bufferGuard = error < -lowMargin * guardScale || error > HighWaterGuardFrames * guardScale;

            double desired;
            if (!bufferGuard && referencePhaseFrames is { } phase && double.IsFinite(phase))
            {
                // Advance source samples slightly faster when the network reference pulls ahead.
                // A separate integral allows known fixed delay and the buffer target to stay unchanged.
                if (!FollowingReference) referenceIntegralPpm = CorrectionPpm;
                FollowingReference = true;
                phase = RemoveDeadband(phase, ReferenceDeadbandFrames);
                referenceIntegralPpm = ClampPpm(referenceIntegralPpm + phase * .01);
                desired = ClampPpm(referenceIntegralPpm + phase * .6);
            }
            else
            {
                FollowingReference = false;
                error = RemoveDeadband(error, DeadbandFrames);
                integralPpm = ClampPpm(integralPpm + error * .01);
                desired = ClampPpm(integralPpm + error * .6);
            }

            // Keep the common slew bound even when the hardware reference falls back to FIFO control.
            CorrectionPpm += Math.Clamp(desired - CorrectionPpm, -MaximumStepPpm, MaximumStepPpm);
        }
        RestartWindow();
    }

    internal void ChangeDelay(int difference)
    {
        if (target is { } established) target = Math.Max(0, established + difference);
        LoseReference();
        RestartWindow();
    }

    internal void LoseReference()
    {
        FollowingReference = false;
        referenceIntegralPpm = 0;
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
        bufferGuard = false;
        LoseReference();
        RestartWindow();
    }

    private static double RemoveDeadband(double value, double deadband) =>
        Math.CopySign(Math.Max(0, Math.Abs(value) - deadband), value);

    private static double ClampPpm(double value) => Math.Clamp(value, -MaximumPpm, MaximumPpm);
}
