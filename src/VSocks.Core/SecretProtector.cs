using System.Runtime.InteropServices;
using System.Text;

namespace VSocks.Core;

// Enkripsi/dekripsi lokal menggunakan Windows DPAPI (CurrentUser)
// agar password proxy manual tidak pernah tersimpan sebagai plaintext di disk.
public static class SecretProtector
{
    public const string Prefix = "dpapi:";

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string? Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return null;
        if (IsProtected(plainText)) return plainText;

        var bytes = Encoding.UTF8.GetBytes(plainText);
        var inBlob = new DataBlob
        {
            cbData = bytes.Length,
            pbData = Marshal.AllocHGlobal(bytes.Length)
        };
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(bytes, 0, inBlob.pbData, bytes.Length);
            // dwFlags = 0 -> lingkup CurrentUser sesuai standar DPAPI lokal.
            if (!CryptProtectData(ref inBlob, "VSocks.ProxySecret", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
                throw new InvalidOperationException($"DPAPI protect failed (Win32 error {Marshal.GetLastWin32Error()}).");

            var encrypted = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, encrypted, 0, outBlob.cbData);
            return Prefix + Convert.ToBase64String(encrypted);
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero)
            {
                // Hapus jejak plaintext dari memori unmanaged sebelum dilepas.
                Marshal.Copy(new byte[bytes.Length], 0, inBlob.pbData, bytes.Length);
                Marshal.FreeHGlobal(inBlob.pbData);
            }
            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    public static string? Unprotect(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue)) return null;
        if (!IsProtected(storedValue))
            return storedValue; // Kompatibilitas nilai lama untuk migrasi.

        byte[] encrypted;
        try
        {
            encrypted = Convert.FromBase64String(storedValue[Prefix.Length..]);
        }
        catch
        {
            return null;
        }

        if (encrypted.Length == 0) return null;

        var inBlob = new DataBlob
        {
            cbData = encrypted.Length,
            pbData = Marshal.AllocHGlobal(encrypted.Length)
        };
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(encrypted, 0, inBlob.pbData, encrypted.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
                return null; // Gagal dekripsi (mis. beda user/mesin) tidak boleh menggagalkan startup.

            var plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero)
                Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }
}
