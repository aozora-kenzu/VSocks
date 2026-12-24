using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace VSocks.Core;

// Cuplikan pengaturan proxy sistem Windows sebelum dimodifikasi VSocks agar dapat dipulihkan utuh.
public readonly record struct SystemProxySnapshot(
    bool Enabled,
    string? Server,
    string? Override,
    string? AutoConfigUrl);

// Pasang/lepas proxy sistem Windows (HKCU Internet Settings).
// Ini satu-satunya penulisan registry yang diizinkan untuk VSocks,
// dan nilai sebelumnya selalu disimpan agar bisa dipulihkan.
public static class SystemProxy
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    // Pengecualian alamat lokal agar trafik loopback/LAN tidak memutar balik ke bridge.
    public const string DefaultProxyOverride = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    public static SystemProxySnapshot Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        if (key is null) return new SystemProxySnapshot(false, null, null, null);
        var enabled = key.GetValue("ProxyEnable") is int v && v != 0;
        var server = key.GetValue("ProxyServer") as string;
        var proxyOverride = key.GetValue("ProxyOverride") as string;
        var autoConfig = key.GetValue("AutoConfigURL") as string;
        return new SystemProxySnapshot(enabled, server, proxyOverride, autoConfig);
    }

    // Pasang proxy HTTP langsung (tanpa bridge lokal). Format "host:port" didukung penuh oleh
    // Windows Settings, WinINet, Edge/Chrome, dan aplikasi .NET untuk HTTP maupun HTTPS CONNECT.
    public static void Apply(ProxyEntry entry)
    {
        var value = entry.Protocol == ProxyProtocol.Socks5
            ? $"socks={entry.Host}:{entry.Port}"
            : $"{entry.Host}:{entry.Port}";
        Write(enabled: true, server: value, proxyOverride: DefaultProxyOverride, autoConfigUrl: null);
    }

    // Pasang alamat bridge lokal HTTP->SOCKS5 / HTTP berkredensial (127.0.0.1:<port>).
    public static void ApplyLocalBridge(int port)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        Write(enabled: true, server: $"127.0.0.1:{port}", proxyOverride: DefaultProxyOverride, autoConfigUrl: null);
    }

    public static void Restore(SystemProxySnapshot snapshot) =>
        Write(snapshot.Enabled, snapshot.Server, snapshot.Override, snapshot.AutoConfigUrl);

    public static void Restore(bool enabled, string? server) =>
        Write(enabled, server, proxyOverride: null, autoConfigUrl: null, preserveOtherValues: true);

    public static void Disable() =>
        Write(enabled: false, server: null, proxyOverride: null, autoConfigUrl: null, preserveOtherValues: true);

    private static void Write(
        bool enabled,
        string? server,
        string? proxyOverride,
        string? autoConfigUrl,
        bool preserveOtherValues = false)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(KeyPath);

        key.SetValue("ProxyEnable", enabled ? 1 : 0, RegistryValueKind.DWord);
        SetOrDeleteString(key, "ProxyServer", server);

        if (!preserveOtherValues)
        {
            SetOrDeleteString(key, "ProxyOverride", proxyOverride);
            SetOrDeleteString(key, "AutoConfigURL", autoConfigUrl);
        }

        Refresh();
    }

    private static void SetOrDeleteString(RegistryKey key, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            key.DeleteValue(name, throwOnMissingValue: false);
        else
            key.SetValue(name, value, RegistryValueKind.String);
    }

    // Beri tahu WinINet agar aplikasi lain langsung memakai pengaturan baru.
    private static void Refresh()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}
