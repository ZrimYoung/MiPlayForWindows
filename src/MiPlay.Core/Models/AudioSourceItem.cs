namespace DLNACast.Core.Models;

public sealed record AudioSourceItem(string Id, string DisplayName, int? ProcessId = null)
{
    public int? Channels { get; init; }
    public double? SampleRate { get; init; }
    public bool PhysicalOutput { get; init; }
    public bool VirtualDevice { get; init; }
    public override string ToString() => DisplayName;
}

