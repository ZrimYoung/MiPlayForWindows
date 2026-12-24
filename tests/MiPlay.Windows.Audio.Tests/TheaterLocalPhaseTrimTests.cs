using MiPlay.Core.Audio;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows.Audio.Tests;

public sealed class TheaterLocalPhaseTrimTests
{
    private const int Second = TheaterAudioBlock.SampleRate;
    private const int Millisecond = Second / 1000;
    private const int Queue = Second / 2;

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    [InlineData(20)]
    [InlineData(-20)]
    [InlineData(39)]
    [InlineData(-39)]
    public void SustainedOffsetsCloseSmoothlyWithoutCrossingTheCalibratedPosition(int milliseconds)
    {
        var clock = new TheaterLocalClockRecovery();
        clock.Observe(Queue, Second);
        var phase = (double)milliseconds * Millisecond;
        var direction = Math.Sign(milliseconds);
        var previous = 0d;
        for (var second = 0; second < 70; second++)
        {
            clock.Observe(Queue, Second, phase);
            Assert.InRange(Math.Abs(clock.CorrectionPpm), 0, 1_000);
            Assert.InRange(Math.Abs(clock.CorrectionPpm - previous), 0, 125);
            if (second == 0) Assert.InRange(Math.Abs(clock.CorrectionPpm), 0, 5);
            if (second == 5) Assert.True(clock.CorrectionPpm * direction > 400);
            previous = clock.CorrectionPpm;
            phase -= (clock.ReadRate - 1) * Second;
            Assert.True(phase * direction >= 0);
        }
        Assert.InRange(Math.Abs(phase), 0, 2 * Millisecond);
        Assert.InRange(Math.Abs(clock.CorrectionPpm), 0, 75);
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(20, -20)]
    [InlineData(15, 29)]
    [InlineData(40, 40)]
    public void SmallUnstableOrCoarseErrorsKeepTheNormalRateLimit(int first, int second)
    {
        var clock = new TheaterLocalClockRecovery();
        clock.Observe(Queue, Second);
        clock.Observe(Queue, Second, first * Millisecond);
        var before = clock.CorrectionPpm;
        clock.Observe(Queue, Second, second * Millisecond);
        Assert.InRange(Math.Abs(clock.CorrectionPpm - before), 0, 5);
    }

    [Theory]
    [InlineData(20, 30)]
    [InlineData(-20, 640)]
    public void QueueProtectionOverridesAnActivePhaseTrim(int phase, int buffered)
    {
        var clock = Warm(phase);
        clock.Observe(buffered * Millisecond, Second, phase * Millisecond);
        Assert.False(clock.FollowingReference);
        Assert.True(clock.CorrectionPpm * phase <= 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NewCalibrationOrLostReferenceDoesNotInheritTheTemporaryRate(int change)
    {
        var clock = Warm(25);
        if (change == 0) clock.RecenterBuffer();
        else if (change == 1) clock.ChangeDelay(-20 * Millisecond);
        else clock.LoseReference();
        var queue = change == 1 ? Queue - 20 * Millisecond : Queue;
        for (var i = 0; i < 10; i++)
        {
            clock.Observe(queue, Second, change == 2 ? null : 0d);
            Assert.InRange(Math.Abs(clock.CorrectionPpm), 0, 5);
        }
    }

    private static TheaterLocalClockRecovery Warm(int phase)
    {
        var clock = new TheaterLocalClockRecovery();
        clock.Observe(Queue, Second);
        for (var i = 0; i < 12; i++) clock.Observe(Queue, Second, phase * Millisecond);
        Assert.True(clock.CorrectionPpm * Math.Sign(phase) > 900);
        return clock;
    }
}
