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
                byte[]? plainBytes = null;
                DATA_BLOB dataIn = default;
                DATA_BLOB dataOut = default;
                DATA_BLOB entropy = default;

                try
                {
                    plainBytes = Encoding.UTF8.GetBytes(plainText);
                    dataIn = new DATA_BLOB { cbData = plainBytes.Length, pbData = Marshal.AllocHGlobal(plainBytes.Length) };
                    Marshal.Copy(plainBytes, 0, dataIn.pbData, plainBytes.Length);

                    if (CryptProtectData(ref dataIn, "SpanCoderKey", ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref dataOut))
                    {
                        byte[] cipherBytes = new byte[dataOut.cbData];
                        Marshal.Copy(dataOut.pbData, cipherBytes, 0, dataOut.cbData);
                        return Convert.ToBase64String(cipherBytes);
                    }
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[DpapiHelper] Windows encryption failed: {ex.Message}", ex);
                }
                finally
                {
                    if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
                    ZeroAndFreeHGlobal(dataIn.pbData, dataIn.cbData);
                    if (dataOut.pbData != IntPtr.Zero) LocalFree(dataOut.pbData);
                }
            }

            // Fallback for non-Windows (Linux/WSL/macOS) using AES-256-GCM ("SPN\x03")
            return EncryptFallback(plainText);
        }

        public static string Decrypt(string cipherText)
        {
            if (string.IsNullOrEmpty(cipherText)) return "";

            if (IsWindows)
            {
                byte[]? plainBytes = null;
                DATA_BLOB dataIn = default;
                DATA_BLOB dataOut = default;
                DATA_BLOB entropy = default;

                try
                {
                    byte[] cipherBytes = Convert.FromBase64String(cipherText);
                    dataIn = new DATA_BLOB { cbData = cipherBytes.Length, pbData = Marshal.AllocHGlobal(cipherBytes.Length) };
                    Marshal.Copy(cipherBytes, 0, dataIn.pbData, cipherBytes.Length);

                    if (CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref dataOut))
                    {
                        plainBytes = new byte[dataOut.cbData];
                        Marshal.Copy(dataOut.pbData, plainBytes, 0, dataOut.cbData);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                }
                catch (Exception ex) when (ex is FormatException or CryptographicException or OutOfMemoryException)
                {
                    // If it was encrypted with fallback, or decryption failed, attempt fallback decrypt
                    SpanCoderDiagnostics.LogDebug($"[DpapiHelper] Windows DPAPI decrypt fell back: {ex.Message}");
                }
                finally
                {
                    if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
                    ZeroAndFreeHGlobal(dataIn.pbData, dataIn.cbData);
                    ZeroAndLocalFree(dataOut.pbData, dataOut.cbData);
                }
            }

            return DecryptFallback(cipherText);
        }

        private static unsafe void ZeroAndFreeHGlobal(IntPtr ptr, int length)
        {
            if (ptr != IntPtr.Zero)
            {
                if (length > 0)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, length));
                }
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static unsafe void ZeroAndLocalFree(IntPtr ptr, int length)
        {
            if (ptr != IntPtr.Zero)
            {
                if (length > 0)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, length));
                }
                LocalFree(ptr);
            }
        }

        #region Cross-platform AES-256-GCM Fallback

        private static readonly byte[] MagicHeaderV2 = new byte[] { 0x53, 0x50, 0x4E, 0x02 }; // "SPN" + v2 (AES-GCM, legacy empty AAD)
        private static readonly byte[] MagicHeaderV3 = new byte[] { 0x53, 0x50, 0x4E, 0x03 }; // "SPN" + v3 (AES-GCM, header AAD bound)
        private static readonly object KeyFileLock = new();

        private static string GetDefaultKeyPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            return Path.Combine(appData, "SpanCoder", "local.key");
        }

        internal static byte[] GetOrCreateLocalAesKey(string? explicitKeyPath = null)
        {
            string keyPath = string.IsNullOrWhiteSpace(explicitKeyPath)
                ? GetDefaultKeyPath()
                : Path.GetFullPath(explicitKeyPath);
            string keyDir = Path.GetDirectoryName(keyPath) ?? ".";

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
                    throw new CryptographicException($"Local key file '{keyPath}' is corrupted ({existing.Length} bytes; expected 32).");
                }

                Directory.CreateDirectory(keyDir);
                byte[] newKey = new byte[32];
                RandomNumberGenerator.Fill(newKey);
                string tempPath = Path.Combine(keyDir, $"local.key.{Guid.NewGuid():N}.tmp");
                bool cleanupTemp = true;
                try
                {
                    var streamOpts = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None
                    };
                    if (!OperatingSystem.IsWindows())
                    {
                        streamOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    using (var fs = new FileStream(tempPath, streamOpts))
                    {
                        fs.Write(newKey);
                        fs.Flush(flushToDisk: true);
                    }

                    try
                    {
                        File.Move(tempPath, keyPath, overwrite: false);
                        cleanupTemp = false;
                        return newKey;
                    }
                    catch (IOException) when (File.Exists(keyPath))
                    {
                        // Lost a multi-process first-boot race; scrub local candidate and read the winner's key.
                        CryptographicOperations.ZeroMemory(newKey);
                        byte[] winner = File.ReadAllBytes(keyPath);
                        if (winner.Length == 32)
                        {
                            return winner;
                        }
                        CryptographicOperations.ZeroMemory(winner);
                        throw new CryptographicException($"Local key file '{keyPath}' is corrupted ({winner.Length} bytes; expected 32).");
                    }
                }
                finally
                {
                    if (cleanupTemp && File.Exists(tempPath))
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
                }
            }
        }

        private static string EncryptFallback(string plainText)
            => EncryptFallbackWithKeyPath(plainText, null);

        internal static string EncryptFallbackWithKeyPath(string plainText, string? explicitKeyPath)
        {
            if (string.IsNullOrEmpty(plainText)) return "";

            byte[]? key = null;
            byte[]? plainBytes = null;
            try
            {
                key = GetOrCreateLocalAesKey(explicitKeyPath);
                plainBytes = Encoding.UTF8.GetBytes(plainText);

                byte[] nonce = new byte[12];
                RandomNumberGenerator.Fill(nonce);
                byte[] tag = new byte[16];
                byte[] cipherBytes = new byte[plainBytes.Length];

                using (var aesGcm = new AesGcm(key, 16))
                {
                    aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag, MagicHeaderV3);
                }

                byte[] output = new byte[MagicHeaderV3.Length + nonce.Length + tag.Length + cipherBytes.Length];
                Buffer.BlockCopy(MagicHeaderV3, 0, output, 0, MagicHeaderV3.Length);
                Buffer.BlockCopy(nonce, 0, output, MagicHeaderV3.Length, nonce.Length);
                Buffer.BlockCopy(tag, 0, output, MagicHeaderV3.Length + nonce.Length, tag.Length);
                Buffer.BlockCopy(cipherBytes, 0, output, MagicHeaderV3.Length + nonce.Length + tag.Length, cipherBytes.Length);
                return Convert.ToBase64String(output);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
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
            => DecryptFallbackWithKeyPath(cipherText, null);

        internal static string DecryptFallbackWithKeyPath(string cipherText, string? explicitKeyPath)
        {
            if (string.IsNullOrEmpty(cipherText)) return "";

            byte[]? key = null;
            byte[]? plainBytes = null;
            try
            {
                byte[] cipherBytes = Convert.FromBase64String(cipherText);

                bool hasV3 = HasMagicPrefix(cipherBytes, MagicHeaderV3);
                bool hasV2 = !hasV3 && HasMagicPrefix(cipherBytes, MagicHeaderV2);
                if (!hasV3 && !hasV2)
                {
                    // Fail closed on unauthenticated V1 CBC ("SPN\x01") or raw legacy payloads.
                    return "";
                }

                key = GetOrCreateLocalAesKey(explicitKeyPath);
                int headerLen = MagicHeaderV3.Length;
                int nonceOffset = headerLen;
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
                        plainBytes,
                        hasV3 ? MagicHeaderV3 : ReadOnlySpan<byte>.Empty);
                }
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException or IOException or UnauthorizedAccessException)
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

        private static bool HasMagicPrefix(ReadOnlySpan<byte> data, ReadOnlySpan<byte> magic) =>
            data.Length >= magic.Length + 12 + 16 &&
            data.Slice(0, magic.Length).SequenceEqual(magic);

        #endregion
    }
}
