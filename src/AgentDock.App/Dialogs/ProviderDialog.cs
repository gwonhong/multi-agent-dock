using AgentDock.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentDock.App.Dialogs;

/// <summary>Create/edit a provider (Phase 1: direct input, no presets).</summary>
internal static class ProviderDialog
{
    public static string ProtocolText(UpstreamProtocol p) => p switch
    {
        UpstreamProtocol.Anthropic => "Anthropic Messages",
        UpstreamProtocol.OpenAIChat => "OpenAI Chat Completions",
        _ => "OpenAI Responses",
    };

    /// <summary>Returns the saved provider, or null when cancelled.</summary>
    public static async Task<Provider?> EditAsync(XamlRoot root, Provider? existing)
    {
        var p = existing ?? new Provider { Name = "", Protocol = UpstreamProtocol.Anthropic, AuthScheme = AuthScheme.XApiKey };

        var name = new TextBox { Header = "이름", Text = p.Name, PlaceholderText = "예: GLM (Z.ai)" };
        var protocol = new ComboBox { Header = "프로토콜", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var v in Enum.GetValues<UpstreamProtocol>()) protocol.Items.Add(new ComboBoxItem { Content = ProtocolText(v), Tag = v });
        protocol.SelectedIndex = (int)p.Protocol;
        var protocolHint = new TextBlock { Style = (Style)Application.Current.Resources["Hint"], Text = "Phase 1은 Anthropic Messages만 지원합니다. OpenAI 변환은 Phase 2에서 추가됩니다." };
        var baseUrl = new TextBox { Header = "Base URL", Text = p.BaseUrl, PlaceholderText = "예: https://open.bigmodel.cn/api/anthropic" };
        var auth = new ComboBox { Header = "인증", HorizontalAlignment = HorizontalAlignment.Stretch };
        auth.Items.Add(new ComboBoxItem { Content = "x-api-key", Tag = AuthScheme.XApiKey });
        auth.Items.Add(new ComboBoxItem { Content = "Authorization: Bearer", Tag = AuthScheme.Bearer });
        auth.SelectedIndex = p.AuthScheme == AuthScheme.XApiKey ? 0 : 1;
        var key = new PasswordBox
        {
            Header = existing is null ? "API Key" : "API Key (비워 두면 기존 키 유지)",
            PlaceholderText = p.ApiKeyUnreadable ? "이 PC에서 풀 수 없습니다. 다시 입력하세요" : existing is not null && !string.IsNullOrEmpty(p.ApiKey) ? "••••••••  (저장됨)" : "",
        };
        var clearKey = new CheckBox { Content = "저장된 키 지우기", Visibility = existing is null ? Visibility.Collapsed : Visibility.Visible };
        var headers = new TextBox
        {
            Header = "추가 헤더 (한 줄에 하나, 이름: 값)",
            AcceptsReturn = true,
            Height = 80,
            Text = string.Join("\r", p.ExtraHeaders.Select(kv => $"{kv.Key}: {kv.Value}")),
        };
        var error = new TextBlock { Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.IndianRed), TextWrapping = TextWrapping.Wrap };

        var panel = new StackPanel { Spacing = 10, Width = 460 };
        foreach (var c in new UIElement[] { name, protocol, protocolHint, baseUrl, auth, key, clearKey, headers, error }) panel.Children.Add(c);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = existing is null ? "프로바이더 추가" : "프로바이더 편집",
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "저장",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var problem = string.IsNullOrWhiteSpace(name.Text) ? "이름을 입력하세요."
                : !Uri.TryCreate(baseUrl.Text.Trim(), UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http") ? "Base URL은 http(s):// 로 시작하는 주소여야 합니다."
                : existing is null && string.IsNullOrEmpty(key.Password) ? "API 키를 입력하세요."
                : ParseHeaders(headers.Text, out var _discard) is { } hp ? hp
                : null;
            error.Text = problem ?? "";
            if (problem is not null) args.Cancel = true;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        p.Name = name.Text.Trim();
        p.Protocol = (UpstreamProtocol)((ComboBoxItem)protocol.SelectedItem).Tag;
        p.BaseUrl = baseUrl.Text.Trim();
        p.AuthScheme = (AuthScheme)((ComboBoxItem)auth.SelectedItem).Tag;
        ParseHeaders(headers.Text, out var parsed);
        p.ExtraHeaders = parsed;
        var updateKey = !string.IsNullOrEmpty(key.Password) || clearKey.IsChecked == true;
        p.ApiKey = clearKey.IsChecked == true ? null : string.IsNullOrEmpty(key.Password) ? p.ApiKey : key.Password;
        App.Services.SaveProvider(p, updateKey);
        return p;
    }

    private static string? ParseHeaders(string text, out Dictionary<string, string> result)
    {
        result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var i = line.IndexOf(':');
            if (i <= 0) return $"헤더 형식이 잘못됐습니다: {line}";
            var k = line[..i].Trim();
            if (k.Equals("authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
                return "인증 헤더는 [인증]과 API Key로 지정하세요.";
            result[k] = line[(i + 1)..].Trim();
        }
        return null;
    }
}
