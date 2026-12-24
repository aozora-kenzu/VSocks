using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using VSocks.Core;
using Xunit;

namespace VSocks.Core.Tests;

public class CoreTests
{
    [Fact]
    public void ParseAkzApi_ReadsValidEntriesAndSkipsInvalid()
    {
        const string json = """
        {"count":5,"proxies":[
          {"host":"31.56.65.108","port":80,"protocol":"http","country":"US","latency_ms":140,"anonymity":"elite","exit_ip":"31.56.65.108","source":"upstream-a"},
          {"host":"189.231.70.151","port":"1080","protocol":"socks5","country":"id","latency_ms":682,"anonymity":"anonymous","exit_ip":"189.231.70.151","source":"upstream-b"},
          {"host":"10.0.0.3","port":70000,"protocol":"http","country":"SG"},
          {"host":"10.0.0.4","port":1080,"protocol":"socks4","country":"US"},
          {"host":"","port":8080,"protocol":"http","country":"US"}
        ]}
        """;
        var list = ProxySources.ParseAkzApi(json);
        Assert.Equal(2, list.Count);

        Assert.Equal("31.56.65.108", list[0].Host);
        Assert.Equal(80, list[0].Port);
        Assert.Equal(ProxyProtocol.Http, list[0].Protocol);
        Assert.Equal("US", list[0].Country);
        Assert.Equal(140, list[0].LatencyMs);
        Assert.Equal("Elite", list[0].Anonymity);
        Assert.Equal("31.56.65.108", list[0].ExitIp);
        Assert.True(list[0].IsAlive);
        Assert.Equal(ProxySources.DefaultSourceName, list[0].Source);

        Assert.Equal("189.231.70.151", list[1].Host);
        Assert.Equal(1080, list[1].Port);
        Assert.Equal(ProxyProtocol.Socks5, list[1].Protocol);
        Assert.Equal("ID", list[1].Country);
        Assert.Equal(682, list[1].LatencyMs);
        Assert.Equal("Anonymous", list[1].Anonymity);
    }

    [Fact]
    public void ParseAkzApi_FiltersByProtocolAndCountry()
    {
        const string json = """
        {"count":3,"proxies":[
          {"host":"1.1.1.1","port":80,"protocol":"http","country":"ID","latency_ms":120,"anonymity":"elite"},
          {"host":"2.2.2.2","port":1080,"protocol":"socks5","country":"ID","latency_ms":210,"anonymity":"elite"},
          {"host":"3.3.3.3","port":1080,"protocol":"socks5","country":"US","latency_ms":95,"anonymity":"anonymous"}
        ]}
        """;

        var idSocks = ProxySources.ParseAkzApi(json, ProxyProtocol.Socks5, "id");
        Assert.Single(idSocks);
        Assert.Equal("2.2.2.2", idSocks[0].Host);

        var allSocks = ProxySources.ParseAkzApi(json, ProxyProtocol.Socks5, "all");
        Assert.Equal(2, allSocks.Count);

        var idAll = ProxySources.ParseAkzApi(json, null, "ID");
        Assert.Equal(2, idAll.Count);
    }

    [Fact]
    public void ParseIpInfo_ReadsMyIpShape()
    {
        const string json = """{"ok":true,"ip_info":{"query":"203.0.113.7","countryCode":"ID"}}""";
        var (ip, country) = ProxyChecker.ParseIpInfo(json);
        Assert.Equal("203.0.113.7", ip);
        Assert.Equal("ID", country);
    }

    [Theory]
    [InlineData("""{"headers":{"x-forwarded-for":"1.1.1.1"}}""", "Transparent")]
    [InlineData("""{"headers":{"via":"1.1 proxy"}}""", "Anonymous")]
    [InlineData("""{"headers":{"host":"example.com"}}""", "Elite")]
    public void DetectAnonymity_ClassifiesHeaders(string json, string expected)
    {
        Assert.Equal(expected, ProxyChecker.DetectAnonymity(json));
    }

    [Fact]
    public void ProxyChecker_CreateDirectHandler_DisablesSystemProxy()
    {
        using var handler = ProxyChecker.CreateDirectHandler();
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
    }

    [Fact]
    public void SettingsStore_RoundTripsSettingsAndProtectsPasswordWithDpapi()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsocks-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            var settings = new AppSettings { HideDead = true, ProtocolFilter = "Socks5" };
            settings.Favorites.Add(new ProxyEntry { Host = "1.2.3.4", Port = 1080, IsFavorite = true });
            settings.ManualProxies.Add(new ProxyEntry
            {
                Host = "5.6.7.8",
                Port = 1081,
                Protocol = ProxyProtocol.Socks5,
                Username = "alice",
                Password = "s3cr3t-password!",
                Source = "Manual"
            });
            store.SaveSettings(settings);

