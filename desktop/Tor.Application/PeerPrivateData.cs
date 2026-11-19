using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Tor.Core;

namespace Tor.Application;

/// <summary>Protect private endpoint payloads within their owning user profile.</summary>
internal static class PeerPrivateData
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    internal static string Extension => OperatingSystem.IsWindows() ? ".dpapi" : ".sealed";

    internal static byte[] Protect(byte[] clear, string directory) => OperatingSystem.IsLinux()
        ? SealLinux(clear, directory, decrypt: false) : Transform(clear, decrypt: false);
    internal static byte[] Unprotect(byte[] payload, string directory) => OperatingSystem.IsLinux()
        ? SealLinux(payload, directory, decrypt: true) : Transform(payload, decrypt: true);

    private static byte[] SealLinux(byte[] input, string directory, bool decrypt)
    {
        const int header = 4, nonceLength = 12, tagLength = 16, overhead = header + nonceLength + tagLength;
        ReadOnlySpan<byte> format = "TLP1"u8;
        if (decrypt && (input.Length < overhead || !input.AsSpan(0, header).SequenceEqual(format)))
            throw new CryptographicException("Invalid protected Linux profile data.");

        PrivateStorage.RequireOwnerOnly(directory);
        // shortcut: the Linux key lives in the private profile; use a system key service if off-host backup is needed.
        var path = Path.Combine(directory, ".profile-key");
        byte[] key = new byte[32];
        try
        {
            if (!decrypt && !File.Exists(path))
            {
                RandomNumberGenerator.Fill(key);
                using var created = PrivateStorage.OpenPrivateFile(path, FileMode.CreateNew);
                created.Write(key);
                created.Flush(flushToDisk: true);
            }
            else
            {
                PrivateStorage.RequireOwnerOnlyFile(path);
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length != key.Length) throw new CryptographicException("Invalid Linux profile key.");
                file.ReadExactly(key);
            }
            using var aes = new AesGcm(key, tagLength);
            if (decrypt)
            {
                var clear = new byte[input.Length - overhead];
                try
                {
                    aes.Decrypt(input.AsSpan(header, nonceLength), input.AsSpan(overhead),
                        input.AsSpan(header + nonceLength, tagLength), clear, format);
                    return clear;
                }
                catch { CryptographicOperations.ZeroMemory(clear); throw; }
            }
            var encrypted = new byte[checked(input.Length + overhead)];
            format.CopyTo(encrypted);
            var nonce = encrypted.AsSpan(header, nonceLength);
            RandomNumberGenerator.Fill(nonce);
            aes.Encrypt(nonce, input, encrypted.AsSpan(overhead), encrypted.AsSpan(header + nonceLength, tagLength), format);
            return encrypted;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Transform(byte[] source, bool decrypt)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows user scope is required.");
        var pinned = GCHandle.Alloc(source, GCHandleType.Pinned);
        var input = new DataBlob { Data = pinned.AddrOfPinnedObject(), Length = source.Length };
        DataBlob output = default;
        try
        {
            const uint noUi = 1;
            bool ok = decrypt
                ? CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out output)
                : CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastPInvokeError());
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                if (decrypt)
                    for (int offset = 0; offset < output.Length; offset++) Marshal.WriteByte(output.Data, offset, 0);
                _ = LocalFree(output.Data);
            }
            pinned.Free();
        }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr allocation);
}
