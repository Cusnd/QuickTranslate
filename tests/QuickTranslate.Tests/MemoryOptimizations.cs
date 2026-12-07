using System.Buffers.Binary;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Threading;
using QuickTranslate.Core;
using QuickTranslate.Windows;

namespace QuickTranslate.Tests;

internal static partial class Program
{
    private static Task GeneratedJson(string dir)
    {
        string path = Path.Combine(dir, "config.json");
        var store = new ConfigService(path);
        File.WriteAllText(path, "{}");
        var defaults = store.Load();
        Equal(new AppConfig(), defaults);
        Equal("none", defaults.ReasoningEffort);
        Equal("env", defaults.ApiKeySource);
        Equal("system", defaults.Theme);
        Equal("", defaults.ApiKeyProtected);
        Equal(defaults, JsonSerializer.Deserialize("{}", AppJsonContext.Default.AppConfig));
        File.WriteAllText(path, """{"MoDeL":"测试","extra":true}""");
        var config = new AppConfig { Model = "测试" };
        Equal(config, store.Load());
        File.WriteAllText(path, """{"model":"测试","reasoningEffort":" HiGH ","theme":" LiGhT "}""");
        config = config with { ReasoningEffort = "high", Theme = "light" };
        Equal(config, store.Load());
        store.Save(config);
        var originalOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string saved = File.ReadAllText(path);
        Equal(JsonSerializer.Serialize(config, originalOptions), saved);
        using var configJson = JsonDocument.Parse(saved);
        Equal("high", configJson.RootElement.GetProperty("reasoningEffort").GetString());
        Equal("light", configJson.RootElement.GetProperty("theme").GetString());
        Equal("env", configJson.RootElement.GetProperty("apiKeySource").GetString());
        Equal("", configJson.RootElement.GetProperty("apiKeyProtected").GetString());
        Check(!configJson.RootElement.TryGetProperty("reasoning_effort", out _));
        store.Save(config with { ReasoningEffort = "" });
        using var serverDefault = JsonDocument.Parse(File.ReadAllText(path));
        Equal("", serverDefault.RootElement.GetProperty("reasoningEffort").GetString());
        Equal("", store.Load().ReasoningEffort);
        ChatMessage[] messages = [new("user", "中文 <test>")];
        var request = new DeepSeekRequest("model", .5, true, messages);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var wireMessages = new[] { new { role = "user", content = "中文 <test>" } };
        Equal(JsonSerializer.Serialize(new { model = "model", temperature = .5, stream = true, messages = wireMessages }, web),
            JsonSerializer.Serialize(request, AppJsonContext.Default.DeepSeekRequest));
        Equal(JsonSerializer.Serialize(new { model = "model", temperature = .5, stream = true, messages = wireMessages, reasoning_effort = "high" }, web),
            JsonSerializer.Serialize(request with { ReasoningEffort = "high" }, AppJsonContext.Default.DeepSeekRequest));
        return Task.CompletedTask;
    }

