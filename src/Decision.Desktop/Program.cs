using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Decision.Desktop;

internal static class Program
{
    private const string MutexName = @"Local\DecisionStudio.SingleInstance";

    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            ActivateExistingInstance();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args));
    }

    private static void ActivateExistingInstance()
    {
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                if (process.Id == current.Id || process.MainWindowHandle == IntPtr.Zero)
                {
                    continue;
                }

                if (NativeMethods.IsIconic(process.MainWindowHandle))
                {
                    NativeMethods.ShowWindow(process.MainWindowHandle, NativeMethods.SwRestore);
                }

                NativeMethods.SetForegroundWindow(process.MainWindowHandle);
                return;
            }
        }
    }
}

internal static partial class NativeMethods
{
    public const int SwRestore = 9;
    public const int DwmwaUseImmersiveDarkMode = 20;
    public const int DwmwaBorderColor = 34;
    public const int DwmwaCaptionColor = 35;
    public const int DwmwaTextColor = 36;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyDarkTitleBar(IntPtr hwnd, Color caption, Color text, Color border)
    {
        var enabled = 1;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        // Border/caption/text colors are Windows 11 only; older builds ignore the call.
        var borderRef = ColorTranslator.ToWin32(border);
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderRef, sizeof(int));
        var captionRef = ColorTranslator.ToWin32(caption);
        DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionRef, sizeof(int));
        var textRef = ColorTranslator.ToWin32(text);
        DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textRef, sizeof(int));
    }
}