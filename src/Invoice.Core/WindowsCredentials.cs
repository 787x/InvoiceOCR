using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Invoice.Core;

internal static class WindowsCredentials
{
    private const string Prefix = "dpapi:";

    internal static string Protect(string value) => string.IsNullOrEmpty(value) || !OperatingSystem.IsWindows()
        ? value : Prefix + Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(value), protect: true));

    internal static string Unprotect(string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return value;
        if (!OperatingSystem.IsWindows()) return "";
        try { return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(value[Prefix.Length..]), protect: false)); }
        catch (Exception ex) when (ex is Win32Exception or FormatException) { return ""; }
    }

    private static unsafe byte[] Transform(byte[] value, bool protect)
    {
        fixed (byte* pointer = value)
        {
            Blob input = new() { Size = value.Length, Pointer = (nint)pointer };
            bool success = protect ? CryptProtectData(ref input, null, 0, 0, 0, 1, out var output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output);
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Pointer, result, 0, output.Size);
                return result;
            }
            finally { _ = LocalFree(output.Pointer); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public nint Pointer; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, nint entropy,
        nint reserved, nint prompt, uint flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
