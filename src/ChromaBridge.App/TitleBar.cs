// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ChromaBridge.App;

/// <summary>
/// Works around https://github.com/dotnet/wpf/issues/12153. For the Fluent backdrop WPF extends
/// the window frame into the client area from every side. Windows then draws the title bar
/// buttons of a maximized window at their normal height, a few pixels into the content.
/// Extending it from the bottom alone covers the same area and leaves the title bar as it is.
/// </summary>
internal static class TitleBar
{
    /// <summary>
    /// Call when the window has a handle, and again when its state or the Windows theme changes,
    /// after which WPF may have extended the frame anew.
    /// </summary>
    public static void KeepButtonsInside(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;

        // Without a backdrop (Windows 10, high contrast) WPF extends nothing
        if (handle == IntPtr.Zero
            || DwmGetWindowAttribute(handle, SystemBackdropType, out var backdrop, sizeof(int)) != 0
            || backdrop <= NoBackdrop)
        {
            return;
        }

        var margins = new Margins { Bottom = short.MaxValue };

        // Failing only leaves the buttons as WPF has them
        _ = DwmExtendFrameIntoClientArea(handle, ref margins);
    }

    private const int SystemBackdropType = 38;
    private const int NoBackdrop = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);
}
