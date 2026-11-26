namespace DLNACast.Core.Audio;

public enum AudioChannelRoute
{
    Stereo,
    LeftAsMono,
    RightAsMono,
    TheaterFrontLeft,
    TheaterFrontRight,
    TheaterFrontCenter,
    TheaterLowFrequency,
    TheaterSurroundLeft,
    TheaterSurroundRight,
    TheaterSurroundMono,
}

internal static class AudioChannelRoutes
{
    private const int FirstTheaterMixRoute = 1024;
    internal const int MaximumSharedRoutes = 63;

    internal static AudioChannelRoute TheaterMixRoute(int slot)
    {
        if (slot is < 0 or >= MaximumSharedRoutes) throw new ArgumentOutOfRangeException(nameof(slot));
        return (AudioChannelRoute)(FirstTheaterMixRoute + slot);
    }

    internal static bool IsTheaterMix(this AudioChannelRoute route) =>
        (int)route is >= FirstTheaterMixRoute and < (FirstTheaterMixRoute + MaximumSharedRoutes);

    internal static bool IsTheater(this AudioChannelRoute route) => route.IsTheaterMix() || route is
        >= AudioChannelRoute.TheaterFrontLeft and <= AudioChannelRoute.TheaterSurroundMono;
}
