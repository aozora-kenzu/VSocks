using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VSocks.Core;

// Bridge proxy lokal HTTP/HTTPS (127.0.0.1:<port>) yang meneruskan trafik ke upstream SOCKS5
// (RFC 1928 + autentikasi RFC 1929) atau HTTP proxy berkredensial.
// Diperlukan karena Windows System Proxy (WinINet/Chromium) memperlakukan "socks=" sebagai SOCKS4
// dan tidak mendukung kredensial pada pengaturan proxy sistem.
public sealed class LocalProxyBridge : IDisposable
{
    private const int MaxHeaderBytes = 64 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly object _sync = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private volatile ProxyEntry? _upstream;
    private bool _disposed;

    public bool IsRunning
    {
        get
        {
            lock (_sync) return _listener is not null;
        }
    }

    public int Port
    {
        get
        {
            lock (_sync)
                return _listener?.LocalEndpoint is IPEndPoint ep ? ep.Port : 0;
        }
    }

    public string ListenAddress => Port > 0 ? $"127.0.0.1:{Port}" : "";

    // Menentukan apakah entri proxy perlu melewati local bridge saat dipasang ke sistem Windows.
    public static bool NeedsLocalBridge(ProxyEntry entry) =>
        entry.Protocol == ProxyProtocol.Socks5 || !string.IsNullOrEmpty(entry.Username);

    // Mulai listener loopback (atau ganti target upstream langsung bila listener sudah berjalan).
    public int Start(ProxyEntry upstream)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _upstream = upstream.Clone();

