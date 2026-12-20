using System.IO;
using System.Text.Json;

namespace FinEduApp;

/// <summary>Local list of usernames that have signed in; passwords are never stored here.</summary>
internal sealed class LoginHistory
{
    internal const string FileName = "login-history.json";
    private readonly List<string> accounts;

    internal static string FilePath => Path.Combine(Backend.DataRoot, FileName);

    private LoginHistory(List<string> accounts)
    {
        this.accounts = accounts;
    }

    internal IReadOnlyList<string> Accounts => accounts;
    internal bool HasAccounts => accounts.Count > 0;

    internal static LoginHistory Load()
    {
        var accounts = new List<string>();
        try
        {
            if (!File.Exists(FilePath)) return new LoginHistory(accounts);
            if (new FileInfo(FilePath).Length > 65_536) return new LoginHistory(accounts);
            using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return new LoginHistory(accounts);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var username = item.GetString()?.Trim() ?? "";
                if (IsValidUsername(username) &&
                    !accounts.Any(existing => string.Equals(existing, username, StringComparison.OrdinalIgnoreCase)))
                    accounts.Add(username);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new LoginHistory(accounts);
        }
        return new LoginHistory(accounts);
    }

    internal void Add(string username)
    {
        username = username.Trim();
        if (!IsValidUsername(username)) return;
        var index = accounts.FindIndex(existing => string.Equals(existing, username, StringComparison.OrdinalIgnoreCase));
        if (index == 0) return;
        if (index > 0) accounts.RemoveAt(index);
        accounts.Insert(0, username);
        try
        {
            WriteFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failed history write must not turn a successful sign-in into a failed one.
        }
    }

    private static bool IsValidUsername(string username) =>
        username.Length is >= 1 and <= 32 &&
        username.All(ch => char.IsLetter(ch) || char.IsNumber(ch) || ch is '_' or '-');

    private void WriteFile()
    {
        var path = FilePath;
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(accounts));
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { }
            }
        }
    }
}
