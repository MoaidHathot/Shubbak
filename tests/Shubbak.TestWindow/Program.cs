using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Shubbak.TestWindow;

/// <summary>
/// A window whose UI thread can be made busy without suspending or injecting into an
/// application. Only test-owned processes are used to measure cross-process focus.
/// </summary>
internal static class Program
{
    private const string ClassName = "ShubbakControlledTestWindow";
    private static int s_foregroundCount;
    private static GeometryTrace? s_geometry;

    private static unsafe int Main(string[] args)
    {
        if (args is ["--worker-owner"]) return WorkerOwner.Run();
        if (args is ["--worker-leaf"])
        {
            Console.WriteLine(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            Console.Out.Flush(); // The parent must observe readiness while this process is still alive.
            Thread.Sleep(TimeSpan.FromSeconds(90));
            return 0;
        }
        bool withHiddenHelper = args is ["--test-window", "--hidden-helper"];
        if (args is ["--test-window", "--geometry-output", var path]) s_geometry = new GeometryTrace(path);
        else if (args is not ["--test-window"] && !withHiddenHelper) return 1;

        fixed (char* name = ClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WindowProc,
                lpszClassName = name,
            };

            if (PInvoke.RegisterClassEx(in wc) == 0) return 2;
        }

        HWND window = PInvoke.CreateWindowEx(
            0, ClassName, "Shubbak controlled test window",
            WINDOW_STYLE.WS_OVERLAPPEDWINDOW,
            100, 100, 320, 240, HWND.Null, (SafeHandle?)null, (SafeHandle?)null, null);

        if (window.IsNull) return 3;

        HWND helper = HWND.Null;
        try
        {
            if (withHiddenHelper)
            {
                helper = PInvoke.CreateWindowEx(
                    0, ClassName, "Shubbak controlled test window",
                    WINDOW_STYLE.WS_OVERLAPPEDWINDOW,
                    100, 100, 320, 240, HWND.Null, (SafeHandle?)null, (SafeHandle?)null, null);
                if (helper.IsNull) return 3;
            }

            PInvoke.ShowWindow(window, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
            Console.WriteLine(((nint)window.Value).ToString(CultureInfo.InvariantCulture));
            if (withHiddenHelper) Console.WriteLine(((nint)helper.Value).ToString(CultureInfo.InvariantCulture));

            while (PInvoke.GetMessage(out MSG message, default, 0, 0))
            {
                if (message.message is PInvoke.WM_CLOSE or PInvoke.WM_QUIT) break;

                if (message.message == PInvoke.WM_APP + 1)
                {
                    // Bounded even if the parent dies. The acknowledgement makes the
                    // busy period a precondition, rather than a race with the caller.
                    Console.WriteLine("busy");
                    Thread.Sleep((int)Math.Min(message.wParam.Value, 2000u));
                    Console.WriteLine("ready");
                    continue;
                }

                if (message.message == PInvoke.WM_APP + 2)
                {
                    Console.WriteLine(s_foregroundCount.ToString(CultureInfo.InvariantCulture));
                    continue;
                }

                if (message.message == PInvoke.WM_APP + 3)
                {
                    bool visible = message.wParam.Value != 0;
                    PInvoke.ShowWindow(message.hwnd, visible ? SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE : SHOW_WINDOW_CMD.SW_HIDE);
                    Console.WriteLine(visible ? "shown" : "hidden");
                    continue;
                }

                if (message.message == PInvoke.WM_APP + 4)
                {
                    Console.WriteLine(PInvoke.SetWindowText(message.hwnd, ControlledWindow.RenamedTitle) ? "renamed" : "rename failed");
                    continue;
                }

                PInvoke.TranslateMessage(in message);
                PInvoke.DispatchMessage(in message);
            }
        }
        finally
        {
            if (!helper.IsNull) PInvoke.DestroyWindow(helper);
            PInvoke.DestroyWindow(window);
            s_geometry?.Save();
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe LRESULT WindowProc(HWND window, uint message, WPARAM wParam, LPARAM lParam)
    {
        // WM_SETFOCUS, and only when this really is the system foreground. Remembering
        // arrival lets the parent distinguish a missed activation from someone taking
        // focus elsewhere after it landed.
        if (message == 7 && PInvoke.GetForegroundWindow() == window) s_foregroundCount++;
        if (message == 0x47) s_geometry?.Record((nint)window.Value); // WM_WINDOWPOSCHANGED
        return PInvoke.DefWindowProc(window, message, wParam, lParam);
    }
}
