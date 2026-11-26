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
    internal static bool IsTheater(this AudioChannelRoute route) => route is
        >= AudioChannelRoute.TheaterFrontLeft and <= AudioChannelRoute.TheaterSurroundMono;
}
