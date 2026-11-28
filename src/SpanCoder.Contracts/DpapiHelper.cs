using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SpanCoder.Contracts
{
    public static partial class DpapiHelper
    {
        #region Windows DPAPI P/Invoke

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string? szDataDescr,
            ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            ref DATA_BLOB pDataOut);

        [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            ref DATA_BLOB pDataOut);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial IntPtr LocalFree(IntPtr hMem);

        #endregion

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x01;
        private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static string Encrypt(string plainText)
        {
            if (string.IsNullOrEmpty(plainText)) return "";

            if (IsWindows)
            {
                try
                {
                    byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
                    DATA_BLOB dataIn = new DATA_BLOB { cbData = plainBytes.Length, pbData = Marshal.AllocHGlobal(plainBytes.Length) };
                    Marshal.Copy(plainBytes, 0, dataIn.pbData, plainBytes.Length);

                    DATA_BLOB dataOut = new DATA_BLOB();
                    DATA_BLOB entropy = new DATA_BLOB();

                    try
                    {
                        if (CryptProtectData(ref dataIn, "SpanCoderKey", ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref dataOut))
                        {
                            byte[] cipherBytes = new byte[dataOut.cbData];
                            Marshal.Copy(dataOut.pbData, cipherBytes, 0, dataOut.cbData);
                            return Convert.ToBase64String(cipherBytes);
                        }
                    }
                    finally
                    {
                        if (dataIn.pbData != IntPtr.Zero) Marshal.FreeHGlobal(dataIn.pbData);
                        if (dataOut.pbData != IntPtr.Zero) LocalFree(dataOut.pbData);
                    }
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[DpapiHelper] Windows encryption failed: {ex.Message}", ex);
                }
            }

            // Fallback for non-Windows (Linux/WSL/macOS) using AES
            return EncryptFallback(plainText);
        }

        public static string Decrypt(string cipherText)
        {
            if (string.IsNullOrEmpty(cipherText)) return "";

            if (IsWindows)
            {
                try
                {
                    byte[] cipherBytes = Convert.FromBase64String(cipherText);
                    DATA_BLOB dataIn = new DATA_BLOB { cbData = cipherBytes.Length, pbData = Marshal.AllocHGlobal(cipherBytes.Length) };
                    Marshal.Copy(cipherBytes, 0, dataIn.pbData, cipherBytes.Length);

                    DATA_BLOB dataOut = new DATA_BLOB();
                    DATA_BLOB entropy = new DATA_BLOB();

                    try
                    {
                        if (CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref dataOut))
                        {
                            byte[] plainBytes = new byte[dataOut.cbData];
                            Marshal.Copy(dataOut.pbData, plainBytes, 0, dataOut.cbData);
                            return Encoding.UTF8.GetString(plainBytes);
                        }
                    }
                    finally
                    {
                        if (dataIn.pbData != IntPtr.Zero) Marshal.FreeHGlobal(dataIn.pbData);
                        if (dataOut.pbData != IntPtr.Zero) LocalFree(dataOut.pbData);
                    }
                }
                catch (Exception ex) when (ex is FormatException or CryptographicException or OutOfMemoryException)
                {
                    // If it was encrypted with fallback, or decryption failed, attempt fallback decrypt
                    SpanCoderDiagnostics.LogDebug($"[DpapiHelper] Windows DPAPI decrypt fell back: {ex.Message}");
                }
            }

            return DecryptFallback(cipherText);
        }

        #region Cross-platform AES Fallback

        private static readonly byte[] MagicHeader = new byte[] { 0x53, 0x50, 0x4E, 0x01 }; // "SPN" + version 1 (legacy CBC)
        private static readonly byte[] MagicHeaderV2 = new byte[] { 0x53, 0x50, 0x4E, 0x02 }; // "SPN" + version 2 (AES-GCM)
        private static readonly object KeyFileLock = new();

        private static byte[] GetOrCreateLocalAesKey()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            string keyDir = Path.Combine(appData, "SpanCoder");
            string keyPath = Path.Combine(keyDir, "local.key");

            lock (KeyFileLock)
            {
                if (File.Exists(keyPath))
                {
                    byte[] existing = File.ReadAllBytes(keyPath);
                    if (existing.Length == 32)
                    {
                        return existing;
                    }
                    CryptographicOperations.ZeroMemory(existing);
                }

                Directory.CreateDirectory(keyDir);
                byte[] newKey = new byte[32];
                RandomNumberGenerator.Fill(newKey);
                string tempPath = Path.Combine(keyDir, $"local.key.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(tempPath, newKey);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    File.Move(tempPath, keyPath, overwrite: true);
                }
                catch
                {
                    if (File.Exists(tempPath))
                    {
                        try
                        {
                            File.Delete(tempPath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            SpanCoderDiagnostics.LogWarning($"[DpapiHelper] Failed cleaning up temp key file '{tempPath}': {ex.Message}");
                        }
                    }
                    throw;
                }
                return newKey;
            }
        }

        private static byte[] GetFallbackKey()
        {
            string machine = Environment.MachineName;
            string user = Environment.UserName;
            string keyStr = (machine + user + "SpanCoderFallbackSalt!").PadRight(32).Substring(0, 32);
            return Encoding.UTF8.GetBytes(keyStr);
        }

        private static byte[] GetFallbackIv()
        {
            return Encoding.UTF8.GetBytes("SpanCoderIV12345"); // Legacy fallback static IV
        }

        private static string EncryptFallback(string plainText)
        {
            byte[]? key = null;
            byte[]? plainBytes = null;
            try
            {
                key = GetOrCreateLocalAesKey();
                plainBytes = Encoding.UTF8.GetBytes(plainText);

                byte[] nonce = new byte[12];
                RandomNumberGenerator.Fill(nonce);
                byte[] tag = new byte[16];
                byte[] cipherBytes = new byte[plainBytes.Length];

                using (var aesGcm = new AesGcm(key, 16))
                {
                    aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
                }

                byte[] output = new byte[MagicHeaderV2.Length + nonce.Length + tag.Length + cipherBytes.Length];
                Buffer.BlockCopy(MagicHeaderV2, 0, output, 0, MagicHeaderV2.Length);
                Buffer.BlockCopy(nonce, 0, output, MagicHeaderV2.Length, nonce.Length);
                Buffer.BlockCopy(tag, 0, output, MagicHeaderV2.Length + nonce.Length, tag.Length);
                Buffer.BlockCopy(cipherBytes, 0, output, MagicHeaderV2.Length + nonce.Length + tag.Length, cipherBytes.Length);
                return Convert.ToBase64String(output);
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[DpapiHelper] Fallback encryption failed: {ex.Message}", ex);
                return "";
            }
            finally
            {
                if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
                if (key != null) CryptographicOperations.ZeroMemory(key);
            }
        }

        private static string DecryptFallback(string cipherText)
        {
            byte[]? key = null;
            byte[]? plainBytes = null;
            try
            {
                byte[] cipherBytes = Convert.FromBase64String(cipherText);

                bool hasV2 = cipherBytes.Length >= MagicHeaderV2.Length + 12 + 16 &&
                             cipherBytes[0] == MagicHeaderV2[0] &&
                             cipherBytes[1] == MagicHeaderV2[1] &&
                             cipherBytes[2] == MagicHeaderV2[2] &&
                             cipherBytes[3] == MagicHeaderV2[3];
                if (hasV2)
                {
                    key = GetOrCreateLocalAesKey();
                    int nonceOffset = MagicHeaderV2.Length;
                    int tagOffset = nonceOffset + 12;
                    int payloadOffset = tagOffset + 16;
                    int payloadLen = cipherBytes.Length - payloadOffset;

                    plainBytes = new byte[payloadLen];
                    using (var aesGcm = new AesGcm(key, 16))
                    {
                        aesGcm.Decrypt(
                            cipherBytes.AsSpan(nonceOffset, 12),
                            cipherBytes.AsSpan(payloadOffset, payloadLen),
                            cipherBytes.AsSpan(tagOffset, 16),
                            plainBytes);
                    }
                    return Encoding.UTF8.GetString(plainBytes);
                }

                // Legacy V1 CBC decryption (read-only compatibility for existing blobs)
                bool hasMagic = cipherBytes.Length >= MagicHeader.Length + 16;
                if (hasMagic)
                {
                    for (int i = 0; i < MagicHeader.Length; i++)
                    {
                        if (cipherBytes[i] != MagicHeader[i])
                        {
                            hasMagic = false;
                            break;
                        }
                    }
                }

                if (hasMagic)
                {
                    byte[] iv = new byte[16];
                    Buffer.BlockCopy(cipherBytes, MagicHeader.Length, iv, 0, 16);

                    using var aes = Aes.Create();
                    aes.Key = GetFallbackKey();
                    aes.IV = iv;

                    using var ms = new MemoryStream();
                    using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                    {
                        cs.Write(cipherBytes, MagicHeader.Length + 16, cipherBytes.Length - (MagicHeader.Length + 16));
                    }
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
                else
                {
                    // Fallback to legacy static IV for backward compatibility
                    using var aes = Aes.Create();
                    aes.Key = GetFallbackKey();
                    aes.IV = GetFallbackIv();

                    using var ms = new MemoryStream();
                    using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                    {
                        cs.Write(cipherBytes, 0, cipherBytes.Length);
                    }
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                SpanCoderDiagnostics.LogWarning($"[DpapiHelper] Fallback decryption failed: {ex.Message}");
                return "";
            }
            finally
            {
                if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
                if (key != null) CryptographicOperations.ZeroMemory(key);
            }
        }

        #endregion
    }
}
