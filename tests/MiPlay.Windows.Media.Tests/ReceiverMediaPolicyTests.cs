using MiPlay.Windows.Media;

namespace MiPlay.Windows.Media.Tests;

public sealed class ReceiverMediaPolicyTests
{
    [Fact]
    public void ReceiverPauseAndResumeAreAbsoluteEvenWhenThePlayerAllowsToggle()
    {
        Assert.Equal(MediaAction.Pause, MediaSessionPolicy.ResolveAction(MediaAction.Pause, true, true, true, true));
        Assert.Null(MediaSessionPolicy.ResolveAction(MediaAction.Pause, false, true, true, true));
        Assert.Equal(MediaAction.Resume, MediaSessionPolicy.ResolveAction(MediaAction.Resume, false, true, true, true));
        Assert.Null(MediaSessionPolicy.ResolveAction(MediaAction.Resume, true, true, true, true));
    }

    [Fact]
    public void ToggleOnlyPlayersAcceptTheLocalButtonButNotAnAbsoluteRequest()
    {
        Assert.Null(MediaSessionPolicy.ResolveAction(MediaAction.Pause, true, false, false, true));
        Assert.Null(MediaSessionPolicy.ResolveAction(MediaAction.Resume, false, false, false, true));
        Assert.Equal(MediaAction.PlayPause, MediaSessionPolicy.ResolveAction(MediaAction.PlayPause, true, false, false, true));
        Assert.Equal(MediaAction.Pause, MediaSessionPolicy.ResolveAction(MediaAction.PlayPause, true, true, true, true));
        Assert.Equal(MediaAction.Resume, MediaSessionPolicy.ResolveAction(MediaAction.PlayPause, false, true, true, true));
    }

    [Fact]
    public void TrackAndSeekRequestsKeepTheirMeaningWhenPaused()
    {
        foreach (var action in new[] { MediaAction.Previous, MediaAction.Next, MediaAction.Seek })
            Assert.Equal(action, MediaSessionPolicy.ResolveAction(action, false, false, false, false));
    }
}
