using System.Text.Json;

namespace VSocks.Core;

// Penyimpanan JSON sederhana di folder data/ di samping exe (portable).
// Melakukan validasi schema dan enkripsi DPAPI untuk kredensial proxy manual.
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> ValidProtocolFilters = new(StringComparer.Ordinal)
    {
        "All",
        "Socks5",
        "Http"
    };

    public string DataDirectory { get; }

    public SettingsStore(string? baseDirectory = null)
    {
        var root = baseDirectory ?? AppContext.BaseDirectory;
        DataDirectory = Path.Combine(root, "data");
        Directory.CreateDirectory(DataDirectory);
    }

    public AppSettings LoadSettings()
    {
        var loaded = Load("settings.json", new AppSettings());
        var migrated = SanitizeAndMigrateSettings(loaded);
        // Jika ada data lama (mis. password plaintext atau schema lama), tulis ulang versi aman.
        if (migrated)
        {
            try
            {
                SaveSettings(loaded);
            }
            catch
            {
                // Jangan gagalkan startup bila disk hanya-baca.
            }
        }
        return loaded;
    }

    public void SaveSettings(AppSettings settings)
    {
        var toSave = new AppSettings
        {
            SchemaVersion = AppSettings.CurrentSchemaVersion,
            ForceSmoothAnimations = settings.ForceSmoothAnimations,
            AutoCheckUpdates = settings.AutoCheckUpdates,
            IsLogsVisible = settings.IsLogsVisible,
            HideDead = settings.HideDead,
            ProtocolFilter = ValidProtocolFilters.Contains(settings.ProtocolFilter)
                ? settings.ProtocolFilter : "All",
            Favorites = SanitizeProxyList(settings.Favorites, forceFavorite: true)
                .Select(p => p.CloneForPersistence()).ToList(),
            ManualProxies = SanitizeProxyList(settings.ManualProxies, forceFavorite: false)
                .Select(p => p.CloneForPersistence()).ToList(),
            PreviousProxyEnabled = settings.PreviousProxyEnabled,
            PreviousProxyServer = settings.PreviousProxyServer,
            PreviousProxyOverride = settings.PreviousProxyOverride,
            PreviousAutoConfigUrl = settings.PreviousAutoConfigUrl,
            AppliedProxyKey = settings.AppliedProxyKey
        };
        Save("settings.json", toSave);
    }

    public WindowState LoadWindowState()
    {
        var loaded = Load("window-state.json", new WindowState());
        var migrated = SanitizeWindowState(loaded);
        if (migrated)
        {
            try
            {
                SaveWindowState(loaded);
            }
            catch
            {
                // Abaikan jika gagal menyimpan migrasi state jendela.
            }
        }
        return loaded;
    }

    public void SaveWindowState(WindowState state)
    {
        var clean = new WindowState
        {
            SchemaVersion = WindowState.CurrentSchemaVersion,
            X = IsFinite(state.X) ? state.X : 120,
            Y = IsFinite(state.Y) ? state.Y : 80,
            Width = IsFinite(state.Width) && state.Width >= 400 ? state.Width : 1180,
            Height = IsFinite(state.Height) && state.Height >= 300 ? state.Height : 760,
            Maximized = state.Maximized
        };
        Save("window-state.json", clean);
    }

    private static bool SanitizeAndMigrateSettings(AppSettings settings)
    {
        var changed = false;

        if (settings.SchemaVersion < AppSettings.CurrentSchemaVersion)
        {
            settings.SchemaVersion = AppSettings.CurrentSchemaVersion;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(settings.ProtocolFilter) ||
            !ValidProtocolFilters.Contains(settings.ProtocolFilter))
        {
            settings.ProtocolFilter = "All";
            changed = true;
        }

        if (settings.Favorites is null)
        {
            settings.Favorites = new List<ProxyEntry>();
            changed = true;
        }

        if (settings.ManualProxies is null)
        {
            settings.ManualProxies = new List<ProxyEntry>();
            changed = true;
        }

        var cleanFavs = SanitizeProxyList(settings.Favorites, forceFavorite: true, out var favChanged);
        var cleanManual = SanitizeProxyList(settings.ManualProxies, forceFavorite: false, out var manualChanged);
        settings.Favorites = cleanFavs;
        settings.ManualProxies = cleanManual;

        return changed || favChanged || manualChanged;
    }

    private static List<ProxyEntry> SanitizeProxyList(List<ProxyEntry>? source, bool forceFavorite) =>
        SanitizeProxyList(source, forceFavorite, out _);

    private static List<ProxyEntry> SanitizeProxyList(
        List<ProxyEntry>? source, bool forceFavorite, out bool changed)
    {
        changed = false;
        var result = new List<ProxyEntry>();
        if (source is null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
        {
            if (item is null ||
                string.IsNullOrWhiteSpace(item.Host) ||
                item.Port is < 1 or > 65535)
            {
                changed = true;
                continue;
            }

            item.Host = item.Host.Trim();
            if (string.IsNullOrWhiteSpace(item.Country))
                item.Country = "--";
            if (string.IsNullOrWhiteSpace(item.Source))
                item.Source = "Manual";
            if (forceFavorite && !item.IsFavorite)
                item.IsFavorite = true;

            // Migrasi password plaintext ke DPAPI atau dekripsi ProtectedPassword ke memori.
            if (!string.IsNullOrEmpty(item.Password) && string.IsNullOrEmpty(item.ProtectedPassword))
            {
                // Password berasal dari file lama yang masih plaintext.
                item.ProtectedPassword = SecretProtector.Protect(item.Password);
                changed = true;
            }
            else if (!string.IsNullOrEmpty(item.ProtectedPassword))
            {
                if (!SecretProtector.IsProtected(item.ProtectedPassword))
                {
                    item.Password = item.ProtectedPassword;
                    item.ProtectedPassword = SecretProtector.Protect(item.Password);
                    changed = true;
                }
                else
                {
                    item.Password = SecretProtector.Unprotect(item.ProtectedPassword);
                }
            }

            if (seen.Add(item.Key))
                result.Add(item);
            else
                changed = true;
        }

        return result;
    }

    private static bool SanitizeWindowState(WindowState state)
    {
        var changed = false;
        if (state.SchemaVersion < WindowState.CurrentSchemaVersion)
        {
            state.SchemaVersion = WindowState.CurrentSchemaVersion;
            changed = true;
        }
        if (!IsFinite(state.X) || Math.Abs(state.X) > 25000)
        {
            state.X = 120;
            changed = true;
        }
        if (!IsFinite(state.Y) || Math.Abs(state.Y) > 25000)
        {
            state.Y = 80;
            changed = true;
        }
        if (!IsFinite(state.Width) || state.Width < 400 || state.Width > 10000)
        {
            state.Width = 1180;
            changed = true;
        }
        if (!IsFinite(state.Height) || state.Height < 300 || state.Height > 10000)
        {
            state.Height = 760;
            changed = true;
        }
        return changed;
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private T Load<T>(string fileName, T fallback)
    {
        try
        {
            var path = Path.Combine(DataDirectory, fileName);
            if (!File.Exists(path)) return fallback;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? fallback;
        }
        catch
        {
            // File rusak tidak boleh menggagalkan startup; pakai nilai bawaan.
            return fallback;
        }
    }

    private void Save<T>(string fileName, T value)
    {
        var path = Path.Combine(DataDirectory, fileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
