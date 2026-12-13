using System.Collections.ObjectModel;
using ServiceLib.Common;
using ServiceLib.Handler;
using ServiceLib.Handler.Data;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Manager;
using ServiceLib.Models;
using ServiceLib.Models.Entities;
using ServiceLib.Services;

namespace ServiceLib.ViewModels;

/// <summary>
/// One-tap auto-connect for the simple mode (parents):
/// fast path re-tests the saved top-25, otherwise full chain
/// (cores, geo and RU routing check, subscription update, built-in
/// real-delay test of all servers, built-in sort, fastest non-Russian
/// server + chosen routing preset, system proxy on, connect).
/// </summary>
public partial class SimpleModeViewModel : MyReactiveObject
{
    private const int TopN = 25;
    private const int FastMaxDelayMs = 1500;
    private const long StaleFullMs = 7L * 24 * 3600 * 1000;
    private static readonly TimeSpan FastPingBudget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FullPingBudget = TimeSpan.FromMinutes(20);

    private readonly Config _config;
    private readonly MainWindowViewModel _mainVm;
    private SpeedtestService? _speedtestService;
    private CancellationTokenSource? _cts;
    private bool _connected;

    [Reactive]
    public partial bool IsBusy { get; set; }

    [Reactive]
    public partial bool IsRunning { get; set; }

    [Reactive]
    public partial string StatusText { get; set; }

    [Reactive]
    public partial string QualityText { get; set; }

    [Reactive]
    public partial string SelectedRemark { get; set; }

    [Reactive]
    public partial string DelayText { get; set; }

    [Reactive]
    public partial string Region { get; set; }

    [Reactive]
    public partial List<NamedOption> RegionOptions { get; set; }

    [Reactive]
    public partial List<NamedOption> AvailableRoutings { get; set; }

    [Reactive]
    public partial string SimpleRouting { get; set; }

    [Reactive]
    public partial bool TunEnabled { get; set; }

    public sealed record NamedOption(string Code, string Label);

    [Reactive]
    public partial string? ErrorText { get; set; }

    public ObservableCollection<string> LogLines { get; } = [];

    public ReactiveCommand<RxVoid, RxVoid> ToggleConnectCmd { get; }
    public ReactiveCommand<RxVoid, RxVoid> ExitSimpleModeCmd { get; }

    public SimpleModeViewModel(Config config, MainWindowViewModel mainVm)
    {
        _config = config;
        _mainVm = mainVm;
        StatusText = string.Empty;
        QualityText = string.Empty;
        SelectedRemark = string.Empty;
        DelayText = string.Empty;
        Region = config.UiItem.SimpleRegion ?? SimpleModeSelector.RegionAuto;
        RegionOptions = [new NamedOption(SimpleModeSelector.RegionAuto, ResUI.SimpleRegionAuto)];
        SimpleRouting = config.UiItem.SimpleRouting ?? "auto";
        AvailableRoutings = BuildRoutingOptions();
        TunEnabled = config.TunModeItem.EnableTun;
        QualityText = FormatQuality(0, false);
        _connected = (int)AppManager.Instance.RunningCoreType != 0;
        ToggleConnectCmd = ReactiveCommand.CreateFromTask(async () =>
        {
            if (IsBusy)
            {
                Cancel();
                return;
            }
            if (IsRunning)
            {
                await DisconnectAsync();
                return;
            }
            await SmartConnectAsync();
        });
        ExitSimpleModeCmd = ReactiveCommand.CreateFromTask(DisableSimpleModeAsync);
        _ = RefreshSnapshotAsync();
    }

    public event EventHandler? SimpleModeClosed;