    private static void TrayArtwork()
    {
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream("QuickTranslate.TrayIcon.ico")!;
        byte[] ico = new byte[stream.Length];
        stream.ReadExactly(ico);
        Equal(5, (int)BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4)));
        foreach (int size in new[] { 16, 20, 24, 32, 48 })
        {
            var dib = TrayIcon.SelectFrame(ico, size);
            Equal(size, BinaryPrimitives.ReadInt32LittleEndian(dib[4..]));
            Equal(size * 2, BinaryPrimitives.ReadInt32LittleEndian(dib[8..]));
            using var icon = TrayIcon.Create(size);
            nint handle = icon.DangerousGetHandle();
            Check(!icon.IsInvalid);
            Check(GetIconInfo(handle, out var info));
            // GetIconInfo transfers ownership of its bitmap copies to the caller.
            try { Check(info.IsIcon && info.Color != 0 && info.Mask != 0); }
            finally { DeleteObject(info.Color); DeleteObject(info.Mask); }
            icon.Dispose();
            Check(icon.IsClosed);
        }
        Equal(24, BinaryPrimitives.ReadInt32LittleEndian(TrayIcon.SelectFrame(ico, 22)[4..]));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public bool IsIcon; public uint HotX, HotY; public nint Mask, Color; }
    [DllImport("user32.dll")] private static extern bool GetIconInfo(nint icon, out IconInfo info);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("user32.dll")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SendMessageW(nint hwnd, uint msg, nint w, nint l);

    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu, int index);
    [DllImport("user32.dll")] private static extern uint GetMenuState(nint menu, uint index, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetMenuStringW(nint menu, uint index, StringBuilder label, int capacity, uint flags);

    private static void TrayMenuAndCallbacks()
    {
        Equal(0x7bu, TrayHost.DecodeCallback(true, -1, (1 << 16) | 0x7b));
        Equal(0x401u, TrayHost.DecodeCallback(true, 0, (1 << 16) | 0x401));
        Equal(0u, TrayHost.DecodeCallback(true, 1, (2 << 16) | 0x7b));
        Equal(0x205u, TrayHost.DecodeCallback(false, 1, 0x205));
        Equal(0u, TrayHost.DecodeCallback(false, 2, 0x205));
        const uint byPosition = 0x400;
        string[] labels = ["呼出翻译 (Alt+Q)", "设置…", "打开 config.json", "开机自启", "", "退出"];
        uint[] ids = [(uint)TrayCommand.Summon, (uint)TrayCommand.Settings, (uint)TrayCommand.OpenConfig,
            (uint)TrayCommand.Startup, 0, (uint)TrayCommand.Exit];
        foreach (bool? enabled in new bool?[] { true, false, null })
        {
            nint menu = CreatePopupMenu();
            Check(menu != 0);
            try
            {
                Check(TrayHost.PopulateMenu(menu, labels[0], enabled));
                Equal(6, GetMenuItemCount(menu));
                for (int i = 0; i < labels.Length; i++)
                {
                    var text = new StringBuilder(64);
                    GetMenuStringW(menu, (uint)i, text, text.Capacity, byPosition);
                    Equal(labels[i], text.ToString());
                    Equal(ids[i], GetMenuItemID(menu, i));
                }
                uint state = GetMenuState(menu, 3, byPosition);
                Equal(enabled == true, (state & 8) != 0);
                Equal(enabled == null, (state & 3) != 0);
                Check((GetMenuState(menu, 4, byPosition) & 0x800) != 0);
            }
            finally { Check(DestroyMenu(menu)); }
        }
    }

    private static void NativeWindowAndWorkArea()
    {
        using var window = new NativeShellWindow();
        nint handle = window.Handle;
        Check(DesktopInterop.IsWindow(handle) && !IsWindowVisible(handle) && GetParent(handle) == 0);
        bool received = false;
        window.MessageReceived += (msg, w, l) => { if (msg == 0x8100 && w == 9 && l == 12) received = true; };
        SendMessageW(handle, 0x8100, 9, 12);
        Check(received);
        window.Dispose();
        Check(!DesktopInterop.IsWindow(handle));
        Rectangle primary = DesktopInterop.PrimaryWorkArea();
        Check(primary.Width > 0 && primary.Height > 0);
        Equal(primary, DesktopInterop.WorkAreaAt(Point.Empty));
        Equal(primary, DesktopInterop.WorkAreaAt(new Point(primary.Left + primary.Width / 2, primary.Top + primary.Height / 2)));
        var nearest = DesktopInterop.WorkAreaAt(new Point(-1_000_000, -1_000_000));
        Check(nearest.Width > 0 && nearest.Height > 0);
    }

    private static void ShadowCache()
    {
        var shell = new ShadowNineSlice();
        System.Windows.Media.VisualTreeHelper.SetRootDpi(shell, new System.Windows.DpiScale(1.75, 1.75));
        shell.SetCard(new System.Windows.Rect(64, 48, 384, 80));
        Equal(1, shell.CachedProfiles);
        shell.SetCard(new System.Windows.Rect(64, 48, 384, 81));
        Equal(1, shell.CachedProfiles);
        shell.SetCard(new System.Windows.Rect(64, 48, 384, 144));
        Equal(2, shell.CachedProfiles);
        // Displace entries populated by the real monitor before checking FIFO order.
        foreach (int dpi in new[] { 96, 104, 112 }) ShadowNineSlice.TemplateForDpi(dpi);
        var first = ShadowNineSlice.TemplateForDpi(120);
        var second = ShadowNineSlice.TemplateForDpi(144);
        Check(ReferenceEquals(first, ShadowNineSlice.TemplateForDpi(120)));
        ShadowNineSlice.TemplateForDpi(192);
        Check(ReferenceEquals(second, ShadowNineSlice.TemplateForDpi(144)));
        Check(!ReferenceEquals(first, ShadowNineSlice.TemplateForDpi(120)));

        var dark = ShadowNineSlice.TemplateForDpi(96);
        var light = ShadowNineSlice.TemplateForDpi(96, true);
        Check(!ReferenceEquals(dark, light));
        Check(ReferenceEquals(dark, ShadowNineSlice.TemplateForDpi(96, false)));
        Check(ReferenceEquals(light, ShadowNineSlice.TemplateForDpi(96, true)));
        Check(light.All(tile => tile.IsFrozen) && dark.All(tile => tile.IsFrozen));
        ShadowNineSlice.TemplateForDpi(144, true);
        Check(ReferenceEquals(light, ShadowNineSlice.TemplateForDpi(96, true)));
        Check(!ReferenceEquals(dark, ShadowNineSlice.TemplateForDpi(96, false)));
    }

    private static async Task IdleReclamation()
    {
        bool quiet = true;
        int collections = 0;
        var interval = TimeSpan.FromMilliseconds(25);
        using var idle = new IdleMemoryReclaimer(Dispatcher.CurrentDispatcher, () => quiet, interval, () => collections++);
        async Task WaitPastDeadline() => await Task.Delay(80);
        idle.Recheck();
        await WaitPastDeadline();
        Equal(0, collections);
        using (idle.BeginOperation())
        {
            idle.WindowUseEnded();
            using (idle.BeginOperation()) { }
            await WaitPastDeadline();
            Equal(0, collections);
        }
        // An input arriving before the scheduled callback invalidates the full quiet period.
        idle.Interrupt();
        await WaitPastDeadline();
        Equal(0, collections);
        idle.Recheck();
        quiet = false;
        await WaitPastDeadline();
        Equal(0, collections);
        quiet = true;
        idle.Recheck();
        await Until(() => collections == 1);
        idle.Recheck();
        await WaitPastDeadline();
        Equal(1, collections);
        idle.WindowUseEnded();
        idle.Dispose();
        await WaitPastDeadline();
        Equal(1, collections);
    }
}
