using Decision.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Decision.Desktop;

/// <summary>Taskbar progress while runs are in progress, and a toast when one finishes or waits for approval.</summary>
internal sealed partial class MainForm
{
    private NotifyIcon? _notifyIcon;

    private void WatchActivity(IServiceProvider services)
    {
        var activity = services.GetRequiredService<AppActivity>();
        activity.RunningChanged += _ => OnUiThread(() =>
        {
            // Read the current count: events from parallel runs can arrive out of order.
            TaskbarStatus.Set(Handle, activity.Running > 0 ? TaskbarState.Running : TaskbarState.None);
        });
        activity.Completed += report => OnUiThread(() => Notify(report, activity.Running));
    }

    private void OnUiThread(Action action)
    {
        if (!IsHandleCreated || IsDisposed) return;
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The window closed meanwhile.
        }
    }

    private void Notify(ActivityReport report, int running)
    {
        var focused = NativeMethods.GetForegroundWindow() == Handle;
        // A scheduled run has no progress on screen, so report it even while the window is in front.
        if (focused && !report.Scheduled) return;

        if (running == 0 && !focused)
        {
            if (report.PendingApprovals > 0) TaskbarStatus.Set(Handle, TaskbarState.Waiting);
            else if (report.Failed) TaskbarStatus.Set(Handle, TaskbarState.Error);
        }

        var (title, body) = ShellText.Notification(report);
        _notifyIcon ??= CreateNotifyIcon();
        _notifyIcon.Visible = true;
        _notifyIcon.ShowBalloonTip(5000, title, body, ToolTipIcon.None);
    }

    private NotifyIcon CreateNotifyIcon()
    {
        var icon = new NotifyIcon { Icon = Icon, Text = AppTitle };
        icon.BalloonTipClicked += (_, _) => ShowFromNotification();
        icon.Click += (_, _) => ShowFromNotification();
        return icon;
    }

    private void ShowFromNotification()
    {
        if (WindowState == System.Windows.Forms.FormWindowState.Minimized)
        {
            NativeMethods.ShowWindow(Handle, NativeMethods.SwRestore);
        }

        NativeMethods.SetForegroundWindow(Handle);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_notifyIcon is not null) _notifyIcon.Visible = false;
        if (_webApp?.Services.GetService<AppActivity>() is { Running: 0 }) TaskbarStatus.Set(Handle, TaskbarState.None);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _notifyIcon?.Dispose();
        base.OnFormClosed(e);
    }
}
