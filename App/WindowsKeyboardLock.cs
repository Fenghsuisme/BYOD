using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ByodKioskBrowser;

/// <summary>
/// Windows：考試期間攔截 Win 鍵、Alt+Tab、Alt+Esc、Ctrl+Esc、Ctrl+Shift+Esc、Alt+F4。
/// 以本行程的低階鍵盤掛鉤（WH_KEYBOARD_LL）實作：不需系統管理員權限、不寫登錄檔，
/// 程式結束（含被強制結束）時由系統自動移除，零殘留。
/// Ctrl+Alt+Del 與 Win+L 由系統保護、無法攔截，改由失焦偵測記錄。
/// 掛鉤必須安裝在有訊息迴圈的執行緒（Avalonia UI 執行緒）。
/// Win 鍵被攔下會連帶擋掉 Win+空白鍵（Windows 切換輸入法），且工作列的輸入法圖示被全螢幕視窗蓋住，
/// 因此偵測到 Win+空白鍵時由本程式代為切換到下一個輸入法（只對本程式的焦點視窗送出切換要求，不改系統設定）。
/// </summary>
internal sealed class WindowsKeyboardLock : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int VkSpace = 0x20;
    private const int WmInputLangChangeRequest = 0x0050;
    private static readonly IntPtr HklNext = (IntPtr)1;
    private const int LlkhfAltDown = 0x20;

    private const int VkTab = 0x09;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkEscape = 0x1B;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkApps = 0x5D;
    private const int VkF4 = 0x73;

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public int VkCode;
        public int ScanCode;
        public int Flags;
        public int Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int CbSize;
        public int Flags;
        public IntPtr HwndActive;
        public IntPtr HwndFocus;
        public IntPtr HwndCapture;
        public IntPtr HwndMenuOwner;
        public IntPtr HwndMoveSize;
        public IntPtr HwndCaret;
        public Rect RcCaret;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    // 委派須以欄位保存，避免被 GC 回收後系統呼叫到已釋放的函式
    private readonly LowLevelKeyboardProc _proc;
    private readonly Action<string> _onBlocked;
    private IntPtr _hook;
    private bool _winDown;   // Win 鍵被攔下，系統不知道它按著，自己記錄

    public WindowsKeyboardLock(Action<string> onBlocked)
    {
        _proc = HookCallback;
        _onBlocked = onBlocked;
    }

    /// <summary>安裝掛鉤；失敗回傳 false（不影響其他防弊機制）。</summary>
    public bool Install()
    {
        if (!OperatingSystem.IsWindows() || _hook != IntPtr.Zero)
        {
            return _hook != IntPtr.Zero;
        }
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(module?.ModuleName), 0);
        return _hook != IntPtr.Zero;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var down = msg is WmKeyDown or WmSysKeyDown;
            if (info.VkCode is VkLWin or VkRWin)
            {
                _winDown = down;
            }
            else if (info.VkCode == VkSpace && _winDown)
            {
                // Win+空白鍵：代為切換輸入法（放開事件一併吃掉）
                if (down) SwitchInputMethod();
                return (IntPtr)1;
            }
            var blocked = Describe(info);
            if (blocked != null)
            {
                // 只在按下時記錄一次（放開事件同樣攔下，但不重複記錄）
                if (msg is WmKeyDown or WmSysKeyDown)
                {
                    _onBlocked(blocked);
                }
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static string? Describe(KbdLlHookStruct info)
    {
        var alt = (info.Flags & LlkhfAltDown) != 0;
        var ctrl = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
        var shift = (GetAsyncKeyState(VkShift) & 0x8000) != 0;
        return info.VkCode switch
        {
            VkLWin or VkRWin => "Win 鍵",
            VkApps => "選單鍵",
            VkTab when alt => "Alt+Tab",
            VkEscape when alt => "Alt+Esc",
            VkEscape when ctrl && shift => "Ctrl+Shift+Esc",
            VkEscape when ctrl => "Ctrl+Esc",
            VkF4 when alt => "Alt+F4",
            _ => null
        };
    }

    /// <summary>要求目前焦點視窗（本程式的瀏覽器）切到下一個已安裝的輸入法。</summary>
    private static void SwitchInputMethod()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return;
            GetWindowThreadProcessId(fg, out var pid);
            if (pid != (uint)Environment.ProcessId) return;   // 只處理本程式的視窗
            var info = new GuiThreadInfo { CbSize = Marshal.SizeOf<GuiThreadInfo>() };
            // 0 = 前景輸入佇列：CEF 瀏覽器子視窗與主視窗共用，取得的是真正有鍵盤焦點的視窗
            var target = GetGUIThreadInfo(0, ref info) && info.HwndFocus != IntPtr.Zero ? info.HwndFocus : fg;
            PostMessage(target, WmInputLangChangeRequest, IntPtr.Zero, HklNext);
        }
        catch
        {
            // 切換失敗不影響考試
        }
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }
}
