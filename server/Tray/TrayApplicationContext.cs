using System.Drawing;
using System.Windows.Forms;
using AudioDeck.Audio;
using Microsoft.Win32;

namespace AudioDeck.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string StartupRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "AudioDeck";

    private readonly AudioEngine _engine;
    private readonly UpdateService _updateService;
    private readonly Action _requestShutdown;
    private readonly string? _icoSavePath;
    private Icon _trayIcon;
    private readonly NotifyIcon _notifyIcon;
    private readonly FlyoutForm _flyout;
    private readonly ContextMenuStrip _menu;
    private readonly System.Windows.Forms.Timer _iconPollTimer;

    private readonly ToolStripMenuItem _itemOpen;
    private readonly ToolStripMenuItem _itemOutputMenu;
    private readonly ToolStripMenuItem _itemInputMenu;
    private readonly ToolStripMenuItem _itemPresetsMenu;
    private readonly ToolStripMenuItem _itemSync;
    private readonly ToolStripMenuItem _itemMuteOut;
    private readonly ToolStripMenuItem _itemMuteMic;
    private readonly ToolStripMenuItem _itemStartup;
    private readonly ToolStripMenuItem _itemUpdate;
    private readonly ToolStripMenuItem _itemVersion;
    private readonly ToolStripMenuItem _itemExit;

    private bool _lastMuted;
    private bool _lastLightTheme;
    private bool _exiting;

    public TrayApplicationContext(
        string url,
        string? icoSavePath,
        AudioEngine engine,
        UpdateService updateService,
        bool showOnStart,
        Action requestShutdown)
    {
        _engine = engine;
        _updateService = updateService;
        _requestShutdown = requestShutdown;
        _icoSavePath = icoSavePath;

        _lastLightTheme = TrayIconFactory.IsLightTaskbar();
        _lastMuted = ReadInitialMasterMuted();
        _trayIcon = TrayIconFactory.CreateAdaptiveTrayIcon(_lastMuted, _icoSavePath);
        _flyout = new FlyoutForm(url, _trayIcon);

        _menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        _itemOpen = new ToolStripMenuItem("Open Deck", null, (_, _) => ShowFlyout())
        {
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };

        _itemOutputMenu = new ToolStripMenuItem("Output");
        _itemInputMenu = new ToolStripMenuItem("Input");
        _itemPresetsMenu = new ToolStripMenuItem("Presets") { Visible = false };

        _itemSync = new ToolStripMenuItem("Sync All Apps", null, async (_, _) =>
        {
            try { await _engine.SyncAllAppsAsync(); } catch { }
        });
        _itemMuteOut = new ToolStripMenuItem("Mute Out", null, async (_, _) =>
        {
            try
            {
                var st = await _engine.GetFullStateAsync();
                await _engine.SetMasterAsync(new MasterRequest(null, !st.Master.Muted, null));
                RefreshTrayIconIfNeeded(force: true);
            }
            catch { }
        });
        _itemMuteMic = new ToolStripMenuItem("Mute Mic", null, async (_, _) =>
        {
            try
            {
                var st = await _engine.GetFullStateAsync();
                await _engine.SetMicAsync(new MicRequest(null, !st.Mic.Muted, null));
            }
            catch { }
        });
        _itemStartup = new ToolStripMenuItem("Run at Startup", null, (_, _) => ToggleStartup());
        _itemUpdate = new ToolStripMenuItem("Check for Updates", null, async (_, _) => await HandleUpdateMenuClickAsync());
        _itemVersion = new ToolStripMenuItem($"AUDIO-DECK {_updateService.CurrentVersion}")
        {
            Enabled = false
        };
        _itemExit = new ToolStripMenuItem("Exit", null, (_, _) => RequestExit());

        _menu.Items.AddRange(new ToolStripItem[]
        {
            _itemOpen,
            new ToolStripSeparator(),
            _itemOutputMenu,
            _itemInputMenu,
            _itemPresetsMenu,
            new ToolStripSeparator(),
            _itemSync,
            _itemMuteOut,
            _itemMuteMic,
            new ToolStripSeparator(),
            _itemStartup,
            _itemUpdate,
            _itemVersion,
            new ToolStripSeparator(),
            _itemExit
        });

        _menu.Opening += (_, _) => PopulateDynamicMenu();

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = _lastMuted ? "AUDIO-DECK (MUTED)" : "AUDIO-DECK",
            Visible = true,
            ContextMenuStrip = _menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _flyout.ToggleFlyout();
            }
        };

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // Lightweight poll (1.2s) to sync tray icon mute dot & taskbar theme changes automatically
        _iconPollTimer = new System.Windows.Forms.Timer { Interval = 1200 };
        _iconPollTimer.Tick += (_, _) => RefreshTrayIconIfNeeded(force: false);
        _iconPollTimer.Start();

        _flyout.Prewarm();

        if (showOnStart)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 120 };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                timer.Dispose();
                if (!_exiting) _flyout.ShowFlyout();
            };
            timer.Start();
        }
    }

    public bool IsPinned => _flyout.IsPinned;
    public bool IsFlyoutVisible => _flyout.Visible;

    public void InvokeOnUi(Action action)
    {
        if (_exiting) return;
        if (_flyout.IsHandleCreated)
        {
            try { _flyout.BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }

    public void ShowFlyout() => InvokeOnUi(() => _flyout.ShowFlyout());
    public void HideFlyout() => InvokeOnUi(() => _flyout.HideFlyout());
    public void ToggleFlyout() => InvokeOnUi(() => _flyout.ToggleFlyout());
    public void SetPinned(bool pinned) => InvokeOnUi(() => _flyout.SetPinned(pinned));
    public void SetDesiredHeight(int height) => InvokeOnUi(() => _flyout.SetDesiredHeight(height));

    public void RequestExit()
    {
        if (_exiting) return;
        _exiting = true;

        void DoExit()
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            try { _iconPollTimer.Stop(); _iconPollTimer.Dispose(); } catch { }
            try { _notifyIcon.Visible = false; } catch { }
            try { _flyout.Hide(); _flyout.Dispose(); } catch { }
            try { _notifyIcon.Dispose(); } catch { }
            try { _menu.Dispose(); } catch { }
            try { _trayIcon.Dispose(); } catch { }
            _requestShutdown();
            ExitThread();
        }

        if (_flyout.IsHandleCreated && _flyout.InvokeRequired)
        {
            try { _flyout.BeginInvoke(DoExit); } catch { DoExit(); }
        }
        else
        {
            DoExit();
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
        {
            InvokeOnUi(() => RefreshTrayIconIfNeeded(force: true));
        }
    }

    private bool ReadInitialMasterMuted()
    {
        try
        {
            return _engine.GetMeterTickAsync().GetAwaiter().GetResult().MasterMuted;
        }
        catch
        {
            return false;
        }
    }

    private async void RefreshTrayIconIfNeeded(bool force)
    {
        if (_exiting) return;
        bool lightTheme = TrayIconFactory.IsLightTaskbar();
        bool muted = _lastMuted;
        try
        {
            var tick = await _engine.GetMeterTickAsync();
            muted = tick.MasterMuted;
        }
        catch { }

        if (_exiting) return;
        if (!force && lightTheme == _lastLightTheme && muted == _lastMuted) return;

        _lastLightTheme = lightTheme;
        _lastMuted = muted;

        InvokeOnUi(() =>
        {
            if (_exiting) return;
            var oldIcon = _trayIcon;
            _trayIcon = TrayIconFactory.CreateAdaptiveTrayIcon(_lastMuted);
            _notifyIcon.Icon = _trayIcon;
            _notifyIcon.Text = _lastMuted ? "AUDIO-DECK (MUTED)" : "AUDIO-DECK";
            _flyout.Icon = _trayIcon;
            try { oldIcon.Dispose(); } catch { }
        });
    }

    private async Task HandleUpdateMenuClickAsync()
    {
        var current = _updateService.GetStatus();
        if (current.Status == "available" && !string.IsNullOrEmpty(current.AvailableVersion))
        {
            _updateService.StartApplyUpdate();
            return;
        }

        if (current.Status is "checking" or "downloading" or "ready")
        {
            return;
        }

        var result = await _updateService.CheckForUpdatesAsync();
        if (result.Status == "available" && !string.IsNullOrEmpty(result.AvailableVersion))
        {
            ShowFlyout();
        }
    }

    private void RefreshUpdateMenuItems()
    {
        var upd = _updateService.GetStatus();
        _itemVersion.Text = $"AUDIO-DECK {upd.CurrentVersion}";

        switch (upd.Status)
        {
            case "available" when !string.IsNullOrEmpty(upd.AvailableVersion):
                _itemUpdate.Text = $"Update to {upd.AvailableVersion}";
                _itemUpdate.Enabled = true;
                break;
            case "checking":
                _itemUpdate.Text = "Checking for Updates...";
                _itemUpdate.Enabled = false;
                break;
            case "downloading":
                _itemUpdate.Text = $"Downloading ({upd.DownloadProgress}%)...";
                _itemUpdate.Enabled = false;
                break;
            case "ready":
                _itemUpdate.Text = "Restarting to Update...";
                _itemUpdate.Enabled = false;
                break;
            default:
                _itemUpdate.Text = "Check for Updates";
                _itemUpdate.Enabled = true;
                break;
        }
    }

    private void PopulateDynamicMenu()
    {
        _itemStartup.Checked = IsStartupEnabled();
        RefreshUpdateMenuItems();

        FullStateDto? state = null;
        try
        {
            state = _engine.GetFullStateAsync().GetAwaiter().GetResult();
        }
        catch { }

        if (state == null) return;

        _itemMuteOut.Checked = state.Master.Muted;
        _itemMuteMic.Checked = state.Mic.Muted;

        // 1. Dynamic Output submenu
        _itemOutputMenu.DropDownItems.Clear();
        if (state.Outputs.Count == 0)
        {
            _itemOutputMenu.DropDownItems.Add(new ToolStripMenuItem("(None)") { Enabled = false });
        }
        else
        {
            foreach (var dev in state.Outputs)
            {
                string devId = dev.Id;
                var item = new ToolStripMenuItem(EscapeMenuText(dev.Name))
                {
                    Checked = dev.IsDefaultConsole
                };
                item.Click += async (_, _) =>
                {
                    try { await _engine.SwitchDeviceAsync(new SwitchRequest("output", devId, null)); } catch { }
                };
                _itemOutputMenu.DropDownItems.Add(item);
            }
        }

        // 2. Dynamic Input submenu
        _itemInputMenu.DropDownItems.Clear();
        if (state.Inputs.Count == 0)
        {
            _itemInputMenu.DropDownItems.Add(new ToolStripMenuItem("(None)") { Enabled = false });
        }
        else
        {
            foreach (var dev in state.Inputs)
            {
                string devId = dev.Id;
                var item = new ToolStripMenuItem(EscapeMenuText(dev.Name))
                {
                    Checked = dev.IsDefaultConsole
                };
                item.Click += async (_, _) =>
                {
                    try { await _engine.SwitchDeviceAsync(new SwitchRequest("input", devId, null)); } catch { }
                };
                _itemInputMenu.DropDownItems.Add(item);
            }
        }

        // 3. Dynamic Presets submenu (shown when saved presets exist)
        _itemPresetsMenu.DropDownItems.Clear();
        if (state.Presets.Count > 0)
        {
            _itemPresetsMenu.Visible = true;
            foreach (var preset in state.Presets)
            {
                string presetId = preset.Id;
                bool matched =
                    (string.IsNullOrEmpty(preset.OutputId) || preset.OutputId == state.Master.DeviceId) &&
                    (string.IsNullOrEmpty(preset.InputId) || preset.InputId == state.Mic.DeviceId);
                var item = new ToolStripMenuItem(EscapeMenuText(preset.Name))
                {
                    Checked = matched
                };
                item.Click += async (_, _) =>
                {
                    try { await _engine.ApplyPresetAsync(presetId); } catch { }
                };
                _itemPresetsMenu.DropDownItems.Add(item);
            }
        }
        else
        {
            _itemPresetsMenu.Visible = false;
        }
    }

    private static string EscapeMenuText(string text) => text.Replace("&", "&&");

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegPath, false);
            var val = key?.GetValue(StartupValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegPath, true)
                ?? Registry.CurrentUser.CreateSubKey(StartupRegPath);
            if (key == null) return;

            if (IsStartupEnabled())
            {
                key.DeleteValue(StartupValueName, false);
            }
            else
            {
                string exePath = Environment.ProcessPath
                    ?? Path.Combine(AppContext.BaseDirectory, "AudioDeck.exe");
                key.SetValue(StartupValueName, $"\"{exePath}\" --tray-only");
            }
        }
        catch { }
    }
}
