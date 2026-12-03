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
    private const double NeutralReturnStepPpm = 125;
    private const int OpposingPhaseFrames = TheaterAudioBlock.SampleRate * 15 / 1000;
    private const int OpposingWindowsBeforeReturn = 2;
    private const double DeadbandFrames = 24; // Half a millisecond at 48 kHz.
    private const double ReferenceDeadbandFrames = 48;
    private const int LowWaterGuardFrames = TheaterAudioBlock.SampleRate * 60 / 1000;
    private const int LowWaterReleaseFrames = TheaterAudioBlock.SampleRate / 50;
    private const int HighWaterGuardFrames = TheaterAudioBlock.SampleRate / 10;
    private int windowFrames;
    private int lowWater = int.MaxValue;
    private double? target;
    private double integralPpm;
    private double referenceIntegralPpm;
    private QueueGuard bufferGuard;
    private int opposingWindows;
    private bool returningToNeutral;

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
            var lowFloor = Math.Min(LowWaterGuardFrames, target.Value / 2);
            if (bufferGuard == QueueGuard.Low)
                lowFloor = Math.Min(3 * target.Value / 4, lowFloor + LowWaterReleaseFrames);
            var highMarginScale = bufferGuard == QueueGuard.High ? .5 : 1;
            bufferGuard = lowWater <= lowFloor ? QueueGuard.Low
                : error > HighWaterGuardFrames * highMarginScale ? QueueGuard.High : QueueGuard.None;

            if (!TryFollowReference(referencePhaseFrames, out var desired))
            {
                FollowingReference = false;
                error = RemoveDeadband(error, DeadbandFrames);
                integralPpm = ClampPpm(integralPpm + error * .01);
                desired = ClampPpm(integralPpm + error * .6);
            }

            if (FollowingReference && bufferGuard == QueueGuard.None &&
                referencePhaseFrames is { } phase && OpposesCorrection(phase))
            {
                if (++opposingWindows >= OpposingWindowsBeforeReturn) RetireOpposingCorrection(phase);
            }
            else opposingWindows = 0;

            // Remove a confirmed wrong-way rate faster, without rushing into the opposite rate.
            // Keep the normal slew limit when the queue needs protection.
            var returnToNeutral = returningToNeutral && bufferGuard == QueueGuard.None;
            var step = returnToNeutral ? NeutralReturnStepPpm : MaximumStepPpm;
            if (returnToNeutral) desired = 0;
            CorrectionPpm += Math.Clamp(desired - CorrectionPpm, -step, step);
            if (returningToNeutral && CorrectionPpm == 0)
            {
                returningToNeutral = false;
                integralPpm = referenceIntegralPpm = 0;
            }
        }
        RestartWindow();
    }

    private bool TryFollowReference(double? referencePhaseFrames, out double desired)
    {
        desired = 0;
        if (referencePhaseFrames is not { } phase || !double.IsFinite(phase)) return false;

        // A high queue can safely speed up, and a low queue can safely slow down.
        // Examine the actual rate request so the integral cannot steer past that guard.
        phase = RemoveDeadband(phase, ReferenceDeadbandFrames);
        var integral = FollowingReference ? referenceIntegralPpm : CorrectionPpm;
        integral = ClampPpm(integral + phase * .01);
        desired = ClampPpm(integral + phase * .6);
        if (bufferGuard == QueueGuard.Low && desired > 0 || bufferGuard == QueueGuard.High && desired < 0)
            return false;

        referenceIntegralPpm = integral;
        FollowingReference = true;
        return true;
    }

    internal void RecenterBuffer()
    {
        // The next complete audio window establishes water level after the hold or splice.
        // Keep the active resampling rate continuous across that phase change.
        target = null;
        integralPpm = CorrectionPpm;
        bufferGuard = QueueGuard.None;
        LoseReference();
        RestartWindow();
    }

    internal void RetireOpposingCorrection(double phase)
    {
        if (returningToNeutral || !OpposesCorrection(phase)) return;
        returningToNeutral = true;
        integralPpm = referenceIntegralPpm = 0;
    }

    private bool OpposesCorrection(double phase) =>
        Math.Abs(phase) >= OpposingPhaseFrames && CorrectionPpm * phase < 0;

    internal void ChangeDelay(int difference)
    {
        if (target is { } established) target = Math.Max(0, established + difference);
        returningToNeutral = false;
        LoseReference();
        RestartWindow();
    }

    internal void LoseReference()
    {
        FollowingReference = false;
        referenceIntegralPpm = 0;
        opposingWindows = 0;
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
        bufferGuard = QueueGuard.None;
        returningToNeutral = false;
        LoseReference();
        RestartWindow();
    }

    private static double RemoveDeadband(double value, double deadband) =>
        Math.CopySign(Math.Max(0, Math.Abs(value) - deadband), value);

    private static double ClampPpm(double value) => Math.Clamp(value, -MaximumPpm, MaximumPpm);

    private enum QueueGuard { None, Low, High }
}
