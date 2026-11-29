using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MiPlay.Core.Audio;

namespace MiPlay.Windows;

public sealed partial class TheaterSpeakerLayoutView : UserControl
{
    private const string Unassigned = "未分配输出设备";

    internal sealed record Assignment(string Name, TheaterStereoMix Mix, bool IsOnline = true,
        bool IsStereoPair = false, bool? LeftOnline = null, bool? RightOnline = null,
        string? LeftSpeakerName = null, string? RightSpeakerName = null);

    private readonly Marker[] markers;
    private readonly Style mappedStyle;
    internal Action<TheaterChannel>? EditChannel { get; set; }
    private bool canEdit = true;

    public TheaterSpeakerLayoutView()
    {
        InitializeComponent();
        mappedStyle = (Style)Resources["MappedSpeakerButton"];
        markers =
        [
            CreateMarker(FrontLeft, TheaterChannel.FrontLeft, "前左", "前左声道", "FL"),
            CreateMarker(FrontCenter, TheaterChannel.FrontCenter, "中置", "中置声道", "FC"),
            CreateMarker(FrontRight, TheaterChannel.FrontRight, "前右", "前右声道", "FR"),
            CreateMarker(LowFrequency, TheaterChannel.LowFrequency, "低频", "低频效果声道", "LFE"),
            CreateMarker(SideLeft, TheaterChannel.SideLeft, "侧左", "侧左环绕声道", "SL"),
            CreateMarker(SideRight, TheaterChannel.SideRight, "侧右", "侧右环绕声道", "SR"),
            CreateMarker(BackLeft, TheaterChannel.BackLeft, "后左", "后左环绕声道", "BL"),
            CreateMarker(BackRight, TheaterChannel.BackRight, "后右", "后右环绕声道", "BR"),
        ];
        SetAssignments([]);
    }

    internal void SetAssignments(IEnumerable<Assignment> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        var assignments = outputs.ToArray();
        foreach (var marker in markers)
        {
            var matching = new List<Match>();
            foreach (var output in assignments)
            {
                var leftMatch = output.Mix.Left.Contains(marker.Channel);
                var rightMatch = output.Mix.Right.Contains(marker.Channel);
                if (!leftMatch && !rightMatch) continue;
                var deviceName = string.IsNullOrWhiteSpace(output.Name) ? "未命名设备" : output.Name;
                matching.Add(new(deviceName, output.IsStereoPair,
                    leftMatch ? output.LeftOnline ?? output.IsOnline : null,
                    rightMatch ? output.RightOnline ?? output.IsOnline : null,
                    leftMatch ? output.LeftSpeakerName : null,
                    rightMatch ? output.RightSpeakerName : null));
            }

            if (marker.Matches.SequenceEqual(matching) && marker.HasStatus) continue;
            marker.Matches = matching.ToArray();
            marker.HasStatus = true;
            UpdateMarker(marker, assignmentsChanged: true);
        }
    }

