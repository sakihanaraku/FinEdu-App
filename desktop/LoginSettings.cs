using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FinEduApp;

/// <summary>Locally remembered login information; the password is protected with DPAPI.</summary>
internal sealed class LoginSettings
{
    internal const string FileName = "login-settings.json";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FinEduApp.LoginSettings.v1");
    internal static string FilePath => Path.Combine(Backend.DataRoot, FileName);

    internal bool Remember { get; private set; }
    internal bool AutoLogin { get; private set; }
    internal string Username { get; private set; } = "";
    private byte[]? protectedPassword;

    internal bool HasSavedLogin => Remember && Username.Length > 0 && protectedPassword is { Length: > 0 };

    internal static LoginSettings Load()
    {
        var settings = new LoginSettings();
        try
        {
            if (!File.Exists(FilePath)) return settings;
            if (new FileInfo(FilePath).Length > 16_384) return settings;
            using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return settings;
            var remember = root.TryGetProperty("Remember", out var rememberValue) &&
                           rememberValue.ValueKind == JsonValueKind.True;
            var autoLogin = root.TryGetProperty("AutoLogin", out var autoValue) &&
                            autoValue.ValueKind == JsonValueKind.True;
            var username = root.TryGetProperty("Username", out var userValue) &&
                           userValue.ValueKind == JsonValueKind.String
                ? userValue.GetString()?.Trim() ?? ""
                : "";
            var password = root.TryGetProperty("Password", out var passwordValue) &&
                           passwordValue.ValueKind == JsonValueKind.String
                ? passwordValue.GetString() ?? ""
                : "";
            if (remember && username.Length is > 0 and <= 32 && password.Length > 0)
            {
                var blob = Convert.FromBase64String(password);
                if (blob.Length is > 0 and <= 4096)
                {
                    settings.Remember = true;
                    settings.AutoLogin = autoLogin;
                    settings.Username = username;
                    settings.protectedPassword = blob;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return new LoginSettings();
        }
        return settings;
    }

    /// <summary>Decrypts the saved password for the current Windows user; null when absent or unreadable.</summary>
    internal SecureString? ReadPassword()
    {
        if (protectedPassword is null) return null;
        byte[]? plain = null;
        try
        {
            plain = ProtectedData.Unprotect(protectedPassword, Entropy, DataProtectionScope.CurrentUser);
            if (plain.Length is < 2 or > 256 || plain.Length % 2 != 0) return null;
            var secret = new SecureString();
            for (var i = 0; i < plain.Length; i += 2)
                secret.AppendChar((char)(plain[i] | (plain[i + 1] << 8)));
            secret.MakeReadOnly();
            return secret;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal void Save(string username, SecureString password, bool autoLogin)
    {
        username = username.Trim();
        if (username.Length is < 1 or > 32)
            throw new ArgumentException("Invalid username", nameof(username));
        if (password.Length is < 1 or > 128)
            throw new ArgumentException("Invalid password", nameof(password));
        var plain = ToBytes(password);
        byte[]? encrypted = null;
        try
        {
            encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var previous = protectedPassword;
            Remember = true;
            AutoLogin = autoLogin;
            Username = username;
            protectedPassword = encrypted;
            try
            {
                WriteFile();
            }
            catch
            {
                Remember = false;
                AutoLogin = false;
                Username = "";
                protectedPassword = previous;
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal void SetAutoLogin(bool enabled)
    {
        if (!HasSavedLogin) throw new InvalidOperationException("No saved login information.");
        if (AutoLogin == enabled) return;
        var previous = AutoLogin;
        AutoLogin = enabled;
        try
        {
            WriteFile();
        }
        catch
        {
            AutoLogin = previous;
            throw;
        }
    }

    internal void Clear()
    {
        Remember = false;
        AutoLogin = false;
        Username = "";
        protectedPassword = null;
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    private void WriteFile()
    {
        if (!HasSavedLogin) throw new InvalidOperationException("No saved login information.");
        var path = FilePath;
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                Remember = true,
                AutoLogin,
                Username,
                Password = Convert.ToBase64String(protectedPassword!)
            });
            File.WriteAllText(temp, json);
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static byte[] ToBytes(SecureString value)
    {
        var bytes = new byte[value.Length * 2];
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(value);
        try
        {
            for (var i = 0; i < bytes.Length; i++) bytes[i] = Marshal.ReadByte(pointer, i);
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(pointer);
        }
        return bytes;
    }
}
