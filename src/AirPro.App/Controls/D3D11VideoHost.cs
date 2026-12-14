using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AirPro.App.Controls;

/// <summary>
/// Lightweight native Win32 child HWND host for Direct3D 11 DXGI Flip-Model SwapChain presentation.
/// Renders directly to GPU with zero WPF software copy overhead, while forwarding mouse drag,
/// double-click fullscreen, and hover events to the parent MirrorWindow.
/// </summary>
public sealed class D3D11VideoHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_SIZE = 0x0005;
    private const int WM_ERASEBKGND = 0x0014;

    private nint _hwnd;
    private static bool _classRegistered;
    private const string WindowClassName = "AirProD3D11VideoSurface";

    public nint SurfaceHandle => _hwnd;

    public event Action<nint, int, int>? SurfaceCreated;
    public event Action<int, int>? SurfaceResized;
    public event Action? DragMoveRequested;
    public event Action? DoubleClicked;
    public event Action? MouseActivity;
    public event Action? RightClicked;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);
    private static readonly WndProcDelegate DefProcRef = DefWindowProc;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint crColor);

    [DllImport("user32.dll")]
    private static extern nint LoadCursor(nint hInstance, int lpCursorName);

    [DllImport("kernel32.dll")]
    private static extern nint GetModuleHandle(string? lpModuleName);

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClassRegistered();

        int w = Math.Max(64, (int)Math.Round(ActualWidth));
        int h = Math.Max(64, (int)Math.Round(ActualHeight));

        _hwnd = CreateWindowEx(
            0,
            WindowClassName,
            "",
            WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
            0, 0, w, h,
            hwndParent.Handle,
            nint.Zero,
            GetModuleHandle(null),
            nint.Zero);

        SurfaceCreated?.Invoke(_hwnd, w, h);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != nint.Zero)
            DestroyWindow(hwnd.Handle);
        _hwnd = nint.Zero;
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                handled = true;
                return new nint(1);

            case WM_SIZE:
            {
                int w = lParam.ToInt32() & 0xFFFF;
                int h = (lParam.ToInt32() >> 16) & 0xFFFF;
                if (w > 16 && h > 16)
                    SurfaceResized?.Invoke(w, h);
                break;
            }

            case WM_MOUSEMOVE:
                MouseActivity?.Invoke();
                break;

            case WM_LBUTTONDOWN:
                MouseActivity?.Invoke();
                DragMoveRequested?.Invoke();
                break;

            case WM_LBUTTONDBLCLK:
                DoubleClicked?.Invoke();
                handled = true;
                return nint.Zero;

            case WM_RBUTTONUP:
                RightClicked?.Invoke();
                handled = true;
                return nint.Zero;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private static void EnsureClassRegistered()
    {
        if (_classRegistered) return;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0x0008 | 0x0002 | 0x0001, // CS_DBLCLKS | CS_HREDRAW | CS_VREDRAW
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(DefProcRef),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(nint.Zero, 32512), // IDC_ARROW
            hbrBackground = CreateSolidBrush(0x00120E0D), // deep obsidian BGR
            lpszClassName = WindowClassName
        };
        RegisterClassEx(ref wc);
        _classRegistered = true;
    }
}
