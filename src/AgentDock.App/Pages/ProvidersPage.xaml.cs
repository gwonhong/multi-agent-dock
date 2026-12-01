using AgentDock.App.Dialogs;
using AgentDock.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace AgentDock.App.Pages;

public sealed class ProviderItem
{
    public ProviderItem(Provider p, int usedBy)
    {
        Model = p;
        Name = p.Name;
        Detail = $"{ProviderDialog.ProtocolText(p.Protocol)} · {p.BaseUrl} · {(p.AuthScheme == AuthScheme.Bearer ? "Bearer" : "x-api-key")} · 워크스페이스 {usedBy}개";
        KeyState = p.ApiKeyUnreadable ? "⚠ API 키를 이 PC에서 풀 수 없습니다. 편집에서 다시 입력하세요."
            : string.IsNullOrEmpty(p.ApiKey) ? "API 키 없음"
            : "API 키 저장됨 (DPAPI)";
        KeyBrush = new SolidColorBrush(p.ApiKeyUnreadable || string.IsNullOrEmpty(p.ApiKey) ? ColorHelper.FromArgb(255, 180, 83, 9) : ColorHelper.FromArgb(255, 107, 114, 128));
    }

    public Provider Model { get; }
    public override string ToString() => Name;
    public string Name { get; }
    public string Detail { get; }
    public string KeyState { get; }
    public Brush KeyBrush { get; }
}

public sealed partial class ProvidersPage : Page
{
    private static WorkspaceService Svc => App.Services;

    public ProvidersPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e) => Reload();

    private void Reload() =>
        List.ItemsSource = Svc.Store.ListProviders().Select(p => new ProviderItem(p, Svc.Store.CountWorkspacesUsing(p.Id))).ToList();

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (await ProviderDialog.EditAsync(XamlRoot, null) is not null) Reload();
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        var item = (ProviderItem)((FrameworkElement)sender).Tag;
        if (await ProviderDialog.EditAsync(XamlRoot, item.Model) is not null)
        {
            Reload();
            Info.Severity = InfoBarSeverity.Success;
            Info.Title = "저장했습니다";
            Info.Message = "이 프로바이더를 쓰는 워크스페이스 모두에 바로 적용됩니다(게이트웨이 알림).";
            Info.IsOpen = true;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var item = (ProviderItem)((FrameworkElement)sender).Tag;
        var used = Svc.Store.CountWorkspacesUsing(item.Model.Id);
        var text = used == 0
            ? "이 프로바이더와 저장된 API 키를 지웁니다."
            : $"워크스페이스 {used}개가 이 프로바이더를 씁니다. 지우면 그 워크스페이스는 프로바이더 없음 상태가 되어 대화가 실패합니다.";
        if (!await Ui.ConfirmAsync(XamlRoot, $"'{item.Name}' 삭제", text, "삭제", danger: true)) return;
        Svc.DeleteProvider(item.Model.Id);
        Reload();
    }
}