            var rawJson = File.ReadAllText(Path.Combine(store.DataDirectory, "settings.json"));
            Assert.DoesNotContain("s3cr3t-password!", rawJson);
            Assert.Contains("dpapi:", rawJson);

            var loaded = new SettingsStore(dir).LoadSettings();
            Assert.True(loaded.HideDead);
            Assert.Equal("Socks5", loaded.ProtocolFilter);
            Assert.Single(loaded.Favorites);
            Assert.Equal("1.2.3.4", loaded.Favorites[0].Host);
            Assert.Single(loaded.ManualProxies);
            Assert.Equal("s3cr3t-password!", loaded.ManualProxies[0].Password);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStore_MigratesLegacyPlaintextPasswordAndInvalidSchema()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsocks-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            var legacyJson = """
            {
              "ProtocolFilter": "InvalidProto",
              "ManualProxies": [
                { "Host": "9.8.7.6", "Port": 1080, "Protocol": 1, "Username": "bob", "Password": "legacy-plain-secret", "Source": "Manual" },
                { "Host": "", "Port": 99999, "Protocol": 1 }
              ]
            }
            """;
            var settingsPath = Path.Combine(store.DataDirectory, "settings.json");
            File.WriteAllText(settingsPath, legacyJson);

            var loaded = store.LoadSettings();
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal("All", loaded.ProtocolFilter);
            Assert.Single(loaded.ManualProxies);
            Assert.Equal("legacy-plain-secret", loaded.ManualProxies[0].Password);

            // Pastikan file di disk sudah dimigrasi ke DPAPI tanpa plaintext.
            var migratedJson = File.ReadAllText(settingsPath);
            Assert.DoesNotContain("legacy-plain-secret", migratedJson);
            Assert.Contains("dpapi:", migratedJson);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WindowBoundsHelper_ClampsOffScreenWindowToPrimaryMonitor()
    {
        var primary = new ScreenBounds(0, 0, 1920, 1040);
        var secondary = new ScreenBounds(1920, 0, 1920, 1040);
        var screens = new[] { primary, secondary };

        // Posisi di luar semua monitor (misal monitor ke-3 dilepas).
        var offScreen = new WindowState { X = 4500, Y = 2000, Width = 1180, Height = 760 };
        var clamped = WindowBoundsHelper.ClampToScreens(offScreen, 900, 560, screens, primary);
        Assert.InRange(clamped.X, primary.X, primary.Right - 900);
        Assert.InRange(clamped.Y, primary.Y, primary.Bottom - 560);
        Assert.Equal(1180, clamped.Width);
        Assert.Equal(760, clamped.Height);

        // Posisi valid di monitor sekunder harus dipertahankan.
        var onSecondary = new WindowState { X = 2100, Y = 120, Width = 1100, Height = 700 };
        var kept = WindowBoundsHelper.ClampToScreens(onSecondary, 900, 560, screens, primary);
        Assert.Equal(2100, kept.X);
        Assert.Equal(120, kept.Y);
    }

    [Fact]
    public void ProxyEntry_DisplayHelpers_FormatFavoriteIconAndError()
    {
        var dead = new ProxyEntry
        {
            Host = "1.2.3.4",
            Port = 1080,
            Protocol = ProxyProtocol.Socks5,
            IsFavorite = true,
            IsAlive = false,
            CheckError = "Connection refused",
            CheckErrorDetail = "No connection could be made because the target machine actively refused it. (1.2.3.4:1080)"
        };
        Assert.Equal("socks5://1.2.3.4:1080/", dead.ToProxyUri().ToString());
        Assert.Equal("★", dead.FavoriteIcon);
        Assert.Equal("Dead", dead.LatencyDisplay);
        Assert.Equal("Connection refused", dead.ExitOrErrorDisplay);
        Assert.Contains("actively refused", dead.ExitOrErrorTooltip);
        Assert.True(dead.HasCheckError);

        var alive = new ProxyEntry
        {
            Host = "1.2.3.5",
            Port = 8080,
            IsFavorite = false,
            IsAlive = true,
            LatencyMs = 85,
            ExitIp = "203.0.113.10"
        };
        Assert.Equal("", alive.FavoriteIcon);
        Assert.Equal("85 ms", alive.LatencyDisplay);
        Assert.Equal("203.0.113.10", alive.ExitOrErrorDisplay);
        Assert.Equal("203.0.113.10", alive.ExitOrErrorTooltip);
        Assert.False(alive.HasCheckError);
    }

