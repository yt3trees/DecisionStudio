using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Decision.Core.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Decision.Desktop;

internal sealed partial class MainForm
{
    private sealed record UpdateSettings(string Channel, bool AutoDownload, bool ApplyOnExit);

    private readonly UpdateClient _updates = new();
    private readonly CancellationTokenSource _updateLifetime = new();
    private readonly ToolStripMenuItem _updateNotice = new() { Alignment = ToolStripItemAlignment.Right, Visible = false };
    private UpdateSettings _updateSettings = new("off", false, false);
    private UpdateManifest? _availableUpdate;
    private string? _updatePackage;
    private string _updateStatus = "";
    private int? _updatePercent;
    private bool _checkingUpdate, _closingForUpdate, _preparingExit;
    private System.Windows.Forms.Timer? _updateTimer;
    private event Action? UpdateChanged;
    private static readonly string UpdateHome = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DecisionStudio");
    private static string UpdateSettingsPath => Path.Combine(UpdateHome, "updates.json");
    private static string UpdateText(string en, string ja) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? ja : en;

    private string[] OriginalArgs => _args.Length >= 2 && _args[0] == "--update-handshake" ? _args[2..] : _args;
    private string[] WebServerArgs() => OriginalArgs.Where(a => a != "--devtools").ToArray();