    public async Task DisableSimpleModeAsync()
    {
        _config.UiItem.SimpleMode = false;
        await ConfigTextHandler.SaveConfig();
        SimpleModeClosed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetRegionAsync(string region)
    {
        Region = region.ToUpperInvariant();
        _config.UiItem.SimpleRegion = Region;
        await ConfigTextHandler.SaveConfig();
        await RefreshSnapshotAsync();
    }

    private static List<NamedOption> BuildRoutingOptions() =>
    [
        new("auto", ResUI.SimpleRoutingAuto),
        new("all", ResUI.SimpleRoutingAll),
        new("blocked", ResUI.SimpleRoutingBlocked),
    ];

    public async Task SetSimpleRoutingAsync(string code)
    {
        code = (code ?? "auto").ToLowerInvariant();
        if (code != "all" && code != "blocked")
        {
            code = "auto";
        }
        SimpleRouting = code;
        _config.UiItem.SimpleRouting = code;
        await ConfigTextHandler.SaveConfig();
    }

    public void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _speedtestService?.ExitLoop();
        IsBusy = false;
        StatusText = string.Empty;
    }

    public async Task SmartConnectAsync()
    {
        if (IsBusy)
        {
            Cancel();
            return;
        }

        Cancel();
        _cts = new CancellationTokenSource();
        IsBusy = true;
        ErrorText = null;
        LogLines.Clear();
        StatusText = ResUI.SimpleStageChecking;

        try
        {
            var snapshots = await ReadSnapshotsAsync();
            UpdateRegions(snapshots);

            // 1. Fast path: re-test the saved top in AUTO mode, unless stale.
            var topRemarks = LoadTopRemarks();
            var stale = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _config.UiItem.SimpleTopTime > StaleFullMs;
            var fastResolved = Region == SimpleModeSelector.RegionAuto && topRemarks.Count > 0 && !stale
                ? ResolveTop(snapshots, topRemarks)
                : [];
            if (fastResolved.Count > 0)
            {
                PushLog(string.Format(ResUI.SimpleLogPinging, fastResolved.Count));
                var fastItems = new List<ProfileItem>();
                foreach (var s in fastResolved)
                {
                    var p = await ConfigDbQuery.GetProfileItem(s.IndexId);
                    if (p is not null)
                    {
                        fastItems.Add(p);
                    }
                }
                await TestProfilesAsync(fastItems, FastPingBudget, _cts.Token);
                var fresh = await ReadSnapshotsAsync();
                var wanted = fastResolved.Select(s => s.IndexId).ToHashSet();
                var fastBest = fresh
                    .Where(s => wanted.Contains(s.IndexId) && s.DelayMillis is >= 1 and <= FastMaxDelayMs)
                    .MinBy(s => s.DelayMillis);
                if (fastBest != null)
                {
                    await ConnectAndVerifyAsync(fastBest);
                    return;
                }
                PushLog(ResUI.SimpleLogTopFailed);
            }
            else if (topRemarks.Count == 0)
            {
                PushLog(ResUI.SimpleLogFirstRun);
            }

            // 2. Cores, geo files and RU routing rules: check (daily / once) and update when available.
            StatusText = ResUI.SimpleStageUpdating;
            await EnsureCoresUpdatedAsync(_cts.Token);
            await EnsureRuRoutingAsync(_cts.Token);

            // 3. Refresh subscriptions (proxy when connected, direct fallback on retry).
            StatusText = ResUI.SimpleStageUpdating;
            var subIds = await EnabledSubscriptionIdsAsync();
            if (subIds.Count == 0)
            {
                Fail(ResUI.SimpleErrorNoSubscriptions);
                return;
            }
            var updated = await RunSubscriptionUpdateAsync(subIds, _connected);
            if (!updated)
            {
                updated = await RunSubscriptionUpdateAsync(subIds, true);
            }
            if (!updated)
            {
                PushLog(ResUI.SimpleLogUpdateFailed);
                Fail(ResUI.SimpleErrorUpdateFailed);
                return;
            }

            // 4. Built-in real-delay test for ALL servers, then built-in sort, then save the new top.
            StatusText = ResUI.SimpleStagePinging;
            var allProfiles = await AllProfilesAsync();
            if (allProfiles.Count > 0)
            {
                PushLog(string.Format(ResUI.SimpleLogPinging, allProfiles.Count));
                await TestProfilesAsync(allProfiles, FullPingBudget, _cts.Token);
                foreach (var subId in subIds)
                {
                    await ConfigDbHandler.SortServers(subId, nameof(EServerColName.DelayVal), true);
                }
                await ProfileExManager.Instance.SaveTo();
                snapshots = await ReadSnapshotsAsync();
                SaveTop(snapshots);
                UpdateRegions(snapshots);
            }
            else
            {
                snapshots = await ReadSnapshotsAsync();
            }

            // 5. Pick the fastest server in the chosen region (RU never in AUTO),
            // then activate the chosen RU routing preset.
            var best = SimpleModeSelector.PickBest(snapshots, Region);
            if (best is null)
            {
                PushLog(ResUI.SimpleLogNoServerRegion);
                Fail(Region == SimpleModeSelector.RegionAuto
                    ? ResUI.SimpleErrorNoServers
                    : ResUI.SimpleErrorRegionUnavailable);
                return;
            }
            await ApplySimpleRoutingAsync(SimpleRouting, _cts.Token);
            await ConnectAndVerifyAsync(best);
        }
        catch (OperationCanceledException)
        {
            IsBusy = false;
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            Fail(ResUI.SimpleErrorGeneric);
            NoticeManager.Instance.Enqueue(ex.Message);
        }
    }