    [Theory]
    [InlineData("No connection could be made because the target machine actively refused it. (82.144.219.59:1081)", "Connection refused")]
    [InlineData("The SSL connection could not be established, see inner exception.", "SSL/TLS handshake error")]
    [InlineData("An error occurred while establishing a connection to the proxy tunnel.", "Proxy tunnel error")]
    [InlineData("No such host is known. (proxy.invalid:1080)", "DNS resolution failed")]
    [InlineData("HTTP 403", "HTTP 403")]
    [InlineData("HTTP 407", "Proxy auth required (407)")]
    public void ProxyChecker_SummarizeErrorMessage_ShortensVerboseNetworkErrors(string raw, string expected)
    {
        Assert.Equal(expected, ProxyChecker.SummarizeErrorMessage(raw));
    }

    [Fact]
    public void LocalProxyBridge_NeedsLocalBridge_IdentifiesSocks5AndAuthenticatedHttp()
    {
        Assert.True(LocalProxyBridge.NeedsLocalBridge(new ProxyEntry { Protocol = ProxyProtocol.Socks5 }));
        Assert.True(LocalProxyBridge.NeedsLocalBridge(new ProxyEntry { Protocol = ProxyProtocol.Http, Username = "user" }));
        Assert.False(LocalProxyBridge.NeedsLocalBridge(new ProxyEntry { Protocol = ProxyProtocol.Http }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalProxyBridge_TunnelsConnectAndPlainHttpOverMockSocks5(bool requireAuth)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loopback = IPAddress.Loopback.ToString();

        // 1. Jalankan target TCP/HTTP tiruan di loopback.
        using var targetServer = new TcpListener(IPAddress.Loopback, 0);
        targetServer.Start();
        var targetPort = ((IPEndPoint)targetServer.LocalEndpoint).Port;
        var targetTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient conn;
                try { conn = await targetServer.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (conn)
                    using (var s = conn.GetStream())
                    {
                        var buf = new byte[1024];
                        var n = await s.ReadAsync(buf, cts.Token);
                        var req = Encoding.ASCII.GetString(buf, 0, n);
                        if (req.StartsWith("PING", StringComparison.Ordinal))
                        {
                            await s.WriteAsync("PONG-TUNNEL"u8.ToArray(), cts.Token);
                        }
                        else
                        {
                            var body = "hello-via-socks5";
                            var resp = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(resp), cts.Token);
                        }
                        await s.FlushAsync(cts.Token);
                    }
                }, CancellationToken.None);
            }
        }, CancellationToken.None);

        // 2. Jalankan server SOCKS5 tiruan (mendukung No Auth & RFC 1929 Username/Password).
        using var socksServer = new TcpListener(IPAddress.Loopback, 0);
        socksServer.Start();
        var socksPort = ((IPEndPoint)socksServer.LocalEndpoint).Port;
        var socksTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await socksServer.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var s = client.GetStream())
                    {
                        var hdr = new byte[2];
                        await s.ReadExactlyAsync(hdr, cts.Token);
                        var methods = new byte[hdr[1]];
                        await s.ReadExactlyAsync(methods, cts.Token);

                        if (requireAuth)
                        {
                            await s.WriteAsync(new byte[] { 0x05, 0x02 }, cts.Token);
                            var authHdr = new byte[2];
                            await s.ReadExactlyAsync(authHdr, cts.Token);
                            var userBuf = new byte[authHdr[1]];
                            await s.ReadExactlyAsync(userBuf, cts.Token);
                            var passLenBuf = new byte[1];
                            await s.ReadExactlyAsync(passLenBuf, cts.Token);
                            var passBuf = new byte[passLenBuf[0]];
                            await s.ReadExactlyAsync(passBuf, cts.Token);

                            var ok = Encoding.UTF8.GetString(userBuf) == "alice" &&
                                     Encoding.UTF8.GetString(passBuf) == "pass123";
                            await s.WriteAsync(new byte[] { 0x01, ok ? (byte)0x00 : (byte)0x01 }, cts.Token);
                            if (!ok) return;
                        }
                        else
                        {
                            await s.WriteAsync(new byte[] { 0x05, 0x00 }, cts.Token);
                        }

                        var reqHdr = new byte[4];
                        await s.ReadExactlyAsync(reqHdr, cts.Token);
                        string destHost;
                        if (reqHdr[3] == 0x01)
                        {
                            var ipBytes = new byte[4];
                            await s.ReadExactlyAsync(ipBytes, cts.Token);
                            destHost = new IPAddress(ipBytes).ToString();
                        }
                        else
                        {
                            var lenBuf = new byte[1];
                            await s.ReadExactlyAsync(lenBuf, cts.Token);
                            var domainBytes = new byte[lenBuf[0]];
                            await s.ReadExactlyAsync(domainBytes, cts.Token);
                            destHost = Encoding.ASCII.GetString(domainBytes);
                        }
                        var portBuf = new byte[2];
                        await s.ReadExactlyAsync(portBuf, cts.Token);
                        var destPort = BinaryPrimitives.ReadUInt16BigEndian(portBuf);

                        using var dest = new TcpClient();
                        await dest.ConnectAsync(destHost, destPort, cts.Token);
                        using var ds = dest.GetStream();

                        await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 }, cts.Token);
                        await s.FlushAsync(cts.Token);

                        var a = s.CopyToAsync(ds, cts.Token);
                        var b = ds.CopyToAsync(s, cts.Token);
                        await Task.WhenAny(a, b);
                    }
                }, CancellationToken.None);
            }
        }, CancellationToken.None);

        // 3. Jalankan LocalProxyBridge mengarah ke server SOCKS5 tiruan.
        using var bridge = new LocalProxyBridge();
        var upstream = new ProxyEntry
        {
            Host = loopback,
            Port = socksPort,
            Protocol = ProxyProtocol.Socks5,
            Username = requireAuth ? "alice" : null,
            Password = requireAuth ? "pass123" : null
        };
        var bridgePort = bridge.Start(upstream);
        Assert.InRange(bridgePort, 1, 65535);

        // Uji 1: HTTP CONNECT tunnel melalui bridge lokal ke target TCP.
        using (var probe = new TcpClient())
        {
            await probe.ConnectAsync(IPAddress.Loopback, bridgePort, cts.Token);
            using var ps = probe.GetStream();
            var connectReq = $"CONNECT {loopback}:{targetPort} HTTP/1.1\r\nHost: {loopback}:{targetPort}\r\n\r\n";
            await ps.WriteAsync(Encoding.ASCII.GetBytes(connectReq), cts.Token);

            var respBuf = new byte[256];
            var n = await ps.ReadAsync(respBuf, cts.Token);
            var statusLine = Encoding.ASCII.GetString(respBuf, 0, n);
            Assert.Contains("200 Connection Established", statusLine);

            await ps.WriteAsync("PING"u8.ToArray(), cts.Token);
            var pongBuf = new byte[64];
            var pn = await ps.ReadAsync(pongBuf, cts.Token);
            Assert.Equal("PONG-TUNNEL", Encoding.ASCII.GetString(pongBuf, 0, pn));
        }

        // Uji 2: Plain HTTP GET melalui HttpClient dengan WebProxy menunjuk ke bridge lokal.
        var proxyUri = new UriBuilder("http", loopback, bridgePort).Uri;
        var targetUri = new UriBuilder("http", loopback, targetPort, "/test").Uri;
        using (var handler = new HttpClientHandler
        {
            Proxy = new WebProxy(proxyUri),
            UseProxy = true
        })
        using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) })
        {
            var text = await http.GetStringAsync(targetUri, cts.Token);
            Assert.Equal("hello-via-socks5", text);
        }

        cts.Cancel();
        bridge.Stop();
        targetServer.Stop();
        socksServer.Stop();
        await Task.WhenAll(targetTask, socksTask);
    }

    [Fact]
    public void UpdateService_ParsesReleaseAndComparesVersionsAndSha256()
    {
        const string json = """
        {
          "tag_name": "v1.1.0",
          "html_url": "https://example.invalid/releases/v1.1.0",
          "assets": [
            { "name": "VSocks.exe", "browser_download_url": "https://example.invalid/VSocks.exe" },
            { "name": "VSocks.exe.sha256", "browser_download_url": "https://example.invalid/VSocks.exe.sha256" }
          ]
        }
        """;

        var newer = UpdateService.ParseReleaseJson(json, "1.0.0");
        Assert.True(newer.IsUpdateAvailable);
        Assert.Equal("v1.1.0", newer.LatestTag);
        Assert.Equal("https://example.invalid/VSocks.exe", newer.ExeDownloadUrl);
        Assert.Equal("https://example.invalid/VSocks.exe.sha256", newer.Sha256DownloadUrl);

        var same = UpdateService.ParseReleaseJson(json, "1.1.0");
        Assert.False(same.IsUpdateAvailable);

        var hex = "22c25051346536f0ea05b9df20f303654807e114edf4bd378f960c5670a6e95a";
        Assert.Equal(hex, UpdateService.ExtractSha256Hex($"{hex}  VSocks.exe\r\n"));
        Assert.Null(UpdateService.ExtractSha256Hex("not-a-valid-sha256"));
    }

    [Fact]
    public void SecretRedactor_MasksRegisteredSecretsInLogText()
    {
        var redactor = new SecretRedactor();
        redactor.Register("MySuperSecret!42");

        var sanitized = redactor.Redact("Proxy auth failed for user:MySuperSecret!42@10.0.0.1");
        Assert.DoesNotContain("MySuperSecret!42", sanitized);
        Assert.Contains("[REDACTED]", sanitized);
    }
}
