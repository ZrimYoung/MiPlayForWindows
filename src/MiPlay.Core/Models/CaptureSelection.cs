namespace DLNACast.Core.Models;

public abstract record CaptureSelection
{
    private CaptureSelection() { }

    public sealed record SystemMix(string EndpointId, string DisplayName, bool MuteLocalOutput = false) : CaptureSelection;

    public sealed record Process(int ProcessId, string DisplayName, bool IncludeChildren = true,
        bool MuteLocalOutput = false) : CaptureSelection;

    /// <summary>An explicitly selected virtual input. Never follows the default microphone.</summary>
    public sealed record InputDevice(string EndpointId, string DisplayName) : CaptureSelection;
}

