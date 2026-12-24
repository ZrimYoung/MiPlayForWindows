namespace MiPlay.Core.Audio;

public enum TheaterAmbienceTarget { None, Rear, Side }

public enum TheaterDetectionMode { TrackStart, Locked, Continuous }

/// <summary>Tracks native activity before mixing on endpoints which always expose eight lanes.</summary>
internal sealed class TheaterSurroundDetector
{
    private const int WindowFrames = TheaterAudioBlock.SampleRate / 50; // 20 ms of PCM, independent of capture packets
    private const int ConfirmWindows = 40;
    private const int OpeningWindows = 400;
    private const int HoldWindows = 250;
    private const float FrontThreshold = .001f;
    private const float NativeThreshold = .0001f;

    private int frames, evidence, rearHold, sideHold, centerOrLfeHold, audibleWindows;
    private bool fronts, rear, side, centerOrLfe;
    private TheaterAmbienceTarget candidate;

    public TheaterAmbienceTarget Target { get; private set; }

    public void Reset()
    {
        audibleWindows = frames = evidence = rearHold = sideHold = centerOrLfeHold = 0;
        fronts = rear = side = centerOrLfe = false;
        candidate = Target = TheaterAmbienceTarget.None;
    }

    public void CaptureGap()
    {
        // A dropped capture packet is not a track boundary. Keep native evidence and any locked decision.
        if (rear) rearHold = HoldWindows;
        if (side) sideHold = HoldWindows;
        if (centerOrLfe) centerOrLfeHold = HoldWindows;
        frames = evidence = 0;
        fronts = rear = side = centerOrLfe = false;
    }

    public void Observe(ReadOnlySpan<float> frame, TheaterDetectionMode mode)
    {
        var continuous = mode == TheaterDetectionMode.Continuous;
        if (!continuous && audibleWindows >= OpeningWindows)
        {
            // No reclassification after the opening. The recommended policy can only relinquish
            // an already generated pair, never re-enable it during a quiet passage.
            if (mode == TheaterDetectionMode.TrackStart && Target != TheaterAmbienceTarget.None)
            {
                int lane = Target == TheaterAmbienceTarget.Rear ? 4 : 6;
                if (Active(frame[lane]) || Active(frame[lane + 1])) Target = TheaterAmbienceTarget.None;
            }
            return;
        }
        fronts = fronts || Active(frame[0], FrontThreshold) || Active(frame[1], FrontThreshold);
        centerOrLfe = centerOrLfe || Active(frame[2]) || Active(frame[3]);
        rear = rear || Active(frame[4]) || Active(frame[5]);
        side = side || Active(frame[6]) || Active(frame[7]);

        // Start yielding to native audio on the first active sample, without waiting for a whole window.
        if ((rear && Target == TheaterAmbienceTarget.Rear) || (side && Target == TheaterAmbienceTarget.Side))
            Target = TheaterAmbienceTarget.None;

        if (++frames < WindowFrames) return;
        if (!continuous && (fronts || rear || side || centerOrLfe)) audibleWindows++;
        rearHold = Hold(rear, rearHold, continuous);
        sideHold = Hold(side, sideHold, continuous);
        centerOrLfeHold = Hold(centerOrLfe, centerOrLfeHold, continuous);

        // An isolated center/dialogue or LFE track is not evidence for a stereo program.
        var next = (rearHold > 0, sideHold > 0) switch
        {
            (true, true) => TheaterAmbienceTarget.None,
            (true, false) => TheaterAmbienceTarget.Side,
            (false, true) => TheaterAmbienceTarget.Rear,
            _ => centerOrLfeHold > 0 ? TheaterAmbienceTarget.None : TheaterAmbienceTarget.Rear,
        };
        if (next != candidate)
        {
            candidate = next;
            evidence = 0;
            Target = TheaterAmbienceTarget.None;
        }
        if (Target == TheaterAmbienceTarget.None && candidate != TheaterAmbienceTarget.None)
        {
            evidence = fronts ? evidence + 1 : Math.Max(0, evidence - 1);
            if (evidence >= ConfirmWindows) Target = candidate;
        }
        frames = 0;
        fronts = rear = side = centerOrLfe = false;
    }

    private static int Hold(bool present, int remaining, bool continuous) =>
        present ? HoldWindows : continuous ? Math.Max(0, remaining - 1) : remaining;

    private static bool Active(float sample, float threshold = NativeThreshold) =>
        float.IsFinite(sample) && Math.Abs(sample) > threshold;
}
