using System.Text.Json;
using AgentDock.Core;
using AgentDock.Core.Data;
using AgentDock.Core.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AgentDock.App.Pages;

public sealed partial class GatewayPage : Page
{
    private static WorkspaceService Svc => App.Services;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };

    public GatewayPage()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshAsync();
        Unloaded += (_, _) => _timer.Stop();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        PortBox.Value = Svc.Store.GatewayPort;
        await RefreshAsync();
        _timer.Start();
    }

    private async Task RefreshAsync()
    {
        var status = await GatewayPipe.SendAsync("status", 1000);
        if (status is null)
        {
            StateText.Text = "중지됨";
            DetailText.Text = "워크스페이스를 실행하면 자동으로 시작합니다. 모든 워크스페이스 Desktop이 닫히고 10분이 지나면 스스로 종료합니다.";
            StopButton.IsEnabled = false;
            Recent.ItemsSource = null;
            return;
        }
        StopButton.IsEnabled = true;
        try
        {
            using var doc = JsonDocument.Parse(status);
            var port = doc.RootElement.GetProperty("port").GetInt32();
            var running = doc.RootElement.GetProperty("running").EnumerateArray().Select(x => x.GetString()).ToList();
            StateText.Text = $"실행 중 · http://127.0.0.1:{port}";
            DetailText.Text = running.Count == 0 ? "실행 중인 워크스페이스 없음" : "실행 중인 워크스페이스: " + string.Join(", ", running);
            var names = Svc.Store.ListWorkspaces().ToDictionary(w => w.Id, w => w.Name);
            Recent.ItemsSource = doc.RootElement.GetProperty("recent").EnumerateArray().Select(r =>
            {
                var ws = r.GetProperty("WorkspaceId").GetString() ?? "";
                var time = r.GetProperty("Time").GetDateTimeOffset().ToLocalTime().ToString("HH:mm:ss");
                string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                string N(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32().ToString() : "-";
                var note = S("Note");
                return $"{time}  {(names.TryGetValue(ws, out var nm) ? nm : ws),-14} {S("Kind"),-12} {S("ClientModel")} → {S("Upstream")}  {r.GetProperty("Status").GetInt32()}  {r.GetProperty("LatencyMs").GetInt64()}ms  in {N("InputTokens")} / out {N("OutputTokens")}{(note.Length > 0 ? "  · " + note : "")}";
            }).ToList();
        }
        catch (Exception ex)
        {
            DetailText.Text = ex.Message;
        }
    }

    private void SavePort_Click(object sender, RoutedEventArgs e)
    {
        var port = (int)PortBox.Value;
        if (port is < 1024 or > 65535) return;
        Svc.Store.SetSetting(Store.GatewayPortKey, port.ToString());
        Info.Severity = InfoBarSeverity.Informational;
        Info.Title = "포트를 저장했습니다";
        Info.Message = "게이트웨이를 다시 시작하고, 실행 중인 워크스페이스 Desktop도 다시 시작해야 새 포트를 씁니다(3P 프로필은 실행할 때 다시 씀).";
        Info.IsOpen = true;
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (Svc.Tracker.RunningWorkspaceIds().Count > 0 &&
            !await Ui.ConfirmAsync(XamlRoot, "게이트웨이 중지", "실행 중인 워크스페이스가 있습니다. 중지하면 그 Desktop의 대화가 실패합니다(다음 실행 때 다시 시작).", "중지"))
            return;
        await GatewayPipe.SendAsync("stop");
        await Task.Delay(500);
        await RefreshAsync();
    }
}
