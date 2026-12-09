using System.Collections.ObjectModel;
using System.Diagnostics;
using AgentDock.Core;
using AgentDock.Core.Backup;
using AgentDock.Core.FileSystem;
using AgentDock.Core.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;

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

    // ---------- backup: export / import ----------

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var w = ItemOf(sender).Model;
        await ExportAsync([w.Id], $"AgentDock-{SafeFileName(w.Name)}-{DateTime.Now:yyyyMMdd-HHmm}");
    }

    private async void ExportAll_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
        {
            ShowInfo(InfoBarSeverity.Informational, "백업할 워크스페이스가 없습니다", "");
            return;
        }
        await ExportAsync(_items.Select(i => i.Model.Id).ToList(), $"AgentDock-백업-{DateTime.Now:yyyyMMdd-HHmm}");
    }

    private async Task ExportAsync(IReadOnlyList<string> ids, string suggestedName)
    {
        var includeData = new CheckBox { Content = "대화 기록과 Desktop 데이터 포함", IsChecked = true };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = (ids.Count == 1 ? "" : $"워크스페이스 {ids.Count}개를 ") +
                   ".zip 파일 하나로 내보냅니다. 설정·모델 맵핑·아이콘과 사용하는 프로바이더(주소·헤더)가 들어갑니다.\n" +
                   "API 키는 넣지 않습니다. 다른 PC에서 가져오면 프로바이더의 API 키만 다시 입력하세요. 워크스페이스 환경 변수는 그대로 들어갑니다.",
        });
        content.Children.Add(includeData);
        content.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["Hint"],
            Text = "Chat·Cowork 대화, Code 세션 목록, 격리한 .claude(대화 본문·메모리·설정)를 함께 담습니다. " +
                   "캐시, 로그, Desktop이 다시 받는 Claude Code 바이너리, 공유 VM과 ~/.claude 정션은 뺍니다. " +
                   "데이터를 포함하려면 그 워크스페이스의 Desktop을 닫아야 합니다.",
        });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ids.Count == 1 ? $"'{_items.FirstOrDefault(i => i.Model.Id == ids[0])?.Model.Name}' 내보내기" : "모든 워크스페이스 백업",
            Content = content,
            PrimaryButtonText = "저장할 위치 고르기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add("AgentDock 백업 (.zip)", [".zip"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindow!.Hwnd);
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;

        var data = includeData.IsChecked == true;
        await RunBusyAsync("내보내는 중…", async () =>
        {
            var r = await Task.Run(() => Svc.Export(ids, file.Path, data));
            var size = new FileInfo(file.Path).Length;
            var msg = $"{file.Path} ({SafeTree.FormatSize(size)})" + (data ? $"\n데이터 파일 {r.Files}개, 원본 {SafeTree.FormatSize(r.Bytes)}" : "\n설정만 담았습니다.");
            if (r.Skipped.Count > 0)
                ShowInfo(InfoBarSeverity.Warning, $"워크스페이스 {r.Workspaces}개를 내보냈지만 읽지 못한 파일 {r.Skipped.Count}개는 빠졌습니다", msg + "\n" + string.Join("\n", r.Skipped.Take(5)));
            else
                ShowInfo(InfoBarSeverity.Success, $"워크스페이스 {r.Workspaces}개를 내보냈습니다", msg);
        }, "내보내지 못했습니다");
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".zip");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindow!.Hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        ArchiveManifest manifest;
        try
        {
            manifest = await Task.Run(() => WorkspaceArchive.ReadManifest(file.Path));
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "백업 파일을 읽지 못했습니다", ex.Message);
            return;
        }
        if (manifest.Workspaces.Count == 0)
        {
            ShowInfo(InfoBarSeverity.Informational, "백업 파일에 워크스페이스가 없습니다", file.Path);
            return;
        }

        var existing = Svc.Store.ListWorkspaces().Select(w => w.Id).ToHashSet();
        var boxes = new List<(CheckBox Box, ArchivedWorkspace W)>();
        var list = new StackPanel { Spacing = 4 };
        foreach (var w in manifest.Workspaces)
        {
            var detail = string.Join(" · ", new[]
            {
                w.ProviderName,
                w.HasData ? "데이터 포함" : "설정만",
                existing.Contains(w.Id) ? "이미 있음 → 복사본으로 가져옴" : null,
            }.Where(s => s is not null));
            var cb = new CheckBox { IsChecked = true, Content = $"{w.Name}  ({detail})" };
            boxes.Add((cb, w));
            list.Children.Add(cb);
        }
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"{manifest.ExportedAt.ToLocalTime():yyyy-MM-dd HH:mm}에 만든 백업입니다" + (manifest.AppVersion is { } v ? $" (AgentDock {v})." : ".") +
                   "\n기존 워크스페이스는 덮어쓰지 않습니다. 같은 id가 이미 있으면 새 id의 복사본으로 가져옵니다.",
        });
        content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 280 });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "워크스페이스 가져오기",
            Content = content,
            PrimaryButtonText = "가져오기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var ids = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.W.Id).ToList();
        if (ids.Count == 0) return;

        await RunBusyAsync("가져오는 중…", async () =>
        {
            var r = await Task.Run(() => Svc.Import(file.Path, ids));
            await ReloadAsync();
            var lines = r.Workspaces.Select(w => $"• {w.Workspace.Name}" + (w.Renamed ? $" (새 id {w.Workspace.Id})" : "")).ToList();
            if (r.ProvidersNeedingKey.Count > 0)
            {
                lines.Add($"\n프로바이더 페이지에서 API 키를 입력하세요: {string.Join(", ", r.ProvidersNeedingKey.Select(p => p.Name))}");
                ShowInfo(InfoBarSeverity.Warning, $"워크스페이스 {r.Workspaces.Count}개를 가져왔습니다. API 키가 필요합니다", string.Join("\n", lines));
            }
            else
            {
                lines.Add("\n바로가기는 [더 보기] 메뉴에서 만드세요.");
                ShowInfo(InfoBarSeverity.Success, $"워크스페이스 {r.Workspaces.Count}개를 가져왔습니다", string.Join("\n", lines));
            }
        }, "가져오지 못했습니다");
    }

    private async Task RunBusyAsync(string message, Func<Task> work, string failTitle)
    {
        Busy.Visibility = Visibility.Visible;
        ShowInfo(InfoBarSeverity.Informational, message, "워크스페이스 크기에 따라 시간이 걸릴 수 있습니다.");
        IsEnabled = false;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, failTitle, ex.Message);
        }
        finally
        {
            IsEnabled = true;
            Busy.Visibility = Visibility.Collapsed;
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return s.Length == 0 ? "workspace" : s;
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
