using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using VSocks.App.Controls;
using VSocks.App.ViewModels;
using VSocks.Core;

namespace VSocks.App;

public partial class MainWindow : Window
{
    private readonly SettingsStore _store = new();
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _busyTimer;
    private readonly string _appVersion;
    private int _busyFrame;
    private PixelPoint _lastNormalPosition;
    private Size _lastNormalSize;
    private bool _hasNormalBounds;
    private bool _restoredWithScreens;
    private UpdateCheckResult? _pendingUpdate;
    private bool _isUpdating;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = _vm;

        var ver = typeof(MainWindow).Assembly.GetName().Version;
        _appVersion = ver is null ? "1.0.0" : $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";

        var badge = this.FindControl<TextBlock>("AboutVersionBadge");
        if (badge is not null) badge.Text = $"v{_appVersion}";
        var verText = this.FindControl<TextBlock>("AboutVersionText");
        if (verText is not null) verText.Text = _appVersion;

        RestoreWindowState();
        UpdateWindowChromeState();

        // Terima sinyal aktivasi dari instance kedua agar jendela ini fokus & muncul toast.
        Program.StartActivationListener(() => Dispatcher.UIThread.Post(BringToFrontAndNotify));

        Opened += (_, _) =>
        {
            if (!_restoredWithScreens)
                RestoreWindowState();
            UpdateWindowChromeState();
            if (_vm.AutoCheckUpdates)
                _ = CheckUpdatesAsync(isManual: false);
        };

        // Timer animasi busy hanya berjalan saat IsBusy dan ForceSmoothAnimations aktif.
        _busyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _busyTimer.Tick += (_, _) =>
        {
            _busyFrame = (_busyFrame + 1) % 4;
            var dots = this.FindControl<TextBlock>("BusyDots");
            if (dots is not null)
                dots.Text = _busyFrame switch
                {
                    0 => "● ○ ○",
                    1 => "○ ● ○",
                    2 => "○ ○ ●",
                    _ => "○ ● ○"
                };
        };

        ApplyAnimationPreference();
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Logs.CollectionChanged += OnLogsCollectionChanged;

