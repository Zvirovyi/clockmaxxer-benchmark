using System;
using System.Runtime.InteropServices;

namespace Clockmaxxer
{
    // Borderless window on the main monitor. Linux uses X11 through xcb (also works under Wayland through XWayland); written but not yet tried on a Linux PC.
    public sealed class VkWindow : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public UIntPtr w; public IntPtr l; public uint time; public int x, y; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr l);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG m, IntPtr h, uint a, uint b, uint r);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG m);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int k);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string n);
        [StructLayout(LayoutKind.Sequential)] private struct ScreenIter { public IntPtr Data; public int Rem, Index; }
        [DllImport("libxcb.so.1")] private static extern IntPtr xcb_connect(IntPtr name, IntPtr screen);
        [DllImport("libxcb.so.1")] private static extern int xcb_connection_has_error(IntPtr c);
        [DllImport("libxcb.so.1")] private static extern IntPtr xcb_get_setup(IntPtr c);
        [DllImport("libxcb.so.1")] private static extern ScreenIter xcb_setup_roots_iterator(IntPtr setup);
        [DllImport("libxcb.so.1")] private static extern uint xcb_generate_id(IntPtr c);
        [DllImport("libxcb.so.1")] private static extern uint xcb_create_window(IntPtr c, byte depth, uint id, uint parent, short x, short y, ushort w, ushort h, ushort border, ushort cls, uint visual, uint mask, uint[] values);
        [DllImport("libxcb.so.1")] private static extern uint xcb_map_window(IntPtr c, uint id);
        [DllImport("libxcb.so.1")] private static extern int xcb_flush(IntPtr c);
        [DllImport("libxcb.so.1")] private static extern IntPtr xcb_poll_for_event(IntPtr c);
        [DllImport("libxcb.so.1")] private static extern void xcb_disconnect(IntPtr c);
        [DllImport("libc")] private static extern void free(IntPtr p);
        // Windows: window and module handle. Linux: xcb window ID and connection.
        public IntPtr Hwnd, Hinst; public uint W, H;
        // w = 0: cover the whole main monitor
        public VkWindow(string title, uint w = 0, uint h = 0)
        {
            if (!VkGpu.Windows) { OpenXcb(w, h); return; }
            SetProcessDPIAware(); W = w == 0 ? (uint)GetSystemMetrics(0) : w; H = w == 0 ? (uint)GetSystemMetrics(1) : h; Hinst = GetModuleHandleW(null);
            Hwnd = CreateWindowExW(0x08000000, "STATIC", title, 0x90000000u, 0, 0, (int)W, (int)H, IntPtr.Zero, IntPtr.Zero, Hinst, IntPtr.Zero); if (Hwnd == IntPtr.Zero) throw new Exception("CreateWindowEx failed"); ShowWindow(Hwnd, 4);
        }
        private void OpenXcb(uint w, uint h)
        {
            Hinst = xcb_connect(IntPtr.Zero, IntPtr.Zero); if (Hinst == IntPtr.Zero || xcb_connection_has_error(Hinst) != 0) throw new Exception("No X11 display (is DISPLAY set?)");
            IntPtr s = xcb_setup_roots_iterator(xcb_get_setup(Hinst)).Data; uint root = unchecked((uint)Marshal.ReadInt32(s, 0)), black = unchecked((uint)Marshal.ReadInt32(s, 12)); W = w == 0 ? (ushort)Marshal.ReadInt16(s, 20) : w; H = w == 0 ? (ushort)Marshal.ReadInt16(s, 22) : h;
            uint id = xcb_generate_id(Hinst); xcb_create_window(Hinst, 0, id, root, 0, 0, (ushort)W, (ushort)H, 0, 1, 0, 2 | 512, new uint[] { black, 1 }); xcb_map_window(Hinst, id); xcb_flush(Hinst); Hwnd = new IntPtr((long)id); // no window manager decorations
        }
        // Call regularly from the thread that created the window.
        public void Pump() { if (!VkGpu.Windows) { IntPtr e; while ((e = xcb_poll_for_event(Hinst)) != IntPtr.Zero) free(e); return; } MSG m; while (PeekMessageW(out m, Hwnd, 0, 0, 1)) DispatchMessageW(ref m); }
        public void Dispose() { if (!VkGpu.Windows) { if (Hinst != IntPtr.Zero) xcb_disconnect(Hinst); Hinst = IntPtr.Zero; return; } if (Hwnd != IntPtr.Zero) { DestroyWindow(Hwnd); Hwnd = IntPtr.Zero; } }
    }
}