    public async Task DisconnectAsync()
    {
        Cancel();
        await CoreManager.Instance.CoreStop();
        _connected = false;
        IsRunning = false;
        StatusText = string.Empty;
    }

    public async Task RefreshSnapshotAsync()
    {
        var snapshots = await ReadSnapshotsAsync();
        UpdateRegions(snapshots);
        var selected = snapshots.FirstOrDefault(s => s.IndexId == _config.IndexId);
        SelectedRemark = selected?.Remarks ?? string.Empty;
        DelayText = selected is { DelayMillis: > 0 } ? string.Format(ResUI.SimpleDelayValue, selected.DelayMillis) : string.Empty;
        IsRunning = _connected;
    }

    private async Task ConnectAndVerifyAsync(SimpleServerSnapshot best)
    {
        if (await ConfigTextHandler.SetDefaultServerIndex(best.IndexId) != 0)
        {
            Fail(ResUI.OperationFailed);
            return;
        }
        SelectedRemark = best.Remarks;
        StatusText = ResUI.SimpleStageConnecting;
        PushLog(string.Format(ResUI.SimpleLogConnecting, ShortRemark(best.Remarks), best.DelayMillis));
        await _mainVm.Reload();
        await Task.Delay(2500);

        // The simple mode always works with the system proxy on, like a regular VPN.
        // Going through StatusBarViewModel keeps its labels and the tray icon in sync.
        try
        {
            _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedChange;
            await ConfigTextHandler.SaveConfig();
            await StatusBarViewModel.Instance.ChangeSystemProxyAsync(ESysProxyType.ForcedChange, true);
            PushLog(ResUI.SimpleLogProxySet);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            PushLog(ex.Message);
            Fail(ResUI.SimpleErrorProxy);
            return;
        }

        var fresh = (await ReadSnapshotsAsync()).FirstOrDefault(s => s.IndexId == best.IndexId);
        var ok = _config.IndexId == best.IndexId && fresh is { DelayMillis: > 0 };
        _connected = ok;
        IsRunning = _connected;
        var qualityWord = SimpleModeSelector.QualityFor(fresh?.DelayMillis ?? 0, _connected) switch
        {
            SimpleModeSelector.Quality.Excellent => ResUI.SimpleQualityExcellent,
            SimpleModeSelector.Quality.Good => ResUI.SimpleQualityGood,
            SimpleModeSelector.Quality.Medium => ResUI.SimpleQualityMedium,
            SimpleModeSelector.Quality.Poor => ResUI.SimpleQualityPoor,
            _ => ResUI.SimpleQualityNone,
        };
        QualityText = string.Format(ResUI.SimpleQualityPrefix, qualityWord);
        IsBusy = false;
        StatusText = string.Empty;
        ErrorText = null;
        PushLog(ok ? ResUI.SimpleLogConnected : ResUI.SimpleLogConnectedUnverified);
        if (fresh != null && fresh.DelayMillis > 0)
        {
            DelayText = string.Format(ResUI.SimpleDelayValue, fresh.DelayMillis);
        }
    }

