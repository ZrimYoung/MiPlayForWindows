using DLNACast.Core.Audio;
using MiPlay.Core.Audio;

namespace MiPlay.Desktop.Services;

public enum TheaterSpeakerRole
{
    FrontLeft,
    FrontRight,
    FrontCenter,
    LowFrequency,
    SurroundLeft,
    SurroundRight,
    SurroundMono,
}

public sealed record TheaterSpeakerAssignment(
    string SpeakerId, TheaterSpeakerRole Role, int DelayMilliseconds = 1000, int? Volume = null,
    TheaterStereoMix? Mix = null);

public sealed record TheaterMemberStatus(TheaterSpeakerAssignment Assignment, string Name, CastStatus Status);

internal static class TheaterSpeakerRoutes
{
    internal static AudioChannelRoute ToAudioRoute(this TheaterSpeakerRole role) => role switch
    {
        TheaterSpeakerRole.FrontLeft => AudioChannelRoute.TheaterFrontLeft,
        TheaterSpeakerRole.FrontRight => AudioChannelRoute.TheaterFrontRight,
        TheaterSpeakerRole.FrontCenter => AudioChannelRoute.TheaterFrontCenter,
        TheaterSpeakerRole.LowFrequency => AudioChannelRoute.TheaterLowFrequency,
        TheaterSpeakerRole.SurroundLeft => AudioChannelRoute.TheaterSurroundLeft,
        TheaterSpeakerRole.SurroundRight => AudioChannelRoute.TheaterSurroundRight,
        TheaterSpeakerRole.SurroundMono => AudioChannelRoute.TheaterSurroundMono,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown theater speaker role."),
    };
}
