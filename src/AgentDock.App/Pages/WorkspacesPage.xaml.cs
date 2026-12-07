using System.Collections.ObjectModel;
using System.Diagnostics;
using AgentDock.Core;
using AgentDock.Core.FileSystem;
using AgentDock.Core.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;

namespace AgentDock.App.Pages;

public sealed partial class WorkspaceItem : ObservableObject
{
    public WorkspaceItem(Workspace model) => Model = model;

    // Accessible name of the list row (otherwise UI Automation reads the type name).
    public override string ToString() => Name;

    public Workspace Model { get; set; }

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string ProviderLine { get; set; } = "";
    [ObservableProperty] public partial string MappingLine { get; set; } = "";
    [ObservableProperty] public partial BitmapImage? Icon { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial Visibility RestartVisibility { get; set; } = Visibility.Collapsed;

    public string StatusText => IsRunning ? "실행 중" : "중지";
    public Brush StatusBrush => new SolidColorBrush(IsRunning ? ColorHelper.FromArgb(255, 22, 128, 61) : ColorHelper.FromArgb(255, 107, 114, 128));

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
    }
}

public sealed partial class WorkspacesPage : Page
{
    private readonly ObservableCollection<WorkspaceItem> _items = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private static WorkspaceService Svc => App.Services;

    public WorkspacesPage()
    {
        InitializeComponent();
        List.ItemsSource = _items;
        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        Unloaded += (_, _) => _timer.Stop();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        await ReloadAsync();
        _timer.Start();
    }