    private string FormatQuality(int delayMillis, bool isRunning)
    {
        var word = SimpleModeSelector.QualityFor(delayMillis, isRunning) switch
        {
            SimpleModeSelector.Quality.Excellent => ResUI.SimpleQualityExcellent,
            SimpleModeSelector.Quality.Good => ResUI.SimpleQualityGood,
            SimpleModeSelector.Quality.Medium => ResUI.SimpleQualityMedium,
            SimpleModeSelector.Quality.Poor => ResUI.SimpleQualityPoor,
            _ => ResUI.SimpleQualityNone,
        };
        return string.Format(ResUI.SimpleQualityPrefix, word);
    }

    /// <summary>
    /// Makes sure the runetfreedom RU routing rules exist (imports the Russia
    /// preset on first run), so they are present right after install.
    /// </summary>
    private async Task EnsureRuRoutingAsync(CancellationToken ct)
    {
        var items = await ConfigDbQuery.RoutingItems();
        if (items.Any(r => (r.Remarks ?? string.Empty).StartsWith("RUv1", StringComparison.Ordinal)))
        {
            return;
        }
        PushLog(ResUI.SimpleLogRoutingSetup);
        ct.ThrowIfCancellationRequested();
        await ConfigDbHandler.ApplyRegionalPreset(EPresetType.Russia);
        await ConfigTextHandler.SaveConfig();
        await ConfigDbHandler.InitRouting();
    }

    /// <summary>
    /// Activates the RU routing preset chosen in the simple mode:
    /// auto = all except Russia, all, blocked-only.
    /// </summary>
    private async Task ApplySimpleRoutingAsync(string choice, CancellationToken ct)
    {
        var items = await ConfigDbQuery.RoutingItems();
        var ru = items
            .Where(r => (r.Remarks ?? string.Empty).StartsWith("RUv1", StringComparison.Ordinal))
            .ToList();
        if (ru.Count == 0)
        {
            PushLog(ResUI.SimpleLogNoRouting);
            return;
        }
        ct.ThrowIfCancellationRequested();
        RoutingItem? target = choice switch
        {
            "all" => ru.FirstOrDefault(r => r.Remarks == "RUv1-Всё") ?? ru.First(),
            "blocked" => ru.FirstOrDefault(r => (r.Remarks ?? string.Empty).Contains("Заблокир", StringComparison.Ordinal)) ?? ru.First(),
            _ => ru.FirstOrDefault(r => (r.Remarks ?? string.Empty).Contains("кроме", StringComparison.Ordinal)) ?? ru.First(),
        };
        if (await ConfigDbHandler.SetDefaultRouting(target) != 0)
        {
            PushLog(ResUI.SimpleLogNoRouting);
            return;
        }
        PushLog(string.Format(ResUI.SimpleLogRouting, target.Remarks));
    }

    private async Task<bool> RunSubscriptionUpdateAsync(List<string> subIds, bool useProxy)
    {
        var workflow = new SubscriptionWorkflowHandler(_config, (_, _) => Task.CompletedTask);
        return await workflow.RunAsync(new SubscriptionWorkflowItem
        {
            SubIds = subIds,
            UseProxy = useProxy,
            AutoTestAfterUpdateSubscription = false,
            AutoRemoveInvalidAfterTest = false,
            AutoSortAfterTest = false,
        });
    }