    private void StartUpdateChecks()
    {
        if (!_updates.Enabled) return;
        _updateSettings = new(_updates.CurrentChannel, true, false);
        var tools = Path.Combine(UpdateHome, "Updates", "Tools");
        var failure = Path.Combine(tools, "failure.txt");
        try
        {
            if (File.Exists(UpdateSettingsPath))
            {
                var saved = JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(UpdateSettingsPath));
                _updateSettings = saved is { Channel: "stable" or "latest" or "off" } ? saved : new("off", false, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _updateSettings = new("off", false, false);
            _updateStatus = ex.Message;
        }
        try
        {
            // An updater copy is locked while it waits for this window to start.
            if (Directory.Exists(tools))
            {
                foreach (var file in Directory.EnumerateFiles(tools, "*.exe"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) &&
                        File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1))
                        File.Delete(file);
            }
            if (File.Exists(failure))
            {
                _updateStatus = File.ReadAllText(failure);
                File.Delete(failure);
                _updateNotice.Text = UpdateText("Update failed", "更新に失敗しました");
                _updateNotice.Visible = true;
                return; // Do not automatically retry the failed update on this launch.
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _updateStatus = ex.Message;
        }
        _updateTimer = new System.Windows.Forms.Timer { Interval = 6 * 60 * 60 * 1000 };
        _updateTimer.Tick += async (_, _) => await CheckForUpdates();
        _updateTimer.Start();
        _ = CheckForUpdates();
    }

    // The updater leaves profiles, pipelines and samples alone, so the new version refreshes the samples users did not edit.
    private async Task RefreshSamplesAsync()
    {
        if (!_updates.Enabled) return;
        SampleFiles.Result result;
        try { result = await Task.Run(() => SampleFiles.Refresh(AppContext.BaseDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result = new(0, [ex.Message]); }
        if (result.Errors.Count > 0)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "DecisionStudio-updater.log"),
                    $"{DateTimeOffset.Now:O} Samples not refreshed: {string.Join("; ", result.Errors)}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        // The page may have listed the old samples already. Leave it alone once the user has started something.
        if (result.Changed > 0 && !IsDisposed && !_updateLifetime.IsCancellationRequested && _webView.CoreWebView2 is { } core)
        {
            try
            {
                await core.ExecuteScriptAsync(
                    "(() => { const p = window.decisionPipelineUpdateState(); if (!state.dirty && !p.dirty && !p.running && " +
                    "!['homeAsk', 'chatInput'].some(id => document.getElementById(id)?.value)) location.reload(); })()");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException)
            {
            }
        }
    }

    private void ShowUpdates()
    {
        using var dialog = new Form
        {
            Text = UpdateText("Updates", "更新"), StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        var layout = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16)
        };
        dialog.Controls.Add(layout);
        var version = new Label
        {
            AutoSize = true, Text = _updates.Enabled ? Strings.AboutVersion(_updates.CurrentVersion)
                : UpdateText("Updates require a signed release build.", "自動更新には署名付きのリリース版が必要です。")
        };
        var channel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        channel.Items.AddRange([UpdateText("Off (manual only)", "無効（手動確認のみ）"),
            UpdateText("Stable", "Stable（安定版）"), UpdateText("Latest", "Latest（最新版）")]);
        channel.SelectedIndex = _updateSettings.Channel switch { "stable" => 1, "latest" => 2, _ => 0 };
        var download = new CheckBox { AutoSize = true, Checked = _updateSettings.AutoDownload,
            Text = UpdateText("Download automatically", "自動的にダウンロードする") };
        var apply = new CheckBox { AutoSize = true, Checked = _updateSettings.ApplyOnExit,
            Text = UpdateText("Apply on exit (no startup rollback)", "終了時に適用する（起動失敗時の自動復元なし）") };
        var status = new Label { AutoSize = true, MaximumSize = new Size(460, 0), Padding = new Padding(0, 8, 0, 8) };
        var bar = new ProgressBar { Width = 380, Visible = false };
        var check = new Button { Text = UpdateText("Check now", "今すぐ確認"), AutoSize = true };
        var notes = new Button { Text = UpdateText("Release notes", "リリースノート"), AutoSize = true };
        var restart = new Button { AutoSize = true };
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        actions.Controls.AddRange([check, notes, restart]);
        layout.Controls.AddRange([version, channel, download, apply, status, bar, actions]);

        void RefreshControls()
        {
            channel.Enabled = check.Enabled = _updates.Enabled && !_checkingUpdate;
            download.Enabled = channel.Enabled && channel.SelectedIndex != 0;
            apply.Enabled = download.Enabled && download.Checked;
            notes.Enabled = _availableUpdate != null;
            restart.Enabled = notes.Enabled && !_checkingUpdate;
            restart.Text = _updatePackage == null ? UpdateText("Download and restart", "ダウンロードして再起動")
                : UpdateText("Restart to update", "再起動して更新");
            status.Text = _updateStatus;
            bar.Visible = _updatePercent != null;
            bar.Value = _updatePercent ?? 0;
        }

        void Save(object? sender, EventArgs args)
        {
            var next = new UpdateSettings(channel.SelectedIndex switch { 1 => "stable", 2 => "latest", _ => "off" },
                download.Checked, apply.Checked);
            try
            {
                Directory.CreateDirectory(UpdateHome);
                File.WriteAllText(UpdateSettingsPath, JsonSerializer.Serialize(next));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(dialog, ex.Message, AppTitle);
                dialog.Close();
                return;
            }
            if (next.Channel != _updateSettings.Channel)
            {
                _availableUpdate = null;
                _updatePackage = null;
                _updateNotice.Visible = false;
                _updateStatus = "";
            }
            _updateSettings = next;
            RefreshControls();
        }

        channel.SelectedIndexChanged += Save;
        download.CheckedChanged += Save;
        apply.CheckedChanged += Save;
        check.Click += async (_, _) => await CheckForUpdates(manual: true);
        notes.Click += (_, _) => { if (_availableUpdate != null) OpenExternal(_availableUpdate.ReleaseNotesUrl); };
        restart.Click += async (_, _) =>
        {
            if (_updatePackage == null) await CheckForUpdates(manual: true, downloadCurrent: true);
            if (dialog.IsDisposed || !dialog.Visible || _updatePackage == null) return;
            dialog.Close();
            await FinishUpdateClose(restart: true);
        };
        RefreshControls();
        UpdateChanged += RefreshControls;
        try { dialog.ShowDialog(this); }
        finally { UpdateChanged -= RefreshControls; }
    }

    private async Task CheckForUpdates(bool manual = false, bool downloadCurrent = false)
    {
        if (!_updates.Enabled || _checkingUpdate || _preparingExit) return;
        var channel = _updateSettings.Channel;
        if (channel == "off" && !manual) return;
        _checkingUpdate = true;
        _updateStatus = UpdateText("Checking for updates…", "更新を確認しています…");
        UpdateChanged?.Invoke();
        try
        {
            var ct = _updateLifetime.Token;
            var next = downloadCurrent ? _availableUpdate :
                await _updates.CheckAsync(channel == "off" ? _updates.CurrentChannel : channel, ct);
            if (next != _availableUpdate) _updatePackage = null;
            _availableUpdate = next;
            if (next == null)
            {
                _updateStatus = UpdateText("No update available.", "更新はありません。");
                return;
            }
            if (_updatePackage == null && (downloadCurrent || (channel != "off" && _updateSettings.AutoDownload)))
            {
                var label = UpdateText("Downloading ", "ダウンロード中　") + next.Version;
                _updateStatus = label;
                UpdateChanged?.Invoke();
                var downloading = true;
                var progress = new Progress<(long Received, long? Total)>(p =>
                {
                    if (!downloading) return; // A queued report can arrive after the download ended.
                    const double MB = 1024 * 1024;
                    _updatePercent = p.Total > 0 ? (int)Math.Min(100, p.Received * 100 / p.Total.Value) : null;
                    _updateStatus = label + (p.Total > 0
                        ? $"\n{_updatePercent}% ({p.Received / MB:0} / {p.Total.Value / MB:0} MB)"
                        : $"\n{p.Received / MB:0} MB");
                    UpdateChanged?.Invoke();
                });
                try { _updatePackage = await _updates.DownloadAsync(next, ct, progress); }
                finally
                {
                    downloading = false;
                    _updatePercent = null;
                }
            }
            _updateStatus = (_updatePackage == null ? UpdateText("Available: ", "更新あり　")
                : UpdateText("Ready to install: ", "更新の準備完了　")) + next.Version;
        }
        catch (Exception ex) { _updateStatus = UpdateText("Update failed: ", "更新失敗　") + ex.Message; }
        finally
        {
            _checkingUpdate = false;
            if (!_updateLifetime.IsCancellationRequested)
            {
                _updateNotice.Text = _updatePackage == null ? UpdateText("Update available", "更新あり")
                    : UpdateText("Update ready", "更新の準備完了");
                _updateNotice.Visible = _availableUpdate != null;
                UpdateChanged?.Invoke();
            }
        }
    }

    private bool ShouldDeferClose(FormClosingEventArgs e)
    {
        if (_closingForUpdate || e.CloseReason != CloseReason.UserClosing) return false;
        if (!_preparingExit && (_updatePackage == null || _updateSettings.Channel == "off" ||
            !_updateSettings.AutoDownload || !_updateSettings.ApplyOnExit)) return false;
        e.Cancel = true;
        if (!_preparingExit) _ = FinishUpdateClose(restart: false);
        return true;
    }

    private async Task FinishUpdateClose(bool restart)
    {
        if (_preparingExit || _updatePackage == null || _availableUpdate == null) return;
        _preparingExit = true;
        try
        {
            if (_webView.CoreWebView2 is not { } core || IsDisposed)
            {
                return;
            }

            var safe = await core.ExecuteScriptAsync(
                "(() => { const p = window.decisionPipelineUpdateState(); return !state.dirty && !p.dirty && !p.running; })()");
            if (safe != "true" || _webApp?.Services.GetService<PipelineExecutionService>()?.HasActiveRuns != false)
            {
                MessageBox.Show(this, UpdateText("Save your edits and wait for any pipeline to finish before updating.",
                    "更新前に編集内容を保存し、パイプラインの終了を待ってください。"), AppTitle);
                return;
            }
            var tools = Path.Combine(UpdateHome, "Updates", "Tools");
            Directory.CreateDirectory(tools);
            var exe = Path.Combine(tools, Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Decision.Updater.exe"), exe);
            File.SetLastWriteTimeUtc(exe, DateTime.UtcNow);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "--package", _updatePackage, "--sha256", _availableUpdate.Sha256,
                "--install-dir", AppContext.BaseDirectory, "--parent-pid", Environment.ProcessId.ToString() })
                start.ArgumentList.Add(arg);
            if (restart)
            {
                start.ArgumentList.Add("--restart");
                start.ArgumentList.Add("--");
                foreach (var arg in OriginalArgs) start.ArgumentList.Add(arg);
            }
            using var updater = Process.Start(start) ?? throw new IOException("Could not start updater.");
            _closingForUpdate = true;
            Close();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, AppTitle); }
        finally { _preparingExit = false; }
    }
}
