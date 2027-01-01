using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Klang_WinUI.Services;

namespace Klang_WinUI.Controls;

/// <summary>全透明的鼠标指针。WinUI 没有现成的“无指针”，只能从一个空白的 Win32 指针转换过来。</summary>
internal static class BlankCursor
{
    private static InputCursor? _cursor;
    private static bool _failed;

    /// <summary>创建失败时返回 null，也就是普通指针。</summary>
    public static InputCursor? Instance
    {
        get
        {
            if (_cursor != null || _failed) return _cursor;
            try { _cursor = Create(); }
            catch (Exception ex)
            {
                _failed = true;
                App.LogError("Blank cursor", ex.Message);
            }
            return _cursor;
        }
    }

    private static unsafe InputCursor Create()
    {
        // 与掩码全 1、异或掩码全 0 = 每个像素都透明
        var and = new byte[32 * 32 / 8];
        Array.Fill(and, (byte)0xFF);
        IntPtr handle = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, and, new byte[32 * 32 / 8]);
        if (handle == IntPtr.Zero) throw new InvalidOperationException("CreateCursor failed");

        // IInputCursorStaticsInterop（Microsoft.UI.Input.InputCursor.Interop.h）：
        // IInspectable 占虚表前 6 项，第 7 项是 CreateFromHCursor
        var iid = new Guid("ac6f5065-90c4-46ce-beb7-05e138e54117");
        using var factory = WinRT.ActivationFactory.Get("Microsoft.UI.Input.InputCursor");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, in iid, out IntPtr interop));
        IntPtr abi = IntPtr.Zero;
        try
        {
            var create = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)(*(void***)interop)[6];
            Marshal.ThrowExceptionForHR(create(interop, handle, &abi));
            return InputCursor.FromAbi(abi);
        }
        finally
        {
            if (abi != IntPtr.Zero) Marshal.Release(abi);
            Marshal.Release(interop);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateCursor(IntPtr instance, int hotX, int hotY, int width, int height, byte[] andPlane, byte[] xorPlane);
}
