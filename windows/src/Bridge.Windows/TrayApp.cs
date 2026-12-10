using System.Drawing;
using Bridge.Core.Devices;
using Bridge.Core.Identity;
using Bridge.Core.Protocol;
using Bridge.Net;
using Microsoft.Extensions.Logging;

namespace Bridge.Windows;

/// <summary>
/// The tray application: owns the server, the clipboard watcher and the tray icon, and turns protocol
/// events into Windows behaviour (clipboard writes, notifications, opening links and folders).
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Control _ui = new();
    private readonly NotifyIcon _tray = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Icon _iconIdle = Shell.CreateIcon(connected: false);
    private readonly Icon _iconConnected = Shell.CreateIcon(connected: true);
    private readonly string[] _startupArgs;
    private readonly BlePresence _ble = new();

    private DeviceIdentity? _identity;
    private BridgeServer? _server;
    private ClipboardWatcher? _clipboard;
    private PairingForm? _pairingForm;
    private Action? _balloonAction;

    public TrayApp(string[] args)
    {
        _startupArgs = args;
        _ui.CreateControl(); // gives us a handle to marshal onto the UI thread

        _tray.Icon = _iconIdle;
        _tray.Text = "Bridge: starting";
        _tray.ContextMenuStrip = _menu;
        _tray.Visible = true;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowPairingOrMenu();
        };
        _tray.BalloonTipClicked += (_, _) => _balloonAction?.Invoke();
        _menu.Opening += (_, _) => BuildMenu();

        _ = StartAsync();
    }

    // ------------------------------------------------------------------ startup

    private async Task StartAsync()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDirectory);
            _identity = new IdentityStore(AppSettings.DataDirectory).LoadOrCreate(Environment.MachineName);
            var devices = new PairedDeviceStore(AppSettings.DataDirectory);

            _server = new BridgeServer(new BridgeServerOptions
            {
                DataDirectory = AppSettings.DataDirectory,
                SaveDirectory = _settings.EffectiveSaveDirectory,
                AutoAcceptFiles = _settings.AutoAcceptFiles,
            }, _identity, devices);

            WireServerEvents(_server);
            await _server.StartAsync(logging => logging.AddProvider(new AppLogProvider()));

            _clipboard = new ClipboardWatcher();
            _clipboard.Changed += OnLocalClipboardChanged;

            _ble.StateChanged += () => OnUi(UpdateTrayState);
            _ = _ble.StartAsync(_identity.DeviceId);

            _ = InstancePipe.ListenAsync(args => _ui.BeginInvoke(() => HandleArgs(args)), _stop.Token);
            UpdateTrayState();
            AppLog.Info($"Started on port {_server.Port}, {devices.All.Count} paired device(s)");

            if (devices.All.Count == 0 && !_startupArgs.Contains("--background"))
                ShowPairing();
            HandleArgs(_startupArgs);
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup failed", ex);
            var hint = ex is IOException && ex.Message.Contains("address", StringComparison.OrdinalIgnoreCase)
                ? $"\n\nPort {BridgeServerOptions.DefaultPort} is in use. Is bridge-host or another copy of Bridge running?"
                : "";
            MessageBox.Show($"Bridge could not start.\n\n{ex.Message}{hint}", "Bridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitThread();
        }
    }

    private void WireServerEvents(BridgeServer server)
    {
        server.ConfirmPairing = approval => OnUiAsync(() =>
        {
            var answer = MessageBox.Show(
                $"Pair with \"{approval.Name}\"?\n\nCheck that your {PlatformName(approval.Platform)} shows this code:\n\n        {approval.ConfirmationCode}",
                "Bridge pairing", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2,
                MessageBoxOptions.DefaultDesktopOnly);
            return answer == DialogResult.Yes;
        });

        server.AcceptFileOffer = (device, offer) =>
        {
            if (_settings.AutoAcceptFiles) return Task.FromResult(true);
            var names = string.Join("\n", offer.Files.Take(10).Select(f => $"  {f.Name} ({FormatBytes(f.Size)})"));
            if (offer.Files.Count > 10) names += $"\n  and {offer.Files.Count - 10} more";
            return OnUiAsync(() => MessageBox.Show(
                $"{device.Name} wants to send {offer.Files.Count} file(s), {FormatBytes(offer.Files.Sum(f => f.Size))}:\n\n{names}\n\nSave to {_settings.EffectiveSaveDirectory}?",
                "Bridge", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1,
                MessageBoxOptions.DefaultDesktopOnly) == DialogResult.Yes);
        };

        server.Paired += d => OnUi(() => Notify("Paired", $"{d.Name} is now paired with this PC."));
        server.DeviceConnected += _ => OnUi(UpdateTrayState);
        server.DeviceDisconnected += _ => OnUi(UpdateTrayState);
        server.ClipboardReceived += clip => OnUi(() => ApplyRemoteClipboard(clip));
        server.UrlReceived += (device, body) => OnUi(() => OpenRemoteUrl(device, body));
        server.FileReceived += f => OnUi(() =>
            Notify($"File from {f.Device.Name}", Path.GetFileName(f.SavedPath), () => Shell.RevealFile(f.SavedPath)));
        server.OutboundTransferFinished += (device, done) => OnUi(() =>
        {
            int ok = done.Results.Count(r => r.Ok);
            Notify("Sent", ok == done.Results.Count
                ? $"{ok} file(s) sent to {device.Name}."
                : $"{ok} of {done.Results.Count} file(s) reached {device.Name}.");
        });
    }

    // ------------------------------------------------------------------ clipboard

    private async void OnLocalClipboardChanged(LocalClip clip)
    {
        if (_server is null || !_settings.SyncClipboardToPhone || _server.Devices.All.Count == 0) return;
        try
        {
            if (clip.Text is not null) await _server.SendClipTextAsync(clip.Text);
            else if (clip.Png is not null) await _server.SendClipImageAsync(clip.Png, "image/png");

            // Phones that are not connected right now get a Bluetooth ping, which wakes Bridge on the iPhone
            // so it can fetch the item in the background.
            var online = _server.Connections.Select(c => c.DeviceId).ToHashSet();
            if (_server.Devices.All.Any(d => !online.Contains(d.DeviceId)))
                await _ble.PingAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            AppLog.Error("Could not send clipboard", ex);
        }
    }

    private void ApplyRemoteClipboard(ClipReceived clip)
    {
        if (!_settings.SyncClipboardFromPhone || _clipboard is null) return;
        if (clip.Clip.Kind == ClipKind.Image && clip.ImageBytes is { } bytes)
        {
            var png = ImageConvert.ToPng(bytes);
            if (png is null)
            {
                AppLog.Error($"Unsupported image type from phone: {clip.Clip.Mime}");
                Notify("Bridge", $"Could not paste the image from {clip.Device.Name} (format {clip.Clip.Mime}).");
                return;
            }
            _clipboard.Apply(new LocalClip(null, png));
        }
        else if (clip.Clip.Text is { } text)
        {
            _clipboard.Apply(new LocalClip(text, null));
        }

        if (_settings.ShowClipboardNotifications)
            Notify("Clipboard", $"Copied from {clip.Device.Name}");
    }

    private void OpenRemoteUrl(PairedDevice device, UrlOpenBody body)
    {
        if (_settings.OpenLinksAutomatically)
        {
            Shell.OpenUrl(body.Url);
            Notify($"Link from {device.Name}", body.Title ?? body.Url);
        }
        else
        {
            Notify($"Link from {device.Name}", $"{body.Title ?? body.Url}\nClick to open.", () => Shell.OpenUrl(body.Url));
        }
    }

    // ------------------------------------------------------------------ files and arguments

    private void HandleArgs(string[] args)
    {
        if (args.Length == 0 || args[0] != "--send") return;
        var paths = args.Skip(1).ToList();
        if (paths.Count == 0)
        {
            PickAndSendFiles();
            return;
        }
        _ = SendFilesAsync(paths);
    }

    private void PickAndSendFiles()
    {
        using var dialog = new OpenFileDialog { Multiselect = true, Title = "Send files to your iPhone or iPad" };
        if (dialog.ShowDialog() == DialogResult.OK)
            _ = SendFilesAsync(dialog.FileNames);
    }

    private async Task SendFilesAsync(IReadOnlyList<string> paths)
    {
        if (_server is null) return;
        var files = paths.Where(File.Exists).ToList();
        if (files.Count < paths.Count)
            Notify("Bridge", "Folders can't be sent yet, only files.");
        if (files.Count == 0) return;

        var target = _server.Connections.FirstOrDefault();
        if (target is null)
        {
            Notify("No device connected", "Open Bridge on your iPhone or iPad, then try again.");
            return;
        }
        try
        {
            await _server.SendFilesAsync(target.DeviceId, files);
            Notify("Sending", $"Offered {files.Count} file(s) to {target.Device.Name}.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            AppLog.Error("Send files failed", ex);
            Notify("Bridge", $"Could not send: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ tray UI

    private void ShowPairingOrMenu()
    {
        if (_server is not null && _server.Devices.All.Count == 0) ShowPairing();
        else _menu.Show(Cursor.Position);
    }

    private void ShowPairing()
    {
        if (_server is null) return;
        if (_pairingForm is { IsDisposed: false })
        {
            _pairingForm.Activate();
            return;
        }
        _pairingForm = new PairingForm(_server);
        _pairingForm.FormClosed += (_, _) => _pairingForm = null;
        _pairingForm.Show();
        _pairingForm.Activate();
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        var connected = _server?.Connections.Select(c => c.DeviceId).ToHashSet() ?? [];
        var devices = _server?.Devices.All ?? [];

        _menu.Items.Add(new ToolStripMenuItem(StatusText()) { Enabled = false });
        _menu.Items.Add(BluetoothText(), null, (_, _) => MessageBox.Show(
            _ble.Problem ?? $"Bluetooth wake-up is on. {_ble.SubscriberCount} iPhone(s) are listening.\n\n" +
                "When you copy something here, iPhones that aren't connected get a Bluetooth ping so Bridge can fetch it in the background.",
            "Bridge: Bluetooth", MessageBoxButtons.OK, _ble.Problem is null ? MessageBoxIcon.Information : MessageBoxIcon.Warning));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Pair a new device…", null, (_, _) => ShowPairing());
        _menu.Items.Add(new ToolStripMenuItem("Send files…", null, (_, _) => PickAndSendFiles()) { Enabled = connected.Count > 0 });

        var devicesMenu = new ToolStripMenuItem("Devices") { Enabled = devices.Count > 0 };
        foreach (var device in devices)
        {
            var item = new ToolStripMenuItem($"{device.Name}  ({(connected.Contains(device.DeviceId) ? "connected" : "offline")})");
            item.DropDownItems.Add("Unpair", null, async (_, _) =>
            {
                if (MessageBox.Show($"Unpair {device.Name}? It will need a new QR scan to connect again.", "Bridge",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes && _server is not null)
                {
                    await _server.UnpairAsync(device.DeviceId);
                    UpdateTrayState();
                }
            });
            devicesMenu.DropDownItems.Add(item);
        }
        _menu.Items.Add(devicesMenu);
        _menu.Items.Add("Open received files", null, (_, _) => Shell.OpenFolder(_settings.EffectiveSaveDirectory));
        _menu.Items.Add(new ToolStripSeparator());

        var settings = new ToolStripMenuItem("Settings");
        settings.DropDownItems.Add(Toggle("Send this PC's clipboard to my devices", _settings.SyncClipboardToPhone, v => _settings.SyncClipboardToPhone = v));
        settings.DropDownItems.Add(Toggle("Paste what my devices copy", _settings.SyncClipboardFromPhone, v => _settings.SyncClipboardFromPhone = v));
        settings.DropDownItems.Add(Toggle("Open links from my devices automatically", _settings.OpenLinksAutomatically, v => _settings.OpenLinksAutomatically = v));
        settings.DropDownItems.Add(Toggle("Accept files without asking", _settings.AutoAcceptFiles, v => _settings.AutoAcceptFiles = v));
        settings.DropDownItems.Add(Toggle("Notify when the clipboard syncs", _settings.ShowClipboardNotifications, v => _settings.ShowClipboardNotifications = v));
        settings.DropDownItems.Add(new ToolStripSeparator());
        settings.DropDownItems.Add(ShellToggle("Start with Windows", () => Shell.StartsWithWindows, v => Shell.StartsWithWindows = v));
        settings.DropDownItems.Add(ShellToggle("Add \"Bridge\" to the Send to menu", () => Shell.InSendToMenu, v => Shell.InSendToMenu = v));
        settings.DropDownItems.Add(new ToolStripSeparator());
        settings.DropDownItems.Add("Change received files folder…", null, (_, _) => ChooseSaveFolder());
        settings.DropDownItems.Add("Open log folder", null, (_, _) => Shell.OpenFolder(AppLog.Folder));
        _menu.Items.Add(settings);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Quit Bridge", null, (_, _) => ExitThread());
    }

    private ToolStripMenuItem Toggle(string text, bool value, Action<bool> set)
    {
        var item = new ToolStripMenuItem(text) { Checked = value, CheckOnClick = true };
        item.CheckedChanged += (_, _) =>
        {
            set(item.Checked);
            _settings.Save();
        };
        return item;
    }

    private static ToolStripMenuItem ShellToggle(string text, Func<bool> get, Action<bool> set)
    {
        bool current;
        try
        {
            current = get();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            current = false;
        }
        var item = new ToolStripMenuItem(text) { Checked = current, CheckOnClick = true };
        item.CheckedChanged += (_, _) =>
        {
            try
            {
                set(item.Checked);
            }
            catch (Exception ex)
            {
                AppLog.Error($"Could not change '{text}'", ex);
                MessageBox.Show($"Could not change this setting.\n\n{ex.Message}", "Bridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        return item;
    }

    private void ChooseSaveFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Where should Bridge save files from your devices?",
            UseDescriptionForTitle = true,
            SelectedPath = _settings.EffectiveSaveDirectory,
        };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        _settings.SaveDirectory = dialog.SelectedPath;
        _settings.Save();
        MessageBox.Show("Files will be saved there after Bridge restarts.", "Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private string StatusText()
    {
        if (_server is null) return "Bridge is starting…";
        int paired = _server.Devices.All.Count, online = _server.Connections.Count;
        if (paired == 0) return "No devices paired";
        return online == 0 ? $"{paired} paired, none connected" : $"{online} of {paired} device(s) connected";
    }

    private string BluetoothText()
    {
        if (_ble.Problem is not null) return "Bluetooth wake-up: off (click for why)";
        int listening = _ble.SubscriberCount;
        return listening == 0 ? "Bluetooth wake-up: waiting for iPhone" : $"Bluetooth wake-up: {listening} iPhone(s) listening";
    }

    private void UpdateTrayState()
    {
        bool connected = _server?.Connections.Count > 0;
        _tray.Icon = connected ? _iconConnected : _iconIdle;
        var text = $"Bridge: {StatusText()}";
        _tray.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon limit
    }

    private void Notify(string title, string text, Action? onClick = null)
    {
        _balloonAction = onClick;
        _tray.ShowBalloonTip(5000, title, text, ToolTipIcon.None);
    }

    // ------------------------------------------------------------------ threading helpers

    private void OnUi(Action action)
    {
        if (_ui.IsDisposed) return;
        if (_ui.InvokeRequired) _ui.BeginInvoke(action);
        else action();
    }

    private Task<T> OnUiAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnUi(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private static string PlatformName(DevicePlatform platform) => platform switch
    {
        DevicePlatform.Ios => "iPhone",
        DevicePlatform.Ipados => "iPad",
        _ => "device",
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    // ------------------------------------------------------------------ shutdown

    protected override void ExitThreadCore()
    {
        _stop.Cancel();
        _tray.Visible = false;
        _pairingForm?.Close();
        _clipboard?.Dispose();
        _ble.Dispose();
        if (_server is not null)
        {
            // Close connections cleanly so phones see the PC go away instead of timing out.
            Task.Run(() => _server.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
        }
        _identity?.Dispose();
        AppLog.Info("Stopped");
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _menu.Dispose();
            _iconIdle.Dispose();
            _iconConnected.Dispose();
            _ui.Dispose();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
