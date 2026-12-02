using AgentDock.App.Dialogs;
using AgentDock.Core;
using AgentDock.Core.Prep;
using AgentDock.Core.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;

namespace AgentDock.App.Pages;

/// <summary>
/// New-workspace wizard (5 steps, 5절) and editor (same sections on one page).
/// Navigation parameter: workspace id to edit, or null for the wizard.
/// </summary>
public sealed partial class WorkspaceEditorPage : Page
{
    private static WorkspaceService Svc => App.Services;

    private Workspace _ws = new();
    private Workspace? _before;
    private bool _isNew;
    private int _step;
    private string _color = IconFactory.Palette[0];
    private bool _badgeTextTouched;
    private StackPanel[] _steps = [];
    private static readonly string[] StepNames = ["이름·아이콘", "프로바이더", "모델 맵핑", "실행 환경", "바로가기"];

    public WorkspaceEditorPage()
    {
        InitializeComponent();
        _steps = [StepName, StepProvider, StepMapping, StepClaude, StepShortcut];
        foreach (var hex in IconFactory.Palette)
        {
            var b = new Button
            {
                Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), Tag = hex,
                Background = new SolidColorBrush(ToColor(hex)),
            };
            ToolTipService.SetToolTip(b, hex);
            b.Click += async (s, args) => { _color = (string)((Button)s).Tag; await UpdatePreviewAsync(); };
            Palette.Items.Add(b);
        }
    }

    private static Windows.UI.Color ToColor(string hex)
    {
        var c = IconFactory.ParseColor(hex);
        return Windows.UI.Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        var id = e.Parameter as string;
        _isNew = id is null;
        if (!_isNew)
        {
            var w = Svc.Store.GetWorkspace(id!);
            if (w is null)
            {
                Frame.GoBack();
                return;
            }
            _ws = w;
            _before = Svc.Store.GetWorkspace(id!);
            _badgeTextTouched = true;
        }
        else
        {
            _ws.Icon.Color = IconFactory.Palette[Svc.Store.ListWorkspaces().Count % IconFactory.Palette.Length];
        }

        LoadProviders(_ws.ProviderId);
        NameBox.Text = _ws.Name;
        _color = _ws.Icon.Color;
        BadgeText.Text = _ws.Icon.Text;
        IconKind.SelectedIndex = _ws.Icon.Kind == "image" ? 1 : 0;
        ImagePath.Text = _ws.Icon.Source ?? "";

        UpHaiku.Text = _ws.Slot(Tier.Haiku).UpstreamModel;
        UpSonnet.Text = _ws.Slot(Tier.Sonnet).UpstreamModel;
        UpOpus.Text = _ws.Slot(Tier.Opus).UpstreamModel;
        M1Haiku.IsChecked = _ws.Slot(Tier.Haiku).Supports1M;
        M1Sonnet.IsChecked = _ws.Slot(Tier.Sonnet).Supports1M;
        M1Opus.IsChecked = _ws.Slot(Tier.Opus).Supports1M;
        AliasHaiku.Text = _ws.Slot(Tier.Haiku).Alias;
        AliasSonnet.Text = _ws.Slot(Tier.Sonnet).Alias;
        AliasOpus.Text = _ws.Slot(Tier.Opus).Alias;

        ModeBox.SelectedIndex = (int)_ws.ClaudeMode;
        // Advanced settings stay folded unless this workspace already uses something other than the defaults.
        AdvancedExpander.IsExpanded = _ws.ClaudeMode != ClaudeMode.Isolated;
        SeedBox.SelectedIndex = _ws.SettingsSeed == SettingsSeed.Copy ? 0 : 1;
        MdBox.SelectedIndex = _ws.ClaudeMdMode switch { ClaudeMdMode.Reference => 0, ClaudeMdMode.Copy => 1, _ => 2 };
        EnvBox.Text = string.Join("\r", _ws.Env.Select(kv => $"{kv.Key}={kv.Value}"));
        EgressBox.Text = string.Join(", ", _ws.EgressHosts);

        TitleText.Text = _isNew ? "새 워크스페이스" : $"편집: {_ws.Name}";
        StepShortcut.Visibility = _isNew ? Visibility.Visible : Visibility.Collapsed;
        UpdateStepUi();
        await UpdatePreviewAsync();
    }

    private void LoadProviders(string? select)
    {
        var providers = Svc.Store.ListProviders();
        ProviderBox.ItemsSource = providers;
        ProviderBox.SelectedItem = providers.FirstOrDefault(p => p.Id == select) ?? (select is null ? providers.FirstOrDefault() : null);
    }

    // ---------- wizard navigation ----------

    private void UpdateStepUi()
    {
        if (!_isNew)
        {
            foreach (var s in _steps.Take(4)) s.Visibility = Visibility.Visible;
            StepText.Text = $"id {_ws.Id} · {Svc.Paths.WorkspaceDir(_ws.Id)}";
            BackButton.Visibility = NextButton.Visibility = Visibility.Collapsed;
            SaveButton.Content = "저장";
            return;
        }
        for (var i = 0; i < _steps.Length; i++) _steps[i].Visibility = i == _step ? Visibility.Visible : Visibility.Collapsed;
        StepText.Text = $"{_step + 1} / {_steps.Length} · {StepNames[_step]}";
        BackButton.IsEnabled = _step > 0;
        var last = _step == _steps.Length - 1;
        NextButton.Visibility = last ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Visibility = last ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Content = "생성";
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (ValidateStep(_step) is { } problem)
        {
            ShowError(problem);
            return;
        }
        Info.IsOpen = false;
        _step = Math.Min(_step + 1, _steps.Length - 1);
        UpdateStepUi();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Info.IsOpen = false;
        _step = Math.Max(0, _step - 1);
        UpdateStepUi();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(WorkspacesPage));

    private void ShowError(string message)
    {
        Info.Severity = InfoBarSeverity.Error;
        Info.Title = "확인이 필요합니다";
        Info.Message = message;
        Info.IsOpen = true;
    }

    private string? ValidateStep(int step)
    {
        switch (step)
        {
            case 0:
                if (string.IsNullOrWhiteSpace(NameBox.Text)) return "이름을 입력하세요.";
                if (IconKind.SelectedIndex == 1 && (string.IsNullOrEmpty(ImagePath.Text) || !File.Exists(ImagePath.Text))) return "아이콘 이미지를 고르세요.";
                return null;
            case 1:
                return ProviderBox.SelectedItem is null ? "프로바이더를 고르거나 새로 만드세요." : null;
            case 2:
                if (string.IsNullOrWhiteSpace(UpSonnet.Text) && (string.IsNullOrWhiteSpace(UpHaiku.Text) || string.IsNullOrWhiteSpace(UpOpus.Text)))
                    return "Sonnet 업스트림 모델을 입력하세요 (빈 슬롯은 Sonnet 값으로 채워집니다).";
                var aliases = new[] { AliasHaiku.Text.Trim(), AliasSonnet.Text.Trim(), AliasOpus.Text.Trim() };
                foreach (var a in aliases)
                    if (ModelAliases.Validate(a) is { } bad) return $"별칭 '{a}': {bad}";
                if (aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3) return "세 별칭은 서로 달라야 합니다.";
                return null;
            case 3:
                if (ParseEnv(out _) is { } envProblem) return envProblem;
                var bad2 = ParseEgress().FirstOrDefault(h => !EgressHosts.IsValid(h));
                return bad2 is null ? null : $"허용 호스트 형식이 잘못됐습니다: {bad2}";
            default:
                return null;
        }
    }

    // ---------- collect & save ----------

    private string? ParseEnv(out Dictionary<string, string> env)
    {
        env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in EnvBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var i = line.IndexOf('=');
            if (i <= 0) return $"환경 변수 형식이 잘못됐습니다: {line}";
            var k = line[..i].Trim();
            if (WorkspacePreparer.IsReservedEnv(k)) return $"{k}는 AgentDock이 관리하는 변수라 지정할 수 없습니다.";
            env[k] = line[(i + 1)..].Trim();
        }
        return null;
    }

    private List<string> ParseEgress() =>
        EgressBox.Text.Split([',', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void Collect()
    {
        _ws.Name = NameBox.Text.Trim();
        _ws.Icon = new IconSpec
        {
            Kind = IconKind.SelectedIndex == 1 ? "image" : "badge",
            Color = _color,
            Text = string.IsNullOrWhiteSpace(BadgeText.Text) ? IconFactory.DefaultBadgeText(_ws.Name) : BadgeText.Text.Trim(),
            Source = IconKind.SelectedIndex == 1 ? ImagePath.Text : null,
        };
        _ws.ProviderId = (ProviderBox.SelectedItem as Provider)?.Id;
        Set(Tier.Haiku, AliasHaiku.Text, UpHaiku.Text, M1Haiku.IsChecked == true);
        Set(Tier.Sonnet, AliasSonnet.Text, UpSonnet.Text, M1Sonnet.IsChecked == true);
        Set(Tier.Opus, AliasOpus.Text, UpOpus.Text, M1Opus.IsChecked == true);
        _ws.ClaudeMode = (ClaudeMode)Math.Max(0, ModeBox.SelectedIndex);
        _ws.SettingsSeed = SeedBox.SelectedIndex == 1 ? SettingsSeed.Empty : SettingsSeed.Copy;
        _ws.ClaudeMdMode = MdBox.SelectedIndex switch { 1 => ClaudeMdMode.Copy, 2 => ClaudeMdMode.None, _ => ClaudeMdMode.Reference };
        ParseEnv(out var env);
        _ws.Env = env;
        var egress = ParseEgress();
        _ws.EgressHosts = egress.Count == 0 ? ["127.0.0.1", "localhost"] : egress;
    }

    private void Set(Tier t, string alias, string upstream, bool m1)
    {
        var s = _ws.Slot(t);
        s.Alias = alias.Trim();
        s.UpstreamModel = upstream.Trim();
        s.Supports1M = m1;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        for (var i = 0; i < 4; i++)
        {
            if (ValidateStep(i) is { } problem)
            {
                if (_isNew) { _step = i; UpdateStepUi(); }
                ShowError(problem);
                return;
            }
        }
        Collect();
        try
        {
            if (_isNew)
            {
                var ws = _ws;
                var desktop = ShortcutDesktop.IsChecked == true;
                var start = ShortcutStart.IsChecked == true;
                var created = new List<string>();
                await Task.Run(() =>
                {
                    Svc.Create(ws);
                    if (desktop) created.Add(Svc.CreateShortcut(ws, ShortcutLocation.Desktop));
                    if (start) created.Add(Svc.CreateShortcut(ws, ShortcutLocation.StartMenu));
                });
            }
            else
            {
                var ws = _ws;
                var before = _before!;
                await Task.Run(() => Svc.Update(ws, before));
            }
            Frame.Navigate(typeof(WorkspacesPage));
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    // ---------- icon ----------

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_badgeTextTouched)
        {
            BadgeText.TextChanged -= BadgeText_TextChanged;
            BadgeText.Text = string.IsNullOrWhiteSpace(NameBox.Text) ? "" : IconFactory.DefaultBadgeText(NameBox.Text);
            BadgeText.TextChanged += BadgeText_TextChanged;
        }
        _ = UpdatePreviewAsync();
    }

    private void BadgeText_TextChanged(object sender, TextChangedEventArgs e)
    {
        _badgeTextTouched = true;
        _ = UpdatePreviewAsync();
    }

    private void IconKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var image = IconKind.SelectedIndex == 1;
        BadgePanel.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        ImagePanel.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        _ = UpdatePreviewAsync();
    }

    private async void PickImage_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { ViewMode = PickerViewMode.Thumbnail, SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (var ext in new[] { ".png", ".ico", ".jpg", ".jpeg", ".bmp" }) picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.MainWindow!.Hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        ImagePath.Text = file.Path;
        await UpdatePreviewAsync();
    }

    private async Task UpdatePreviewAsync()
    {
        var spec = new IconSpec
        {
            Kind = IconKind.SelectedIndex == 1 ? "image" : "badge",
            Color = _color,
            Text = string.IsNullOrWhiteSpace(BadgeText.Text) ? IconFactory.DefaultBadgeText(string.IsNullOrWhiteSpace(NameBox.Text) ? "W" : NameBox.Text) : BadgeText.Text,
            Source = ImagePath.Text,
        };
        var tmp = Path.Combine(Path.GetTempPath(), "agentdock-preview.png");
        try
        {
            await Task.Run(() => IconFactory.RenderPng(spec, 128, tmp));
            IconPreview.Source = await Ui.LoadImageAsync(tmp);
        }
        catch { /* preview only */ }
    }

    private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var show = ModeBox.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
        SeedPanel.Visibility = SeedHint.Visibility = show;
    }

    private async void NewProvider_Click(object sender, RoutedEventArgs e)
    {
        var p = await ProviderDialog.EditAsync(XamlRoot, null);
        if (p is not null) LoadProviders(p.Id);
    }
}