    private Marker CreateMarker(Button button, TheaterChannel channel, string caption, string name, string code)
    {
        var detail = new TextBlock { Text = code, FontSize = 10, Opacity = .82,
            HorizontalAlignment = HorizontalAlignment.Center };
        var title = new TextBlock { Text = caption, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        button.Width = 50;
        button.Height = 42;
        button.Padding = new Thickness(2);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Center;
        if (button.ReadLocalValue(HorizontalAlignmentProperty) == DependencyProperty.UnsetValue)
            button.HorizontalAlignment = HorizontalAlignment.Center;
        button.Content = new StackPanel { Spacing = 0, Children = { title, detail } };
        var flyout = new Flyout();
        button.Flyout = flyout;
        var header = $"{name} · {code}";
        var marker = new Marker(button, detail, flyout, channel, header, code);
        marker.Edit.Click += (_, _) =>
        {
            flyout.Hide();
            if (canEdit) EditChannel?.Invoke(channel);
        };
        AutomationProperties.SetName(button, header);
        return marker;
    }

    private void UpdateMarker(Marker marker, bool assignmentsChanged = false)
    {
        var anyAvailable = marker.Matches.Any(match => match.LeftOnline == true || match.RightOnline == true);
        marker.Button.Style = anyAvailable ? mappedStyle : null;
        marker.Detail.Text = marker.Audition ? "试听中" : marker.Signal == true ? "有信号" :
            !anyAvailable && marker.Matches.Length > 0 ? "离线" : marker.Code;
        marker.SignalText.Text = marker.Audition ? "正在试听这一侧音响" : marker.Signal switch
        {
            true => "分配前有信号", false => "分配前暂无信号", _ => "尚无实时信号数据"
        };

        const int tooltipLimit = 3;
        var summary = marker.Matches.Length == 0 ? Unassigned : string.Join("\n", marker.Matches.Take(tooltipLimit)
            .Select(match => $"{match.Name} · {DescribeSides(match)}"));
        if (marker.Matches.Length > tooltipLimit) summary += $"\n另有 {marker.Matches.Length - tooltipLimit} 个输出";
        summary += "\n" + marker.SignalText.Text;
        ToolTipService.SetToolTip(marker.Button, new TextBlock { Text = $"{marker.Header}\n{summary}",
            MaxWidth = 280, TextWrapping = TextWrapping.Wrap });
        AutomationProperties.SetHelpText(marker.Button, summary);
        // Populate the flyout before WinUI opens it, including the unassigned state.
        if (assignmentsChanged) FillFlyout(marker);
    }

    internal void SetSignals(IReadOnlyList<float>? peaks, bool editable)
    {
        canEdit = editable;
        foreach (var marker in markers)
        {
            marker.Edit.IsEnabled = editable;
            var index = (int)marker.Channel;
            bool? signal = peaks is not null && index < peaks.Count ? peaks[index] > .0001f : null;
            if (marker.Signal == signal) continue;
            marker.Signal = signal;
            UpdateMarker(marker);
        }
    }

    internal void SetAudition(IReadOnlyList<TheaterChannel> channels)
    {
        foreach (var marker in markers)
        {
            marker.Audition = channels.Contains(marker.Channel);
            UpdateMarker(marker);
        }
    }

    private static void FillFlyout(Marker marker)
    {
        var body = new StackPanel { Spacing = 10 };
        if (marker.Matches.Length == 0)
            body.Children.Add(new TextBlock { Text = Unassigned });
        foreach (var match in marker.Matches)
        {
            var name = new TextBlock { Text = match.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap };
            var detail = new TextBlock { Text = DescribeSides(match), FontSize = 12, Opacity = .82, TextWrapping = TextWrapping.Wrap };
            body.Children.Add(new StackPanel { Spacing = 2, Children = { name, detail } });
        }

        var header = new TextBlock { Text = marker.Header, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var scroll = new ScrollViewer { Content = body, MaxHeight = 236, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (marker.Flyout.Content is StackPanel previous) previous.Children.Clear();
        marker.Flyout.Content = new StackPanel { Spacing = 10, MinWidth = 160, MaxWidth = 280,
            Children = { header, marker.SignalText, scroll, marker.Edit } };
    }

    private static string DescribeSides(Match match)
    {
        var left = match.IsStereoPair ? "左侧音响" : "左声道";
        var right = match.IsStereoPair ? "右侧音响" : "右声道";
        if (match.LeftOnline is { } leftOnline && match.RightOnline is { } rightOnline)
        {
            if (leftOnline == rightOnline && match.LeftSpeakerName is null && match.RightSpeakerName is null)
            {
                var both = match.IsStereoPair ? "左右两台音响" : "左右声道";
                return $"{both} {Availability(leftOnline)}";
            }
            return $"{DescribeSide(left, match.LeftSpeakerName, leftOnline)}，{DescribeSide(right, match.RightSpeakerName, rightOnline)}";
        }
        return match.LeftOnline is { } onlyLeft
            ? DescribeSide(left, match.LeftSpeakerName, onlyLeft)
            : DescribeSide(right, match.RightSpeakerName, match.RightOnline == true);
    }

    private static string DescribeSide(string side, string? speakerName, bool online) => string.IsNullOrWhiteSpace(speakerName)
        ? $"{side} {Availability(online)}"
        : $"{side}「{speakerName}」 {Availability(online)}";

    private static string Availability(bool online) => online ? "在线" : "离线";

    private sealed record Match(string Name, bool IsStereoPair, bool? LeftOnline, bool? RightOnline,
        string? LeftSpeakerName, string? RightSpeakerName);

    private sealed record Marker(Button Button, TextBlock Detail, Flyout Flyout, TheaterChannel Channel, string Header, string Code)
    {
        internal Match[] Matches { get; set; } = [];
        internal bool HasStatus { get; set; }
        internal bool? Signal { get; set; }
        internal bool Audition { get; set; }
        internal TextBlock SignalText { get; } = new();
        internal Button Edit { get; } = new() { Content = "分配音响" };
    }
}
