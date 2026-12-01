using AgentDock.Core;
using AgentDock.Core.Shell;

namespace AgentDock.Tests;

public class ShellTests
{
    [Fact]
    public void Badge_icon_has_all_sizes_as_png_entries()
    {
        using var env = new TestEnv();
        var ico = Path.Combine(env.Dir, "a.ico");
        IconFactory.Badge("#2563EB", "GL", ico);
        var bytes = File.ReadAllBytes(ico);
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 0));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 2));
        Assert.Equal(IconFactory.Sizes.Length, BitConverter.ToUInt16(bytes, 4));
        var offset = BitConverter.ToInt32(bytes, 6 + 12);
        Assert.Equal(0x89, bytes[offset]); // PNG signature
        using var icon = new System.Drawing.Icon(ico, 32, 32);
        Assert.Equal(32, icon.Width);
    }

    [Fact]
    public void Png_is_converted_to_multi_size_ico()
    {
        using var env = new TestEnv();
        var png = Path.Combine(env.Dir, "src.png");
        using (var b = new System.Drawing.Bitmap(300, 150))
        {
            using var g = System.Drawing.Graphics.FromImage(b);
            g.Clear(System.Drawing.Color.Red);
            b.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        }
        var ico = Path.Combine(env.Dir, "out.ico");
        IconFactory.FromImage(png, ico);
        Assert.Equal(IconFactory.Sizes.Length, BitConverter.ToUInt16(File.ReadAllBytes(ico), 4));
    }

    [Theory]
    [InlineData("GLM Work", "GW")]
    [InlineData("kimi", "KI")]
    [InlineData("오픈라우터", "오픈")]
    public void Default_badge_text(string name, string expected) => Assert.Equal(expected, IconFactory.DefaultBadgeText(name));

    [Fact]
    public void Shortcut_round_trip_find_and_refresh()
    {
        using var env = new TestEnv();
        var folder = Path.Combine(env.Dir, "lnks");
        var ico1 = Path.Combine(env.Dir, "1.ico");
        var ico2 = Path.Combine(env.Dir, "2.ico");
        IconFactory.Badge("#000000", "A", ico1);
        IconFactory.Badge("#FFFFFF", "B", ico2);
        var exe = Path.Combine(env.Dir, "AgentDock.exe");
        File.WriteAllText(exe, "");

        var path = Shortcuts.Create(folder, "My: WS?", exe, "abcd1234", ico1);
        Assert.Equal("My_ WS_.lnk", Path.GetFileName(path));
        var info = Shortcuts.Read(path);
        Assert.Equal("launch --id abcd1234", info.Arguments);
        Assert.Equal(exe, info.Target, ignoreCase: true);
        Assert.Equal(ico1, info.IconLocation);

        // A renamed shortcut is still found by its arguments.
        var renamed = Path.Combine(folder, "renamed.lnk");
        File.Move(path, renamed);
        Shortcuts.Create(folder, "other", exe, "zzzz9999", ico1);
        Assert.Single(Shortcuts.FindForWorkspace("abcd1234", [folder]));

        Assert.Equal(1, Shortcuts.RefreshForWorkspace("abcd1234", "My WS", exe, ico2, [folder]));
        Assert.Equal(ico2, Shortcuts.Read(renamed).IconLocation);
        Assert.Equal(ico1, Shortcuts.FindForWorkspace("zzzz9999", [folder])[0].IconLocation);

        Assert.Equal(1, Shortcuts.DeleteForWorkspace("abcd1234", [folder]));
        Assert.False(File.Exists(renamed));
    }
}