    /// <summary>
    /// Checks core and geo updates at most once a day and applies them.
    /// Never blocks connecting: any failure is logged and ignored.
    /// </summary>
    private async Task EnsureCoresUpdatedAsync(CancellationToken ct)
    {
        const long dayMs = 24L * 3600 * 1000;
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _config.UiItem.SimpleCoresTime < dayMs)
        {
            return;
        }
        PushLog(ResUI.SimpleLogCheckingCores);
        _config.UiItem.SimpleCoresTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await ConfigTextHandler.SaveConfig();
        try
        {
            using var downloadService = await DownloadService.CreateDownloadServiceWithCheck(_connected);
            foreach (var type in new[] { ECoreType.Xray, ECoreType.sing_box, ECoreType.mihomo })
            {
                ct.ThrowIfCancellationRequested();
                string? downloaded = null;
                var svc = new UpdateService(downloadService, _config, (ok, msg) =>
                {
                    if (ok && File.Exists(msg))
                    {
                        downloaded = msg;
                    }
                    else
                    {
                        RxSchedulers.MainThreadScheduler.Schedule(() => PushLog(msg));
                    }
                    return Task.CompletedTask;
                });
                try
                {
                    await svc.CheckUpdateCore(type, false, ct);
                }
                catch (Exception ex)
                {
                    PushLog(ex.Message);
                    continue;
                }
                if (downloaded is { } file)
                {
                    try
                    {
                        ReplaceCoreFiles(type.ToString(), file);
                        PushLog(ResUI.SimpleLogCoresUpdated);
                    }
                    catch (Exception ex)
                    {
                        PushLog(string.Format(ResUI.SimpleLogCoreUpdateFailed, ex.Message));
                    }
                }
            }
            try
            {
                var geoSvc = new UpdateService(downloadService, _config, (_, msg) =>
                {
                    RxSchedulers.MainThreadScheduler.Schedule(() => PushLog(msg));
                    return Task.CompletedTask;
                });
                await geoSvc.UpdateGeoFileAll(ct);
            }
            catch (Exception ex)
            {
                PushLog(ex.Message);
            }
        }
        catch (Exception ex)
        {
            PushLog(ex.Message);
        }
    }

    private static void ReplaceCoreFiles(string coreTypeStr, string fileName)
    {
        var toPath = Utils.GetBinPath("", coreTypeStr);
        if (fileName.Contains(".tar.gz"))
        {
            FileUtils.DecompressTarFile(fileName, toPath);
            var dir = new DirectoryInfo(toPath);
            if (dir.Exists)
            {
                foreach (var subDir in dir.GetDirectories())
                {
                    FileUtils.CopyDirectory(subDir.FullName, toPath, false, true);
                    subDir.Delete(true);
                }
            }
        }
        else if (fileName.Contains(".gz"))
        {
            FileUtils.DecompressFile(fileName, toPath, coreTypeStr);
        }
        else
        {
            FileUtils.ZipExtractToFile(fileName, toPath, "geo");
        }
        if (Utils.IsNonWindows())
        {
            var coreFile = Path.Combine(toPath, coreTypeStr.ToLowerInvariant());
            if (File.Exists(coreFile))
            {
                _ = Utils.SetLinuxChmod(coreFile);
            }
        }
        if (File.Exists(fileName))
        {
            File.Delete(fileName);
        }
    }

    private async Task TestProfilesAsync(List<ProfileItem> items, TimeSpan budget, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return;
        }
        _speedtestService = new SpeedtestService(_config, _ => Task.CompletedTask);
        using var timeoutCts = new CancellationTokenSource(budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await _speedtestService.RunLoop(ESpeedActionType.Realping, items, linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // Budget exceeded: continue with partial results.
        }
        finally
        {
            await ProfileExManager.Instance.SaveTo();
        }
    }

    private async Task<List<string>> EnabledSubscriptionIdsAsync()
    {
        var subs = await ConfigDbQuery.SubscriptionSubItems();
        return subs?
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Url))
            .Select(s => s.Id)
            .ToList() ?? [];
    }

    private async Task<List<ProfileItem>> AllProfilesAsync()
    {
        var result = new List<ProfileItem>();
        foreach (var subId in await EnabledSubscriptionIdsAsync())
        {
            var profiles = await ConfigDbQuery.ProfileItems(subId);
            if (profiles is not null)
            {
                result.AddRange(profiles);
            }
        }
        return result;
    }

    private async Task<List<SimpleServerSnapshot>> ReadSnapshotsAsync()
    {
        var exs = await ProfileExManager.Instance.GetProfileExs();
        var delays = exs.ToDictionary(e => e.IndexId, e => e.Delay);
        var result = new List<SimpleServerSnapshot>();
        foreach (var p in await AllProfilesAsync())
        {
            delays.TryGetValue(p.IndexId, out var delay);
            result.Add(new SimpleServerSnapshot(p.IndexId, p.Remarks ?? string.Empty, p.Address ?? string.Empty, delay));
        }
        return result;
    }

    private void UpdateRegions(List<SimpleServerSnapshot> snapshots)
    {
        var present = snapshots
            .Select(s => SimpleModeSelector.DetectRegion(s.Remarks, s.Host))
            .ToHashSet();
        var ordered = SimpleModeSelector.RegionOrder
            .Where(r => r == SimpleModeSelector.RegionAuto || present.Contains(r))
            .ToList();
        if (ordered.Count == 0)
        {
            ordered = [SimpleModeSelector.RegionAuto];
        }
        RegionOptions = ordered.Select(code => new NamedOption(code, RegionLabel(code))).ToList();
    }

    private static string RegionLabel(string code) => code switch
    {
        SimpleModeSelector.RegionAuto => ResUI.SimpleRegionAuto,
        SimpleModeSelector.RegionOther => ResUI.SimpleRegionOther,
        SimpleModeSelector.RegionRU => ResUI.SimpleRegionRu,
        _ => code,
    };

    public async Task SetTunEnabledAsync(bool enabled)
    {
        TunEnabled = enabled;
        _config.TunModeItem.EnableTun = enabled;
        await ConfigTextHandler.SaveConfig();
        if (_connected)
        {
            await _mainVm.Reload();
        }
    }

    private List<string> LoadTopRemarks()
    {
        var json = _config.UiItem.SimpleTopRemarks;
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveTop(List<SimpleServerSnapshot> snapshots)
    {
        var top = SimpleModeSelector.TopN(snapshots, SimpleModeSelector.RegionAuto, TopN);
        _config.UiItem.SimpleTopRemarks = System.Text.Json.JsonSerializer.Serialize(top.Select(s => s.Remarks).ToList());
        _config.UiItem.SimpleTopTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _ = ConfigTextHandler.SaveConfig();
    }

    private static List<SimpleServerSnapshot> ResolveTop(List<SimpleServerSnapshot> snapshots, List<string> remarks)
    {
        var byRemark = snapshots.GroupBy(s => s.Remarks).ToDictionary(g => g.Key, g => g.ToList());
        var result = new List<SimpleServerSnapshot>();
        foreach (var remark in remarks)
        {
            if (byRemark.TryGetValue(remark, out var candidates))
            {
                var first = candidates.FirstOrDefault(c => !SimpleModeSelector.IsRussian(c.Remarks, c.Host));
                if (first is not null && result.All(r => r.IndexId != first.IndexId))
                {
                    result.Add(first);
                }
            }
            if (result.Count >= TopN)
            {
                break;
            }
        }
        return result;
    }

    private void PushLog(string line)
    {
        LogLines.Add(line);
        while (LogLines.Count > 6)
        {
            LogLines.RemoveAt(0);
        }
        ErrorText = null;
    }

    private void Fail(string message)
    {
        IsBusy = false;
        StatusText = string.Empty;
        ErrorText = message;
    }

    private static string ShortRemark(string remark)
    {
        var clean = (remark ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return "…";
        }
        return clean.Length <= 28 ? clean : clean[..27] + "…";
    }
}
