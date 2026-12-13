using Zapret2UI.Localization;
using Zapret2UI.Mvvm;
using Zapret2UI.Services.Infrastructure;

namespace Zapret2UI.ViewModels;

/// <summary>
/// Engine updates and the app's own update — both ask GitHub what the newest release is. The app
/// update installs only after the user presses «Обновить» (one click: download, verify, restart).
/// </summary>
public sealed partial class MainViewModel
{
    private bool _isUpdating;
    public bool IsUpdating
    {
        get => _isUpdating;
        private set
        {
            if (SetField(ref _isUpdating, value))
            {
                OnPropertyChanged(nameof(CanStart));
                RaiseCommandStates();
            }
        }
    }

    private double _updateProgress;
    public double UpdateProgress { get => _updateProgress; private set => SetField(ref _updateProgress, value); }

    /// <summary>True only while the engine zip is actually being fetched/installed. The progress bar
    /// binds to THIS, not to <see cref="IsUpdating"/>: a routine "is there a newer engine?" check is
    /// also an update operation, and showing a progress bar (holding its previous value, no less) for
    /// a plain network check made it look like the engine re-downloads on every launch.</summary>
    private bool _isDownloadingEngine;
    public bool IsDownloadingEngine { get => _isDownloadingEngine; private set => SetField(ref _isDownloadingEngine, value); }

    private string _updateStatus = "";
    public string UpdateStatus { get => _updateStatus; private set => SetField(ref _updateStatus, value); }

    private string _engineVersion = "—";
    public string EngineVersion { get => _engineVersion; private set => SetField(ref _engineVersion, value); }

    // ---- app self-update notification -------------------------------------

    /// <summary>This app's version, shown in the caption bar (e.g. "v0.1.0").</summary>
    public string AppVersion => "v" + UpdaterService.AppVersion;

    private bool _appUpdateAvailable;
    public bool AppUpdateAvailable { get => _appUpdateAvailable; private set => SetField(ref _appUpdateAvailable, value); }

    private string _appUpdateText = "";
    public string AppUpdateText { get => _appUpdateText; private set => SetField(ref _appUpdateText, value); }

    private string _appLatestUrl = AppSelfUpdater.ReleasesPage;

    private readonly AppSelfUpdater _selfUpdater = new();
    private AppRelease? _pendingAppRelease;
    private bool _isInstallingAppUpdate;
    private bool _appUpdateFailed;
    private CancellationTokenSource? _appUpdateLoopCts;

    /// <summary>A newer release was found (its version, e.g. "v2.1.0"). The shell asks the user.</summary>
    public event Action<string>? AppUpdateFound;

    /// <summary>The verified new exe is in place (its path, and whether the engine was running): the
    /// shell restarts into it.</summary>
    public event Action<string, bool>? AppUpdateReady;

    /// <summary>Set by the launch after an update when the engine was running before it: start it again
    /// whatever «запускать обход при старте» says.</summary>
    public bool StartEngineOnLaunch { get; set; }

    /// <summary>The caption-bar button and the update dialog: download, verify, install, restart. After a
    /// failure the same button opens the release page instead.</summary>
    public RelayCommand InstallAppUpdateCommand { get; private set; } = null!;

    private void InitAppUpdateCommands()
    {
        InstallAppUpdateCommand = new RelayCommand(_ =>
        {
            if (_appUpdateFailed || _pendingAppRelease is null) OpenUrl(_appLatestUrl);
            else _ = InstallAppUpdateAsync();
        }, _ => !_isInstallingAppUpdate);
    }

    /// <summary>Check now, then every six hours: the app sits in the tray for days at a time.</summary>
    private void StartAppUpdateChecks()
    {
        _appUpdateLoopCts?.Cancel();
        var cts = _appUpdateLoopCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await CheckAppUpdateAsync(cts.Token);
                using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
                while (await timer.WaitForNextTickAsync(cts.Token))
                    await CheckAppUpdateAsync(cts.Token);
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task CheckAppUpdateAsync(CancellationToken ct)
    {
        if (_isInstallingAppUpdate) return;
        AppRelease? latest;
        try { latest = await _selfUpdater.FetchLatestAsync(ct); }
        catch (OperationCanceledException) { throw; }
        catch { return; }
        if (latest is null || !AppUpdateCore.IsNewer(latest.Version, UpdaterService.AppVersion)) return;

        string ver = "v" + latest.Version.ToString(3);
        OnUi(() =>
        {
            if (_pendingAppRelease?.Version == latest.Version) return;   // already announced
            _pendingAppRelease = latest;
            _appUpdateFailed = false;
            if (!string.IsNullOrEmpty(latest.PageUrl)) _appLatestUrl = latest.PageUrl;
            AppUpdateText = Loc.T("Обновить до {0}", ver);
            AppUpdateAvailable = true;
            AppUpdateFound?.Invoke(ver);
        });
    }

    private async Task InstallAppUpdateAsync()
    {
        if (_pendingAppRelease is not { } release || _isInstallingAppUpdate) return;
        string? exe = Environment.ProcessPath;
        if (exe is null) { ReportAppUpdateFailed(Loc.T("не удалось определить путь программы")); return; }

        _isInstallingAppUpdate = true;
        InstallAppUpdateCommand.RaiseCanExecuteChanged();
        AppUpdateText = Loc.T("Скачивание обновления…");
        Notify?.Invoke(Loc.T("Обновление"), Loc.T("Скачиваю версию {0}…", "v" + release.Version.ToString(3)));
        var progress = new Progress<double>(f => AppUpdateText = Loc.T("Скачивание обновления… {0}%", (int)(f * 100)));
        try
        {
            // A stalled download must not hang forever (the body read has no timeout of its own).
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            string newExe = await Task.Run(() => _selfUpdater.PrepareAsync(release, exe, progress, limit.Token));
            AppUpdateText = Loc.T("Установка…");
            AppUpdateReady?.Invoke(newExe, IsRunning);
        }
        catch (Exception ex)
        {
            ReportAppUpdateFailed(ex.Message);
        }
    }

    /// <summary>Show an update failure; the caption-bar button then opens the release page.</summary>
    public void ReportAppUpdateFailed(string reason)
    {
        OnUi(() =>
        {
            _isInstallingAppUpdate = false;
            _appUpdateFailed = true;
            AppUpdateText = Loc.T("Обновление не удалось — скачать вручную");
            AppUpdateAvailable = true;
            InstallAppUpdateCommand.RaiseCanExecuteChanged();
            AppendLog(Loc.T("Обновление программы не удалось: {0}", reason));
            Notify?.Invoke(Loc.T("Обновление не удалось"), reason);
        });
    }
}
