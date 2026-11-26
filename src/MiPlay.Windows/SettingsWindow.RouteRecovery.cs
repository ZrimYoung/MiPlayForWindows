using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

public sealed partial class SettingsWindow
{
    private RecoverableLocalAudioRoute? pendingOutputRoute;
    private bool resolvingOutputRoute;

    private void RefreshRouteRecovery()
    {
        if (resolvingOutputRoute) return;
        try
        {
            pendingOutputRoute = LocalOutputRouteRecovery.GetPendingRoute();
            RouteRecoveryCard.Visibility = pendingOutputRoute is null ? Visibility.Collapsed : Visibility.Visible;
            if (pendingOutputRoute is { } route)
            {
                var original = string.Join("、", new[] { route.PreviousMultimediaOutputName, route.PreviousConsoleOutputName }
                    .OfType<string>().Distinct());
                RouteRecoveryDescription.Text = $"上次投放留下的输出是 {route.VirtualOutputName}。投放前的输出是 {original}。";
            }
            RestoreRouteButton.IsEnabled = KeepRouteButton.IsEnabled = pendingOutputRoute is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
        {
            pendingOutputRoute = null;
            RestoreRouteButton.IsEnabled = KeepRouteButton.IsEnabled = false;
            ShowRouteRecoveryError("无法读取上次投放的音频路由。");
        }
    }

    private async void RestorePreviousRoute(object sender, RoutedEventArgs args) => await ResolvePreviousRouteAsync(restore: true);
    private async void KeepCurrentRoute(object sender, RoutedEventArgs args) => await ResolvePreviousRouteAsync(restore: false);

    private async Task ResolvePreviousRouteAsync(bool restore)
    {
        if (resolvingOutputRoute || pendingOutputRoute is not { } route) return;
        resolvingOutputRoute = true;
        RestoreRouteButton.IsEnabled = KeepRouteButton.IsEnabled = false;
        RouteRecoveryError.IsOpen = false;
        try { await Task.Run(() => LocalOutputRouteRecovery.Resolve(route, restore)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or InvalidOperationException or AggregateException)
        {
            ShowRouteRecoveryError("无法恢复原输出。请确认原播放设备已连接，并停止当前投放。");
        }
        finally
        {
            resolvingOutputRoute = false;
            RefreshRouteRecovery();
        }
    }

    private void ShowRouteRecoveryError(string message)
    {
        RouteRecoveryError.Message = message;
        RouteRecoveryError.IsOpen = true;
        RouteRecoveryCard.Visibility = Visibility.Visible;
    }
}
