using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace VSocks.Core;

// Protokol proxy yang didukung aplikasi.
public enum ProxyProtocol
{
    Http,
    Socks5
}

// Satu entri proxy beserta hasil pemeriksaannya.
public sealed class ProxyEntry : INotifyPropertyChanged
{
    private bool _isFavorite;
    private bool? _isAlive;
    private long? _latencyMs;
    private string? _exitIp;
    private string? _anonymity;
    private string? _checkError;
    private string? _checkErrorDetail;
    private string _country = "--";

    public string Host { get; set; } = "";
    public int Port { get; set; }
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.Socks5;
    public string? Username { get; set; }

    // Password plaintext hanya hidup di memori; tidak pernah diserialisasi langsung ke disk.
    [JsonIgnore]
    public string? Password { get; set; }

    // Versi terenkripsi DPAPI yang disimpan ke data/settings.json.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtectedPassword { get; set; }

    // Properti bantu hanya untuk migrasi settings.json lama yang masih menyimpan plaintext "Password".
    [JsonPropertyName("Password")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyPlainPassword
    {
        get => null; // Jangan pernah menulis plaintext lagi saat serialisasi.
        set
        {
            if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(Password))
                Password = value;
        }
    }

    public string Country
    {
        get => _country;
        set { _country = value; }
    }

    public string Source { get; set; } = "Manual";

    public bool IsFavorite
    {
        get => _isFavorite;
        set { _isFavorite = value; }
    }

    // Hasil checker; null berarti belum diperiksa.
    public bool? IsAlive
    {
        get => _isAlive;
        set { _isAlive = value; }
    }

    public long? LatencyMs
    {
        get => _latencyMs;
        set { _latencyMs = value; }
    }

    public string? ExitIp
    {
        get => _exitIp;
        set { _exitIp = value; }
    }

    public string? Anonymity
    {
        get => _anonymity;
        set { _anonymity = value; }
    }

    public string? CheckError
    {
        get => _checkError;
        set { _checkError = value; }
    }

    [JsonIgnore]
    public string? CheckErrorDetail
    {
        get => _checkErrorDetail;
        set { _checkErrorDetail = value; }
    }

    [JsonIgnore]
    public string Address => $"{Host}:{Port}";

    [JsonIgnore]
    public string Key => $"{Protocol}|{Host}|{Port}";

    [JsonIgnore]
    public string FavoriteIcon => IsFavorite ? "★" : "";

    [JsonIgnore]
    public string LatencyDisplay => LatencyMs is long ms
        ? $"{ms} ms"
        : IsAlive == false ? "Dead" : "—";

    [JsonIgnore]
    public string ExitOrErrorDisplay => !string.IsNullOrWhiteSpace(ExitIp)
        ? ExitIp
        : (!string.IsNullOrWhiteSpace(CheckError) ? CheckError : "");

    [JsonIgnore]
    public string? ExitOrErrorTooltip => !string.IsNullOrWhiteSpace(ExitIp)
        ? ExitIp
        : (!string.IsNullOrWhiteSpace(CheckErrorDetail) ? CheckErrorDetail
            : (!string.IsNullOrWhiteSpace(CheckError) ? CheckError : null));

    [JsonIgnore]
    public bool HasCheckError => IsAlive == false && !string.IsNullOrWhiteSpace(CheckError);

    public Uri ToProxyUri()
    {
        var scheme = Protocol == ProxyProtocol.Socks5 ? "socks5" : "http";
        return new Uri($"{scheme}://{Host}:{Port}");
    }

    // Dipanggil dari UI thread untuk menyegarkan tampilan baris setelah data berubah.
    public void NotifyDisplayChanged()
    {
        Notify(nameof(Country));
        Notify(nameof(IsFavorite));
        Notify(nameof(FavoriteIcon));
        Notify(nameof(IsAlive));
        Notify(nameof(LatencyMs));
        Notify(nameof(LatencyDisplay));
        Notify(nameof(ExitIp));
        Notify(nameof(Anonymity));
        Notify(nameof(CheckError));
        Notify(nameof(CheckErrorDetail));
        Notify(nameof(ExitOrErrorDisplay));
        Notify(nameof(ExitOrErrorTooltip));
        Notify(nameof(HasCheckError));
    }

    public ProxyEntry CloneForPersistence() => new()
    {
        Host = Host,
        Port = Port,
        Protocol = Protocol,
        Username = Username,
        Password = null,
        ProtectedPassword = SecretProtector.Protect(Password ?? SecretProtector.Unprotect(ProtectedPassword)),
        Country = Country,
        Source = Source,
        IsFavorite = IsFavorite
    };

    public ProxyEntry Clone() => new()
    {
        Host = Host,
        Port = Port,
        Protocol = Protocol,
        Username = Username,
        Password = Password,
        ProtectedPassword = ProtectedPassword,
        Country = Country,
        Source = Source,
        IsFavorite = IsFavorite
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

// Pengaturan aplikasi yang disimpan di folder data/.
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool ForceSmoothAnimations { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool IsLogsVisible { get; set; }
    public bool HideDead { get; set; }
    public string ProtocolFilter { get; set; } = "All";
    public List<ProxyEntry> Favorites { get; set; } = new();
    public List<ProxyEntry> ManualProxies { get; set; } = new();

    // Nilai proxy sistem sebelum aplikasi memasang proxy, untuk dipulihkan.
    public bool? PreviousProxyEnabled { get; set; }
    public string? PreviousProxyServer { get; set; }
    public string? PreviousProxyOverride { get; set; }
    public string? PreviousAutoConfigUrl { get; set; }
    public string? AppliedProxyKey { get; set; }
}

// Keadaan jendela utama yang dipulihkan saat aplikasi dibuka lagi.
public sealed class WindowState
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public double X { get; set; } = 120;
    public double Y { get; set; } = 80;
    public double Width { get; set; } = 1180;
    public double Height { get; set; } = 760;
    public bool Maximized { get; set; }
}
