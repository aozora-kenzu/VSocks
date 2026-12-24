using System.Text.Json;

namespace VSocks.Core;

// Pengambil daftar proxy gratis dari API AKZ Team (https://proxy.akzteam.com/api/v1/proxies).
// Parser dipisah sebagai fungsi statis supaya mudah diuji unit.
public static class ProxySources
{
    public const string ApiUrl = "https://proxy.akzteam.com/api/v1/proxies";
    public const string DefaultSourceName = "AKZ Proxy";

    private static readonly HttpClient Http = new(ProxyChecker.CreateDirectHandler())
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static ProxySources()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("VSocks/1.0 (+https://github.com/aozora-kenzu/VSocks)");
    }

    public static async Task<List<ProxyEntry>> FetchAllAsync(
        ProxyProtocol? protocol, string country, CancellationToken ct)
    {
        var json = await Http.GetStringAsync(ApiUrl, ct);
        var results = ParseAkzApi(json, protocol, country);

        // Hilangkan duplikat berdasarkan protokol + host + port.
        return results
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    // Format AKZ Proxy API:
    // { "count": 796, "proxies": [ { host, port, protocol, country, latency_ms, anonymity, exit_ip, source, checked_at } ] }
    public static List<ProxyEntry> ParseAkzApi(
        string json, ProxyProtocol? protocolFilter = null, string? countryFilter = null)
    {
        var list = new List<ProxyEntry>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("proxies", out var proxies) ||
            proxies.ValueKind != JsonValueKind.Array)
            return list;

        var filterCountry = !string.IsNullOrWhiteSpace(countryFilter) &&
                            !countryFilter.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
            ? countryFilter.Trim().ToUpperInvariant()
            : null;

        foreach (var item in proxies.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var host = item.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String
                ? hostEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(host)) continue;

            if (!TryParsePort(item, out var port)) continue;
            if (!TryParseProtocol(item, out var protocol)) continue;

            if (protocolFilter is ProxyProtocol requiredProto && protocol != requiredProto)
                continue;

            var country = item.TryGetProperty("country", out var ccEl) && ccEl.ValueKind == JsonValueKind.String
                ? ccEl.GetString()?.Trim().ToUpperInvariant()
                : null;
            if (string.IsNullOrWhiteSpace(country)) country = "--";

            if (filterCountry is not null && !country.Equals(filterCountry, StringComparison.OrdinalIgnoreCase))
                continue;

            var anonymity = item.TryGetProperty("anonymity", out var anEl) && anEl.ValueKind == JsonValueKind.String
                ? NormalizeAnonymity(anEl.GetString())
                : null;

            long? latencyMs = null;
            if (item.TryGetProperty("latency_ms", out var latEl))
            {
                if (latEl.ValueKind == JsonValueKind.Number && latEl.TryGetInt64(out var ms) && ms >= 0)
                    latencyMs = ms;
                else if (latEl.ValueKind == JsonValueKind.String &&
                         long.TryParse(latEl.GetString()?.Trim(), out var parsedMs) && parsedMs >= 0)
                    latencyMs = parsedMs;
            }

            var exitIp = item.TryGetProperty("exit_ip", out var exitEl) && exitEl.ValueKind == JsonValueKind.String
                ? exitEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(exitIp)) exitIp = null;

            // API mengembalikan proxy yang sudah diverifikasi server; tandai hidup bila membawa latency/exit IP.
            bool? isAlive = latencyMs.HasValue || exitIp is not null ? true : null;

            list.Add(new ProxyEntry
            {
                Host = host,
                Port = port,
                Protocol = protocol,
                Country = country,
                Anonymity = anonymity,
                LatencyMs = latencyMs,
                ExitIp = exitIp,
                IsAlive = isAlive,
                Source = DefaultSourceName
            });
        }

        return list;
    }

    private static bool TryParsePort(JsonElement item, out int port)
    {
        port = 0;
        if (!item.TryGetProperty("port", out var portEl))
            return false;

        var ok = portEl.ValueKind switch
        {
            JsonValueKind.Number => portEl.TryGetInt32(out port),
            JsonValueKind.String => int.TryParse(portEl.GetString()?.Trim(), out port),
            _ => false
        };

        return ok && port is >= 1 and <= 65535;
    }

    private static bool TryParseProtocol(JsonElement item, out ProxyProtocol protocol)
    {
        protocol = ProxyProtocol.Http;
        if (!item.TryGetProperty("protocol", out var protoEl) || protoEl.ValueKind != JsonValueKind.String)
            return false;

        var raw = protoEl.GetString()?.Trim();
        if (string.Equals(raw, "http", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ProxyProtocol.Http;
            return true;
        }
        if (string.Equals(raw, "socks5", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ProxyProtocol.Socks5;
            return true;
        }
        return false;
    }

    private static string? NormalizeAnonymity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "elite" => "Elite",
            "anonymous" => "Anonymous",
            "transparent" => "Transparent",
            var other => char.ToUpperInvariant(other[0]) + other[1..]
        };
    }
}