        PositionChanged += (_, _) => CaptureNormalBounds();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ClientSizeProperty || e.Property == WindowStateProperty)
                CaptureNormalBounds();
            if (e.Property == WindowStateProperty)
                UpdateWindowChromeState();
        };

        var titleBar = this.FindControl<Border>("TitleBar")!;
        titleBar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            if (e.ClickCount >= 2)
                ToggleMaximize();
            else
                BeginMoveDrag(e);
        };

        this.FindControl<Button>("MinButton")!.Click += (_, _) => WindowState = Avalonia.Controls.WindowState.Minimized;
        this.FindControl<Button>("MaxButton")!.Click += (_, _) => ToggleMaximize();
        this.FindControl<Button>("CloseButton")!.Click += (_, _) => Close();

        var aboutOverlay = this.FindControl<Border>("AboutOverlay")!;
        this.FindControl<Button>("AboutButton")!.Click += (_, _) => aboutOverlay.IsVisible = true;
        this.FindControl<Button>("AboutCloseButton")!.Click += (_, _) => aboutOverlay.IsVisible = false;

        // Tutup modal About saat klik latar belakang overlay.
        aboutOverlay.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, aboutOverlay))
            {
                aboutOverlay.IsVisible = false;
                e.Handled = true;
            }
        };

        // Shortcut keyboard: Escape tutup About, Ctrl+J toggle Live Logs drawer.
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && aboutOverlay.IsVisible)
            {
                aboutOverlay.IsVisible = false;
                e.Handled = true;
            }
            else if (e.Key == Key.J && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                _vm.IsLogsVisible = !_vm.IsLogsVisible;
                e.Handled = true;
            }
        };

        this.FindControl<Button>("GitHubButton")!.Click += (_, _) => OpenUrl("https://github.com/aozora-kenzu");
        this.FindControl<Button>("TelegramButton")!.Click += (_, _) => OpenUrl("https://t.me/AozoraKZ");
        this.FindControl<Button>("UpdateButton")!.Click += async (_, _) => await CheckUpdatesAsync(isManual: true);
        this.FindControl<Button>("InstallUpdateButton")!.Click += async (_, _) => await InstallUpdateAndRestartAsync();

        Closing += (_, _) =>
        {
            _busyTimer.Stop();
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Logs.CollectionChanged -= OnLogsCollectionChanged;
            SaveWindowState();
            _vm.OnExit();
        };
    }

    private void BringToFrontAndNotify()
    {
        if (WindowState == Avalonia.Controls.WindowState.Minimized)
            WindowState = Avalonia.Controls.WindowState.Normal;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        _vm.ShowExternalNotification("VSocks is already running.");
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || !_vm.IsLogsVisible) return;
        var list = this.FindControl<ListBox>("LiveLogsList");
        if (list is not null && _vm.Logs.Count > 0)
            list.ScrollIntoView(_vm.Logs[^1]);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ForceSmoothAnimations) or nameof(MainViewModel.IsBusy))
            ApplyAnimationPreference();
    }

    // Terapkan pengaturan Force smooth animations secara instan pada transisi UI dan indikator busy.
    private void ApplyAnimationPreference()
    {
        Classes.Set("smooth", _vm.ForceSmoothAnimations);

        var dots = this.FindControl<TextBlock>("BusyDots");
        if (!_vm.IsBusy)
        {
            _busyTimer.Stop();
            _busyFrame = 0;
            if (dots is not null) dots.Text = "● ● ●";
            return;
        }

        if (_vm.ForceSmoothAnimations)
        {
            if (!_busyTimer.IsEnabled) _busyTimer.Start();
        }
        else
        {
            _busyTimer.Stop();
            if (dots is not null) dots.Text = "● ● ●";
        }
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == Avalonia.Controls.WindowState.Maximized
            ? Avalonia.Controls.WindowState.Normal
            : Avalonia.Controls.WindowState.Maximized;
        UpdateWindowChromeState();
    }

    private void UpdateWindowChromeState()
    {
        var isMaximized = WindowState == Avalonia.Controls.WindowState.Maximized;
        var maxIcon = this.FindControl<HugeIcon>("MaximizeIcon");
        var restoreIcon = this.FindControl<HugeIcon>("RestoreIcon");
        var maxBtn = this.FindControl<Button>("MaxButton");

        if (maxIcon is not null) maxIcon.IsVisible = !isMaximized;
        if (restoreIcon is not null) restoreIcon.IsVisible = isMaximized;
        if (maxBtn is not null) ToolTip.SetTip(maxBtn, isMaximized ? "Restore" : "Maximize");
    }

    private void CaptureNormalBounds()
    {
        if (WindowState != Avalonia.Controls.WindowState.Normal) return;
        if (Width >= MinWidth && Height >= MinHeight)
        {
            _lastNormalPosition = Position;
            _lastNormalSize = new Size(Width, Height);
            _hasNormalBounds = true;
        }
    }

    private void RestoreWindowState()
    {
        var state = _store.LoadWindowState();
        var activeScreens = Screens.All
            .Select(s => new ScreenBounds(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height))
            .ToList();
        ScreenBounds? primary = Screens.Primary is { } p
            ? new ScreenBounds(p.WorkingArea.X, p.WorkingArea.Y, p.WorkingArea.Width, p.WorkingArea.Height)
            : null;
        _restoredWithScreens = activeScreens.Count > 0;

        var (x, y, width, height) = WindowBoundsHelper.ClampToScreens(
            state, MinWidth, MinHeight, activeScreens, primary);

        Width = width;
        Height = height;
        Position = new PixelPoint(x, y);
        _lastNormalPosition = Position;
        _lastNormalSize = new Size(width, height);
        _hasNormalBounds = true;

        if (state.Maximized)
            WindowState = Avalonia.Controls.WindowState.Maximized;
    }

    private void SaveWindowState()
    {
        CaptureNormalBounds();
        var pos = _hasNormalBounds ? _lastNormalPosition : Position;
        var size = _hasNormalBounds ? _lastNormalSize : new Size(Width, Height);

        _store.SaveWindowState(new VSocks.Core.WindowState
        {
            X = pos.X,
            Y = pos.Y,
            Width = Math.Max(MinWidth, size.Width),
            Height = Math.Max(MinHeight, size.Height),
            Maximized = WindowState == Avalonia.Controls.WindowState.Maximized
        });
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // Abaikan bila browser default tidak tersedia.
        }
    }

    // Cek rilis terbaru di GitHub Releases (manual dari About atau otomatis saat startup).
    private async Task CheckUpdatesAsync(bool isManual)
    {
        if (_isUpdating) return;

        var label = this.FindControl<TextBlock>("UpdateStatus")!;
        var installBtn = this.FindControl<Button>("InstallUpdateButton")!;
        if (isManual)
        {
            label.Text = "Checking GitHub Releases...";
            installBtn.IsVisible = false;
        }

        try
        {
            var result = await UpdateService.CheckLatestAsync(_appVersion, CancellationToken.None);
            _pendingUpdate = result;
            label.Text = result.Message;
            installBtn.IsVisible = result.IsUpdateAvailable && !string.IsNullOrWhiteSpace(result.ExeDownloadUrl);

            if (result.IsUpdateAvailable)
            {
                _vm.AppendLog("INFO", result.Message);
                if (!isManual)
                    _vm.ShowExternalNotification($"Update {result.LatestTag} available (open About to install)");
            }
            else if (isManual)
            {
                _vm.AppendLog("INFO", result.Message);
            }
        }
        catch (Exception ex)
        {
            _pendingUpdate = null;
            installBtn.IsVisible = false;
            if (isManual)
                label.Text = "Update check failed: " + ex.Message;
            _vm.AppendLog("WARN", "Update check failed: " + ex.Message);
        }
    }

    // Unduh biner portable terbaru, verifikasi SHA-256, ganti .exe lama tanpa menyentuh data/, lalu restart.
    private async Task InstallUpdateAndRestartAsync()
    {
        if (_isUpdating || _pendingUpdate is null || !_pendingUpdate.IsUpdateAvailable) return;

        var label = this.FindControl<TextBlock>("UpdateStatus")!;
        var updateBtn = this.FindControl<Button>("UpdateButton")!;
        var installBtn = this.FindControl<Button>("InstallUpdateButton")!;

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) ||
            Path.GetFileName(currentExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            label.Text = "In-app replacement requires running the published portable VSocks.exe.";
            return;
        }

        _isUpdating = true;
        updateBtn.IsEnabled = false;
        installBtn.IsEnabled = false;

        try
        {
            var progress = new Progress<string>(msg =>
            {
                label.Text = msg;
                _vm.AppendLog("INFO", msg);
            });

            var stagedExe = await UpdateService.DownloadAndVerifyAsync(
                _pendingUpdate, _store.DataDirectory, progress, CancellationToken.None);

            SaveWindowState();
            _vm.OnExit();
            Program.ReleaseSingleInstance();

            UpdateService.LaunchSwapScript(stagedExe, currentExe, Environment.ProcessId, _store.DataDirectory);
            Close();
        }
        catch (Exception ex)
        {
            label.Text = "Update failed: " + ex.Message;
            _vm.AppendLog("ERROR", "Update failed: " + ex.Message);
            _isUpdating = false;
            updateBtn.IsEnabled = true;
            installBtn.IsEnabled = true;
        }
    }
}
