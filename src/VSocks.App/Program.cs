using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Avalonia;

namespace VSocks.App;

internal static class Program
{
    // Mutex & Named Pipe single-instance dengan hash SHA-256 deterministik per lokasi portable.
    private static Mutex? _mutex;
    private static CancellationTokenSource? _pipeCts;
    private static string _instanceKey = "default";

    [STAThread]
    public static void Main(string[] args)
    {
        var location = AppContext.BaseDirectory.TrimEnd('\\', '/').ToLowerInvariant();
        _instanceKey = ComputeDeterministicKey(location);
        var mutexName = $"Local\\VSocks.SingleInstance.{_instanceKey}";
        var isUpdateRestart = args.Any(a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));

        if (!TryAcquireMutex(mutexName, waitForRelease: isUpdateRestart))
        {
            // Instance lain sudah berjalan; kirim sinyal aktivasi jendela & toast lalu keluar bersih.
            SignalExistingInstance(_instanceKey);
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            ReleaseSingleInstance();
        }
    }

    public static void StartActivationListener(Action onActivate)
    {
        _pipeCts?.Cancel();
        _pipeCts?.Dispose();
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;
        var pipeName = $"VSocks.Activate.{_instanceKey}";

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var msg = await reader.ReadLineAsync(ct);
                    if (string.Equals(msg, "ACTIVATE", StringComparison.OrdinalIgnoreCase))
                        onActivate();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, CancellationToken.None);
                }
            }
        }, CancellationToken.None);
    }

    // Dipanggil saat keluar normal atau sebelum proses update & restart agar instance baru tidak terblokir.
    public static void ReleaseSingleInstance()
    {
        try { _pipeCts?.Cancel(); } catch { }
        try { _pipeCts?.Dispose(); } catch { }
        _pipeCts = null;

        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            try { _mutex.Dispose(); } catch { }
            _mutex = null;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static bool TryAcquireMutex(string mutexName, bool waitForRelease)
    {
        var deadline = waitForRelease ? DateTime.UtcNow.AddSeconds(5) : DateTime.UtcNow;
        while (true)
        {
            var mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
            if (createdNew)
            {
                _mutex = mutex;
                return true;
            }

            if (waitForRelease && DateTime.UtcNow < deadline)
            {
                try
                {
                    if (mutex.WaitOne(250))
                    {
                        _mutex = mutex;
                        return true;
                    }
                }
                catch (AbandonedMutexException)
                {
                    _mutex = mutex;
                    return true;
                }
            }

            mutex.Dispose();
            if (!waitForRelease || DateTime.UtcNow >= deadline)
                return false;
        }
    }

    private static void SignalExistingInstance(string key)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", $"VSocks.Activate.{key}", PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("ACTIVATE");
        }
        catch
        {
            // Abaikan bila instance lama sedang menutup diri.
        }
    }

    private static string ComputeDeterministicKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }
}
