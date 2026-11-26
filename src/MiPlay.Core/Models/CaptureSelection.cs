namespace DLNACast.Core.Models;

public abstract record CaptureSelection
{
    private CaptureSelection() { }

    public sealed record SystemMix(string EndpointId, string DisplayName, bool MuteLocalOutput = false) : CaptureSelection;
    public sealed record VirtualSystemMix(string EndpointId, string? MonitorEndpointId = null, bool MuteLocalOutput = false) : CaptureSelection;
    public sealed record TheaterMix : CaptureSelection;

    public sealed record Process(int ProcessId, string DisplayName, bool IncludeChildren = true) : CaptureSelection
    {
        public DateTime? StartedAt { get; init; }
    }
}

