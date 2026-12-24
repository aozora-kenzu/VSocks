using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace VSocks.Core;

// Progres pengecekan satu entri proxy agar UI dapat memperbarui baris dan jumlah alive secara langsung.
public readonly record struct ProxyCheckProgress(int Done, ProxyEntry Entry);

// Pemeriksa proxy: membuka https://myip.botsec.dev/api/ip lewat proxy
// lalu membaca IP keluar, negara, dan tanda kebocoran header.
public static class ProxyChecker
{
    public const string TestUrl = "https://myip.botsec.dev/api/ip";

    public static async Task CheckAsync(ProxyEntry entry, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var proxy = new WebProxy(entry.ToProxyUri());
            if (!string.IsNullOrEmpty(entry.Username))
                proxy.Credentials = new NetworkCredential(entry.Username, entry.Password ?? "");

            using var handler = new HttpClientHandler
            {
                Proxy = proxy,
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.All
            };
            using var http = new HttpClient(handler) { Timeout = timeout };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("VSocks/1.0 checker");

            using var resp = await http.GetAsync(TestUrl, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");

            var (exitIp, country) = ParseIpInfo(body);
            entry.IsAlive = true;
            entry.LatencyMs = sw.ElapsedMilliseconds;
            entry.ExitIp = exitIp;
            if (!string.IsNullOrWhiteSpace(country)) entry.Country = country;
            entry.Anonymity = DetectAnonymity(body);
            entry.CheckError = null;
            entry.CheckErrorDetail = null;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            entry.IsAlive = false;
            entry.LatencyMs = null;
            entry.ExitIp = null;
            entry.CheckError = $"Timeout ({(int)timeout.TotalSeconds}s)";
            entry.CheckErrorDetail = $"Request timed out after {(int)timeout.TotalSeconds} seconds.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            entry.IsAlive = false;
            entry.LatencyMs = null;
            entry.ExitIp = null;
            entry.CheckError = SummarizeError(ex);
            entry.CheckErrorDetail = ex.Message;
        }
    }

    // Periksa banyak proxy secara paralel dengan batas konkurensi.
    public static Task CheckManyAsync(
        IReadOnlyList<ProxyEntry> entries, int concurrency, TimeSpan timeout,
        IProgress<int>? progress, CancellationToken ct) =>
        CheckManyAsync(
            entries, concurrency, timeout,
            progress is null ? null : new Progress<ProxyCheckProgress>(p => progress.Report(p.Done)),
            ct);

    // Overload dengan detail entri yang baru selesai diperiksa agar UI bisa update live.
    public static async Task CheckManyAsync(
        IReadOnlyList<ProxyEntry> entries, int concurrency, TimeSpan timeout,
        IProgress<ProxyCheckProgress>? progress, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var done = 0;
        var tasks = entries.Select(async entry =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await CheckAsync(entry, timeout, ct);
            }
            finally
            {
                gate.Release();
                progress?.Report(new ProxyCheckProgress(Interlocked.Increment(ref done), entry));
            }
        });
        await Task.WhenAll(tasks);
    }

    // Ambil IP publik saat ini tanpa proxy (koneksi langsung, dijamin bypass proxy sistem).
    public static async Task<(string Ip, string Country)> GetPublicIpAsync(CancellationToken ct)
    {
        using var handler = CreateDirectHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VSocks/1.0 direct-ip");
        var body = await http.GetStringAsync(TestUrl, ct);
        return ParseIpInfo(body);
    }

    // Ambil IP publik efektif lewat proxy tertentu (dipakai untuk verifikasi exit IP setelah apply).
    public static async Task<(string Ip, string Country)> GetProxyExitIpAsync(ProxyEntry entry, CancellationToken ct)
    {
        var proxy = new WebProxy(entry.ToProxyUri());
        if (!string.IsNullOrEmpty(entry.Username))
            proxy.Credentials = new NetworkCredential(entry.Username, entry.Password ?? "");

        using var handler = new HttpClientHandler
        {
            Proxy = proxy,
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VSocks/1.0 proxy-ip");
        var body = await http.GetStringAsync(TestUrl, ct);
        return ParseIpInfo(body);
    }

    // Handler koneksi langsung yang selalu menonaktifkan proxy sistem Windows.
    public static HttpClientHandler CreateDirectHandler() => new()
    {
        Proxy = null,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All
    };

    public static (string Ip, string Country) ParseIpInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("ip_info", out var info))
        {
            var ip = info.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String
                ? q.GetString() ?? "" : "";
            var cc = info.TryGetProperty("countryCode", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() ?? "--" : "--";
            return (ip, cc);
        }
        var direct = root.TryGetProperty("ip", out var ipEl) && ipEl.ValueKind == JsonValueKind.String
            ? ipEl.GetString() ?? "" : "";
        return (direct, "--");
    }

    // Anonimitas dinilai dari header yang diteruskan proxy ke server tujuan.
    public static string DetectAnonymity(string responseJson)
    {
        var lower = responseJson.ToLowerInvariant();
        if (lower.Contains("x-forwarded-for") || lower.Contains("\"forwarded\""))
            return "Transparent";
        if (lower.Contains("via") || lower.Contains("x-proxy"))
            return "Anonymous";
        return "Elite";
    }

    // Ringkas pesan error jaringan agar kolom tabel tetap rapi dan mudah dipindai.
    public static string SummarizeError(Exception ex) => SummarizeErrorMessage(ex.Message);

    public static string SummarizeErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Connection error";

        var trimmed = message.Trim();
        var lower = trimmed.ToLowerInvariant();

        if (lower.StartsWith("http ", StringComparison.Ordinal))
        {
            if (lower.Contains("407")) return "Proxy auth required (407)";
            return trimmed;
        }
        if (lower.Contains("actively refused") || lower.Contains("connection refused"))
            return "Connection refused";
        if (lower.Contains("ssl connection could not be established") ||
            lower.Contains("authentication failed") ||
            lower.Contains("remote certificate"))
            return "SSL/TLS handshake error";
        if (lower.Contains("establishing a connection to the proxy tunnel") ||
            lower.Contains("proxy tunnel"))
            return "Proxy tunnel error";
        if (lower.Contains("socks"))
            return "SOCKS handshake error";
        if (lower.Contains("no such host") ||
            lower.Contains("name or service not known") ||
            lower.Contains("host not found"))
            return "DNS resolution failed";
        if (lower.Contains("forcibly closed") ||
            lower.Contains("ended prematurely") ||
            lower.Contains("connection reset"))
            return "Connection reset";
        if (lower.Contains("network is unreachable") ||
            lower.Contains("host is unreachable") ||
            lower.Contains("unreachable"))
            return "Host unreachable";
        if (lower.Contains("timed out") || lower.Contains("timeout"))
            return "Timeout";

        return Shorten(trimmed, 56);
    }

    private static string Shorten(string message, int maxLen = 56) =>
        message.Length <= maxLen ? message : message[..maxLen] + "...";
}
