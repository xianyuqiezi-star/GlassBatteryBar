using System.Runtime.InteropServices;

namespace GlassBatteryBar.Services;

public static class NativeMethods
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x00000080;

    public const int SRCCOPY = 0x00CC0020;
    public const int SM_XVIRTUALSCREEN = 76;
    public const int SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78;
    public const int SM_CYVIRTUALSCREEN = 79;

    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_CHILD = 0x40000000;
    public const int WS_VISIBLE = 0x10000000;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const int MW_FILTERMODE_EXCLUDE = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MAGIMAGEHEADER
    {
        public uint width;
        public uint height;
        public Guid format;
        public uint stride;
        public uint offset;
        public IntPtr cbSize;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate bool MagImageScalingCallback(
        IntPtr hwnd,
        IntPtr srcdata,
        MAGIMAGEHEADER srcheader,
        IntPtr destdata,
        MAGIMAGEHEADER destheader,
        IntPtr unclipped,
        IntPtr clipped,
        IntPtr dirty);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern nint GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("gdi32.dll", SetLastError = true)]
    public static extern IntPtr CreateDIBSection(
        IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage,
        out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagInitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagUninitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagSetWindowSource(IntPtr hwnd, RECT rect);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagSetWindowFilterList(IntPtr hwnd, int dwFilterMode, int count, IntPtr[]? pList);

    [DllImport("Magnification.dll", SetLastError = true)]
    public static extern bool MagSetImageScalingCallback(IntPtr hwnd, MagImageScalingCallback? callback);

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    public static void HideFromAltTab(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        exStyle |= (nint)WS_EX_TOOLWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, exStyle);
    }
}

/// <summary>
/// Captures the DWM desktop behind our own Liquid Glass window(s) using Win32 Magnification API
/// (<c>MagSetWindowFilterList(MW_FILTERMODE_EXCLUDE)</c>) instead of <c>WDA_EXCLUDEFROMCAPTURE</c>,
/// so WeChat screenshot (Alt+A), Win+Shift+S, PrintScreen and OBS capture our window normally!
/// Must be called on the UI STA thread.
/// </summary>
public static class BehindWindowCapturer
{
    private static readonly List<IntPtr> ExcludedWindows = [];
    private static readonly List<IntPtr> MenuWindows = [];
    private static IntPtr _hostHwnd;
    private static IntPtr _magHwnd;
    private static int _curW;
    private static int _curH;
    private static bool _initialized;

    // Pinned static delegate so GC never collects the unmanaged callback while Magnifier is alive
    private static readonly NativeMethods.MagImageScalingCallback CallbackDelegate = OnMagImageScaling;

    private static byte[]? _targetBuf;
    private static int _targetCapW;
    private static int _srcCropX, _srcCropY, _srcCropW, _srcCropH;
    private static int _dstX0, _dstY0, _dstW, _dstH;
    private static byte[] _scratchRow = [];
    private static bool _callbackCaptured;

