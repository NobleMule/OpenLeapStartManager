using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenLeapStartManager.Core.Services;

public enum AppThemePreference
{
    System,
    Light,
    Dark
}

/// <summary>
/// Persisted user preferences stored per-user under AppData so single-file executable
/// releases keep settings and saved credentials across updates or moves.
/// </summary>
public sealed record AppSettings
{
    public AppThemePreference Theme { get; init; } = AppThemePreference.System;
    public string? CustomArchiveFolderPath { get; init; }
    public string? SavedLoginEmail { get; init; }
    public string? ProtectedLoginPassword { get; init; }
}

public sealed class AppSettingsStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const string DpapiPrefix = "dpapi:";
    private const string AesPrefix = "aes:";

    private static readonly byte[] DpapiEntropy =
        Encoding.UTF8.GetBytes("OpenLeapStartManager.LeapFrogCredentials.v1");

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsFilePath { get; }

    public AppSettingsStore(string? settingsFilePath = null)
    {
        SettingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(GetDefaultSettingsDirectory(), "settings.json")
            : Path.GetFullPath(settingsFilePath);
    }

    public static string GetDefaultSettingsDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(baseDir, "OpenLeapStartManager");
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return new AppSettings();

            var json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
                return new AppSettings();

            return JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var directory = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var tempPath = SettingsFilePath + ".tmp";
        var json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }

    public static string? ProtectPassword(string? plainPassword)
    {
        if (string.IsNullOrEmpty(plainPassword))
            return null;

        var plainBytes = Encoding.UTF8.GetBytes(plainPassword);
        if (OperatingSystem.IsWindows())
        {
            var cipherBytes = ProtectWithWindowsDpapi(plainBytes);
            return DpapiPrefix + Convert.ToBase64String(cipherBytes);
        }

        return ProtectWithAesGcm(plainBytes);
    }

    public static string? UnprotectPassword(string? protectedPassword)
    {
        if (string.IsNullOrWhiteSpace(protectedPassword))
            return null;

        try
        {
            var trimmed = protectedPassword.Trim();
            if (trimmed.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                    return null;

                var cipherBytes = Convert.FromBase64String(trimmed[DpapiPrefix.Length..]);
                var plainBytes = UnprotectWithWindowsDpapi(cipherBytes);
                return Encoding.UTF8.GetString(plainBytes);
            }

            if (trimmed.StartsWith(AesPrefix, StringComparison.Ordinal))
            {
                var payload = Convert.FromBase64String(trimmed[AesPrefix.Length..]);
                var plainBytes = UnprotectWithAesGcm(payload);
                return Encoding.UTF8.GetString(plainBytes);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string ProtectWithAesGcm(byte[] plainBytes)
    {
        var key = DeriveMachineUserKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag);
        }

        var payload = new byte[nonce.Length + tag.Length + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, payload, nonce.Length, tag.Length);
        Buffer.BlockCopy(ciphertext, 0, payload, nonce.Length + tag.Length, ciphertext.Length);
        return AesPrefix + Convert.ToBase64String(payload);
    }

    private static byte[] UnprotectWithAesGcm(byte[] payload)
    {
        if (payload.Length < 28)
            throw new CryptographicException("Invalid protected payload length.");

        var key = DeriveMachineUserKey();
        var nonce = payload.AsSpan(0, 12);
        var tag = payload.AsSpan(12, 16);
        var ciphertext = payload.AsSpan(28);
        var plainBytes = new byte[ciphertext.Length];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(nonce, ciphertext, tag, plainBytes);
        }

        return plainBytes;
    }

    private static byte[] DeriveMachineUserKey() =>
        SHA256.HashData(Encoding.UTF8.GetBytes(
            $"OpenLeapStartManager.v1|{Environment.UserName}|{Environment.MachineName}|{GetDefaultSettingsDirectory()}"));

    private static byte[] ProtectWithWindowsDpapi(byte[] plainBytes)
    {
        var dataPin = GCHandle.Alloc(plainBytes, GCHandleType.Pinned);
        var entropyPin = GCHandle.Alloc(DpapiEntropy, GCHandleType.Pinned);
        var outputBlob = default(DataBlob);

        try
        {
            var inputBlob = new DataBlob { Size = plainBytes.Length, Data = dataPin.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = DpapiEntropy.Length, Data = entropyPin.AddrOfPinnedObject() };

            if (!CryptProtectData(
                ref inputBlob,
                null,
                ref entropyBlob,
                nint.Zero,
                nint.Zero,
                CryptProtectUiForbidden,
                out outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            var protectedBytes = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, protectedBytes, 0, outputBlob.Size);
            return protectedBytes;
        }
        finally
        {
            if (outputBlob.Data != nint.Zero)
                LocalFree(outputBlob.Data);
            if (entropyPin.IsAllocated)
                entropyPin.Free();
            if (dataPin.IsAllocated)
                dataPin.Free();
        }
    }

    private static byte[] UnprotectWithWindowsDpapi(byte[] cipherBytes)
    {
        var cipherPin = GCHandle.Alloc(cipherBytes, GCHandleType.Pinned);
        var entropyPin = GCHandle.Alloc(DpapiEntropy, GCHandleType.Pinned);
        var outputBlob = default(DataBlob);

        try
        {
            var inputBlob = new DataBlob { Size = cipherBytes.Length, Data = cipherPin.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = DpapiEntropy.Length, Data = entropyPin.AddrOfPinnedObject() };

            if (!CryptUnprotectData(
                ref inputBlob,
                nint.Zero,
                ref entropyBlob,
                nint.Zero,
                nint.Zero,
                CryptProtectUiForbidden,
                out outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            var plainBytes = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, plainBytes, 0, outputBlob.Size);
            return plainBytes;
        }
        finally
        {
            if (outputBlob.Data != nint.Zero)
                LocalFree(outputBlob.Data);
            if (entropyPin.IsAllocated)
                entropyPin.Free();
            if (cipherPin.IsAllocated)
                cipherPin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);
}
