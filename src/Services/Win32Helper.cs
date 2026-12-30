using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace PromptDrawer.Services;

public readonly record struct AutoPasteResult(bool Pasted, string Reason);

public static class Win32Helper
{
    public const int WM_HOTKEY = 0x0312;
    public const int WM_ACTIVATE = 0x0006;
    public const int WA_INACTIVE = 0;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_NOREPEAT = 0x4000;

    public const uint VK_P = 0x50;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public static bool IsExternalWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid != 0 && pid != (uint)Environment.ProcessId;
    }

    public static bool TrySetClipboardText(string text)
    {
        for (int i = 0; i < 10; i++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text ?? string.Empty, true);
                return true;
            }
            catch (COMException) { Thread.Sleep(35); }
            catch (ExternalException) { Thread.Sleep(35); }
        }
        return false;
    }

    public static string TryGetClipboardText()
    {
        for (int i = 0; i < 6; i++)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                    return System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.UnicodeText) ?? string.Empty;
                return string.Empty;
            }
            catch (COMException) { Thread.Sleep(30); }
            catch (ExternalException) { Thread.Sleep(30); }
        }
        return string.Empty;
    }

    /// <summary>
    /// Safely restores focus to targetHwnd and ONLY sends Ctrl+V after verifying the foreground
    /// window is strictly targetHwnd (prevents pasting into wrong window or UIPI silent mis-paste).
    /// </summary>
    public static async Task<AutoPasteResult> PasteToExternalWindowAsync(IntPtr targetHwnd)
    {
        if (!IsExternalWindow(targetHwnd))
            return new AutoPasteResult(false, "未检测到可切回的上一个外部窗口，请切到输入框按 Ctrl+V。");

        if (IsIconic(targetHwnd))
            ShowWindow(targetHwnd, SW_RESTORE);

        if (!SetForegroundWindow(targetHwnd))
            return new AutoPasteResult(false, "系统限制无法自动切焦到目标窗口，内容已在剪贴板，请手动 Ctrl+V。");

        await Task.Delay(110);

        // Critical P0 guard: verify foreground is still strictly the expected target window
        if (GetForegroundWindow() != targetHwnd)
            return new AutoPasteResult(false, "焦点未锁定原目标窗口（可能被切换或目标为管理员权限窗口），已取消自动按键，请手动 Ctrl+V。");

        var inputs = new INPUT[]
        {
            MakeKeyInput(VK_CONTROL, 0),
            MakeKeyInput(VK_V, 0),
            MakeKeyInput(VK_V, KEYEVENTF_KEYUP),
            MakeKeyInput(VK_CONTROL, KEYEVENTF_KEYUP),
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            return new AutoPasteResult(false, "目标窗口可能处于更高权限级别（UIPI 拦截），内容已在剪贴板，请手动 Ctrl+V。");

        return new AutoPasteResult(true, "OK");
    }

    private static INPUT MakeKeyInput(ushort vk, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero }
        }
    };

    public static void OpenPathInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch { /* ignore */ }
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { /* ignore */ }
    }
}
