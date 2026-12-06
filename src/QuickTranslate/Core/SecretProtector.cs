using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QuickTranslate.Core;

internal static class SecretProtector
{
    private const uint CryptProtectUiForbidden = 0x01;
    private static readonly byte[] Entropy = "QuickTranslate.DeepSeekApiKey.v1"u8.ToArray();

    internal static string Protect(string plaintext) => string.IsNullOrEmpty(plaintext)
        ? "" : Transform(Encoding.UTF8.GetBytes(plaintext), protect: true);

    internal static bool TryUnprotect(string? protectedBase64, [NotNullWhen(true)] out string? plaintext)
    {
        plaintext = null;
        if (string.IsNullOrWhiteSpace(protectedBase64)) return false;
        try
        {
            plaintext = Transform(Convert.FromBase64String(protectedBase64), protect: false);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    private static string Transform(byte[] bytes, bool protect)
    {
        DataBlob input = default, entropy = default, output = default;
        try
        {
            input.Allocate(bytes);
            entropy.Allocate(Entropy);
            bool success = protect
                ? CryptProtectData(ref input, 0, ref entropy, 0, 0, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref input, 0, ref entropy, 0, 0, CryptProtectUiForbidden, out output);
            if (!success) throw new CryptographicException(Marshal.GetLastPInvokeError());

            if (!protect) return output.Length == 0 ? "" : Marshal.PtrToStringUTF8(output.Data, output.Length);
            var ciphertext = new byte[output.Length];
            Marshal.Copy(output.Data, ciphertext, 0, ciphertext.Length);
            return Convert.ToBase64String(ciphertext);
        }
        finally
        {
            if (protect) CryptographicOperations.ZeroMemory(bytes);
            var cleartext = protect ? input : output;
            if (cleartext.Data != 0)
                for (int i = 0; i < cleartext.Length; i++) Marshal.WriteByte(cleartext.Data, i, 0);
            Marshal.FreeHGlobal(input.Data);
            Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != 0) LocalFree(output.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public nint Data;

        public void Allocate(byte[] bytes)
        {
            Length = bytes.Length;
            Data = Marshal.AllocHGlobal(Length);
            Marshal.Copy(bytes, 0, Data, Length);
        }
    }

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
