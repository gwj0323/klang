using System;
using System.Runtime.InteropServices;
using Klang_WinUI.Services;

namespace Klang_WinUI.Views;

/// <summary>
/// 监听主窗口的 WM_ENDSESSION：Windows 关机、注销时不会触发窗口的 Closed，进程随后直接被结束，
/// 必须在这条消息返回之前把该存的都存好。窗口藏在托盘里也收得到。
/// </summary>
internal sealed class SessionEndHook
{
    private const uint WM_ENDSESSION = 0x0016;
    private const nuint SubclassId = 0x4B4C5345;
    private readonly SubclassProcedure _procedure;   // 留住引用，避免被回收
    private readonly Action _ending;

    public SessionEndHook(IntPtr hwnd, Action ending)
    {
        _ending = ending;
        _procedure = WindowProcedure;
        if (!SetWindowSubclass(hwnd, _procedure, SubclassId, 0)) App.LogError("Session end hook", "SetWindowSubclass failed");
    }

    private IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr w, IntPtr l, nuint id, nuint data)
    {
        // wParam 为 0 表示关机被取消了
        if (message == WM_ENDSESSION && w != IntPtr.Zero)
        {
            // 原生回调中的异常绝不能穿过 Win32 边界
            try { _ending(); }
            catch (Exception ex) { App.LogError("Session end", ex.Message); }
        }
        return DefSubclassProc(hwnd, message, w, l);
    }

    private delegate IntPtr SubclassProcedure(IntPtr hwnd, uint message, IntPtr w, IntPtr l, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProcedure proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
}
