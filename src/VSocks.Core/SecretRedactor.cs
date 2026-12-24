namespace VSocks.Core;

// Penyaring otomatis kredensial/rahasia agar password proxy tidak pernah bocor ke Live Logs atau file log.
public sealed class SecretRedactor
{
    private readonly object _sync = new();
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

    public void Register(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 3) return;
        lock (_sync) _secrets.Add(secret);
    }

    public string Redact(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";

        string[] snapshot;
        lock (_sync)
        {
            if (_secrets.Count == 0) return message;
            snapshot = _secrets.OrderByDescending(s => s.Length).ToArray();
        }

        var result = message;
        foreach (var secret in snapshot)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
                result = result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        }
        return result;
    }
}
