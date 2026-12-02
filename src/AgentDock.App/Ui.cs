using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AgentDock.App;

internal static class Ui
{
    public static async Task<BitmapImage?> LoadImageAsync(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            // Load through a stream so a rewritten file is never served from the image cache.
            var bytes = await File.ReadAllBytesAsync(path);
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            await bmp.SetSourceAsync(ms.AsRandomAccessStream());
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static async Task MessageAsync(XamlRoot root, string title, string text)
    {
        var d = new ContentDialog { XamlRoot = root, Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "확인" };
        await d.ShowAsync();
    }

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string text, string primary, bool danger = false)
    {
        var d = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary,
            CloseButtonText = "취소",
            DefaultButton = danger ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        return await d.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Advanced-setting label; null for the default (.claude isolated, extensions shared) so lists stay quiet.</summary>
    public static string? ModeText(Core.ClaudeMode m) => m switch
    {
        Core.ClaudeMode.User => ".claude 격리 안 함",
        Core.ClaudeMode.Isolated => null,
        _ => ".claude 완전 격리",
    };
}
