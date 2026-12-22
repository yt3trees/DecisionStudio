using System.Runtime.InteropServices;

namespace Decision.Desktop;

internal enum TaskbarState { None = 0, Running = 0x1, Error = 0x4, Waiting = 0x8 }

/// <summary>Progress bar on the window's taskbar button.</summary>
internal static class TaskbarStatus
{
    private static ITaskbarList3? _taskbar;

    public static void Set(IntPtr window, TaskbarState state)
    {
        try
        {
            if (_taskbar is null)
            {
                _taskbar = (ITaskbarList3)new TaskbarList();
                _taskbar.HrInit();
            }

            _taskbar.SetProgressState(window, (int)state);
            // Error and waiting are only visible on a filled bar.
            if (state is TaskbarState.Error or TaskbarState.Waiting) _taskbar.SetProgressValue(window, 1, 1);
        }
        catch (COMException)
        {
            // No taskbar (for example the Explorer shell is restarting).
        }
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList;

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int flags);
    }
}
