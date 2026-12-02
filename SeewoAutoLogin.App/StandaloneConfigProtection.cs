using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SeewoAutoLogin.App
{
    internal static class StandaloneConfigProtection
    {
        private const string DpapiHeader = "SEEWOCFG2:DPAPI:";
        private const string AesHeader = "SEEWOCFG2:AES:";
        private const int NonceLength = 12;
        private const int TagLength = 16;
        private const int CryptProtectUiForbidden = 0x1;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("com.icc.seewo-autologin/standalone-config/v2");

        public static string Encrypt(string json, string mode, string directory)
        {
            var plain = Encoding.UTF8.GetBytes(json);
            try
            {
                if (string.Equals(mode, "Aes", StringComparison.OrdinalIgnoreCase))
                    return AesHeader + Convert.ToBase64String(EncryptAes(plain, directory));
                return DpapiHeader + Convert.ToBase64String(TransformDpapi(plain, true));
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        public static bool TryDecrypt(string content, string directory, out string json, out string mode)
        {
            json = null;
            mode = null;
            if (content == null) return false;
            byte[] plain = null;
            try
            {
                if (content.StartsWith(DpapiHeader, StringComparison.Ordinal))
                {
                    mode = "Dpapi";
                    plain = TransformDpapi(Convert.FromBase64String(content.Substring(DpapiHeader.Length)), false);
                }
                else if (content.StartsWith(AesHeader, StringComparison.Ordinal))
                {
                    mode = "Aes";
                    plain = DecryptAes(Convert.FromBase64String(content.Substring(AesHeader.Length)), directory);
                }
                else return false;

                json = Encoding.UTF8.GetString(plain);
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException || ex is FormatException || ex is IOException)
            {
                return false;
            }
            finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
        }

        public static bool IsProtected(string content) =>
            content != null && (content.StartsWith(DpapiHeader, StringComparison.Ordinal) ||
                                content.StartsWith(AesHeader, StringComparison.Ordinal));

        private static byte[] EncryptAes(byte[] plain, string directory)
        {
            var key = LoadOrCreateKey(directory);
            try
            {
                var nonce = RandomNumberGenerator.GetBytes(NonceLength);
                var cipher = new byte[plain.Length];
                var tag = new byte[TagLength];
                using (var aes = new AesGcm(key)) aes.Encrypt(nonce, plain, cipher, tag);
                var result = new byte[NonceLength + TagLength + cipher.Length];
                Buffer.BlockCopy(nonce, 0, result, 0, NonceLength);
                Buffer.BlockCopy(tag, 0, result, NonceLength, TagLength);
                Buffer.BlockCopy(cipher, 0, result, NonceLength + TagLength, cipher.Length);
                Array.Clear(cipher, 0, cipher.Length);
                return result;
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        private static byte[] DecryptAes(byte[] payload, string directory)
        {
            if (payload.Length < NonceLength + TagLength)
                throw new CryptographicException("配置密文长度无效。");
            var key = LoadOrCreateKey(directory, false);
            try
            {
                var plain = new byte[payload.Length - NonceLength - TagLength];
                using (var aes = new AesGcm(key))
                    aes.Decrypt(payload.AsSpan(0, NonceLength),
                        payload.AsSpan(NonceLength + TagLength),
                        payload.AsSpan(NonceLength, TagLength), plain);
                return plain;
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        private static byte[] LoadOrCreateKey(string directory, bool create = true)
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "config.key");
            if (File.Exists(path))
            {
                var existing = File.ReadAllBytes(path);
                if (existing.Length != 32)
                    throw new CryptographicException("应用加密密钥文件无效。");
                return existing;
            }
            if (!create)
                throw new CryptographicException("找不到应用加密密钥文件，无法解密配置。");

            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(key, 0, key.Length);
                return (byte[])key.Clone();
            }
            catch
            {
                Array.Clear(key, 0, key.Length);
                throw;
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        private static byte[] TransformDpapi(byte[] data, bool protect)
        {
            var input = CreateBlob(data);
            var entropy = CreateBlob(Entropy);
            DataBlob output = default;
            try
            {
                var success = protect
                    ? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
                if (!success) throw new CryptographicException(Marshal.GetLastWin32Error());
                var result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, output.Length);
                return result;
            }
            finally
            {
                FreeBlob(ref input);
                FreeBlob(ref entropy);
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }

        private static DataBlob CreateBlob(byte[] value)
        {
            var pointer = Marshal.AllocHGlobal(value.Length);
            Marshal.Copy(value, 0, pointer, value.Length);
            return new DataBlob { Length = value.Length, Data = pointer };
        }

        private static void FreeBlob(ref DataBlob blob)
        {
            if (blob.Data == IntPtr.Zero) return;
            var zeros = new byte[blob.Length];
            Marshal.Copy(zeros, 0, blob.Data, blob.Length);
            Marshal.FreeHGlobal(blob.Data);
            blob = default;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int Length; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(ref DataBlob input, string description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
            IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