    private async Task ReloadAsync()
    {
        List<Workspace> list;
        Dictionary<string, Provider> providers;
        try
        {
            list = Svc.Store.ListWorkspaces();
            providers = Svc.Store.ListProviders().ToDictionary(p => p.Id);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "DB를 읽지 못했습니다", ex.Message);
            return;
        }
        _items.Clear();
        foreach (var w in list)
        {
            var item = new WorkspaceItem(w);
            Fill(item, providers);
            _items.Add(item);
            item.Icon = await LoadIconAsync(w);
        }
        EmptyState.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        await RefreshStatusAsync();
    }

    private static void Fill(WorkspaceItem item, Dictionary<string, Provider> providers)
    {
        var w = item.Model;
        item.Name = (w.Pinned ? "📌 " : "") + w.Name;
        var provider = w.ProviderId is not null && providers.TryGetValue(w.ProviderId, out var p) ? p : null;
        var providerText = provider is null ? "프로바이더 없음"
            : provider.ApiKeyUnreadable ? $"{provider.Name} (API 키를 다시 입력해야 합니다)"
            : provider.Name;
        item.ProviderLine = string.Join(" · ", new[] { providerText, Ui.ModeText(w.ClaudeMode), $"id {w.Id}" }.Where(s => s is not null));
        item.MappingLine = string.Join("   ", new[] { Tier.Haiku, Tier.Sonnet, Tier.Opus }.Select(t =>
            ModelMapper.Label(w.Mappings, t) + (w.Slot(t).Supports1M ? " (1M)" : ""))
            .Concat(w.CustomModels.Select(m => ModelMapper.Label(w.Mappings, m) + (m.Supports1M ? " (1M)" : ""))));
        item.RestartVisibility = w.RestartPending ? Visibility.Visible : Visibility.Collapsed;
    }

    private static async Task<BitmapImage?> LoadIconAsync(Workspace w)
    {
        var png = Svc.PreviewPath(w.Id);
        if (!File.Exists(png) || !File.Exists(Svc.Paths.IconPath(w.Id)))
        {
            try { await Task.Run(() => Svc.RenderIcon(w)); } catch { /* shown without icon */ }
        }
        return await Ui.LoadImageAsync(png);
    }

    private async Task RefreshStatusAsync()
    {
        var running = await Task.Run(() => Svc.Tracker.RunningWorkspaceIds());
        foreach (var i in _items)
        {
            var was = i.IsRunning;
            i.IsRunning = running.Contains(i.Model.Id);
            if (was && !i.IsRunning && i.Model.RestartPending)
            {
                // Desktop closed: the pending change will apply on the next launch anyway.
                i.RestartVisibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowInfo(InfoBarSeverity sev, string title, string message)
    {
        Info.Severity = sev;
        Info.Title = title;
        Info.Message = message;
        Info.IsOpen = true;
    }

    private static WorkspaceItem ItemOf(object sender) => (WorkspaceItem)((FrameworkElement)sender).Tag;

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private void New_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(WorkspaceEditorPage), null);

    private void Edit_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(WorkspaceEditorPage), ItemOf(sender).Model.Id);

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        var item = ItemOf(sender);
        var exe = Svc.LauncherExe;
        if (!File.Exists(exe))
        {
            ShowInfo(InfoBarSeverity.Error, "AgentDock.exe를 찾을 수 없습니다", $"{exe}\nscripts\\install.ps1로 설치하세요.");
            return;
        }
        Process.Start(new ProcessStartInfo(exe, Shortcuts.LaunchArguments(item.Model.Id)) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! });
        ShowInfo(InfoBarSeverity.Informational, $"{item.Model.Name} 실행 중", "Desktop 창이 뜨기까지 몇 초 걸릴 수 있습니다.");
        await Task.Delay(1500);
        item.RestartVisibility = Visibility.Collapsed;
        item.Model.RestartPending = false;
        await RefreshStatusAsync();
    }

    private async void ShortcutDesktop_Click(object sender, RoutedEventArgs e) => await MakeShortcut(ItemOf(sender), ShortcutLocation.Desktop);

    private async void ShortcutStart_Click(object sender, RoutedEventArgs e) => await MakeShortcut(ItemOf(sender), ShortcutLocation.StartMenu);

    private async Task MakeShortcut(WorkspaceItem item, ShortcutLocation loc)
    {
        try
        {
            var path = await Task.Run(() => Svc.CreateShortcut(item.Model, loc));
            ShowInfo(InfoBarSeverity.Success, "바로가기를 만들었습니다", path);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "바로가기를 만들지 못했습니다", ex.Message);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = Svc.Paths.WorkspaceDir(ItemOf(sender).Model.Id);
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private async void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        var copy = await Task.Run(() => Svc.Duplicate(ItemOf(sender).Model));
        await ReloadAsync();
        ShowInfo(InfoBarSeverity.Success, "복제했습니다", $"{copy.Name} (id {copy.Id}). 대화 기록과 Desktop 데이터는 복사하지 않습니다.");
    }

    private async void Pin_Click(object sender, RoutedEventArgs e)
    {
        var w = Svc.Store.GetWorkspace(ItemOf(sender).Model.Id);
        if (w is null) return;
        w.Pinned = !w.Pinned;
        Svc.Store.SaveWorkspace(w);
        await ReloadAsync();
    }

    private async void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        var list = Svc.Store.ListWorkspaces();
        var idx = list.FindIndex(w => w.Id == ItemOf(sender).Model.Id);
        if (idx <= 0) return;
        (list[idx - 1], list[idx]) = (list[idx], list[idx - 1]);
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].SortOrder == i) continue;
            list[i].SortOrder = i;
            Svc.Store.SaveWorkspace(list[i]);
        }
        await ReloadAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var item = ItemOf(sender);
        var w = item.Model;
        var dir = Svc.Paths.WorkspaceDir(w.Id);
        var size = await Task.Run(() => Svc.WorkspaceSize(w.Id));
        var shortcuts = await Task.Run(() => Shortcuts.FindForWorkspace(w.Id).Count);
        var mode = w.ClaudeMode == ClaudeMode.User
            ? "\n.claude를 격리하지 않은 워크스페이스라 Code 탭 대화 기록은 ~/.claude에 남습니다. Chat·Cowork 대화는 함께 지워집니다."
            : "\n이 워크스페이스의 Code 탭 대화 기록(claude\\projects)과 Cowork 세션도 함께 지워집니다.";
        var ok = await Ui.ConfirmAsync(XamlRoot, $"'{w.Name}' 삭제",
            $"다음을 지웁니다. 되돌릴 수 없습니다.\n\n• DB의 워크스페이스·맵핑\n• 폴더 {dir} ({SafeTree.FormatSize(size)}, 공유 VM·~/.claude 정션 대상은 건드리지 않음)\n• 바로가기 {shortcuts}개와 아이콘{mode}",
            "삭제", danger: true);
        if (!ok) return;
        try
        {
            await Task.Run(() => Svc.Delete(w.Id));
            await ReloadAsync();
            ShowInfo(InfoBarSeverity.Success, "삭제했습니다", w.Name);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "삭제하지 못했습니다", ex.Message);
        }
    }
}
