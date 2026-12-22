using System.Text;
using FinEduApp;

namespace StudyBriefChecks;

/// <summary>
/// 纯本地校验「学习者画像简化摘要」：不联网、不调用模型、不读取真实用户数据，只喂入自造样例。
/// 运行：dotnet run --project tests\StudyBriefChecks\StudyBriefChecks.csproj -c Release
/// </summary>
internal static class Program
{
    private static int _checks;
    private static readonly List<string> Failures = new();

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            RunAll();
        }
        catch (Exception ex)
        {
            Console.WriteLine("未捕获异常：" + ex);
            return 1;
        }
        Console.WriteLine();
        if (Failures.Count > 0)
        {
            Console.WriteLine($"FAIL: {Failures.Count} 项失败 / 共 {_checks} 项检查。");
            foreach (var f in Failures) Console.WriteLine("  - " + f);
            return 1;
        }
        Console.WriteLine($"PASS: 共 {_checks} 项检查全部通过。");
        return 0;
    }

    private static void RunAll()
    {
        TestFixtureProfile();
        TestExplicitSections();
        TestMasteryBoundary();
        TestFallbacksAndNull();
        TestMarkdownCleanup();
        TestLongContentIsBounded();
        TestTableAndStability();
        Console.WriteLine("画像简化摘要检查完成。");
    }

    private static void TestFixtureProfile()
    {
        const string profile = """
            # 学习者画像

            - 学习目标：提高初二数学成绩（本学期目标 90 分以上）
            - 每周可用时间：5 小时（工作日每天约 40 分钟，周末 1.5 小时）
            - 基线分：62 分（2026-12-14 诊断，满分 100 分）
            - 知识点掌握度：一元一次方程 0.78；分配律 0.62
            - 主要薄弱点：去括号时漏乘常数项；移项后没有变号
            - 学习偏好：先给 1 级提示，再讲完整步骤；每天做 3 道错题重做
            - 上次更新：2026-12-16
            """;
        var b = StudyBrief.SummarizeProfile(profile);
        Check(b.Stable.Contains("一元一次方程") && b.Stable.Contains("78%"), "固定样例：哪里稳含一元一次方程 78%");
        Check(!b.Stable.Contains("分配律"), "固定样例：哪里稳不混入低于 70% 的分配律");
        Check(b.Stuck.Contains("分配律") && b.Stuck.Contains("62%"), "固定样例：哪里卡含分配律 62%");
        Check(b.Stuck.Contains("去括号时漏乘常数项"), "固定样例：哪里卡含具体薄弱点（去括号）");
        Check(b.Stuck.Contains("移项后没有变号"), "固定样例：哪里卡含具体薄弱点（移项）");
        Check(!b.Stuck.Contains("主要薄弱点：") && !b.Stuck.Contains("**"), "固定样例：哪里卡去掉字段名与 Markdown 标记");
        Check(!string.IsNullOrWhiteSpace(b.NextStep) && b.NextStep.Contains("专项练习") && b.NextStep.Contains("分配律"), "固定样例：未写下一步时由卡点给出可行动建议");
        Check(b.Evidence.Contains("基线分") && b.Evidence.Contains("62 分"), "固定样例：依据含基线分 62 分");
        Check(b.Evidence.Contains("上次更新") && b.Evidence.Contains("2026-12-16"), "固定样例：依据含上次更新时间");
        Check(b.Evidence.Contains("一元一次方程") && b.Evidence.Contains("分配律"), "固定样例：依据含掌握度支撑");
        Check(!b.Stable.Contains("学习目标") && !b.Stable.Contains("每周可用时间"), "固定样例：目标与可用时间不冒充优势");
        Check(b.Stable.Length < 120 && b.Stuck.Length < 150 && b.NextStep.Length < 100 && b.Evidence.Length < 220, "固定样例：四段摘要足够简短");
    }

    private static void TestExplicitSections()
    {
        const string profile = """
            # 学习者画像

            ## 哪里稳
            - **计算仔细**：有理数混合运算连续三次全对
            - 愿意先自己想再求助

            ## 哪里卡
            - 几何证明不会写步骤
            - 应用题审题时容易漏条件

            ## 下一步
            1. 每天做 2 道几何证明题，先口述思路再落笔
            2. 周末重做本周错题

            ## 依据
            - 最近三次单元测验与课堂练习记录
            - 2026-12-18 目标诊断
            """;
        var b = StudyBrief.SummarizeProfile(profile);
        Check(b.Stable.Contains("计算仔细") && b.Stable.Contains("愿意先自己想再求助"), "分节画像：哪里稳取显式优势");
        Check(!b.Stable.Contains("**") && !b.Stable.Contains("##"), "分节画像：哪里稳无 Markdown 符号");
        Check(b.Stuck.Contains("几何证明不会写步骤") && b.Stuck.Contains("应用题审题时容易漏条件"), "分节画像：哪里卡取显式薄弱点");
        Check(b.NextStep.Contains("每天做 2 道几何证明题") && !b.NextStep.Contains("周末重做"), "分节画像：下一步优先取第一条明确行动");
        Check(b.Evidence.Contains("最近三次单元测验") && b.Evidence.Contains("2026-12-18 目标诊断"), "分节画像：依据取显式证据");
    }

    private static void TestMasteryBoundary()
    {
        var b = StudyBrief.SummarizeProfile("知识点掌握度：函数 0.70；几何 0.69；概率 1.0；统计 50%");
        Check(b.Stable.Contains("函数（掌握度 70%）"), "掌握度边界：0.70 归入哪里稳");
        Check(b.Stable.Contains("概率（掌握度 100%）"), "掌握度边界：1.0 归入哪里稳");
        Check(!b.Stable.Contains("几何"), "掌握度边界：0.69 不归入哪里稳");
        Check(b.Stuck.Contains("几何（掌握度 69%）"), "掌握度边界：0.69 归入哪里卡");
        Check(b.Stuck.Contains("统计（掌握度 50%）"), "掌握度边界：50% 归入哪里卡");
        Check(!b.Stable.Contains("统计") && !b.Stuck.Contains("函数"), "掌握度边界：两档互斥");
        Check(b.Evidence.Contains("函数（掌握度 70%）") && b.Evidence.Contains("几何（掌握度 69%）"), "掌握度边界：依据含换算后的掌握度");
    }

    private static void TestFallbacksAndNull()
    {
        foreach (var input in new string?[] { null, "", "   \r\n  " })
        {
            var b = StudyBrief.SummarizeProfile(input);
            Check(b.Stable == StudyBrief.NoStable, "空画像：哪里稳给出明确默认值");
            Check(b.Stuck == StudyBrief.NoStuck, "空画像：哪里卡给出明确默认值");
            Check(!string.IsNullOrWhiteSpace(b.NextStep) && b.NextStep.Contains("练习"), "空画像：下一步给出温和行动");
            Check(b.Evidence == StudyBrief.NoEvidence, "空画像：依据给出明确默认值");
        }

        var weakOnly = StudyBrief.SummarizeProfile("主要薄弱点：分数通分不熟");
        Check(weakOnly.NextStep.Contains("分数通分不熟") && weakOnly.NextStep.Contains("专项练习"), "仅薄弱点：下一步由卡点推导");

        var goalOnly = StudyBrief.SummarizeProfile("学习目标：期末达到 85 分");
        Check(goalOnly.NextStep.Contains("期末达到 85 分"), "仅目标：下一步围绕目标给出小练习");

        var prefOnly = StudyBrief.SummarizeProfile("学习偏好：每次先做 2 道基础题");
        Check(prefOnly.NextStep.Contains("每次先做 2 道基础题"), "仅偏好：下一步沿用学习偏好");
    }

    private static void TestMarkdownCleanup()
    {
        var b = StudyBrief.SummarizeProfile("""
            **优势**：<b>审题</b>较细心，[课堂记录](http://example.invalid/private) 显示稳定
            **主要薄弱点**：`移项`时忘记变号
            **下一步**：先复习 [错题说明](http://example.invalid/x) 再做 `3` 道同类题
            **依据**：2026-12-19 的家校记录（**已确认**）
            """);
        foreach (var part in new[] { b.Stable, b.Stuck, b.NextStep, b.Evidence })
        {
            Check(!part.Contains("**") && !part.Contains("`") && !part.Contains("<b>") && !part.Contains("http://"), "清洗：" + Short(part) + " 不含 Markdown/HTML/链接地址");
        }
        Check(b.Stable.Contains("审题") && b.Stable.Contains("稳定"), "清洗：优势保留可见文字");
        Check(b.Stuck.Contains("移项") && b.Stuck.Contains("忘记变号"), "清洗：卡点保留可见文字");
        Check(b.NextStep.Contains("先复习") && b.NextStep.Contains("再做 3 道同类题"), "清洗：下一步保留可见文字");
        Check(b.Evidence.Contains("2026-12-19") && b.Evidence.Contains("已确认"), "清洗：依据保留可见文字");
    }

    private static void TestLongContentIsBounded()
    {
        var longA = new string('稳', 600);
        var longB = new string('卡', 600);
        var longC = new string('行', 600);
        var profile = $"## 优势\n- {longA}\n- 第二个优势：{longA}\n- 第三个优势：{longA}\n## 薄弱点\n- {longB}\n- 第二个卡点：{longB}\n## 下一步\n- {longC}\n- 第二条建议：{longC}\n## 依据\n- 记录一：{longC}\n- 记录二：{longC}\n- 记录三：{longC}\n- 记录四：{longC}\n";
        var b = StudyBrief.SummarizeProfile(profile);
        Check(b.Stable.Length <= 140, "长文本：哪里稳截断到可读长度");
        Check(b.Stuck.Length <= 150, "长文本：哪里卡截断到可读长度");
        Check(b.NextStep.Length <= 90, "长文本：下一步截断到可读长度");
        Check(b.Evidence.Length <= 380, "长文本：依据截断到可读长度");
        Check(!b.Stable.Contains(longA) && !b.Stuck.Contains(longB) && !b.Evidence.Contains(longC), "长文本：不把整段原文搬进摘要");
        Check(b.Stable.Contains('…') && b.Stuck.Contains('…'), "长文本：被截断处以省略号提示");
    }

    private static void TestTableAndStability()
    {
        var input = "| 方面 | 内容 |\n| --- | --- |\n| 优势 | 计算准确 |\n| 薄弱点 | 审题易漏条件 |\n| 依据 | 本周练习记录 |";
        var first = StudyBrief.SummarizeProfile(input);
        var second = StudyBrief.SummarizeProfile(input);
        Check(first == second, "表格画像：同一输入两次摘要完全一致");
        Check(first.Stable.Contains("计算准确"), "表格画像：优势单元格被采纳");
        Check(first.Stuck.Contains("审题易漏条件"), "表格画像：薄弱点单元格被采纳");
        Check(first.Evidence.Contains("本周练习记录"), "表格画像：依据单元格被采纳");

        var withHeadingMarkers = StudyBrief.SummarizeProfile("### 下一步\n> - 明天先复习错题\n");
        Check(withHeadingMarkers.NextStep.Contains("明天先复习错题"), "标题/引用/列表标记：下一步只留行动文字");
        Check(!withHeadingMarkers.NextStep.Contains("#") && !withHeadingMarkers.NextStep.Contains(">"), "标题/引用/列表标记：摘要不含 Markdown 前缀");
    }

    private static string Short(string s) => s.Length <= 24 ? s : s[..24] + "…";

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition)
        {
            Failures.Add(message);
            Console.WriteLine("  [FAIL] " + message);
        }
        else
        {
            Console.WriteLine("  ok  " + message);
        }
    }
}