            if (_listener is not null)
                return ((IPEndPoint)_listener.LocalEndpoint).Port;

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _listener = listener;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, ct), CancellationToken.None);
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }

    public void Stop()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            _upstream = null;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        cts?.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            using var clientStream = client.GetStream();

            var upstream = _upstream;
            if (upstream is null)
            {
                await SendErrorAsync(clientStream, 503, "Service Unavailable", "No upstream proxy configured.", ct);
                return;
            }

            (string headerText, byte[] remainder)? parsed;
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(HandshakeTimeout);
                parsed = await ReadHttpHeadersAsync(clientStream, readCts.Token);
            }
            catch
            {
                return;
            }

            if (parsed is null) return;

            var (headerText, remainder) = parsed.Value;
            var lines = headerText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0])) return;

            var parts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                await SendErrorAsync(clientStream, 400, "Bad Request", "Malformed HTTP request line.", ct);
                return;
            }

            var method = parts[0];
            var target = parts[1];
            var version = parts[2];

            try
            {
                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleConnectAsync(client, clientStream, upstream, target, remainder, ct);
                }
                else
                {
                    await HandlePlainHttpAsync(client, clientStream, upstream, method, target, version, lines, remainder, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Dibatalkan saat stop atau timeout.
            }
            catch (Exception ex)
            {
                await SendErrorAsync(clientStream, 502, "Bad Gateway", ex.Message, ct);
            }
        }
    }

    private static async Task HandleConnectAsync(
        TcpClient client, NetworkStream clientStream, ProxyEntry upstream,
        string authority, byte[] remainder, CancellationToken ct)
    {
        if (!TryParseAuthority(authority, defaultPort: 443, out var targetHost, out var targetPort))
        {
            await SendErrorAsync(clientStream, 400, "Bad Request", "Invalid CONNECT target.", ct);
            return;
        }

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(HandshakeTimeout);

        TcpClient remote;
        byte[]? remoteRemainder = null;

        if (upstream.Protocol == ProxyProtocol.Socks5)
        {
            remote = await ConnectViaSocks5Async(upstream, targetHost, targetPort, handshakeCts.Token);
        }
        else
        {
            (remote, remoteRemainder) = await ConnectViaHttpProxyAsync(upstream, targetHost, targetPort, handshakeCts.Token);
        }

        using (remote)
        {
            remote.NoDelay = true;
            using var remoteStream = remote.GetStream();

            var established = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
            await clientStream.WriteAsync(established, handshakeCts.Token);
            await clientStream.FlushAsync(handshakeCts.Token);

            if (remainder.Length > 0)
                await remoteStream.WriteAsync(remainder, ct);
            if (remoteRemainder is { Length: > 0 })
                await clientStream.WriteAsync(remoteRemainder, ct);

            await RelayAsync(client, clientStream, remote, remoteStream, ct);
        }
    }

    private static async Task HandlePlainHttpAsync(
        TcpClient client, NetworkStream clientStream, ProxyEntry upstream,
        string method, string target, string version, string[] headerLines,
        byte[] remainder, CancellationToken ct)
    {
        string targetHost;
        int targetPort;
        string pathAndQuery;

        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            targetHost = uri.Host;
            targetPort = uri.Port > 0 ? uri.Port : (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
            pathAndQuery = uri.PathAndQuery;
        }
        else
        {
            var hostHeader = FindHeaderValue(headerLines, "Host");
            if (string.IsNullOrWhiteSpace(hostHeader) ||
                !TryParseAuthority(hostHeader, defaultPort: 80, out targetHost, out targetPort))
            {
                await SendErrorAsync(clientStream, 400, "Bad Request", "Missing Host header.", ct);
                return;
            }
            pathAndQuery = string.IsNullOrEmpty(target) ? "/" : target;
        }

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(HandshakeTimeout);

        if (upstream.Protocol == ProxyProtocol.Socks5)
        {
            using var remote = await ConnectViaSocks5Async(upstream, targetHost, targetPort, handshakeCts.Token);
            remote.NoDelay = true;
            using var remoteStream = remote.GetStream();

            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(pathAndQuery).Append(' ').Append(version).Append("\r\n");

            var hasHost = false;
            for (var i = 1; i < headerLines.Length; i++)
            {
                var line = headerLines[i];
                if (string.IsNullOrEmpty(line)) continue;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                if (name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                    hasHost = true;
                sb.Append(line).Append("\r\n");
            }

            if (!hasHost)
            {
                var hostVal = targetPort == 80 ? targetHost : $"{targetHost}:{targetPort}";
                sb.Append("Host: ").Append(hostVal).Append("\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");

            var reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await remoteStream.WriteAsync(reqBytes, handshakeCts.Token);
            if (remainder.Length > 0)
                await remoteStream.WriteAsync(remainder, ct);
            await remoteStream.FlushAsync(ct);

            await RelayAsync(client, clientStream, remote, remoteStream, ct);
        }
        else
        {
            using var remote = new TcpClient();
            await remote.ConnectAsync(upstream.Host, upstream.Port, handshakeCts.Token);
            remote.NoDelay = true;
            using var remoteStream = remote.GetStream();

            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(target).Append(' ').Append(version).Append("\r\n");

            for (var i = 1; i < headerLines.Length; i++)
            {
                var line = headerLines[i];
                if (string.IsNullOrEmpty(line)) continue;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                if (name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                    (name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrEmpty(upstream.Username)))
                    continue;
                sb.Append(line).Append("\r\n");
            }

            if (!string.IsNullOrEmpty(upstream.Username))
            {
                var token = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{upstream.Username}:{upstream.Password ?? ""}"));
                sb.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
            }
            sb.Append("Proxy-Connection: close\r\nConnection: close\r\n\r\n");

            var reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await remoteStream.WriteAsync(reqBytes, handshakeCts.Token);
            if (remainder.Length > 0)
                await remoteStream.WriteAsync(remainder, ct);
            await remoteStream.FlushAsync(ct);

            await RelayAsync(client, clientStream, remote, remoteStream, ct);
        }
    }

    // Handshake klien SOCKS5 (RFC 1928) beserta autentikasi username/password (RFC 1929).
    private static async Task<TcpClient> ConnectViaSocks5Async(
        ProxyEntry upstream, string targetHost, int targetPort, CancellationToken ct)
    {
        var remote = new TcpClient();
        try
        {
            await remote.ConnectAsync(upstream.Host, upstream.Port, ct);
            remote.NoDelay = true;
            var stream = remote.GetStream();

            var hasAuth = !string.IsNullOrEmpty(upstream.Username);
            byte[] greeting = hasAuth
                ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                : new byte[] { 0x05, 0x01, 0x00 };
            await stream.WriteAsync(greeting, ct);

            var choice = new byte[2];
            await ReadExactAsync(stream, choice, ct);
            if (choice[0] != 0x05)
                throw new InvalidOperationException($"Invalid SOCKS5 server version: {choice[0]}.");

            if (choice[1] == 0x02)
            {
                if (!hasAuth)
                    throw new InvalidOperationException("SOCKS5 proxy requires authentication.");

                var userBytes = Encoding.UTF8.GetBytes(upstream.Username!);
                var passBytes = Encoding.UTF8.GetBytes(upstream.Password ?? "");
                if (userBytes.Length > 255 || passBytes.Length > 255)
                    throw new InvalidOperationException("SOCKS5 credentials exceed 255 bytes.");

                var authReq = new byte[3 + userBytes.Length + passBytes.Length];
                authReq[0] = 0x01;
                authReq[1] = (byte)userBytes.Length;
                Buffer.BlockCopy(userBytes, 0, authReq, 2, userBytes.Length);
                authReq[2 + userBytes.Length] = (byte)passBytes.Length;
                Buffer.BlockCopy(passBytes, 0, authReq, 3 + userBytes.Length, passBytes.Length);

                await stream.WriteAsync(authReq, ct);

                var authResp = new byte[2];
                await ReadExactAsync(stream, authResp, ct);
                if (authResp[1] != 0x00)
                    throw new InvalidOperationException("SOCKS5 username/password authentication failed.");
            }
            else if (choice[1] != 0x00)
            {
                throw new InvalidOperationException($"SOCKS5 proxy rejected authentication methods (0x{choice[1]:X2}).");
            }

            // Susun paket CONNECT (ATYP: IPv4 / IPv6 / Domain agar resolusi DNS dilakukan di sisi proxy).
            byte[] addrPayload;
            byte atyp;
            if (IPAddress.TryParse(targetHost, out var ip))
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    atyp = 0x01;
                    addrPayload = ip.GetAddressBytes();
                }
                else
                {
                    atyp = 0x04;
                    addrPayload = ip.GetAddressBytes();
                }
            }
            else
            {
                var hostBytes = Encoding.ASCII.GetBytes(targetHost);
                if (hostBytes.Length is 0 or > 255)
                    throw new InvalidOperationException("Invalid target hostname length.");
                atyp = 0x03;
                addrPayload = new byte[1 + hostBytes.Length];
                addrPayload[0] = (byte)hostBytes.Length;
                Buffer.BlockCopy(hostBytes, 0, addrPayload, 1, hostBytes.Length);
            }

            var req = new byte[4 + addrPayload.Length + 2];
            req[0] = 0x05;
            req[1] = 0x01; // CMD = CONNECT
            req[2] = 0x00; // RSV
            req[3] = atyp;
            Buffer.BlockCopy(addrPayload, 0, req, 4, addrPayload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(4 + addrPayload.Length, 2), (ushort)targetPort);

            await stream.WriteAsync(req, ct);
            await stream.FlushAsync(ct);

            var replyHeader = new byte[4];
            await ReadExactAsync(stream, replyHeader, ct);
            if (replyHeader[0] != 0x05)
                throw new InvalidOperationException("Invalid SOCKS5 connect reply.");
            if (replyHeader[1] != 0x00)
                throw new InvalidOperationException($"SOCKS5 connect failed ({DescribeSocks5Reply(replyHeader[1])}).");

            // Baca sisa BND.ADDR + BND.PORT agar stream siap untuk data payload.
            int remainingBytes;
            switch (replyHeader[3])
            {
                case 0x01: // IPv4
                    remainingBytes = 4 + 2;
                    break;
                case 0x04: // IPv6
                    remainingBytes = 16 + 2;
                    break;
                case 0x03: // Domain
                    var lenBuf = new byte[1];
                    await ReadExactAsync(stream, lenBuf, ct);
                    remainingBytes = lenBuf[0] + 2;
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported SOCKS5 reply address type 0x{replyHeader[3]:X2}.");
            }

            var drain = new byte[remainingBytes];
            await ReadExactAsync(stream, drain, ct);
            return remote;
        }
        catch
        {
            remote.Dispose();
            throw;
        }
    }

    // Tunnel CONNECT melalui upstream HTTP proxy (mendukung Basic Proxy-Authorization).
    private static async Task<(TcpClient Client, byte[] Remainder)> ConnectViaHttpProxyAsync(
        ProxyEntry upstream, string targetHost, int targetPort, CancellationToken ct)
    {
        var remote = new TcpClient();
        try
        {
            await remote.ConnectAsync(upstream.Host, upstream.Port, ct);
            remote.NoDelay = true;
            var stream = remote.GetStream();

            var authority = targetHost.Contains(':') ? $"[{targetHost}]:{targetPort}" : $"{targetHost}:{targetPort}";
            var sb = new StringBuilder();
            sb.Append("CONNECT ").Append(authority).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(authority).Append("\r\n");
            if (!string.IsNullOrEmpty(upstream.Username))
            {
                var token = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{upstream.Username}:{upstream.Password ?? ""}"));
                sb.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
            }
            sb.Append("Proxy-Connection: Keep-Alive\r\n\r\n");

            await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
            await stream.FlushAsync(ct);

            var resp = await ReadHttpHeadersAsync(stream, ct);
            if (resp is null)
                throw new InvalidOperationException("Upstream HTTP proxy closed connection during CONNECT.");

            var firstLine = resp.Value.HeaderText.Split("\r\n", 2)[0];
            var statusParts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out var code) || code < 200 || code >= 300)
                throw new InvalidOperationException($"Upstream HTTP proxy rejected CONNECT ({firstLine}).");

            return (remote, resp.Value.Remainder);
        }
        catch
        {
            remote.Dispose();
            throw;
        }
    }

    private static async Task RelayAsync(
        TcpClient client, NetworkStream clientStream,
        TcpClient remote, NetworkStream remoteStream, CancellationToken ct)
    {
        var c2r = PumpAsync(clientStream, remoteStream, remote, ct);
        var r2c = PumpAsync(remoteStream, clientStream, client, ct);
        await Task.WhenAll(c2r, r2c);
    }

    private static async Task PumpAsync(NetworkStream source, NetworkStream destination, TcpClient destClient, CancellationToken ct)
    {
        try
        {
            await source.CopyToAsync(destination, 16384, ct);
        }
        catch
        {
            // Koneksi ditutup salah satu sisi; normal saat EOF/reset.
        }
        finally
        {
            try { destClient.Client.Shutdown(SocketShutdown.Send); } catch { }
        }
    }

    private static async Task<(string HeaderText, byte[] Remainder)?> ReadHttpHeadersAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();

        while (ms.Length < MaxHeaderBytes)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0) return null;
            ms.Write(buffer, 0, n);

            var data = ms.GetBuffer();
            var total = (int)ms.Length;
            var markerIdx = FindHeaderEnd(data, total);
            if (markerIdx >= 0)
            {
                var headerText = Encoding.ASCII.GetString(data, 0, markerIdx);
                var bodyOffset = markerIdx + 4;
                var remLen = total - bodyOffset;
                var remainder = remLen > 0 ? data.AsSpan(bodyOffset, remLen).ToArray() : Array.Empty<byte>();
                return (headerText, remainder);
            }
        }

        throw new InvalidOperationException("HTTP header exceeded maximum size.");
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' &&
                buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n == 0)
                throw new EndOfStreamException("Unexpected EOF from upstream proxy.");
            offset += n;
        }
    }

    private static async Task SendErrorAsync(
        NetworkStream stream, int code, string reason, string body, CancellationToken ct)
    {
        try
        {
            var text = $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nConnection: close\r\n\r\n{body}\r\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            await stream.FlushAsync(ct);
        }
        catch
        {
            // Abaikan bila klien sudah menutup koneksi.
        }
    }

    private static string? FindHeaderValue(string[] lines, string headerName)
    {
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (line[..colon].Trim().Equals(headerName, StringComparison.OrdinalIgnoreCase))
                return line[(colon + 1)..].Trim();
        }
        return null;
    }

    public static bool TryParseAuthority(string authority, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(authority)) return false;

        var trimmed = authority.Trim();
        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            if (close <= 1) return false;
            host = trimmed[1..close];
            if (close + 1 < trimmed.Length)
            {
                if (trimmed[close + 1] != ':' ||
                    !int.TryParse(trimmed[(close + 2)..], out port) ||
                    port is < 1 or > 65535)
                    return false;
            }
            return !string.IsNullOrWhiteSpace(host);
        }

        var colon = trimmed.LastIndexOf(':');
        if (colon > 0 && trimmed.IndexOf(':') == colon)
        {
            host = trimmed[..colon].Trim();
            if (!int.TryParse(trimmed[(colon + 1)..], out port) || port is < 1 or > 65535)
                return false;
            return !string.IsNullOrWhiteSpace(host);
        }

        host = trimmed;
        return !string.IsNullOrWhiteSpace(host);
    }

    private static string DescribeSocks5Reply(byte rep) => rep switch
    {
        0x01 => "general SOCKS server failure",
        0x02 => "connection not allowed by ruleset",
        0x03 => "network unreachable",
        0x04 => "host unreachable",
        0x05 => "connection refused",
        0x06 => "TTL expired",
        0x07 => "command not supported",
        0x08 => "address type not supported",
        _ => $"error 0x{rep:X2}"
    };
}
