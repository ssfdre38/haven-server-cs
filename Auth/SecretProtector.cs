using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AshServer.Auth;

/// <summary>
/// Zero-dependency cross-platform secret encryption at rest for Haven Server CS.
/// - Encrypts sensitive backend API keys and OAuth token/client-secret files with AES-256-GCM
///   using a per-install 256-bit master key (or explicit HAVEN_SECRET_KEY env override).
/// - On Windows, the master key file (.haven_master.key) is additionally bound to the current
///   user profile via native Win32 DPAPI (CryptProtectData / CryptUnprotectData).
/// - On Linux/macOS, the master key file is created with strict owner-only 0600 permissions.
/// - Fully backward-compatible: legacy plaintext values without the "enc:v1:" prefix read
///   cleanly and are transparently upgraded to ciphertext on write or DB initialization.
/// </summary>
public sealed class SecretProtector
{
    public const string CipherPrefix = "enc:v1:";
    public const string MasterKeyFileName = ".haven_master.key";
    private const string DpapiPrefix = "dpapi:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly string _keyDirectory;
    private readonly string? _explicitKeyMaterial;
    private readonly object _keyLock = new();
    private byte[]? _masterKey;

    public SecretProtector(string? keyDirectory = null, string? explicitKeyMaterial = null)
    {
        _keyDirectory = string.IsNullOrWhiteSpace(keyDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(keyDirectory);
        _explicitKeyMaterial = explicitKeyMaterial;
    }

    public string MasterKeyPath => Path.Combine(_keyDirectory, MasterKeyFileName);

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(CipherPrefix, StringComparison.Ordinal);

    public string? Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext) || IsProtected(plaintext))
            return plaintext;

        var key = GetOrCreateMasterKey();
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        }

        var combined = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, combined, NonceSize + TagSize, cipher.Length);
        return CipherPrefix + Convert.ToBase64String(combined);
    }

    public string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !IsProtected(stored))
            return stored;

        var payload = Convert.FromBase64String(stored[CipherPrefix.Length..]);
        if (payload.Length < NonceSize + TagSize)
            throw new CryptographicException("Encrypted secret payload is truncated.");

        var nonce = payload.AsSpan(0, NonceSize);
        var tag = payload.AsSpan(NonceSize, TagSize);
        var cipher = payload.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];

        var key = GetOrCreateMasterKey();
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Decrypt(nonce, cipher, tag, plain);
        }

        return Encoding.UTF8.GetString(plain);
    }

    public bool TryUnprotect(string? stored, out string? plaintext)
    {
        if (string.IsNullOrEmpty(stored) || !IsProtected(stored))
        {
            plaintext = stored;
            return true;
        }

        try
        {
            plaintext = Unprotect(stored);
            return true;
        }
        catch
        {
            plaintext = null;
            return false;
        }
    }

    private byte[] GetOrCreateMasterKey()
    {
        if (_masterKey != null) return _masterKey;
        lock (_keyLock)
        {
            if (_masterKey != null) return _masterKey;

            var overrideMaterial = !string.IsNullOrWhiteSpace(_explicitKeyMaterial)
                ? _explicitKeyMaterial
                : Environment.GetEnvironmentVariable("HAVEN_SECRET_KEY");

            if (!string.IsNullOrWhiteSpace(overrideMaterial))
            {
                _masterKey = SHA256.HashData(Encoding.UTF8.GetBytes(overrideMaterial.Trim()));
                return _masterKey;
            }

            var path = MasterKeyPath;
            if (File.Exists(path))
            {
                var raw = File.ReadAllText(path).Trim();
                if (raw.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                {
                    if (!OperatingSystem.IsWindows())
                        throw new CryptographicException("Master key is Windows DPAPI-protected and cannot be decrypted on this OS. Set HAVEN_SECRET_KEY for cross-platform portability.");
                    var wrapped = Convert.FromBase64String(raw[DpapiPrefix.Length..]);
                    _masterKey = DpapiUnprotect(wrapped);
                }
                else
                {
                    _masterKey = Convert.FromBase64String(raw);
                }

                if (_masterKey.Length != 32)
                    throw new CryptographicException($"Invalid master key length ({_masterKey.Length} bytes).");
                return _masterKey;
            }

            var fresh = RandomNumberGenerator.GetBytes(32);
            Directory.CreateDirectory(_keyDirectory);

            string serialized;
            if (OperatingSystem.IsWindows() && TryDpapiProtect(fresh, out var wrappedBytes))
            {
                serialized = DpapiPrefix + Convert.ToBase64String(wrappedBytes);
            }
            else
            {
                serialized = Convert.ToBase64String(fresh);
            }

            WriteOwnerOnlyText(path, serialized);

            _masterKey = fresh;
            return _masterKey;
        }
    }

    /// <summary>
    /// Writes sensitive text atomically with owner-only 0600 permissions from creation on Unix,
    /// eliminating any race window where a newly created key/token file is world-readable.
    /// </summary>
    public static void WriteOwnerOnlyText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        if (!OperatingSystem.IsWindows())
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            using var fs = new FileStream(path, opts);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { }
        }
        else
        {
            File.WriteAllBytes(path, bytes);
        }
    }

    // ── Native Windows DPAPI (CurrentUser scope, zero NuGet dependencies) ─────

    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static bool TryDpapiProtect(byte[] data, out byte[] protectedBytes)
    {
        protectedBytes = Array.Empty<byte>();
        var inPtr = IntPtr.Zero;
        var outBlob = default(DATA_BLOB);
        try
        {
            inPtr = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, inPtr, data.Length);
            var inBlob = new DATA_BLOB { cbData = data.Length, pbData = inPtr };
            if (!CryptProtectData(ref inBlob, "HavenMasterKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return false;

            protectedBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, protectedBytes, 0, outBlob.cbData);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[] DpapiUnprotect(byte[] protectedData)
    {
        var inPtr = IntPtr.Zero;
        var outBlob = default(DATA_BLOB);
        try
        {
            inPtr = Marshal.AllocHGlobal(protectedData.Length);
            Marshal.Copy(protectedData, 0, inPtr, protectedData.Length);
            var inBlob = new DATA_BLOB { cbData = protectedData.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                throw new CryptographicException($"Windows DPAPI CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

            var plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return plain;
        }
        finally
        {
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}
