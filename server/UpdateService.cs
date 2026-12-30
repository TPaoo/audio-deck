using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace AudioDeck;

public sealed record UpdateStatusDto(
    string CurrentVersion,
    string? AvailableVersion,
    string Status,
    int DownloadProgress,
    bool IsInstalled,
    string? Message,
    string? LastCheckedAt
);

public sealed class UpdateService : IDisposable
{
    private const string RepoUrl = "https://github.com/TPaoo/audio-deck";

    private readonly object _lock = new();
    private readonly SemaphoreSlim _opGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private UpdateManager? _manager;
    private UpdateInfo? _pendingUpdate;

    private string _currentVersion;
    private string? _availableVersion;
    private string _status = "idle";
    private int _downloadProgress;
    private bool _isInstalled;
    private string? _message;
    private string? _lastCheckedAt;

    public event Action<UpdateStatusDto>? StatusChanged;

    public UpdateService()
    {
        _currentVersion = ReadAssemblyVersion();

        try
        {
            var source = new GithubSource(RepoUrl, accessToken: null, prerelease: false);
            _manager = new UpdateManager(source);
            _isInstalled = _manager.IsInstalled;

            if (_isInstalled && _manager.CurrentVersion != null)
            {
                _currentVersion = FormatVersion(_manager.CurrentVersion.ToString());
            }

            if (!_isInstalled)
            {
                _status = "dev";
                _message = "Running unpackaged (dev/portable mode).";
            }
        }
        catch (Exception ex)
        {
            _isInstalled = false;
            _status = "dev";
            _message = $"Update manager unavailable: {ex.Message}";
        }
    }

    public string CurrentVersion
    {
        get
        {
            lock (_lock) return _currentVersion;
        }
    }

    public UpdateStatusDto GetStatus()
    {
        lock (_lock)
        {
            return new UpdateStatusDto(
                CurrentVersion: _currentVersion,
                AvailableVersion: _availableVersion,
                Status: _status,
                DownloadProgress: _downloadProgress,
                IsInstalled: _isInstalled,
                Message: _message,
                LastCheckedAt: _lastCheckedAt
            );
        }
    }

    public void StartBackgroundStartupCheck(TimeSpan? delay = null)
    {
        if (!_isInstalled) return;

        var wait = delay ?? TimeSpan.FromSeconds(5);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(wait, _cts.Token);
                await CheckForUpdatesAsync(_cts.Token);
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    public async Task<UpdateStatusDto> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        if (!_isInstalled || _manager == null)
        {
            UpdateState(status: "dev", availableVersion: null, progress: 0, message: "Running unpackaged (dev/portable mode).");
            return GetStatus();
        }

        if (!await _opGate.WaitAsync(0, ct))
        {
            return GetStatus();
        }

        try
        {
            UpdateState(status: "checking", message: "Checking GitHub Releases...");

            var info = await _manager.CheckForUpdatesAsync();
            string checkedAt = DateTimeOffset.UtcNow.ToString("O");

            if (info == null)
            {
                _pendingUpdate = null;
                UpdateState(
                    status: "up_to_date",
                    availableVersion: null,
                    progress: 0,
                    message: "Up to date.",
                    lastCheckedAt: checkedAt);
            }
            else
            {
                _pendingUpdate = info;
                string targetVer = FormatVersion(info.TargetFullRelease.Version.ToString());
                UpdateState(
                    status: "available",
                    availableVersion: targetVer,
                    progress: 0,
                    message: $"Update {targetVer} available.",
                    lastCheckedAt: checkedAt);
            }
        }
        catch (Exception ex)
        {
            UpdateState(
                status: "error",
                message: $"Update check failed: {ex.Message}",
                lastCheckedAt: DateTimeOffset.UtcNow.ToString("O"));
        }
        finally
        {
            _opGate.Release();
        }

        return GetStatus();
    }

    public (bool Started, UpdateStatusDto Status, string? Error) StartApplyUpdate()
    {
        if (!_isInstalled || _manager == null)
        {
            return (false, GetStatus(), "Auto-update is only available in installed builds.");
        }

        lock (_lock)
        {
            if (_status is "downloading" or "ready")
            {
                return (true, GetStatus(), null);
            }
            if (_pendingUpdate == null)
            {
                return (false, GetStatus(), "No update available. Check for updates first.");
            }
        }

        _ = Task.Run(async () =>
        {
            if (!await _opGate.WaitAsync(0)) return;
            try
            {
                var info = _pendingUpdate;
                if (info == null || _manager == null) return;

                string targetVer = FormatVersion(info.TargetFullRelease.Version.ToString());
                UpdateState(status: "downloading", availableVersion: targetVer, progress: 0, message: $"Downloading {targetVer}...");

                await _manager.DownloadUpdatesAsync(info, progress =>
                {
                    int clamped = Math.Clamp(progress, 0, 100);
                    UpdateState(status: "downloading", availableVersion: targetVer, progress: clamped, message: $"Downloading {targetVer} ({clamped}%)...");
                });

                UpdateState(status: "ready", availableVersion: targetVer, progress: 100, message: $"Restarting to apply {targetVer}...");
                await Task.Delay(350);

                _manager.ApplyUpdatesAndRestart(info.TargetFullRelease);
            }
            catch (Exception ex)
            {
                UpdateState(status: "error", progress: 0, message: $"Update failed: {ex.Message}");
            }
            finally
            {
                _opGate.Release();
            }
        });

        return (true, GetStatus(), null);
    }

    private void UpdateState(
        string status,
        string? availableVersion = "__keep__",
        int? progress = null,
        string? message = null,
        string? lastCheckedAt = null)
    {
        UpdateStatusDto snapshot;
        lock (_lock)
        {
            _status = status;
            if (availableVersion != "__keep__")
            {
                _availableVersion = availableVersion;
            }
            if (progress.HasValue)
            {
                _downloadProgress = progress.Value;
            }
            if (message != null)
            {
                _message = message;
            }
            if (lastCheckedAt != null)
            {
                _lastCheckedAt = lastCheckedAt;
            }
            snapshot = new UpdateStatusDto(
                _currentVersion,
                _availableVersion,
                _status,
                _downloadProgress,
                _isInstalled,
                _message,
                _lastCheckedAt);
        }

        try { StatusChanged?.Invoke(snapshot); } catch { }
    }

    private static string ReadAssemblyVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            string clean = plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
            return FormatVersion(clean);
        }

        var ver = asm.GetName().Version;
        if (ver != null)
        {
            return FormatVersion($"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}");
        }

        return "v1.0.0";
    }

    private static string FormatVersion(string raw)
    {
        string trimmed = raw.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? "v" + trimmed[1..]
            : "v" + trimmed;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _opGate.Dispose();
    }
}
