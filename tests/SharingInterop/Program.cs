using System.IO;
using System.Security;
using System.Text;

namespace FinEduApp;

// Replace only the child-process handshake, never the desktop HTTP or DPAPI implementation.
internal sealed partial class Backend
{
    internal Backend(int port, string session)
    {
        origin = new Uri($"http://127.0.0.1:{port}/");
        http.DefaultRequestHeaders.Add("X-FinEdu-Session", session);
    }
}

internal static class Program
{
    private static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException(step);
    }

    private static async Task ExpectError(Task request, string message)
    {
        try { await request; }
        catch (ServiceError error) when (error.Message == message) { return; }
        throw new InvalidOperationException($"Expected desktop error: {message}");
    }

    private static async Task SignIn(Backend client, string username, string password)
    {
        using var secret = new SecureString();
        foreach (var c in password) secret.AppendChar(c);
        secret.MakeReadOnly();
        await client.Login(username, secret, default);
        Check(client.Username == username && (await client.AuthState(default)).Authenticated, "login");
    }

    public static async Task Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        var port = int.Parse(args[0]);
        var session = Console.ReadLine()!;
        using var teacher = new Backend(port, session);
        using var student = new Backend(port, session);
        const string name = "interop_学生";
        await SignIn(teacher, "teacher", "teacher");
        await SignIn(student, name, Console.ReadLine()!);
        Check(teacher.AccountRoot == Backend.DataRoot &&
              student.AccountRoot == Path.Combine(Backend.DataRoot, "profiles", Console.ReadLine()!), "profile");

        const string title = "数学 + A&B / 期末";
        // Split a multi-byte character across the first two chunks.
        var skill = Encoding.UTF8.GetBytes(new string('a', 191_999) + "练习\n");
        var document = new byte[Backend.ShareLimit];
        // Keep the text valid UTF-8 but make swapped or duplicated chunks detectable.
        for (var i = 0; i < document.Length; i++) document[i] = (byte)('a' + i % 23);
        if (args[1] == "publish")
        {
            Check((await teacher.Browse("", "", false, null, default)).Items.Length == 0, "empty sandbox");
            await teacher.Publish("document", "上限", "", "习题.txt", document, default);
            for (var i = 1; i < 20; i++)
                await teacher.Publish("document", $"题目 {i}", "", $"{i}.txt", "题"u8.ToArray(), default);
            await student.Publish("skill", title, "复习", "技能.md", skill, default);
        }

        var first = await student.Browse("", "", false, null, default);
        Check(first.Items.Length == 20 && !string.IsNullOrEmpty(first.NextCursor), "first page");
        var last = await student.Browse("", "", false, first.NextCursor, default);
        var file = last.Items.Single();
        Check(last.NextCursor == null && file.Title == "上限" && file.Role == "teacher" &&
              !file.Mine && file.Author == "teacher" && file.Size == document.Length, "last page");
        Check((await student.Download(file, default)).SequenceEqual(document), "20 MiB document");
        var own = (await student.Browse("", "", true, null, default)).Items.Single();
        Check(own.Mine && own.Author == name && own.Role == "student" && own.Title == title, "mine");
        var other = (await teacher.Browse("skill", title, false, null, default)).Items.Single();
        Check(other.Id == own.Id && !other.Mine && other.FileName == "技能.md" &&
              other.Description == "复习" && other.Kind == "skill", "search");
        Check((await teacher.Browse("document", title, false, null, default)).Items.Length == 0, "kind filter");
        Check((await teacher.Browse("skill", "不存在", false, null, default)).Items.Length == 0, "query filter");
        await ExpectError(teacher.Withdraw(other.Id, default), "当前账户没有执行此操作的权限。");
        Check((await teacher.Download(other, default)).SequenceEqual(skill), "split UTF-8 skill");
        if (args[1] == "restart")
        {
            await student.Withdraw(own.Id, default);
            await ExpectError(teacher.Download(other, default), "资源不存在或已撤回，请刷新列表。");
            Check((await teacher.Browse("skill", "", false, null, default)).Items.Length == 0, "withdraw");
        }
        await student.Logout(default);
        Check(!(await student.AuthState(default)).Authenticated, "logout");
        await teacher.Logout(default);
        Console.WriteLine($"Desktop sharing {args[1]} checks passed.");
    }
}
