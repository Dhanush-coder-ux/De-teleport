using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace RemoteX.Backend.Services;

[SupportedOSPlatform("windows")]
internal static class WindowsRefreshTokenStore
{
    public static string? Load(Uri server)
    {
        string path = GetPath(server);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] plaintext = Transform(File.ReadAllBytes(path), protect: false);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static void Save(Uri server, string value)
    {
        string path = GetPath(server);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] plaintext = Encoding.UTF8.GetBytes(value);
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, Transform(plaintext, protect: true));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temporary);
        }
    }

    public static void Delete(Uri server) => File.Delete(GetPath(server));

    private static string GetPath(Uri server)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.AbsoluteUri)));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteX", "auth", key + ".bin");
    }

    private static byte[] Transform(byte[] value, bool protect)
    {
        const int forbidUi = 1;
        GCHandle pinned = GCHandle.Alloc(value, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { Size = value.Length, Data = pinned.AddrOfPinnedObject() };
            bool success = protect
                ? CryptProtectData(in input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, forbidUi, out DataBlob output)
                : CryptUnprotectData(in input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, forbidUi, out output);
            if (!success)
            {
                throw new Win32Exception();
            }

            try
            {
                byte[] result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (!protect)
                {
                    Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                }
                LocalFree(output.Data);
            }
        }
        finally
        {
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("Crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(in DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("Crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(in DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("Kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
