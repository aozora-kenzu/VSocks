using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VSocks.Core;

// Hasil pemeriksaan rilis terbaru di GitHub Releases.
public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string? LatestTag,
    string? ExeDownloadUrl,
    string? Sha256DownloadUrl,
    string? ReleasePageUrl,
    string Message);

// Layanan cek rilis otomatis/manual, unduh portable .exe + verifikasi SHA-256,
// serta penggantian biner aman tanpa menyentuh folder data/.
public static class UpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/aozora-kenzu/VSocks/releases/latest";

    public static async Task<UpdateCheckResult> CheckLatestAsync(string currentVersion, CancellationToken ct)
    {
        using var handler = ProxyChecker.CreateDirectHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"VSocks/{currentVersion} update-check");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var json = await http.GetStringAsync(LatestReleaseApiUrl, ct);
        return ParseReleaseJson(json, currentVersion);
    }

    public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString()?.Trim()
            : null;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
            ? urlEl.GetString()?.Trim()
            : null;

        if (string.IsNullOrWhiteSpace(tag))
        {
            return new UpdateCheckResult(
                false, currentVersion, null, null, null, htmlUrl,
                "No release information available.");
        }

        string? exeUrl = null;
        string? shaUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                var name = asset.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()?.Trim() ?? ""
                    : "";
                var dl = asset.TryGetProperty("browser_download_url", out var dlEl) && dlEl.ValueKind == JsonValueKind.String
                    ? dlEl.GetString()?.Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(dl)) continue;

                if (name.Equals("VSocks.exe", StringComparison.OrdinalIgnoreCase))
                    exeUrl = dl;
                else if (name.Equals("VSocks.exe.sha256", StringComparison.OrdinalIgnoreCase))
                    shaUrl = dl;
            }
        }

        var isNewer = IsNewerVersion(currentVersion, tag);
        var msg = isNewer
            ? $"New version {tag} is available (you run v{NormalizeVersionText(currentVersion)})."
            : $"You are up to date (v{NormalizeVersionText(currentVersion)}, latest {tag}).";

        return new UpdateCheckResult(isNewer, currentVersion, tag, exeUrl, shaUrl, htmlUrl, msg);
    }

    public static bool IsNewerVersion(string currentVersion, string latestTag)
    {
        var cur = TryParseSemVer(currentVersion);
        var lat = TryParseSemVer(latestTag);
        if (cur is null || lat is null)
            return !string.Equals(NormalizeVersionText(currentVersion), NormalizeVersionText(latestTag), StringComparison.OrdinalIgnoreCase);
        return lat > cur;
    }

    public static string? ExtractSha256Hex(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var token = content.Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (token is null || token.Length != 64) return null;
        foreach (var c in token)
        {
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return null;
        }
        return token.ToLowerInvariant();
    }

    // Unduh biner rilis terbaru ke folder data/updates/ dan verifikasi hash SHA-256 bila tersedia.
    public static async Task<string> DownloadAndVerifyAsync(
        UpdateCheckResult update,
        string dataDirectory,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(update.ExeDownloadUrl))
            throw new InvalidOperationException("Release does not include a portable VSocks.exe asset.");

        var updatesDir = Path.Combine(dataDirectory, "updates");
        Directory.CreateDirectory(updatesDir);
        var stagedExe = Path.Combine(updatesDir, "VSocks.new.exe");

        using var handler = ProxyChecker.CreateDirectHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"VSocks/{update.CurrentVersion} updater");

        progress?.Report($"Downloading {update.LatestTag}...");
        using (var resp = await http.GetAsync(update.ExeDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(stagedExe);
            await src.CopyToAsync(dst, ct);
        }

        if (!string.IsNullOrWhiteSpace(update.Sha256DownloadUrl))
        {
            progress?.Report("Verifying SHA-256 checksum...");
            var shaText = await http.GetStringAsync(update.Sha256DownloadUrl, ct);
            var expected = ExtractSha256Hex(shaText)
                ?? throw new InvalidOperationException("Invalid .sha256 checksum format in release.");
            var actual = await ComputeFileSha256Async(stagedExe, ct);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(stagedExe); } catch { }
                throw new InvalidOperationException("SHA-256 verification failed. Update aborted.");
            }
        }

        progress?.Report("Update verified. Restarting VSocks...");
        return stagedExe;
    }

    // Jalankan skrip pembantu PowerShell tersembunyi untuk mengganti .exe secara aman
    // setelah proses lama keluar, tanpa menyentuh folder data/.
    public static void LaunchSwapScript(string stagedExePath, string targetExePath, int currentPid, string dataDirectory)
    {
        var updatesDir = Path.Combine(dataDirectory, "updates");
        Directory.CreateDirectory(updatesDir);
        var scriptPath = Path.Combine(updatesDir, "apply-update.ps1");

        // Skrip wajib ASCII-only + CRLF; melakukan backup + rollback bila gagal.
        var script = string.Join("\r\n", new[]
        {
            "param(",
            "    [int]$OldPid,",
            "    [string]$StagedExe,",
            "    [string]$TargetExe",
            ")",
            "$ErrorActionPreference = 'Stop'",
            "$backupExe = $TargetExe + '.bak'",
            "$deadline = (Get-Date).AddSeconds(30)",
            "while ((Get-Date) -lt $deadline) {",
            "    if (-not (Get-Process -Id $OldPid -ErrorAction SilentlyContinue)) { break }",
            "    Start-Sleep -Milliseconds 250",
            "}",
            "Start-Sleep -Milliseconds 350",
            "try {",
            "    if (Test-Path -LiteralPath $backupExe) { Remove-Item -LiteralPath $backupExe -Force }",
            "    if (Test-Path -LiteralPath $TargetExe) { Move-Item -LiteralPath $TargetExe -Destination $backupExe -Force }",
            "    Move-Item -LiteralPath $StagedExe -Destination $TargetExe -Force",
            "    Start-Process -FilePath $TargetExe -ArgumentList '--updated'",
            "    Start-Sleep -Milliseconds 800",
            "    if (Test-Path -LiteralPath $backupExe) { Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue }",
            "} catch {",
            "    if ((Test-Path -LiteralPath $backupExe) -and -not (Test-Path -LiteralPath $TargetExe)) {",
            "        Move-Item -LiteralPath $backupExe -Destination $TargetExe -Force -ErrorAction SilentlyContinue",
            "    }",
            "    if (Test-Path -LiteralPath $TargetExe) {",
            "        Start-Process -FilePath $TargetExe",
            "    }",
            "} finally {",
            "    Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue",
            "}",
            ""
        });

        File.WriteAllText(scriptPath, script, Encoding.ASCII);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-OldPid");
        psi.ArgumentList.Add(currentPid.ToString());
        psi.ArgumentList.Add("-StagedExe");
        psi.ArgumentList.Add(stagedExePath);
        psi.ArgumentList.Add("-TargetExe");
        psi.ArgumentList.Add(targetExePath);

        Process.Start(psi);
    }

    public static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string NormalizeVersionText(string raw) =>
        raw.Trim().TrimStart('v', 'V');

    private static Version? TryParseSemVer(string raw)
    {
        var clean = NormalizeVersionText(raw);
        var dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        var plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];
        return Version.TryParse(clean, out var v) ? v : null;
    }
}