    public static void RegisterWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!ExcludedWindows.Contains(hwnd))
        {
            ExcludedWindows.Add(hwnd);
        }
    }

    public static void UnregisterWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ExcludedWindows.Remove(hwnd);
    }

    public static void RegisterMenuWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!MenuWindows.Contains(hwnd))
        {
            MenuWindows.Add(hwnd);
        }
    }

    public static void UnregisterMenuWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        MenuWindows.Remove(hwnd);
    }

    private static bool EnsureInitialized(int w, int h)
    {
        if (!_initialized)
        {
            if (!NativeMethods.MagInitialize())
                return false;

            _curW = Math.Max(16, w);
            _curH = Math.Max(16, h);

            // Hidden host window (no WS_VISIBLE -> completely invisible on desktop, zero hit-testing)
            int hostEx = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
                         NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            _hostHwnd = NativeMethods.CreateWindowEx(
                hostEx, "Static", "", NativeMethods.WS_POPUP,
                0, 0, _curW, _curH, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_hostHwnd == IntPtr.Zero)
            {
                NativeMethods.MagUninitialize();
                return false;
            }

            _magHwnd = NativeMethods.CreateWindowEx(
                0, "Magnifier", "", NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE,
                0, 0, _curW, _curH, _hostHwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_magHwnd == IntPtr.Zero || !NativeMethods.MagSetImageScalingCallback(_magHwnd, CallbackDelegate))
            {
                if (_magHwnd != IntPtr.Zero) NativeMethods.DestroyWindow(_magHwnd);
                NativeMethods.DestroyWindow(_hostHwnd);
                _magHwnd = _hostHwnd = IntPtr.Zero;
                NativeMethods.MagUninitialize();
                return false;
            }

            _initialized = true;
        }

        if (_curW != w || _curH != h)
        {
            _curW = w;
            _curH = h;
            uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE;
            NativeMethods.SetWindowPos(_hostHwnd, IntPtr.Zero, 0, 0, w, h, flags);
            NativeMethods.SetWindowPos(_magHwnd, IntPtr.Zero, 0, 0, w, h, flags);
        }

        return true;
    }

    public static bool CaptureRectIntoBuffer(
        int boxLeft, int boxTop, int boxW, int boxH,
        int srcCropX, int srcCropY, int srcCropW, int srcCropH,
        byte[] dstCapBuffer, int dstCapWidth,
        int dstX0, int dstY0, int dstW, int dstH,
        bool excludeMenusOnly = false)
    {
        if (boxW <= 0 || boxH <= 0 || srcCropW <= 0 || srcCropH <= 0 || dstW <= 0 || dstH <= 0)
            return false;

        if (!EnsureInitialized(boxW, boxH))
            return false;

        var filterList = excludeMenusOnly ? MenuWindows : ExcludedWindows;
        NativeMethods.MagSetWindowFilterList(_magHwnd, NativeMethods.MW_FILTERMODE_EXCLUDE,
            filterList.Count, filterList.Count > 0 ? filterList.ToArray() : null);

        _targetBuf = dstCapBuffer;
        _targetCapW = dstCapWidth;
        _srcCropX = srcCropX;
        _srcCropY = srcCropY;
        _srcCropW = srcCropW;
        _srcCropH = srcCropH;
        _dstX0 = dstX0;
        _dstY0 = dstY0;
        _dstW = dstW;
        _dstH = dstH;
        _callbackCaptured = false;

        var rc = new NativeMethods.RECT
        {
            Left = boxLeft,
            Top = boxTop,
            Right = boxLeft + boxW,
            Bottom = boxTop + boxH
        };

        bool ok = NativeMethods.MagSetWindowSource(_magHwnd, rc);
        _targetBuf = null;
        return ok && _callbackCaptured;
    }

    private static bool OnMagImageScaling(
        IntPtr hwnd, IntPtr srcdata, NativeMethods.MAGIMAGEHEADER sh,
        IntPtr destdata, NativeMethods.MAGIMAGEHEADER dh,
        IntPtr unclipped, IntPtr clipped, IntPtr dirty)
    {
        var dst = _targetBuf;
        if (dst == null || srcdata == IntPtr.Zero || sh.width == 0 || sh.height == 0)
            return true;

        int sw = (int)sh.width;
        int shh = (int)sh.height;
        int stride = (int)sh.stride;

        if (sw == _curW && shh == _curH && _srcCropW == _dstW && _srcCropH == _dstH &&
            _srcCropX >= 0 && _srcCropY >= 0 && _srcCropX + _dstW <= sw && _srcCropY + _dstH <= shh)
        {
            int rowBytes = _dstW * 4;
            int srcByteX = _srcCropX * 4;
            for (int y = 0; y < _dstH; y++)
            {
                IntPtr srcRow = IntPtr.Add(srcdata, (_srcCropY + y) * stride + srcByteX);
                int dstOffset = ((_dstY0 + y) * _targetCapW + _dstX0) * 4;
                if (dstOffset >= 0 && dstOffset + rowBytes <= dst.Length)
                {
                    Marshal.Copy(srcRow, dst, dstOffset, rowBytes);
                }
            }
        }
        else
        {
            int needed = stride * shh;
            if (_scratchRow.Length < needed)
                _scratchRow = new byte[needed];
            Marshal.Copy(srcdata, _scratchRow, 0, needed);

            float scaleX = sw / (float)Math.Max(1, _curW);
            float scaleY = shh / (float)Math.Max(1, _curH);
            for (int y = 0; y < _dstH; y++)
            {
                int sy = Math.Clamp((int)((_srcCropY + (y * _srcCropH) / (float)_dstH) * scaleY), 0, shh - 1);
                int srcRowOff = sy * stride;
                int dstRowOff = ((_dstY0 + y) * _targetCapW + _dstX0) * 4;
                for (int x = 0; x < _dstW; x++)
                {
                    int sx = Math.Clamp((int)((_srcCropX + (x * _srcCropW) / (float)_dstW) * scaleX), 0, sw - 1);
                    int si = srcRowOff + sx * 4;
                    int di = dstRowOff + x * 4;
                    if (di >= 0 && di + 4 <= dst.Length)
                    {
                        dst[di] = _scratchRow[si];
                        dst[di + 1] = _scratchRow[si + 1];
                        dst[di + 2] = _scratchRow[si + 2];
                        dst[di + 3] = 255;
                    }
                }
            }
        }

        _callbackCaptured = true;
        return true;
    }

    public static void Shutdown()
    {
        ExcludedWindows.Clear();
        MenuWindows.Clear();
        if (!_initialized) return;
        _initialized = false;

        try
        {
            if (_magHwnd != IntPtr.Zero)
            {
                NativeMethods.MagSetImageScalingCallback(_magHwnd, null);
                NativeMethods.DestroyWindow(_magHwnd);
                _magHwnd = IntPtr.Zero;
            }
            if (_hostHwnd != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(_hostHwnd);
                _hostHwnd = IntPtr.Zero;
            }
            NativeMethods.MagUninitialize();
        }
        catch { }
    }
}
