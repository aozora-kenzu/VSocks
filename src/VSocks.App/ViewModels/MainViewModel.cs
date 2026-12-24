using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.Input;
using VSocks.Core;

namespace VSocks.App.ViewModels;

// ViewModel utama: daftar proxy, checker, pasang/lepas proxy sistem.
public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly SettingsStore _store = new();
    private readonly AppSettings _settings;
    private readonly LocalProxyBridge _bridge = new();
    private readonly SecretRedactor _redactor = new();
    private CancellationTokenSource? _cts;
    private ProxyEntry? _appliedEntry;
    private bool _exited;

    public MainViewModel()
    {
        _settings = _store.LoadSettings();
        _hideDead = _settings.HideDead;
        _forceSmoothAnimations = _settings.ForceSmoothAnimations;
        _autoCheckUpdates = _settings.AutoCheckUpdates;
        _isLogsVisible = _settings.IsLogsVisible;
        _protocolFilter = _settings.ProtocolFilter;

        foreach (var fav in _settings.Favorites)
        {
            fav.IsFavorite = true;
            _redactor.Register(fav.Password);
            AddOrMerge(fav);
        }
        foreach (var manual in _settings.ManualProxies)
        {
            _redactor.Register(manual.Password);
            AddOrMerge(manual);
        }

        FetchCommand = new RelayCommand(async () => await FetchAsync(), () => !IsBusy);
        CheckCommand = new RelayCommand(async () => await CheckAsync(), () => !IsBusy && VisibleProxies.Count > 0);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        ApplyCommand = new RelayCommand(ApplySelected, () => !IsBusy && Selected is not null);
        RemoveProxyCommand = new RelayCommand(RemoveSystemProxy, () => !IsBusy);
        AddManualCommand = new RelayCommand(AddManual, () => !IsBusy);
        ToggleFavoriteCommand = new RelayCommand(ToggleFavorite, () => Selected is not null);
        ExportCommand = new RelayCommand(ExportAlive, () => !IsBusy && HasAliveProxies);
        RefreshIpCommand = new RelayCommand(async () => await RefreshPublicIpAsync());
        ToggleLogsCommand = new RelayCommand(() => IsLogsVisible = !IsLogsVisible);
        ClearLogsCommand = new RelayCommand(ClearLogs, () => Logs.Count > 0);

        AppendLog("INFO", $"VSocks started (data folder: {DataFolder}).");
        RestoreAppliedState();
        RefreshView();
        _ = RefreshPublicIpAsync();
    }

    public ObservableCollection<ProxyEntry> Proxies { get; } = new();
    public ObservableCollection<ProxyEntry> VisibleProxies { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();

    public IRelayCommand FetchCommand { get; }
    public IRelayCommand CheckCommand { get; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand ApplyCommand { get; }
    public IRelayCommand RemoveProxyCommand { get; }
    public IRelayCommand AddManualCommand { get; }
    public IRelayCommand ToggleFavoriteCommand { get; }
    public IRelayCommand ExportCommand { get; }
    public IRelayCommand RefreshIpCommand { get; }
    public IRelayCommand ToggleLogsCommand { get; }
    public IRelayCommand ClearLogsCommand { get; }

    public string AppFolder => AppContext.BaseDirectory.TrimEnd('\\', '/');
    public string DataFolder => _store.DataDirectory;

    public bool HasAliveProxies => Proxies.Any(p => p.IsAlive == true);

    // Alasan tombol nonaktif (null saat aktif agar tombol berlabel tidak menampilkan tooltip tak perlu).
    public string? FetchDisabledReason => IsBusy
        ? "An operation is already running. Cancel or wait until it finishes."
        : null;

    public string? CheckDisabledReason => IsBusy
        ? "An operation is already running."
        : VisibleProxies.Count == 0
            ? "No visible proxies to check. Fetch a list or adjust filters first."
            : null;

    public string? CancelDisabledReason => !IsBusy
        ? "No active fetch or check operation to cancel."
        : null;

    public string? ApplyDisabledReason => IsBusy
        ? "Wait for the current operation to finish."
        : Selected is null
            ? "Select a proxy from the list first."
            : null;

    public string? ToggleFavoriteDisabledReason => Selected is null
        ? "Select a proxy from the list first."
        : null;

    public string? ExportDisabledReason => IsBusy
        ? "Wait for the current operation to finish."
        : !HasAliveProxies
            ? "No alive proxies available. Run Check proxies first."
            : null;

    private ProxyEntry? _selected;
    public ProxyEntry? Selected
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(_selected, value)) return;
            _selected = value;
            Notify();
            Notify(nameof(SelectedSummary));
            RaiseAllCanExecuteChanged();
        }
    }

    public string SelectedSummary
    {
        get
        {
            if (Selected is null) return "No proxy selected";
            var baseText = $"{Selected.Protocol} {Selected.Address} ({Selected.Country})";
            if (Selected.IsAlive == true)
                return $"{baseText} - Alive ({Selected.LatencyMs} ms, exit {Selected.ExitIp})";
            if (Selected.IsAlive == false)
                return string.IsNullOrWhiteSpace(Selected.CheckError)
                    ? $"{baseText} - Dead"
                    : $"{baseText} - Dead ({Selected.CheckError})";
            return $"{baseText} - Not checked yet";
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            Notify();
            Notify(nameof(BusyVisibility));
            RaiseAllCanExecuteChanged();
        }
    }

    public bool BusyVisibility => IsBusy;

    private string _status = "Ready. Fetch a free proxy list to begin.";
    public string Status
    {
        get => _status;
        set { _status = value; Notify(); }
    }

    private string _toast = "";
    public string Toast
    {
        get => _toast;
        set { _toast = value; Notify(); Notify(nameof(ToastVisible)); }
    }

    public bool ToastVisible => Toast.Length > 0;

    private string _publicIp = "detecting...";
    public string PublicIp
    {
        get => _publicIp;
        set { _publicIp = value; Notify(); }
    }

    private string _appliedInfo = "System proxy: direct connection";
    public string AppliedInfo
    {
        get => _appliedInfo;
        set { _appliedInfo = value; Notify(); }
    }

    private string _search = "";
    public string Search
    {
        get => _search;
        set { _search = value; Notify(); RefreshView(); }
    }

    private string _countryFilter = "all";
    public string CountryFilter
    {
        get => _countryFilter;
        set { _countryFilter = value; Notify(); }
    }

    private string _protocolFilter = "All";
    public string ProtocolFilter
    {
        get => _protocolFilter;
        set { _protocolFilter = value; Notify(); SaveSettings(); RefreshView(); }
    }

    private bool _hideDead;
    public bool HideDead
    {
        get => _hideDead;
        set { _hideDead = value; Notify(); SaveSettings(); RefreshView(); }
    }

    private bool _forceSmoothAnimations = true;
    public bool ForceSmoothAnimations
    {
        get => _forceSmoothAnimations;
        set
        {
            if (_forceSmoothAnimations == value) return;
            _forceSmoothAnimations = value;
            Notify();
            SaveSettings();
        }
    }

    private bool _autoCheckUpdates = true;
    public bool AutoCheckUpdates
    {
        get => _autoCheckUpdates;
        set
        {
            if (_autoCheckUpdates == value) return;
            _autoCheckUpdates = value;
            Notify();
            SaveSettings();
        }
    }

    private bool _isLogsVisible;
    public bool IsLogsVisible
    {
        get => _isLogsVisible;
        set
        {
            if (_isLogsVisible == value) return;
            _isLogsVisible = value;
            Notify();
            SaveSettings();
        }
    }

    public string LogCountInfo => $"{Logs.Count} entries";

    // Isian tambah manual.
    private string _manualHost = "";
    public string ManualHost
    {
        get => _manualHost;
        set { _manualHost = value; Notify(); }
    }

    private string _manualPort = "1080";
    public string ManualPort
    {
        get => _manualPort;
        set { _manualPort = value; Notify(); }
    }

    private string _manualProtocol = "Socks5";
    public string ManualProtocol
    {
        get => _manualProtocol;
        set { _manualProtocol = value; Notify(); }
    }

    private string _manualUsername = "";
    public string ManualUsername
    {
        get => _manualUsername;
        set { _manualUsername = value; Notify(); }
    }

    private string _manualPassword = "";
    public string ManualPassword
    {
        get => _manualPassword;
        set { _manualPassword = value; Notify(); }
    }

    public string CountsInfo =>
        $"{VisibleProxies.Count} shown / {Proxies.Count} total / {Proxies.Count(p => p.IsAlive == true)} alive";

    private void RestoreAppliedState()
    {
        if (string.IsNullOrWhiteSpace(_settings.AppliedProxyKey)) return;

        var current = SystemProxy.Read();
        if (!current.Enabled)
        {
            ClearSavedProxySnapshot();
            SaveSettings();
            return;
        }

        // Jika sesi sebelumnya tertutup mendadak saat bridge lokal (127.0.0.1) aktif,
        // segera pulihkan proxy sistem sebelumnya agar browser tidak mengarah ke port mati.
        if (!string.IsNullOrWhiteSpace(current.Server) &&
            current.Server.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                RestorePreviousSystemProxy();
                SaveSettings();
                Status = "Restored previous Windows proxy after an interrupted local bridge session.";
            }
            catch
            {
                // Abaikan bila registry tidak dapat ditulis saat startup.
            }
            return;
        }

        _appliedEntry = Proxies.FirstOrDefault(p =>
            string.Equals(p.Key, _settings.AppliedProxyKey, StringComparison.OrdinalIgnoreCase));
        AppliedInfo = _appliedEntry is not null
            ? $"System proxy: {_appliedEntry.Protocol} {_appliedEntry.Address}"
            : $"System proxy: {current.Server ?? _settings.AppliedProxyKey}";
    }

    private CancellationToken ResetCts()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    private void ClearCts()
    {
        _cts?.Dispose();
        _cts = null;
    }

    private async Task FetchAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        var ct = ResetCts();
        Status = "Fetching proxy list from proxy.akzteam.com...";
        try
        {
            ProxyProtocol? proto = ProtocolFilter switch
            {
                "Http" => ProxyProtocol.Http,
                "Socks5" => ProxyProtocol.Socks5,
                _ => null
            };
            var fetched = await ProxySources.FetchAllAsync(proto, CountryFilter, ct);
            var added = 0;
            foreach (var entry in fetched)
                if (AddOrMerge(entry)) added++;
            RefreshView();
            Status = $"Fetched {fetched.Count} proxies ({added} new) from proxy.akzteam.com. Click Check proxies to re-verify locally.";
            AppendLog("INFO", $"Fetched {fetched.Count} proxies ({added} new) from proxy.akzteam.com.");
            ShowToast($"Fetched {fetched.Count} proxies");
        }
        catch (OperationCanceledException)
        {
            Status = "Fetch cancelled.";
            AppendLog("WARN", "Fetch cancelled by user.");
        }
        catch (Exception ex)
        {
            Status = "Fetch failed: " + ex.Message;
            AppendLog("ERROR", "Fetch failed: " + ex.Message);
            ShowToast("Fetch failed");
        }
        finally
        {
            ClearCts();
            IsBusy = false;
        }
    }

    private async Task CheckAsync()
    {
        if (IsBusy) return;
        var targets = VisibleProxies.ToList();
        if (targets.Count == 0)
        {
            ShowToast("No visible proxies to check");
            return;
        }

        IsBusy = true;
        var ct = ResetCts();
        var total = targets.Count;
        Status = $"Checking {total} proxies...";
        try
        {
            var progress = new Progress<ProxyCheckProgress>(update =>
            {
                update.Entry.NotifyDisplayChanged();
                Status = $"Checking proxies... {update.Done}/{total}";
                Notify(nameof(CountsInfo));
                if (ReferenceEquals(Selected, update.Entry))
                    Notify(nameof(SelectedSummary));
            });
            await ProxyChecker.CheckManyAsync(
                targets, concurrency: 40, timeout: TimeSpan.FromSeconds(10),
                progress, ct);
            var alive = targets.Count(p => p.IsAlive == true);
            Status = $"Check finished: {alive} alive of {total}.";
            AppendLog("INFO", $"Check finished: {alive} alive of {total} proxies.");
            ShowToast($"{alive} proxies alive");
        }
        catch (OperationCanceledException)
        {
            Status = "Check cancelled.";
            AppendLog("WARN", "Proxy check cancelled by user.");
        }
        finally
        {
            ClearCts();
            foreach (var item in targets)
                item.NotifyDisplayChanged();
            IsBusy = false;
            RefreshView();
            Notify(nameof(SelectedSummary));
        }
    }

    private void ApplySelected()
    {
        if (Selected is null) return;
        try
        {
            // Simpan nilai proxy sistem saat ini sebelum menimpa (termasuk ProxyOverride & AutoConfigURL).
            if (_settings.AppliedProxyKey is null)
            {
                var prev = SystemProxy.Read();
                _settings.PreviousProxyEnabled = prev.Enabled;
                _settings.PreviousProxyServer = prev.Server;
                _settings.PreviousProxyOverride = prev.Override;
                _settings.PreviousAutoConfigUrl = prev.AutoConfigUrl;
            }

            if (LocalProxyBridge.NeedsLocalBridge(Selected))
            {
                var bridgePort = _bridge.Start(Selected);
                SystemProxy.ApplyLocalBridge(bridgePort);
                _appliedEntry = Selected;
                _settings.AppliedProxyKey = Selected.Key;
                SaveSettings();
                AppliedInfo = $"System proxy: {Selected.Protocol} {Selected.Address} via 127.0.0.1:{bridgePort}";
                Status = $"System proxy active via local HTTP bridge (127.0.0.1:{bridgePort}).";
                AppendLog("INFO", $"Applied {Selected.Protocol} {Selected.Address} via local bridge 127.0.0.1:{bridgePort}.");
                ShowToast($"Applied via local bridge :{bridgePort}");
            }
            else
            {
                _bridge.Stop();
                SystemProxy.Apply(Selected);
                _appliedEntry = Selected;
                _settings.AppliedProxyKey = Selected.Key;
                SaveSettings();
                AppliedInfo = $"System proxy: {Selected.Protocol} {Selected.Address}";
                Status = $"System proxy applied ({Selected.Address}).";
                AppendLog("INFO", $"Applied {Selected.Protocol} {Selected.Address} as Windows system proxy.");
                ShowToast("System proxy applied");
            }

            _ = RefreshPublicIpAsync();
        }
        catch (Exception ex)
        {
            Status = "Apply failed: " + ex.Message;
            AppendLog("ERROR", "Apply failed: " + ex.Message);
        }
    }

    private void RemoveSystemProxy()
    {
        try
        {
            RestorePreviousSystemProxy();
            SaveSettings();
            AppliedInfo = "System proxy: direct connection";
            Status = "System proxy removed, previous setting restored.";
            AppendLog("INFO", "System proxy removed and previous Windows setting restored.");
            ShowToast("System proxy removed");
            _ = RefreshPublicIpAsync();
        }
        catch (Exception ex)
        {
            Status = "Remove failed: " + ex.Message;
            AppendLog("ERROR", "Remove failed: " + ex.Message);
        }
    }

    private void RestorePreviousSystemProxy()
    {
        _bridge.Stop();
        if (_settings.PreviousProxyEnabled is bool enabled)
        {
            SystemProxy.Restore(new SystemProxySnapshot(
                enabled,
                _settings.PreviousProxyServer,
                _settings.PreviousProxyOverride,
                _settings.PreviousAutoConfigUrl));
        }
        else
        {
            SystemProxy.Disable();
        }
        _appliedEntry = null;
        ClearSavedProxySnapshot();
    }

    private void ClearSavedProxySnapshot()
    {
        _settings.AppliedProxyKey = null;
        _settings.PreviousProxyEnabled = null;
        _settings.PreviousProxyServer = null;
        _settings.PreviousProxyOverride = null;
        _settings.PreviousAutoConfigUrl = null;
    }

    // Dipanggil saat aplikasi ditutup atau sebelum update & restart: idempotent,
    // hentikan bridge lokal dan pulihkan proxy sistem bila kita yang memasang.
    public void OnExit()
    {
        if (_exited) return;
        _exited = true;

        _cts?.Cancel();
        ClearCts();
        if (_settings.AppliedProxyKey is not null)
        {
            try
            {
                RestorePreviousSystemProxy();
                SaveSettings();
            }
            catch
            {
                // Jangan gagalkan penutupan aplikasi.
            }
        }
        else
        {
            SaveSettings();
        }
        _bridge.Dispose();
    }

    private void AddManual()
    {
        if (string.IsNullOrWhiteSpace(ManualHost) ||
            !int.TryParse(ManualPort, out var port) || port is < 1 or > 65535)
        {
            ShowToast("Enter a valid host and port");
            return;
        }
        var entry = new ProxyEntry
        {
            Host = ManualHost.Trim(),
            Port = port,
            Protocol = ManualProtocol.Equals("Http", StringComparison.OrdinalIgnoreCase)
                ? ProxyProtocol.Http : ProxyProtocol.Socks5,
            Username = string.IsNullOrWhiteSpace(ManualUsername) ? null : ManualUsername.Trim(),
            Password = string.IsNullOrEmpty(ManualPassword) ? null : ManualPassword,
            Source = "Manual"
        };
        _redactor.Register(entry.Password);
        AddOrMerge(entry);
        SaveSettings();
        RefreshView();

        // Kosongkan input kredensial setelah ditambahkan agar password tidak tertinggal di form.
        ManualHost = "";
        ManualUsername = "";
        ManualPassword = "";

        AppendLog("INFO", $"Added manual proxy {entry.Protocol} {entry.Address}.");
        ShowToast("Proxy added");
    }

    private void ToggleFavorite()
    {
        if (Selected is null) return;
        var target = Selected;
        target.IsFavorite = !target.IsFavorite;
        target.NotifyDisplayChanged();
        SaveSettings();
        RefreshView();
        Selected = target;
        ShowToast(target.IsFavorite ? "Added to favorites" : "Removed from favorites");
    }

    private void ExportAlive()
    {
        var alive = Proxies.Where(p => p.IsAlive == true).ToList();
        if (alive.Count == 0)
        {
            ShowToast("No alive proxies to export");
            return;
        }
        var path = Path.Combine(_store.DataDirectory, "alive-proxies.txt");
        var lines = alive.Select(p =>
            $"{p.Protocol.ToString().ToLowerInvariant()}://{p.Address}  # {p.Country} {p.LatencyMs}ms {p.Anonymity}");
        File.WriteAllLines(path, lines);
        Status = $"Exported {alive.Count} alive proxies to {path}";
        ShowToast("Exported alive proxies");
    }

    private async Task RefreshPublicIpAsync()
    {
        try
        {
            // Selalu ambil IP publik langsung (bypass proxy sistem).
            var (ip, country) = await ProxyChecker.GetPublicIpAsync(CancellationToken.None);
            PublicIp = string.IsNullOrWhiteSpace(ip) ? "unknown" : $"{ip} ({country})";
        }
        catch
        {
            PublicIp = "unreachable";
        }

        // Jika ada proxy yang sedang diterapkan, verifikasi exit IP lewat bridge lokal (bila aktif) atau langsung.
        if (_appliedEntry is { } applied)
        {
            try
            {
                var bridgePort = _bridge.IsRunning ? _bridge.Port : 0;
                var probeTarget = bridgePort > 0
                    ? new ProxyEntry { Host = "127.0.0.1", Port = bridgePort, Protocol = ProxyProtocol.Http }
                    : applied;

                var (exitIp, exitCountry) = await ProxyChecker.GetProxyExitIpAsync(probeTarget, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(exitIp) && ReferenceEquals(_appliedEntry, applied))
                {
                    AppliedInfo = bridgePort > 0
                        ? $"System proxy: {applied.Protocol} {applied.Address} via 127.0.0.1:{bridgePort} (exit {exitIp} {exitCountry})"
                        : $"System proxy: {applied.Protocol} {applied.Address} (exit {exitIp} {exitCountry})";
                }
            }
            catch
            {
                // Biarkan alamat proxy tetap tampil meski pengecekan exit IP gagal.
            }
        }
    }

    private bool AddOrMerge(ProxyEntry entry)
    {
        var existing = Proxies.FirstOrDefault(p =>
            string.Equals(p.Key, entry.Key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (entry.IsFavorite) existing.IsFavorite = true;
            if (existing.Country == "--" && entry.Country != "--") existing.Country = entry.Country;
            if (string.IsNullOrWhiteSpace(existing.Anonymity) && !string.IsNullOrWhiteSpace(entry.Anonymity))
                existing.Anonymity = entry.Anonymity;
            if (existing.IsAlive is null && entry.IsAlive == true)
            {
                existing.IsAlive = true;
                existing.LatencyMs = entry.LatencyMs;
                existing.ExitIp = entry.ExitIp;
            }
            if (!string.IsNullOrEmpty(entry.Username)) existing.Username = entry.Username;
            if (!string.IsNullOrEmpty(entry.Password)) existing.Password = entry.Password;
            existing.NotifyDisplayChanged();
            return false;
        }
        Proxies.Add(entry);
        return true;
    }

    // Saring + urutkan: favorit dulu, lalu yang hidup tercepat, lalu belum dicek, lalu mati.
    private void RefreshView()
    {
        var previousSelected = Selected;
        var query = Proxies.AsEnumerable();
        if (ProtocolFilter != "All")
        {
            var proto = ProtocolFilter == "Http" ? ProxyProtocol.Http : ProxyProtocol.Socks5;
            query = query.Where(p => p.Protocol == proto);
        }
        if (HideDead)
            query = query.Where(p => p.IsAlive != false);
        if (!string.IsNullOrWhiteSpace(Search))
        {
            var s = Search.Trim();
            query = query.Where(p =>
                p.Address.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                p.Country.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                p.Source.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(p.ExitIp) && p.ExitIp.Contains(s, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(p.CheckError) && p.CheckError.Contains(s, StringComparison.OrdinalIgnoreCase)));
        }

        var ordered = query
            .OrderByDescending(p => p.IsFavorite)
            .ThenBy(p => p.IsAlive == true ? 0 : p.IsAlive is null ? 1 : 2)
            .ThenBy(p => p.LatencyMs ?? long.MaxValue)
            .ToList();

        VisibleProxies.Clear();
        foreach (var p in ordered) VisibleProxies.Add(p);

        if (previousSelected is not null && VisibleProxies.Contains(previousSelected))
            Selected = previousSelected;
        else if (previousSelected is not null)
            Selected = null;

        Notify(nameof(CountsInfo));
        Notify(nameof(HasAliveProxies));
        RaiseAllCanExecuteChanged();
    }

    private void RaiseAllCanExecuteChanged()
    {
        FetchCommand.NotifyCanExecuteChanged();
        CheckCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
        RemoveProxyCommand.NotifyCanExecuteChanged();
        AddManualCommand.NotifyCanExecuteChanged();
        ToggleFavoriteCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();

        Notify(nameof(FetchDisabledReason));
        Notify(nameof(CheckDisabledReason));
        Notify(nameof(CancelDisabledReason));
        Notify(nameof(ApplyDisabledReason));
        Notify(nameof(ToggleFavoriteDisabledReason));
        Notify(nameof(ExportDisabledReason));
    }

    private void SaveSettings()
    {
        _settings.HideDead = HideDead;
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        _settings.AutoCheckUpdates = AutoCheckUpdates;
        _settings.IsLogsVisible = IsLogsVisible;
        _settings.ProtocolFilter = ProtocolFilter;
        _settings.Favorites = Proxies.Where(p => p.IsFavorite).Select(p => p.Clone()).ToList();
        _settings.ManualProxies = Proxies
            .Where(p => p.Source == "Manual" && !p.IsFavorite)
            .Select(p => p.Clone()).ToList();
        _store.SaveSettings(_settings);
    }

    public void AppendLog(string level, string message)
    {
        var safe = _redactor.Redact(message);
        var line = $"[{DateTime.Now:HH:mm:ss}] [{level}] {safe}";
        Logs.Add(line);
        while (Logs.Count > 400)
            Logs.RemoveAt(0);
        Notify(nameof(LogCountInfo));
        ClearLogsCommand.NotifyCanExecuteChanged();
    }

    public void ShowExternalNotification(string message)
    {
        AppendLog("INFO", message);
        ShowToast(message);
    }

    private void ClearLogs()
    {
        Logs.Clear();
        Notify(nameof(LogCountInfo));
        ClearLogsCommand.NotifyCanExecuteChanged();
    }

    private async void ShowToast(string message)
    {
        var safe = _redactor.Redact(message);
        Toast = safe;
        await Task.Delay(2600);
        if (Toast == safe) Toast = "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
