using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Storage;
using Decision.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Decision.Desktop;

internal sealed partial class MainForm : Form
{
    private const string AppTitle = "Decision Studio";

    private readonly string[] _args;
    private readonly WebView2 _webView;
    private readonly Label _statusLabel;
    private readonly MenuStrip _menu;
    private readonly WindowPlacement? _savedState;
    private readonly AppShutdown _shutdown = new();
    private WebApplication? _webApp;
    private string? _baseUrl;
    private bool _confirmingClose, _closeConfirmed, _firstPaintDone, _startupConfirmed, _placementSaved;


    public MainForm(string[] args)
    {
        _args = args;
        _savedState = WindowPlacement.Load();
        Text = AppTitle;
        MinimumSize = new Size(960, 600);
        BackColor = Theme.Shell;
        ForeColor = Theme.Text;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath);
        RestoreWindowPlacement();

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Theme.Muted,
            Font = new Font("Segoe UI", 12f),
            Text = Strings.Starting
        };
        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Theme.Shell,
            Visible = false
        };
        _menu = BuildMenu();

        Controls.Add(_webView);
        Controls.Add(_statusLabel);
        Controls.Add(_menu);
        MainMenuStrip = _menu;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.ApplyDarkTitleBar(Handle, Theme.Shell, Theme.Text, Theme.Border);
        // Windows shows a new window as plain white until its first paint, so keep it off screen until OnShown has painted it.
        if (!_firstPaintDone) NativeMethods.SetCloaked(Handle, true);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RevealPainted();
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DecisionStudio",
                "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            await _webView.EnsureCoreWebView2Async(environment);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            // Browser fallback has no native script injection, so start without the desktop session token.
            try
            {
                _baseUrl = await StartWebServerAsync(desktopAuthToken: null);
            }
            catch (Exception ex)
            {
                ShowFatal($"{Strings.ServerStartFailed}\n\n{ex.Message}");
                return;
            }

            var open = MessageBox.Show(
                this,
                Strings.WebViewMissing,
                AppTitle,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (open == DialogResult.Yes)
            {
                OpenExternal(_baseUrl);
                _statusLabel.Text = Strings.ShowingInBrowser(_baseUrl);
            }
            else
            {
                Close();
            }

            return;
        }
        catch (Exception ex)
        {
            ShowFatal($"{Strings.WebViewInitFailed}\n\n{ex.Message}");
            return;
        }

        var desktopAuthToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        try
        {
            _baseUrl = await StartWebServerAsync(desktopAuthToken);
        }
        catch (Exception ex)
        {
            ShowFatal($"{Strings.ServerStartFailed}\n\n{ex.Message}");
            return;
        }

        var core = _webView.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.AreDevToolsEnabled = Debugger.IsAttached || _args.Contains("--devtools");
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            OpenExternal(args.Uri);
        };
        core.NavigationStarting += (_, args) =>
        {
            if (!IsAppUrl(args.Uri))
            {
                args.Cancel = true;
                OpenExternal(args.Uri);
            }
        };
        core.WebMessageReceived += OnWebMessageReceived;
        // Over Remote Desktop the screen is sent at a low frame rate, so fast spinners strobe and look jerky.
        // The page calms its animations while this class is set (styles.css: html.remote-session).
        // Also attach the desktop session token to same-origin /api/* fetch calls inside a closure.
        var originLiteral = JsonSerializer.Serialize(_baseUrl.TrimEnd('/'));
        var tokenLiteral = JsonSerializer.Serialize(desktopAuthToken);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            "window.__decisionRemoteSession=" + (SystemInformation.TerminalServerSession ? "true" : "false") + ";" +
            "if(window.__decisionRemoteSession){var f=function(){document.documentElement&&document.documentElement.classList.add('remote-session')};" +
            "if(document.documentElement)f();else document.addEventListener('DOMContentLoaded',f);}" +
            $"(()=>{{if(location.origin!=={originLiteral})return;const t={tokenLiteral},o=window.fetch;if(typeof o!=='function')return;" +
            "window.fetch=function(i,n){try{const u=typeof i==='string'?i:(i instanceof Request?i.url:String(i)),r=new URL(u,location.href);" +
            "if(r.origin===location.origin&&(r.pathname==='/api'||r.pathname.startsWith('/api/'))){" +
            "const h=new Headers(n?.headers??(i instanceof Request?i.headers:undefined));h.set('X-Decision-Token',t);" +
            "return i instanceof Request?o.call(this,new Request(i,{...(n||{}),headers:h})):o.call(this,i,{...(n||{}),headers:h});}}" +
            "catch(_){}return o.apply(this,arguments);};})();");
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

        _webView.KeyDown += OnZoomKey;

        if (_savedState is { Zoom: > 0.4 and < 3 } saved)
        {
            _webView.ZoomFactor = saved.Zoom;
        }

        var eventName = _args.Length >= 2 && _args[0] == "--update-handshake" ? _args[1] : null;
        core.NavigationCompleted += async (_, args) =>
        {
            if (_startupConfirmed || !args.IsSuccess || !core.Source.StartsWith(_baseUrl, StringComparison.OrdinalIgnoreCase) ||
                eventName?.StartsWith(@"Local\DecisionStudio.Update.", StringComparison.Ordinal) == false) return;
            try
            {
                using var ready = eventName is null ? null : EventWaitHandle.OpenExisting(eventName);
                if (await core.ExecuteScriptAsync("typeof state === 'object' && typeof window.decisionPipelineUpdateState === 'function'") != "true"
                    || _startupConfirmed) return;
                _startupConfirmed = true;
                ready?.Set();
                // Only now: until the updater hears that this version works, it may put the previous one back.
                await RefreshSamplesAsync();
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        };
        // Clear only the HTTP disk cache on startup so stale cached index.html from prior versions never masks an update.
        try
        {
            await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
        }
        catch
        {
            // Non-fatal; Cache-Control headers on the embedded server still prevent stale responses.
        }
        _webView.Source = new Uri(_baseUrl);
        _webView.Visible = true;
        _statusLabel.Visible = false;
        StartUpdateChecks();
    }

    // Starting the web server holds the UI thread, so paint now instead of waiting for the message loop.
    private void RevealPainted()
    {
        _firstPaintDone = true;
        try
        {
            // Refresh paints only the control it is called on, not its children.
            Refresh();
            _menu.Refresh();
            _statusLabel.Refresh();
        }
        finally
        {
            NativeMethods.SetCloaked(Handle, false);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_shutdown.IsRunning)
        {
            e.Cancel = true;
            return;
        }

        if (!_shutdown.IsCompleted && (ShouldDeferClose(e) || ShouldConfirmClose(e)))
        {
            return;
        }

        CleanupBeforeClose();

        if (_webApp is not null && e.CloseReason is CloseReason.UserClosing or CloseReason.None)
        {
            e.Cancel = true;
            Hide();
            _ = ShutdownAndCloseAsync();
            return;
        }

        base.OnFormClosing(e);
    }

    private void CleanupBeforeClose()
    {
        _updateTimer?.Dispose();
        _updateTimer = null;
        if (!_updateLifetime.IsCancellationRequested)
        {
            _updateLifetime.Cancel();
        }

        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        if (!_placementSaved)
        {
            SaveWindowPlacement();
            _placementSaved = true;
        }
    }

    private Task StartWebAppShutdown()
    {
        var app = Interlocked.Exchange(ref _webApp, null);
        return app is null
            ? _shutdown.CurrentOrCompleted
            : _shutdown.RunAsync(app.StopAsync, app.DisposeAsync);
    }

    private async Task ShutdownAndCloseAsync()
    {
        await StartWebAppShutdown();
        if (!IsDisposed)
        {
            Close();
        }
    }

    internal void WaitForShutdown() => StartWebAppShutdown().GetAwaiter().GetResult();

    // WebView2 does not raise beforeunload when its window closes, so unsaved edits are checked here.
    private bool ShouldConfirmClose(FormClosingEventArgs e)
    {
        if (_closeConfirmed || _closingForUpdate || e.CloseReason != CloseReason.UserClosing || _webView.CoreWebView2 is null) return false;
        e.Cancel = true;
        if (!_confirmingClose) _ = ConfirmCloseAsync();
        return true;
    }

    private async Task ConfirmCloseAsync()
    {
        _confirmingClose = true;
        try
        {
            var dirty = _webView.CoreWebView2.ExecuteScriptAsync("state.dirty || window.decisionPipelineUpdateState().dirty");
            // A page that does not answer must not keep the window open.
            if (await Task.WhenAny(dirty, Task.Delay(TimeSpan.FromSeconds(3))) == dirty && await dirty == "true" &&
                MessageBox.Show(this, Strings.UnsavedOnClose, AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The page is gone, and its edits with it.
        }
        finally
        {
            _confirmingClose = false;
        }

        _closeConfirmed = true;
        Close();
    }

    private void RestoreWindowPlacement()
    {
        if (_savedState is not null && _savedState.IsVisibleOnAnyScreen())
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = _savedState.Bounds;
            if (_savedState.Maximized)
            {
                WindowState = System.Windows.Forms.FormWindowState.Maximized;
            }

            return;
        }

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 960);
        Size = new Size(Math.Min(1600, area.Width - 40), Math.Min(980, area.Height - 40));
        StartPosition = FormStartPosition.CenterScreen;
    }

    private void SaveWindowPlacement()
    {
        var bounds = WindowState == System.Windows.Forms.FormWindowState.Normal ? Bounds : RestoreBounds;
        new WindowPlacement
        {
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = WindowState == System.Windows.Forms.FormWindowState.Maximized,
            Zoom = _webView.CoreWebView2 is null ? _savedState?.Zoom ?? 1.0 : _webView.ZoomFactor,
            Port = _baseUrl is not null && Uri.TryCreate(_baseUrl, UriKind.Absolute, out var url) ? url.Port : _savedState?.Port ?? 0
        }.Save();
    }

    private MenuStrip BuildMenu()
    {
        var menu = new MenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            BackColor = Theme.Shell,
            ForeColor = Theme.Text,
            Font = new Font("Segoe UI", 9.5f),
            Padding = new Padding(6, 3, 0, 3)
        };

        ToolStripMenuItem Item(string text, string? shortcut, Action onClick)
        {
            var item = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = shortcut, ForeColor = Theme.Text };
            item.Click += (_, _) => onClick();
            return item;
        }

        ToolStripMenuItem Cmd(string text, string? shortcut, string command) => Item(text, shortcut, () => SendCommand(command));

        ToolStripMenuItem Root(string text, params ToolStripItem[] items)
        {
            var root = new ToolStripMenuItem(text) { ForeColor = Theme.Text };
            root.DropDown.BackColor = Theme.Panel;
            root.DropDownItems.AddRange(items);
            return root;
        }


        // The zoom in use, read each time the menu opens: Ctrl+wheel changes it too.
        var zoomReset = Item(Strings.ZoomReset(100), "Ctrl+0", () => SetZoom(1.0));

        menu.Items.AddRange(
        [
            Root(Strings.MenuFile,
                // Ctrl+N makes whichever of the two the sidebar is listing, so neither item claims it.
                Cmd(Strings.NewPipeline, null, "new-pipeline"),
                Cmd(Strings.NewProfile, null, "new-profile"),
                Cmd(Strings.NewFolder, null, "new-folder"),
                Cmd(Strings.OpenInputFile, "Ctrl+O", "open-file"),
                new ToolStripSeparator(),
                Cmd(Strings.Save, "Ctrl+S", "save"),
                new ToolStripSeparator(),
                Item(Strings.OpenProfilesFolder, null, OpenProfilesFolder),
                new ToolStripSeparator(),
                Item(Strings.Exit, "Alt+F4", Close)),
            Root(Strings.MenuRun,
                Cmd(Strings.RunDecision, "Ctrl+Enter", "run"),
                Cmd(Strings.RunTests, "Ctrl+Shift+Enter", "run-tests"),
                Cmd(Strings.RunAllSuites, null, "run-all"),
                new ToolStripSeparator(),
                Cmd(Strings.MockMode, null, "mode-mock"),
                Cmd(Strings.LiveMode, null, "mode-live")),
            Root(Strings.MenuView,
                Cmd(Strings.Sidebar, "Ctrl+B", "toggle-sidebar"),
                Cmd(Strings.SearchList, "Ctrl+K", "search"),
                Cmd(Strings.History, "Ctrl+H", "history"),
                Cmd(Strings.HistoryAll, "Ctrl+Shift+H", "history-all"),
                new ToolStripSeparator(),
                Cmd(Strings.PipelinesView, null, "view-pipeline"),
                Cmd(Strings.ProfilesView, null, "view-profile"),
                new ToolStripSeparator(),
                Cmd(Strings.TryMode, "Ctrl+1", "tab-1"),
                Cmd(Strings.EditMode, "Ctrl+2", "tab-2"),
                Cmd(Strings.TestsMode, "Ctrl+3", "tab-3"),
                Cmd(Strings.HistoryMode, "Ctrl+4", "tab-4"),
                Cmd("JSON", "Ctrl+5", "tab-5"),
                new ToolStripSeparator(),
                Item(Strings.ZoomIn, Strings.ZoomInShortcut, () => SetZoom(_webView.ZoomFactor + 0.1)),
                Item(Strings.ZoomOut, Strings.ZoomOutShortcut, () => SetZoom(_webView.ZoomFactor - 0.1)),
                zoomReset,
                new ToolStripSeparator(),
                Cmd(Strings.Reload, "F5", "reload")),
            Root(Strings.MenuHelp,
                Cmd(Strings.Manual, "F1", "manual"),
                Cmd(Strings.McpCli, null, "mcp"),
                new ToolStripSeparator(),
                Item(UpdateText("Updates…", "更新…"), null, ShowUpdates),
                Item(Strings.About, null, ShowAbout))
        ]);
        ((ToolStripMenuItem)zoomReset.OwnerItem!).DropDownOpening += (_, _) =>
            zoomReset.Text = Strings.ZoomReset((int)Math.Round((_webView.CoreWebView2 is null ? 1.0 : _webView.ZoomFactor) * 100));
        _updateNotice.Click += (_, _) => ShowUpdates();
        menu.Items.Add(_updateNotice);
        return menu;
    }

    // The browser's own shortcuts are off, zoom included, so the ones the View menu shows are handled here.
    private void OnZoomKey(object? sender, KeyEventArgs e)
    {
        if (!e.Control || e.Alt || _webView.CoreWebView2 is null) return;
        double? zoom = e.KeyCode switch
        {
            Keys.Oemplus or Keys.Add => _webView.ZoomFactor + 0.1,
            Keys.OemMinus or Keys.Subtract => _webView.ZoomFactor - 0.1,
            Keys.D0 or Keys.NumPad0 => 1.0,
            _ => null
        };
        if (zoom is not { } value) return;
        SetZoom(value);
        e.Handled = true;
    }

    private void SetZoom(double zoom)
    {
        if (_webView.CoreWebView2 is not null)
        {
            _webView.ZoomFactor = Math.Clamp(Math.Round(zoom, 2), 0.5, 2.0);
        }
    }

    private void SendCommand(string command)
    {
        if (_webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { command }));
        _webView.Focus();
    }

    private void OpenProfilesFolder()
    {
        var current = _webApp?.Services.GetService<DecisionProfileStore>()?.RootDirectory;
        var dir = !string.IsNullOrWhiteSpace(current)
            ? current
            : Path.Combine(AppContext.BaseDirectory, "profiles");
        OpenLocalFolder(Directory.Exists(dir) ? dir : AppContext.BaseDirectory);
    }

    private void ShowAbout()
    {
        var version = _updates.Enabled ? _updates.CurrentVersion :
            Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        MessageBox.Show(this, $"Decision Studio\n{Strings.AboutVersion(version.Split('+')[0])}\n\n{AppContext.BaseDirectory}", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is not (Microsoft.Win32.SessionSwitchReason.RemoteConnect or Microsoft.Win32.SessionSwitchReason.ConsoleConnect))
        {
            return;
        }

        BeginInvoke(async () =>
        {
            if (_webView.CoreWebView2 is null)
            {
                return;
            }

            var remote = SystemInformation.TerminalServerSession ? "true" : "false";
            try
            {
                await _webView.CoreWebView2.ExecuteScriptAsync(
                    $"document.documentElement.classList.toggle('remote-session',{remote})");
            }
            catch
            {
                // The page is reloading; the document-created script sets the class again.
            }
        });
    }

    private static T? TryJsonValue<T>(JsonNode? node) where T : struct =>
        node is JsonValue v && v.TryGetValue<T>(out var value) ? value : null;

    private static string? TryJsonString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var value) ? value : null;

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonNode? request;
        try
        {
            request = JsonNode.Parse(e.WebMessageAsJson);
        }
        catch (JsonException)
        {
            return;
        }

        var id = TryJsonValue<int>(request?["id"]) ?? 0;
        var type = TryJsonString(request?["type"]);
        if (type == "windowState")
        {
            return;
        }
        try
        {
            object? result = type switch
            {
                "openFiles" => OpenFiles(TryJsonValue<bool>(request?["multiple"]) ?? false),
                "pickFolder" => PickFolder(
                    TryJsonString(request?["initial"]),
                    TryJsonValue<bool>(request?["allowNewFolder"]) ?? false,
                    TryJsonString(request?["title"])),
                "pickWorkbook" => PickWorkbook(TryJsonString(request?["initial"])),
                _ => throw new InvalidOperationException($"Unknown request: {type}")
            };
            Reply(new { id, result });
        }
        catch (Exception ex)
        {
            Reply(new { id, error = ex.Message });
        }

    }

    private void Reply(object payload) =>
        _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload));

    private List<object>? OpenFiles(bool multiple)
    {
        using var dialog = new OpenFileDialog
        {
            Title = multiple ? Strings.SelectFilesToEvaluate : Strings.OpenInputFile.TrimEnd('…'),
            Multiselect = multiple,
            Filter = Strings.FileFilter,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return null;
        }

        return DesktopFiles.Read(dialog.FileNames);
    }

    private string? PickWorkbook(string? initial)
    {
        using var dialog = new OpenFileDialog { Title = Strings.SelectWorkbook, Filter = "Excel (*.xlsx;*.xlsm)|*.xlsx;*.xlsm", RestoreDirectory = true };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
        {
            dialog.InitialDirectory = initial;
        }

        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
    }

    private string? PickFolder(string? initial, bool allowNewFolder = false, string? title = null)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = !string.IsNullOrWhiteSpace(title)
                ? title
                : (allowNewFolder ? Strings.SelectProfilesFolder : Strings.SelectFolderToEvaluate),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = allowNewFolder
        };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
        {
            dialog.InitialDirectory = initial;
        }

        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    private async Task<string> StartWebServerAsync(string? desktopAuthToken)
    {
        // Prefer the port used last time so the origin (and its localStorage) stays the same;
        // fall back to any free port when it is taken.
        var savedPort = _savedState?.Port ?? 0;
        if (savedPort is > 1024 and < 65536)
        {
            try
            {
                return await StartWebServerAsync(savedPort, desktopAuthToken);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                if (_webApp is not null)
                {
                    await _webApp.DisposeAsync();
                    _webApp = null;
                }
            }
        }

        return await StartWebServerAsync(0, desktopAuthToken);
    }

    private async Task<string> StartWebServerAsync(int port, string? desktopAuthToken)
    {
        var baseDir = AppContext.BaseDirectory;
        _webApp = DecisionWebApp.Create(WebServerArgs(), new DecisionWebAppOptions
        {
            ContentRootPath = baseDir,
            WebRootPath = Path.Combine(baseDir, "wwwroot"),
            Urls = [$"http://127.0.0.1:{port}"],
            DesktopAuthToken = desktopAuthToken
        });
        WatchActivity(_webApp.Services);
        await _webApp.StartAsync();
        var address = DecisionWebApp.GetListeningAddress(_webApp)
            ?? throw new InvalidOperationException("Listening address is unavailable.");
        return address.TrimEnd('/') + "/";
    }

    private bool IsAppUrl(string uri)
    {
        if (_baseUrl is null)
        {
            return true;
        }

        return uri.StartsWith(_baseUrl, StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
    }

    private static void OpenExternal(string? uri)
    {
        if (!ExternalUri.TryParseAllowed(uri, out var allowed))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(allowed.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore failures to launch the external browser.
        }
    }

    private static void OpenLocalFolder(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(folderPath);
        }
        catch
        {
            return;
        }

        if (!Directory.Exists(fullPath))
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(fullPath);
            Process.Start(psi);
        }
        catch
        {
            // Ignore failures to open Explorer.
        }
    }

    private void ShowFatal(string message)
    {
        MessageBox.Show(this, message, AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
        Close();
    }
}
