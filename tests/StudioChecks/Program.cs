// StudioChecks —— FinEdu 桌面端导出模块（desktop/StudioExport.cs）离线自检。
//
// 全程只操作本进程创建的临时目录：生成真实 .docx / .md，用 ZipArchive + System.Xml.Linq
// 检查 OOXML 结构与可见内容，并额外用 OpenXML SDK 校验器做结构合法性检查。
// 不联网、不调用模型、不读取真实用户数据、不接触应用数据库或密钥。
//
// 运行：dotnet run --project tests\StudioChecks\StudioChecks.csproj -c Release

using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using FinEduApp;

namespace StudioChecks;

internal static class Program
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 14, 7, 0, TimeSpan.FromHours(8));

    private static int _checks;
    private static readonly List<string> Failures = new();
    private static string _work = "";
    private static string? _dumpDir;

    private static ExportDocument? _main;
    private static string _mainMd = "";
    private static byte[] _mainDocx = Array.Empty<byte>();
    private static Dictionary<string, byte[]> _mainParts = new();
    private static XDocument? _mainXml;
    private static string _mainText = "";

    // ------------------------------------------------------------------ 主示例内容（Markdown）

    private const string Assistant1 = """
### 方法讲解

分数乘分数的规则：**分子乘分子，分母乘分母**。用公式表示就是：

$$\frac{2}{3} \times \frac{3}{4}
= \frac{6}{12}
= \frac{1}{2}$$

约分时也可以先约分再相乘，例如 $\frac{2}{3} \times \frac{3}{4}$ 可以先约去 3。

---

## 易错点

- 先复习分数乘法的意义：分子乘分子，分母乘分母。
- 再看约分：能约分的先约分，计算更简单。
  - 约分时，公因数要找最大公因数。
  - 最后结果要化成最简分数。

3. 第一步：读题，圈出关键信息。
4. 第二步：列式并计算。
5. 第三步：检查结果是否最简。

| 步骤 | 算式 | 说明 |
| --- | --- | --- |
| 1 | $\frac{2}{3} \times \frac{3}{4}$ | 先约分：3 和 3 约去 |
| 2 | $\frac{2}{1} \times \frac{1}{4}$ | 分子乘分子，分母乘分母 |
| 3 | $\frac{2}{4} = \frac{1}{2}$ | 化成最简分数 |

> 引用式提示：先约分，再相乘。

```csharp
static Fraction Multiply(Fraction a, Fraction b)
{
    Console.WriteLine("先约分，再相乘");
    return new Fraction(a.Num * b.Num, a.Den * b.Den);
}
```

试试看：$\frac{3}{5} \times \frac{5}{6} = ?$ 独立公式也可以写成 $$a^2 + b^2 = c^2$$。
""";

    private const string Assistant2 = """
## 练习

1. $\frac{1}{2} \times \frac{4}{5} = ?$
2. $\frac{3}{7} \times \frac{7}{9} = ?$
3. 妈妈买了一块蛋糕，小明吃了这块蛋糕的 $\frac{2}{3}$，又吃了剩下的 $\frac{1}{2}$。小明一共吃了这块蛋糕的几分之几？

### 小贴士

记住口诀：**先约分**，再相乘。更多练习可参考[可汗学院分数乘法](https://www.khanacademy.org/math/cc-fifth-grade-math)。

```text
2/3 × 3/4 = 6/12 = 1/2
```

$$\begin{aligned}
a &= b + c \\
d &= e + f
\end{aligned}$$
""";

    private const string User1 = "请用一句话说出你的思路，并说明 6/12 和 1/2 为什么相等。";
    private const string User2 = "老师，我算到 6/12 就停了，为什么还要再约分？\n是不是所有分数都要化成最简分数？";
    private const string User3 = "那再给我几道练习题，最后一道要难一点。";

    private const string HiddenAll = """
可见第一行。
FINEDU_SUGGESTION: {"secret":"SECRET_SUGGESTION"}
可见第二行。
FINEDU_STUDIO_META: {"secret":"SECRET_META"}
FINEDU_STUDY: {"secret":"SECRET_STUDY"}
FINEDU_MEMORY: {"secret":"SECRET_MEMORY"}
FINEDU_GRADE: {"secret":"SECRET_GRADE"}
FINEDU_DELEGATE: {"secret":"SECRET_DELEGATE"}
<think>SECRET_THINK_BLOCK</think>
普通行带 <think>SECRET_INLINE_THOUGHT</think> 但其余保留。
<<<STUDIO_META
SECRET_HEREDOC_LINE
>>>
<think>SECRET_UNCLOSED_THOUGHT
永远不显示的尾行
""";

    // ------------------------------------------------------------------ 入口

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        _work = Path.Combine(Path.GetTempPath(), "finedu-studio-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_work);
        // 可选：`--dump <目录>` 把生成的 md/docx 留档，便于人工用 Word 打开或排查（测试本身不依赖留档）。
        _dumpDir = args.Length >= 2 && args[0] == "--dump" ? args[1] : (args.Length == 1 ? args[0] : null);
        try
        {
            RunAll();
        }
        catch (Exception ex)
        {
            Failures.Add("未捕获异常：" + ex.GetType().Name + ": " + ex.Message);
            Console.WriteLine("未捕获异常：");
            Console.WriteLine(ex);
        }
        finally
        {
            try { Directory.Delete(_work, true); } catch { /* 临时目录清理失败不影响结论 */ }
        }

        Console.WriteLine();
        if (Failures.Count > 0)
        {
            Console.WriteLine($"FAIL: {Failures.Count} 项失败 / 共 {_checks} 项检查。");
            foreach (var f in Failures)
            {
                Console.WriteLine("  - " + f);
            }
            return 1;
        }

        Console.WriteLine($"PASS: 共 {_checks} 项检查全部通过。");
        return 0;
    }

    private static void RunAll()
    {
        Console.WriteLine("[1] 构建主示例文档（Markdown + DOCX）");
        Run("main 构建", () =>
        {
            _main = BuildMainDocument();
            _mainMd = StudioExport.BuildMarkdown(_main);
            _mainDocx = StudioExport.BuildDocx(_main);
            DumpArtifacts(_main, "main");
            _mainParts = CheckPackage(_mainDocx, "main");
            _mainXml = ParseXml(_mainParts["word/document.xml"], "main");
            _mainText = DocumentText(_mainXml);
        });
        if (_mainXml == null)
        {
            return;
        }

        Console.WriteLine("[2] 主文档 Markdown 结构");
        Run("main Markdown", TestMainMarkdown);
        Console.WriteLine("[3] 主文档 Word 结构");
        Run("main Word", TestMainDocx);
        Console.WriteLine("[4] 独立 OpenXML SDK 校验");
        Run("OpenXML main", () => ValidateDocx(_mainDocx, "main"));
        Console.WriteLine("[5] IncludeResults 开关");
        Run("结果开关", TestResultsSwitch);
        Console.WriteLine("[6] 隐藏协议过滤");
        Run("隐藏内容过滤", TestHiddenFiltering);
        Console.WriteLine("[7] 教师角色 / 引用 / XML 转义 / 特殊字符");
        Run("教师角色与转义", TestTeacherAndEscaping);
        Console.WriteLine("[8] 长文本 / 空文档 / null / 仅有结果");
        Run("长文本与空文档", TestLongAndEmpty);
        Console.WriteLine("[9] 导出文件名");
        Run("文件名", TestFileNames);
        Console.WriteLine("[10] 保存与 API 边界");
        Run("保存与 API 边界", TestSaveAndApi);
        Console.WriteLine("[11] 公式写法变体（独占行 $$、\\[ \\]、LaTeX 环境）");
        Run("公式写法变体", TestFormulaVariants);
    }

    private static void Run(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"  ok  {name}");
        }
        catch (Exception ex)
        {
            var site = string.Join(" | ", (ex.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(4));
            Failures.Add($"{name}: 未捕获异常 {ex.GetType().Name}: {ex.Message} @ {site}");
            Console.WriteLine($"  ERR {name}: {ex.GetType().Name}: {ex.Message} @ {site}");
        }
    }

    private static void DumpArtifacts(ExportDocument doc, string slug)
    {
        if (string.IsNullOrEmpty(_dumpDir))
        {
            return;
        }
        Directory.CreateDirectory(_dumpDir);
        StudioExport.SaveMarkdown(doc, Path.Combine(_dumpDir, slug + ".md"));
        StudioExport.SaveDocx(doc, Path.Combine(_dumpDir, slug + ".docx"));
    }

    // ------------------------------------------------------------------ 示例文档

    private static ExportDocument BuildMainDocument()
    {
        return new ExportDocument
        {
            Title = "分数乘法复习 · 第 3 次对话",
            Role = "student",
            ExportedAt = "2026-12-20 14:07",
            IncludeResults = true,
            Dialogue =
            {
                new ExportTurn
                {
                    ActionLabel = "学习教练",
                    IsFollowUp = false,
                    At = "14:01",
                    TargetLabel = "把 2/3 × 3/4 算出来",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "student",
                            At = "14:01",
                            Content = "我想先复习一下分数乘法。",
                        },
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:01",
                            Content = "好的，我们先从 **分数乘分数** 的意义开始。",
                        },
                    },
                },
                new ExportTurn
                {
                    ActionLabel = "错题讲解",
                    IsFollowUp = true,
                    At = "14:04",
                    TargetLabel = "分数乘法练习",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:05",
                            Content = Assistant1,
                        },
                        new ExportMessage
                        {
                            Role = "student",
                            At = "14:05",
                            Quote = User2,
                            Content = User3,
                        },
                    },
                },
                new ExportTurn
                {
                    ActionLabel = "分层练习生成",
                    IsFollowUp = false,
                    At = "14:06",
                    TargetLabel = "分数乘法练习",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:07",
                            Content = Assistant2,
                        },
                    },
                },
            },
            Results =
            {
                new ExportTurn
                {
                    ActionLabel = "分层练习生成",
                    IsFollowUp = false,
                    At = "14:06",
                    TargetLabel = "分数乘法练习",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:06",
                            Content = "### 分层练习\n\n| 层级 | 题目 | 答案 |\n| --- | --- | --- |\n| 基础 | $\\frac{1}{2} \\times \\frac{2}{3}$ | $\\frac{1}{3}$ |\n| 提高 | $\\frac{3}{4} \\times \\frac{8}{9}$ | $\\frac{2}{3}$ |\n\n- 基础题：直接约分。\n- 提高题：先约分再计算。\n\n**温馨提示**：做完后请用 `约分` 检查。",
                        },
                    },
                },
            },
        };
    }

    private static ExportDocument BuildHiddenDocument()
    {
        return new ExportDocument
        {
            Title = "隐藏过滤测试\nFINEDU_STUDIO_META: {\"secret\":\"SECRET_TITLE_META\"}\n<think>SECRET_TITLE_THINK</think>可见标题",
            Role = "student",
            ExportedAt = "2026-12-20 14:10",
            IncludeResults = true,
            Dialogue =
            {
                new ExportTurn
                {
                    ActionLabel = "过滤测试\nFINEDU_DELEGATE: {\"x\":1}",
                    IsFollowUp = false,
                    At = "14:10\nFINEDU_GRADE: {\"secret\":\"SECRET_AT\"}",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "user",
                            At = "14:11\nFINEDU_MEMORY: {\"secret\":\"SECRET_MSG_AT\"}",
                            Quote = "引用开头\nFINEDU_SUGGESTION: {\"secret\":\"SECRET_QUOTE\"}\n引用结尾",
                            Content = "\uFEFF" + HiddenAll,
                        },
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:12",
                            Content = "AI 可见回复：先约分，再相乘。\nFINEDU_MEMORY: {\"secret\": \"SECRET_ASSISTANT_MEMORY\"}\nAI 结尾。",
                        },
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:13",
                            Content = "FINEDU_SUGGESTION: {\"secret\":\"SECRET_HIDDEN_ONLY_MESSAGE\"}",
                        },
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:14",
                            Content = "  \n\n   ",
                        },
                    },
                },
                new ExportTurn
                {
                    ActionLabel = "仅隐藏内容轮",
                    IsFollowUp = false,
                    At = "14:14",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:14",
                            Content = "FINEDU_STUDIO_META: {\"secret\":\"SECRET_HIDDEN_TURN\"}\n<think>SECRET_HIDDEN_TURN_THINK</think>",
                        },
                    },
                },
            },
            Results =
            {
                new ExportTurn
                {
                    ActionLabel = "结果过滤",
                    IsFollowUp = false,
                    At = "14:15",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:15",
                            Content = "### 结果小标题\n结果可见正文_RESULT_VISIBLE。\n\n| 列A | 列B |\n| --- | --- |\n| 值1 | 值2 |\nFINEDU_GRADE: {\"secret\": \"SECRET_RESULT_GRADE\"}",
                        },
                    },
                },
                new ExportTurn
                {
                    ActionLabel = "隐藏结果",
                    IsFollowUp = false,
                    At = "14:16",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "14:16",
                            Content = "FINEDU_SUGGESTION: {\"secret\":\"SECRET_HIDDEN_RESULT\"}",
                        },
                    },
                },
            },
        };
    }

    private static ExportDocument BuildTeacherDocument()
    {
        return new ExportDocument
        {
            Title = "备课：一次函数 & <复习> \"引号\" '单引号'",
            Role = "teacher",
            ExportedAt = "2026-12-20 15:00",
            IncludeResults = false,
            Dialogue =
            {
                new ExportTurn
                {
                    ActionLabel = "备课设计",
                    IsFollowUp = true,
                    At = "15:00",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "teacher",
                            At = "15:00",
                            Quote = "仅引用: 上一次的备课要点",
                            Content = "",
                        },
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "15:01",
                            Content = "教师端内容：\n\n- 目标：理解 $y = kx + b$\n- 重点：**斜率**与截距\n\n比较 3 < 5 且 7 > 2，符号 & \"引号\" 与 '单引号'。\n\nEmoji 😀 与生僻字 𠮷 也应保留。",
                        },
                        new ExportMessage
                        {
                            Role = "system",
                            At = "15:00",
                            Content = "SECRET_SYSTEM_PROMPT_SHOULD_NOT_EXPORT",
                        },
                        new ExportMessage
                        {
                            Role = "tool",
                            At = "15:00",
                            Content = "SECRET_TOOL_RESULT_SHOULD_NOT_EXPORT",
                        },
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "15:00",
                            Content = "   \n\n  ",
                        },
                    },
                },
            },
            Results =
            {
                new ExportTurn
                {
                    ActionLabel = "不应出现的结果",
                    IsFollowUp = false,
                    At = "15:02",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "15:02",
                            Content = "RESULT_SHOULD_NOT_APPEAR_IN_TEACHER_DOC",
                        },
                    },
                },
            },
        };
    }

    private static string LongPara() =>
        string.Concat(Enumerable.Repeat("很长的一段中文正文，用于测试 Word 长文本换行与 XML 转义。", 100));

    private static string LongToken() => string.Concat(Enumerable.Repeat("LongToken0123456789", 700));

    private static ExportDocument BuildLongDocument()
    {
        return new ExportDocument
        {
            Title = new string('题', 120),
            Role = "student",
            ExportedAt = "2026-12-20 15:10",
            IncludeResults = false,
            Dialogue =
            {
                new ExportTurn
                {
                    ActionLabel = "长文本测试",
                    IsFollowUp = false,
                    At = "15:10",
                    Messages =
                    {
                        new ExportMessage
                        {
                            Role = "assistant",
                            At = "15:10",
                            Content = LongPara() + "\n\n" + LongToken() + "\n\n结尾标记_END_OF_LONG_DOC",
                        },
                    },
                },
            },
        };
    }

    // ------------------------------------------------------------------ 主文档 Markdown 检查

    private static void TestMainMarkdown()
    {
        var md = _mainMd;

        Check(md.StartsWith("# 分数乘法复习 · 第 3 次对话\n\n", StringComparison.Ordinal), "md: 首行是会话标题 H1");
        Check(md.Contains("- 角色：学生\n"), "md: 副信息含角色（学生）");
        Check(md.Contains("- 导出时间：2026-12-20 14:07\n"), "md: 副信息含导出时间");
        Check(md.Contains("- 导出方式：本机离线导出（不调用模型、不上传服务器）\n"), "md: 声明本机离线导出");
        Check(md.Contains("> 隐私提醒："), "md: 含隐私提醒引用");
        Check(md.Contains("\n---\n\n## 对话记录\n\n"), "md: 含「对话记录」分节");
        Check(md.Contains("\n---\n\n## 生成结果\n\n"), "md: IncludeResults=true 时含「生成结果」分节");

        // 轮次与追问/对象
        Check(md.Contains("### 第 1 轮 · 学习教练\n\n"), "md: 第 1 轮标题含动作名");
        Check(md.Contains("### 第 2 轮 · 错题讲解\n\n"), "md: 第 2 轮标题含动作名");
        Check(md.Contains("### 第 3 轮 · 分层练习生成\n\n"), "md: 第 3 轮标题含动作名");
        Check(md.Contains("- 动作：学习教练\n- 时间：14:01\n- 追问：否\n"), "md: 第 1 轮元信息（时间/非追问，不显示对象）");
        Check(md.Contains("- 动作：错题讲解\n- 时间：14:04\n- 追问：是（本轮为追问，对象：分数乘法练习）\n"), "md: 第 2 轮元信息（本轮为追问 + 对象）");
        Check(md.Contains("- 动作：分层练习生成\n- 时间：14:06\n- 追问：否\n"), "md: 第 3 轮元信息（非追问不显示对象）");
        Check(md.Contains("### 结果 1 · 分层练习生成\n\n"), "md: 结果标题含动作名");
        Check(md.Contains("- 动作：分层练习生成\n- 时间：14:06\n- 追问：否\n"), "md: 结果元信息");

        // 消息角色与时间
        Check(md.Contains("#### 学生 · 14:01\n\n"), "md: 学生消息角色+时间");
        Check(md.Contains("#### AI 助手 · 14:01\n\n"), "md: AI 助手消息角色+时间");
        Check(md.Contains("#### 学生 · 14:05\n\n**引用**\n\n> 老师，我算到 6/12 就停了，为什么还要再约分？\n> 是不是所有分数都要化成最简分数？\n\n那再给我几道练习题，最后一道要难一点。\n"), "md: 引用块独立成 > 引用行，正文保留，追问紧随引用");
        Check(md.Contains("#### AI 助手 · 14:07\n\n"), "md: AI 助手消息时间 14:07");
        Check(CountOf(md, "#### 学生 · ") == 2, $"md: 学生消息 2 条（实际 {CountOf(md, "#### 学生 · ")}）");
        Check(CountOf(md, "#### AI 助手 · ") == 4, $"md: AI 助手消息 4 条（对话 3 条 + 结果 1 条；实际 {CountOf(md, "#### AI 助手 · ")}）");

        // Markdown 原始结构完整保留
        Check(md.Contains("$$\\frac{2}{3} \\times \\frac{3}{4}\n= \\frac{6}{12}\n= \\frac{1}{2}$$\n"), "md: 多行 $$ 公式块原样保留");
        Check(md.Contains("$\\frac{2}{3} \\times \\frac{3}{4}$"), "md: 行内 $...$ 公式保留");
        Check(md.Contains("$$a^2 + b^2 = c^2$$"), "md: 行内 $$...$$ 公式保留");
        Check(md.Contains("$$\\begin{aligned}\na &= b + c \\\\\nd &= e + f\n\\end{aligned}$$\n"), "md: aligned 公式环境保留");
        Check(md.Contains("| 步骤 | 算式 | 说明 |\n| --- | --- | --- |\n| 1 | $\\frac{2}{3} \\times \\frac{3}{4}$ | 先约分：3 和 3 约去 |\n| 2 | $\\frac{2}{1} \\times \\frac{1}{4}$ | 分子乘分子，分母乘分母 |\n| 3 | $\\frac{2}{4} = \\frac{1}{2}$ | 化成最简分数 |\n"), "md: pipe 表格原样保留（含公式）");
        Check(md.Contains("- 先复习分数乘法的意义：分子乘分子，分母乘分母。\n- 再看约分：能约分的先约分，计算更简单。\n  - 约分时，公因数要找最大公因数。\n  - 最后结果要化成最简分数。\n"), "md: 嵌套无序列表保留");
        Check(md.Contains("3. 第一步：读题，圈出关键信息。\n4. 第二步：列式并计算。\n5. 第三步：检查结果是否最简。\n"), "md: 有序列表（从 3 开始）保留");
        Check(md.Contains("```csharp\nstatic Fraction Multiply(Fraction a, Fraction b)\n{\n    Console.WriteLine(\"先约分，再相乘\");\n    return new Fraction(a.Num * b.Num, a.Den * b.Den);\n}\n```\n"), "md: csharp 代码块（含缩进/引号）原样保留");
        Check(md.Contains("```text\n2/3 × 3/4 = 6/12 = 1/2\n```\n"), "md: text 代码块保留");
        Check(md.Contains("> 引用式提示：先约分，再相乘。\n"), "md: 正文里的 > 引用保留");
        Check(md.Contains("- 基础题：直接约分。\n- 提高题：先约分再计算。\n"), "md: 结果里的列表保留");
        Check(md.Contains("| 层级 | 题目 | 答案 |\n| --- | --- | --- |\n| 基础 | $\\frac{1}{2} \\times \\frac{2}{3}$ | $\\frac{1}{3}$ |\n| 提高 | $\\frac{3}{4} \\times \\frac{8}{9}$ | $\\frac{2}{3}$ |\n"), "md: 结果里的 pipe 表格保留");
        Check(md.Contains("**温馨提示**：做完后请用 `约分` 检查。"), "md: 结果里的粗体与行内代码保留");
        Check(md.Contains("### 分层练习\n"), "md: 结果里的三级标题保留");

        AssertNoHidden(md, "md/main");
        Console.WriteLine($"  md 长度 {md.Length} 字符；轮次 3、结果 1、引用块 1。");
    }

    // ------------------------------------------------------------------ 主文档 Word 检查

    private static void TestMainDocx()
    {
        var xml = _mainXml!;
        var text = _mainText;

        // ---- 标题 / 副标题 / 元信息
        Equal("分数乘法复习 · 第 3 次对话", ParagraphText(OnlyParagraph(xml, "Title")), "docx: Title 段落=会话标题");
        Check(!ParagraphText(OnlyParagraph(xml, "Title")).Contains("小明"), "docx: 标题不含学生姓名");
        var subtitle = ParagraphText(OnlyParagraph(xml, "Subtitle"));
        Check(subtitle.Contains("角色：学生"), $"docx: 副标题含角色（实际：{subtitle}）");
        Check(subtitle.Contains("导出时间：2026-12-20 14:07"), $"docx: 副标题含导出时间（实际：{subtitle}）");

        CheckSequence(
            new[]
            {
                "导出方式：本机离线导出（不调用模型、不上传服务器）",
                "动作：学习教练　·　时间：14:01　·　追问：否",
                "动作：错题讲解　·　时间：14:04　·　追问：是（本轮为追问，对象：分数乘法练习）",
                "动作：分层练习生成　·　时间：14:06　·　追问：否",
                "动作：分层练习生成　·　时间：14:06　·　追问：否",
            },
            TextsOf(xml, "FinMeta"),
            "docx: FinMeta 依次为导出方式 + 3 轮 + 1 条结果（含追问/对象）");

        var privacy = ParagraphText(OnlyParagraph(xml, "FinPrivacy"));
        Equal(StudioExport.PrivacyNotice(_main!), privacy, "docx: FinPrivacy 段落=PrivacyNotice(doc)");
        Check(privacy.Contains("隐私提醒") && privacy.Contains("本地加密环境"), "docx: 隐私提醒说明离开本地加密环境");

        CheckSequence(new[] { "对话记录", "生成结果" }, TextsOf(xml, "Heading1"), "docx: H1 分节=对话记录/生成结果");
        CheckSequence(
            new[]
            {
                "第 1 轮 · 学习教练",
                "第 2 轮 · 错题讲解",
                "易错点",
                "第 3 轮 · 分层练习生成",
                "练习",
                "结果 1 · 分层练习生成",
            },
            TextsOf(xml, "Heading2"),
            "docx: H2 依次为轮次/结果标题与正文 ## 小标题（动作名/追问对象不混入）");
        var turnHeadings = TextsOf(xml, "Heading2").Where(h => h.StartsWith("第 ", StringComparison.Ordinal) || h.StartsWith("结果 ", StringComparison.Ordinal)).ToArray();
        CheckSequence(
            new[] { "第 1 轮 · 学习教练", "第 2 轮 · 错题讲解", "第 3 轮 · 分层练习生成", "结果 1 · 分层练习生成" },
            turnHeadings,
            "docx: 轮次/结果标题（4 个，动作名/追问对象不混入）");
        CheckSequence(new[] { "方法讲解", "小贴士", "分层练习" }, TextsOf(xml, "Heading3"), "docx: 正文与结果里的 ### 标题转为 Heading3");

        // ---- 角色与时间
        CheckSequence(
            new[]
            {
                "学生 · 14:01",
                "AI 助手 · 14:01",
                "AI 助手 · 14:05",
                "学生 · 14:05",
                "AI 助手 · 14:07",
                "AI 助手 · 14:06",
            },
            TextsOf(xml, "FinMessage"),
            "docx: FinMessage 依次区分学生/AI 助手并保留时间（含结果消息）");

        // 对话正文消息在结果分节之前；结果仅在“生成结果”分节中出现
        var body = xml.Root!.Element(W + "body")!;
        int resultHeading = body.Elements(W + "p").ToList().FindIndex(p => StyleOf(p) == "Heading1" && ParagraphText(p) == "生成结果");
        var beforeResultParagraphs = body.Elements(W + "p").Take(resultHeading).ToList();
        var afterResultParagraphs = body.Elements(W + "p").Skip(resultHeading + 1).ToList();
        Check(resultHeading > 0, "docx: 找到「生成结果」标题且位于对话之后");
        Check(beforeResultParagraphs.Any(p => ParagraphText(p) == "试试看：$\\frac{3}{5} \\times \\frac{5}{6} = ?$ 独立公式也可以写成 $$a^2 + b^2 = c^2$$。"), "docx: 对话正文位于「生成结果」之前");
        Check(afterResultParagraphs.Any(p => ParagraphText(p) == "温馨提示：做完后请用 约分 检查。"), "docx: 结果正文位于「生成结果」之后");
        Check(!beforeResultParagraphs.Any(p => ParagraphText(p).Contains("温馨提示")), "docx: 对话部分不混入结果正文");

        // ---- 行内结构：粗体 / 行内代码 / 链接 / 数学
        var boldPara = xml.Descendants(W + "p").First(p => ParagraphText(p).Contains("好的，我们先从 分数乘分数 的意义开始。"));
        var boldRun = Runs(boldPara).Single(r => RunText(r) == "分数乘分数");
        Check(boldRun.Element(W + "rPr")?.Element(W + "b") != null, "docx: **分数乘分数** 转为加粗 run");
        var boldPara2 = xml.Descendants(W + "p").First(p => ParagraphText(p).Contains("记住口诀：先约分，再相乘。"));
        Check(Runs(boldPara2).Any(r => RunText(r) == "先约分" && r.Element(W + "rPr")?.Element(W + "b") != null), "docx: **先约分** 转为加粗 run");

        var resultWarmPara = xml.Descendants(W + "p").First(p => ParagraphText(p).Contains("温馨提示：做完后请用 约分 检查。"));
        var resultInlineCode = Runs(resultWarmPara).Single(r => RunText(r) == "约分");
        Check(resultInlineCode.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value == "Consolas", "docx: 结果中的行内代码 `约分` 保留为等宽 run");
        Check(Runs(resultWarmPara).Any(r => RunText(r) == "温馨提示" && r.Element(W + "rPr")?.Element(W + "b") != null), "docx: 结果中的 **温馨提示** 加粗");

        var linkPara = xml.Descendants(W + "p").First(p => ParagraphText(p).Contains("可汗学院分数乘法"));
        var linkRun = Runs(linkPara).Single(r => RunText(r) == "可汗学院分数乘法");
        var linkPr = linkRun.Element(W + "rPr");
        Check(linkPr?.Element(W + "u") != null, "docx: Markdown 链接文字带下划线");
        Check(ParagraphText(linkPara).Contains("（https://www.khanacademy.org/math/cc-fifth-grade-math）"), "docx: 链接 URL 作为可见文本保留（不漏可见内容）");

        // 行内公式保留 LaTeX
        Equal("$\\frac{2}{3} \\times \\frac{3}{4}$", RunText(Runs(xml.Descendants(W + "p").First(p => ParagraphText(p).Contains("可以先约去 3"))).Single(r => RunText(r) == "$\\frac{2}{3} \\times \\frac{3}{4}$")), "docx: 行内公式 $...$ 完整保留");
        Check(Runs(xml.Descendants(W + "p").First(p => ParagraphText(p).Contains("可以先约去 3"))).Any(r => r.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value == "Cambria Math"), "docx: 数学 run 使用 Cambria Math 字体");
        Check(text.Contains("$$a^2 + b^2 = c^2$$"), "docx: 行内 $$...$$ 公式文本保留");

        // ---- 独立公式块
        Equal("$$\\frac{2}{3} \\times \\frac{3}{4}\n= \\frac{6}{12}\n= \\frac{1}{2}$$", FindParagraphText(xml, "$$\\frac{2}{3}"), "docx: 多行 $$ 公式块为独立居中段落（保留 $$ 与换行）");
        var displayMath = xml.Descendants(W + "p").First(p => ParagraphText(p).StartsWith("$$\\frac{2}{3}", StringComparison.Ordinal));
        var displayRun = Runs(displayMath).Single();
        Check(displayRun.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value == "Cambria Math", "docx: 独立公式 run 使用 Cambria Math");
        Equal("center", displayMath.Element(W + "pPr")?.Element(W + "jc")?.Attribute(W + "val")?.Value, "docx: 独立公式段落居中");
        Check(displayMath.Element(W + "pPr")?.Element(W + "pStyle") == null, "docx: 独立公式不是普通正文样式");
        Check(displayRun.Descendants(W + "br").Count() == 2, $"docx: 公式块内 2 处换行以 w:br 保留（实际 {displayRun.Descendants(W + "br").Count()}）");
        Equal("$$\\begin{aligned}\na &= b + c \\\\\nd &= e + f\n\\end{aligned}$$", FindParagraphText(xml, "$$\\begin{aligned}"), "docx: aligned 公式环境为独立段落并保留反斜杠/换行");
        Check(text.Contains("\\frac{1}{2} \\times \\frac{4}{5} = ?"), "docx: 列表项中的公式 LaTeX 文本保留");
        Check(text.Contains("\\frac{2}{3}") && text.Contains("小明一共吃了这块蛋糕的几分之几"), "docx: 有序列表长句与公式保留");

        // ---- 表格：真正的 Word 表格
        var tables = xml.Descendants(W + "tbl").ToList();
        Check(tables.Count == 2, $"docx: pipe 表格转为 2 个真实 <w:tbl>（实际 {tables.Count}）");
        Check(xml.Descendants(W + "tr").Count() == 7, $"docx: 表格总行数 4+3=7（实际 {xml.Descendants(W + "tr").Count()}）");
        var mainTable = tables[0];
        foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
        {
            var border = mainTable.Element(W + "tblPr")?.Element(W + "tblBorders")?.Element(W + side);
            Check(border?.Attribute(W + "val")?.Value == "single", $"docx: 主表格 {side} 边框为单线（w:val=single）");
        }
        var tableRows = mainTable.Elements(W + "tr").ToList();
        Check(tableRows.Count == 4, "docx: 主表格 4 行（表头+分隔行剔除+3 数据行）");
        Check(tableRows[0].Element(W + "trPr")?.Element(W + "tblHeader") != null, "docx: 表头行设置 <w:tblHeader/>");
        Check(tableRows.Skip(1).All(r => r.Element(W + "trPr")?.Element(W + "tblHeader") == null), "docx: 数据行不重复表头标记");
        Check(tableRows[0].Descendants(W + "tc").Count() == 3 && tableRows.All(r => r.Elements(W + "tc").Count() == 3), "docx: 表格为 4 行 × 3 列");
        Check(tableRows[0].Descendants(W + "shd").Any(s => s.Attribute(W + "fill")?.Value == "EDF5F4"), "docx: 表头单元格有底纹");
        Check(tableRows[0].Descendants(W + "r").All(r => r.Element(W + "rPr")?.Element(W + "b") != null), "docx: 表头文字全部加粗");
        CheckSequence(
            new[] { "步骤", "算式", "说明", "1", "$\\frac{2}{3} \\times \\frac{3}{4}$", "先约分：3 和 3 约去", "2", "$\\frac{2}{1} \\times \\frac{1}{4}$", "分子乘分子，分母乘分母", "3", "$\\frac{2}{4} = \\frac{1}{2}$", "化成最简分数" },
            tableRows.SelectMany(r => r.Elements(W + "tc").Select(CellText)).ToArray(),
            "docx: 主表格逐格文本（表头/数据/公式）正确");
        var mathCellRun = tableRows[1].Elements(W + "tc").ElementAt(1).Descendants(W + "r").First();
        Check(RunText(mathCellRun) == "$\\frac{2}{3} \\times \\frac{3}{4}$" && mathCellRun.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value == "Cambria Math", "docx: 表格单元格内公式保留 LaTeX 并使用数学字体");
        var resultTable = tables[1];
        CheckSequence(
            new[] { "层级", "题目", "答案", "基础", "$\\frac{1}{2} \\times \\frac{2}{3}$", "$\\frac{1}{3}$", "提高", "$\\frac{3}{4} \\times \\frac{8}{9}$", "$\\frac{2}{3}$" },
            resultTable.Descendants(W + "tr").SelectMany(r => r.Elements(W + "tc").Select(CellText)).ToArray(),
            "docx: 结果中的表格逐格文本正确");

        // ---- 列表：项目符号 / 编号 / 嵌套层级
        Check(xml.Descendants(W + "numPr").Any(), "docx: 列表段落带 <w:numPr>");
        Check(xml.Descendants(W + "p").Where(p => ParagraphText(p) == "先复习分数乘法的意义：分子乘分子，分母乘分母。").All(p => p.Element(W + "pPr")?.Element(W + "pStyle") == null), "docx: 列表段落不使用普通正文样式（由 numbering 定义）");
        var allBullets = FindListItems(xml, "1");
        CheckSequence(
            new[]
            {
                "先复习分数乘法的意义：分子乘分子，分母乘分母。",
                "再看约分：能约分的先约分，计算更简单。",
                "约分时，公因数要找最大公因数。",
                "最后结果要化成最简分数。",
                "基础题：直接约分。",
                "提高题：先约分再计算。",
            },
            allBullets.Select(x => x.Text).ToArray(),
            "docx: 项目符号列表逐项文本正确（含结果里的列表）");
        CheckSequence(new[] { "0", "0", "1", "1", "0", "0" }, allBullets.Select(x => x.Ilvl).ToArray(), "docx: 嵌套列表 ilvl=1，其余 ilvl=0");
        var bulletNumIds = allBullets.Select(x => x.NumId).Distinct().ToArray();
        Check(bulletNumIds.Length == 1 && bulletNumIds[0] == "1", $"docx: 所有无序列表共用 bullet numId=1（实际 {string.Join(",", bulletNumIds)}）");

        var ordered = xml.Descendants(W + "p").Select(p => ReadListItem(p)).Where(x => x != null && x.NumId != "1").Select(x => x!).ToList();
        CheckSequence(
            new[]
            {
                "第一步：读题，圈出关键信息。",
                "第二步：列式并计算。",
                "第三步：检查结果是否最简。",
                "$\\frac{1}{2} \\times \\frac{4}{5} = ?$",
                "$\\frac{3}{7} \\times \\frac{7}{9} = ?$",
                "妈妈买了一块蛋糕，小明吃了这块蛋糕的 $\\frac{2}{3}$，又吃了剩下的 $\\frac{1}{2}$。小明一共吃了这块蛋糕的几分之几？",
            },
            ordered.Select(x => x.Text).ToArray(),
            "docx: 有序列表逐项文本正确（两段列表）");
        Check(ordered.All(x => x.Ilvl == "0"), "docx: 有序列表均为顶层 ilvl=0");
        Check(ordered.Take(3).Select(x => x.NumId).Distinct().Count() == 1 && ordered.Skip(3).Select(x => x.NumId).Distinct().Count() == 1, "docx: 每段有序列表各自使用一个 numId");
        Check(ordered[0].NumId != ordered[3].NumId, "docx: 两段有序列表使用不同 numId（不连续编号）");
        var numbering = ParseXml(_mainParts["word/numbering.xml"], "main/numbering");
        Check(numbering.Descendants(W + "abstractNum").Any(a => a.Attribute(W + "abstractNumId")?.Value == "0"), "docx: numbering.xml 定义 bullet abstractNum 0");
        Check(numbering.Descendants(W + "abstractNum").Any(a => a.Attribute(W + "abstractNumId")?.Value == "1"), "docx: numbering.xml 定义 ordered abstractNum 1");
        var firstOrderedNum = numbering.Descendants(W + "num").FirstOrDefault(n => n.Attribute(W + "numId")?.Value == ordered[0].NumId);
        Equal("3", firstOrderedNum?.Descendants(W + "startOverride").FirstOrDefault()?.Attribute(W + "val")?.Value, "docx: 从 3 开始的有序列表写入 startOverride=3");
        var bulletLevels = numbering.Descendants(W + "abstractNum").First(a => a.Attribute(W + "abstractNumId")?.Value == "0").Elements(W + "lvl").Select(l => l.Attribute(W + "ilvl")?.Value).ToArray();
        Check(bulletLevels.Contains("1"), "docx: bullet abstractNum 定义了 ilvl=1 的二级符号");

        // ---- 代码块：等宽字体 + 逐行保留
        var codeParagraphs = xml.Descendants(W + "p").Where(p => StyleOf(p) == "FinCode").ToList();
        var codeTexts = codeParagraphs.Select(ParagraphText).ToArray();
        CheckSequence(
            new[]
            {
                "static Fraction Multiply(Fraction a, Fraction b)",
                "{",
                "    Console.WriteLine(\"先约分，再相乘\");",
                "    return new Fraction(a.Num * b.Num, a.Den * b.Den);",
                "}",
                "2/3 × 3/4 = 6/12 = 1/2",
            },
            codeTexts,
            "docx: 代码块逐行转为 FinCode 段落（保留 4 空格缩进/引号/空行剔除后结构）");
        foreach (var cp in codeParagraphs)
        {
            var runPr = Runs(cp).FirstOrDefault()?.Element(W + "rPr");
            if (runPr?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value != "Consolas")
            {
                Check(false, $"docx: 代码行缺少 Consolas 等宽字体：{ParagraphText(cp).Trim()}");
            }
        }
        Check(true, "docx: 所有代码行 run 均使用 Consolas 等宽字体");
        Check(codeParagraphs[2].Descendants(W + "t").All(t => t.Attribute(XNamespace.Xml + "space")?.Value == "preserve"), "docx: 代码 run 的 w:t 带 xml:space=preserve 以保留缩进");
        var codeLine2 = codeParagraphs[2];
        Equal("    Console.WriteLine(\"先约分，再相乘\");", ParagraphText(codeLine2), "docx: 代码缩进 4 空格与引号原样保留");
        var codeBorder = ParseXml(_mainParts["word/styles.xml"], "main/styles").Descendants(W + "style").FirstOrDefault(s => s.Attribute(W + "styleId")?.Value == "FinCode");
        Check(codeBorder?.Descendants(W + "rFonts").Any(f => f.Attribute(W + "ascii")?.Value == "Consolas") == true, "docx: styles.xml 的 FinCode 样式定义 Consolas");
        var codeShading = codeParagraphs[1].Element(W + "pPr")?.Element(W + "shd");
        Check(codeBorder?.Descendants(W + "shd").Any() == true, "docx: FinCode 样式带代码底纹");

        // ---- 引用：独立 FinQuote 段落（缩进/斜体）
        CheckSequence(
            new[]
            {
                "引用式提示：先约分，再相乘。",
                "老师，我算到 6/12 就停了，为什么还要再约分？",
                "是不是所有分数都要化成最简分数？",
            },
            TextsOf(xml, "FinQuote"),
            "docx: Quote 字段与正文 > 引用转为独立 FinQuote 段落（逐行）");
        CheckSequence(new[] { "引用" }, TextsOf(xml, "FinQuoteLabel"), "docx: 引用块前有独立「引用」标签");
        var stylesXml = ParseXml(_mainParts["word/styles.xml"], "main/styles");
        var quoteStyle = stylesXml.Descendants(W + "style").First(s => s.Attribute(W + "styleId")?.Value == "FinQuote");
        Check(quoteStyle.Descendants(W + "i").Any(), "docx: FinQuote 样式含斜体");
        Check(quoteStyle.Descendants(W + "ind").Any(i => i.Attribute(W + "left") != null), "docx: FinQuote 样式含左缩进");
        int quoteLabelIndex = body.Elements(W + "p").ToList().FindIndex(p => StyleOf(p) == "FinQuoteLabel");
        var quoteSeq = body.Elements(W + "p").Skip(quoteLabelIndex).Take(3).Select(StyleOf).ToArray();
        CheckSequence(new[] { "FinQuoteLabel", "FinQuote", "FinQuote" }, quoteSeq, "docx: 「引用」标签后紧跟两行引用内容");

        // ---- 不丢正文
        foreach (var visible in new[]
        {
            "我想先复习一下分数乘法。",
            "分数乘分数的规则：分子乘分子，分母乘分母。用公式表示就是：",
            "约分时也可以先约分再相乘，例如 $\\frac{2}{3} \\times \\frac{3}{4}$ 可以先约去 3。",
            "试试看：$\\frac{3}{5} \\times \\frac{5}{6} = ?$ 独立公式也可以写成 $$a^2 + b^2 = c^2$$。",
            "记住口诀：先约分，再相乘。更多练习可参考可汗学院分数乘法（https://www.khanacademy.org/math/cc-fifth-grade-math）。",
            "妈妈买了一块蛋糕，小明吃了这块蛋糕的 $\\frac{2}{3}$，又吃了剩下的 $\\frac{1}{2}$。小明一共吃了这块蛋糕的几分之几？",
            "温馨提示：做完后请用 约分 检查。",
        })
        {
            Check(text.Contains(visible, StringComparison.Ordinal), $"docx: 可见正文未丢失：{Shorten(visible)}");
        }
        Check(text.Contains("**", StringComparison.Ordinal) == false, "docx: 粗体标记 ** 已转为格式、不以字面残留");
        Check(!text.Contains("```"), "docx: 代码围栏 ``` 不作为正文残留");

        AssertNoHidden(text, "docx/main text");
        AssertNoHidden(Encoding.UTF8.GetString(_mainParts["word/document.xml"]), "docx/main raw document.xml");
        Console.WriteLine($"  document.xml {_mainParts["word/document.xml"].Length} 字节；段落 {xml.Descendants(W + "p").Count()} 个；表格 2 个；可见文本 {text.Length} 字符。");
    }

    // ------------------------------------------------------------------ IncludeResults 开关

    private static void TestResultsSwitch()
    {
        var off = BuildMainDocument();
        off.IncludeResults = false;
        Check(off.Results.Count > 0, "结果开关: 传入的 Results 非空（验证导出确实尊重开关）");

        var md = StudioExport.BuildMarkdown(off);
        Check(!md.Contains("## 生成结果"), "结果开关/md: IncludeResults=false 不输出「生成结果」分节");
        Check(!md.Contains("结果 1"), "结果开关/md: IncludeResults=false 不输出结果标题");
        Check(!md.Contains("结果里的分层练习结果"), "结果开关/md: IncludeResults=false 不输出结果正文");
        Check(!md.Contains("温馨提示"), "结果开关/md: IncludeResults=false 不输出结果中的内容");
        Check(md.Contains("### 第 3 轮 · 分层练习生成") && md.Contains("### 小贴士"), "结果开关/md: 对话内容仍完整输出");
        Check(!md.Contains("**温馨提示**：做完后请用 `约分` 检查。"), "结果开关/md: 结果里的粗体/行内代码不出现");

        var bytes = StudioExport.BuildDocx(off);
        var parts = CheckPackage(bytes, "results-off");
        var xml = ParseXml(parts["word/document.xml"], "results-off");
        var text = DocumentText(xml);
        CheckSequence(new[] { "对话记录" }, TextsOf(xml, "Heading1"), "结果开关/docx: H1 仅「对话记录」");
        Check(!text.Contains("生成结果"), "结果开关/docx: 不含「生成结果」标题文本");
        Check(!text.Contains("结果里的分层练习结果"), "结果开关/docx: 不含结果正文");
        Check(!text.Contains("温馨提示"), "结果开关/docx: 不含结果段落");
        Check(xml.Descendants(W + "tbl").Count() == 1, "结果开关/docx: 仅保留对话中的 1 个表格");
        Check(xml.Descendants(W + "p").First(p => StyleOf(p) == "Heading1").Element(W + "pPr")?.Element(W + "pageBreakBefore") == null, "结果开关/docx: 对话分节标题不携带分页符");
        Check(xml.Descendants(W + "pageBreakBefore").Count() == 0, "结果开关/docx: 无分页符残留");
        Equal("AI 助手 · 14:07", TextsOf(xml, "FinMessage").Last(), "结果开关/docx: 最后一条消息是对话最后一条，而非结果消息");
        Check(!TextsOf(xml, "FinMeta").Any(m => m.Contains("结果")), "结果开关/docx: FinMeta 不含结果轮");
        ValidateDocx(bytes, "results-off");

        // 显式清空 Results 也一致
        var cleared = BuildMainDocument();
        cleared.Results.Clear();
        cleared.IncludeResults = true;
        Check(!StudioExport.BuildMarkdown(cleared).Contains("生成结果"), "结果开关/md: Results 为空时不输出「生成结果」");

        // 仅有结果（IncludeResults=true）
        var onlyResults = new ExportDocument
        {
            Title = "只有结果的会话",
            Role = "student",
            ExportedAt = "2026-12-20 15:20",
            IncludeResults = true,
            Results =
            {
                new ExportTurn
                {
                    ActionLabel = "分层练习生成",
                    IsFollowUp = true,
                    At = "15:20",
                    TargetLabel = "分数乘法",
                    Messages =
                    {
                        new ExportMessage { Role = "assistant", At = "15:20", Content = "### 仅结果小标题\n仅结果正文_ONLY_RESULTS。" },
                    },
                },
            },
        };
        var onlyMd = StudioExport.BuildMarkdown(onlyResults);
        Check(onlyMd.Contains("## 对话记录\n\n（暂无可导出的对话内容）\n"), "结果开关/md: 对话为空时给出占位说明");
        Check(onlyMd.Contains("---\n\n## 生成结果\n\n### 结果 1 · 分层练习生成\n\n"), "结果开关/md: 仅有结果时仍输出结果分节与标题");
        Check(onlyMd.Contains("- 追问：是（本轮为追问，对象：分数乘法）\n"), "结果开关/md: 结果轮也支持追问与对象");
        Check(onlyMd.Contains("仅结果正文_ONLY_RESULTS。"), "结果开关/md: 仅结果正文保留");
        var onlyBytes = StudioExport.BuildDocx(onlyResults);
        var onlyParts = CheckPackage(onlyBytes, "only-results");
        var onlyXml = ParseXml(onlyParts["word/document.xml"], "only-results");
        CheckSequence(new[] { "对话记录", "生成结果" }, TextsOf(onlyXml, "Heading1"), "结果开关/docx: 仅结果时 H1 仍为两节");
        CheckSequence(
            new[] { "导出方式：本机离线导出（不调用模型、不上传服务器）", "（暂无可导出的对话内容）", "动作：分层练习生成　·　时间：15:20　·　追问：是（本轮为追问，对象：分数乘法）" },
            TextsOf(onlyXml, "FinMeta"),
            "结果开关/docx: 对话占位说明 + 追问的结果轮元信息");
        CheckSequence(new[] { "结果 1 · 分层练习生成" }, TextsOf(onlyXml, "Heading2"), "结果开关/docx: 结果标题");
        CheckSequence(new[] { "仅结果小标题" }, TextsOf(onlyXml, "Heading3"), "结果开关/docx: 结果里的三级标题");
        Check(TextsOf(onlyXml, "FinMessage").SequenceEqual(new[] { "AI 助手 · 15:20" }), "结果开关/docx: 仅结果消息");
        ValidateDocx(onlyBytes, "only-results");
    }

    // ------------------------------------------------------------------ 隐藏协议过滤

    private static void TestHiddenFiltering()
    {
        var doc = BuildHiddenDocument();
        var md = StudioExport.BuildMarkdown(doc);
        var bytes = StudioExport.BuildDocx(doc);
        DumpArtifacts(doc, "hidden");
        var parts = CheckPackage(bytes, "hidden");
        var xml = ParseXml(parts["word/document.xml"], "hidden");
        var text = DocumentText(xml);
        var rawDoc = Encoding.UTF8.GetString(parts["word/document.xml"]);
        var rawCore = Encoding.UTF8.GetString(parts["docProps/core.xml"]);
        var rawStyles = Encoding.UTF8.GetString(parts["word/styles.xml"]);
        var rawNumbering = Encoding.UTF8.GetString(parts["word/numbering.xml"]);

        // 标题/动作/时间里的隐藏协议行被剥离
        Equal("隐藏过滤测试 可见标题", ParagraphText(OnlyParagraph(xml, "Title")), "隐藏/docx: 标题只保留可见文本（隐藏协议行/思考标签剔除）");
        Equal("第 1 轮 · 过滤测试", TextsOf(xml, "Heading2")[0], "隐藏/docx: 动作名中的隐藏协议行被剔除");
        CheckSequence(
            new[]
            {
                "导出方式：本机离线导出（不调用模型、不上传服务器）",
                "动作：过滤测试　·　时间：14:10　·　追问：否",
                "动作：结果过滤　·　时间：14:15　·　追问：否",
            },
            TextsOf(xml, "FinMeta"),
            "隐藏/docx: 元信息中的隐藏协议行被剔除");
        CheckSequence(new[] { "学生 · 14:11", "AI 助手 · 14:12", "AI 助手 · 14:15" }, TextsOf(xml, "FinMessage"), "隐藏/docx: 仅保留有可见内容的 3 条消息（全隐藏消息/空白消息被丢弃）");
        CheckSequence(new[] { "引用开头", "引用结尾" }, TextsOf(xml, "FinQuote"), "隐藏/docx: 引用中夹带的隐藏行被剔除");
        CheckSequence(new[] { "对话记录", "生成结果" }, TextsOf(xml, "Heading1"), "隐藏/docx: 仅有一个可见的隐藏结果轮保留");
        CheckSequence(new[] { "第 1 轮 · 过滤测试", "结果 1 · 结果过滤" }, TextsOf(xml, "Heading2"), "隐藏/docx: 全隐藏轮次不输出（无「仅隐藏内容轮」「隐藏结果」）");
        CheckSequence(new[] { "结果小标题" }, TextsOf(xml, "Heading3"), "隐藏/docx: 结果里的三级标题保留");
        Check(xml.Descendants(W + "tbl").Count() == 1, "隐藏/docx: 结果里的表格仍保留");

        // 可见内容确实保留
        foreach (var visible in new[]
        {
            "可见第一行。",
            "可见第二行。",
            "普通行带",
            "但其余保留。",
            "AI 可见回复：先约分，再相乘。",
            "AI 结尾。",
            "结果可见正文_RESULT_VISIBLE。",
        })
        {
            Check(text.Contains(visible, StringComparison.Ordinal), $"隐藏/docx: 可见内容保留：{visible}");
            Check(md.Contains(visible, StringComparison.Ordinal), $"隐藏/md: 可见内容保留：{visible}");
        }
        Check(!text.Contains("永远不显示的尾行"), "隐藏/docx: 未闭合思考标签之后的内容被吞掉");
        Check(!md.Contains("永远不显示的尾行"), "隐藏/md: 未闭合思考标签之后的内容被吞掉");
        Check(!text.Contains("\uFEFF") && !md.Contains("\uFEFF"), "隐藏: 输出不含 BOM 字符");

        // 所有隐藏协议（Markdown / docx 正文文本 / document.xml 原文 / 其他部件）
        AssertNoHidden(md, "md/hidden", strictMarkers: true);
        AssertNoHidden(text, "docx/hidden text", strictMarkers: true);
        AssertNoHidden(rawDoc, "docx/hidden raw document.xml", strictMarkers: true);
        AssertNoHidden(rawCore, "docx/hidden core.xml", strictMarkers: true);
        AssertNoHidden(rawStyles, "docx/hidden styles.xml", strictMarkers: true);
        AssertNoHidden(rawNumbering, "docx/hidden numbering.xml", strictMarkers: true);
        Check(!rawDoc.Contains("<think", StringComparison.OrdinalIgnoreCase), "隐藏/docx: 原文不含 <think 标签");
        Check(!md.Contains("<think", StringComparison.OrdinalIgnoreCase), "隐藏/md: 不含 <think 标签");
        Check(!ParagraphText(OnlyParagraph(xml, "Title")).Contains('\n'), "隐藏/docx: 标题内换行已归一为空格");

        // 标题/Markdown 结构
        Check(md.StartsWith("# 隐藏过滤测试 可见标题\n\n", StringComparison.Ordinal), "隐藏/md: 清洗后的标题");
        Check(md.Contains("### 第 1 轮 · 过滤测试\n\n- 动作：过滤测试\n- 时间：14:10\n- 追问：否\n\n#### 学生 · 14:11\n\n**引用**\n\n> 引用开头\n> 引用结尾\n\n可见第一行。\n"), "隐藏/md: 轮次元信息/引用/可见正文结构完整");
        Check(!md.Contains("仅隐藏内容轮") && !md.Contains("隐藏结果"), "隐藏/md: 全隐藏轮次不输出");
        Check(md.Contains("### 结果 1 · 结果过滤\n\n"), "隐藏/md: 结果轮重新连续编号为结果 1");
        Check(md.Contains("| 列A | 列B |\n| --- | --- |\n| 值1 | 值2 |\n"), "隐藏/md: 结果里的表格保留");

        ValidateDocx(bytes, "hidden");
        Console.WriteLine("  已断言 FINEDU_SUGGESTION/STUDIO_META/STUDY/MEMORY/GRADE/DELEGATE 及思考标签在 md/docx 中均不存在。");
    }

    // ------------------------------------------------------------------ 教师角色、转义、特殊字符

    private static void TestTeacherAndEscaping()
    {
        var doc = BuildTeacherDocument();
        var md = StudioExport.BuildMarkdown(doc);
        var bytes = StudioExport.BuildDocx(doc);
        DumpArtifacts(doc, "teacher");
        var parts = CheckPackage(bytes, "teacher");
        var xml = ParseXml(parts["word/document.xml"], "teacher");
        var text = DocumentText(xml);
        var rawDoc = Encoding.UTF8.GetString(parts["word/document.xml"]);
        var rawCore = Encoding.UTF8.GetString(parts["docProps/core.xml"]);

        // Markdown
        Check(md.StartsWith("# 备课：一次函数 & <复习> \"引号\" '单引号'\n\n", StringComparison.Ordinal), "教师/md: 标题按会话标题输出（不添加姓名）");
        Check(md.Contains("- 角色：教师\n- 导出时间：2026-12-20 15:00\n"), "教师/md: 副信息角色=教师");
        Check(md.Contains("### 第 1 轮 · 备课设计\n\n- 动作：备课设计\n- 时间：15:00\n- 追问：是（本轮为追问）\n\n"), "教师/md: 追问但无对象时只写「本轮为追问」");
        Check(!md.Contains("对象："), "教师/md: 无对象时不输出对象字段");
        Check(md.Contains("#### 教师 · 15:00\n\n**引用**\n\n> 仅引用: 上一次的备课要点\n\n#### AI 助手 · 15:01\n\n教师端内容：\n"), "教师/md: 教师角色 + 仅引用消息 + AI 助手");
        Check(md.Contains("- 目标：理解 $y = kx + b$\n- 重点：**斜率**与截距\n"), "教师/md: 列表、行内公式、粗体保留");
        Check(md.Contains("Emoji 😀 与生僻字 𠮷 也应保留。"), "教师/md: Emoji 与生僻字保留");
        Check(!md.Contains("## 生成结果"), "教师/md: IncludeResults=false 不输出结果分节");
        Check(!md.Contains("RESULT_SHOULD_NOT_APPEAR_IN_TEACHER_DOC") && !md.Contains("不应出现的结果"), "教师/md: Results 不输出");
        Check(!md.Contains("SECRET_SYSTEM") && !md.Contains("SECRET_TOOL"), "教师/md: system/tool 消息不导出");
        Check(!md.Contains("#### system") && !md.Contains("#### tool"), "教师/md: 不出现 system/tool 角色标题");

        // Word
        Equal("备课：一次函数 & <复习> \"引号\" '单引号'", ParagraphText(OnlyParagraph(xml, "Title")), "教师/docx: 标题文本经 XML 转义后可还原为原字符串");
        Check(rawDoc.Contains("&amp;", StringComparison.Ordinal), "教师/docx: 原文中 & 被转义为 &amp;");
        Check(rawDoc.Contains("&lt;复习&gt;", StringComparison.Ordinal), "教师/docx: 原文中 <复习> 被转义为 &lt;复习&gt;");
        CheckSequence(new[] { "第 1 轮 · 备课设计" }, TextsOf(xml, "Heading2"), "教师/docx: 轮次标题");
        CheckSequence(
            new[] { "导出方式：本机离线导出（不调用模型、不上传服务器）", "动作：备课设计　·　时间：15:00　·　追问：是（本轮为追问）" },
            TextsOf(xml, "FinMeta"),
            "教师/docx: 追问无对象时元信息为「是（本轮为追问）」且无「对象：」");
        Check(!text.Contains("对象：") && !rawDoc.Contains("对象："), "教师/docx: 不含对象字段");
        CheckSequence(new[] { "教师 · 15:00", "AI 助手 · 15:01" }, TextsOf(xml, "FinMessage"), "教师/docx: 消息角色为教师/AI 助手（system/tool/空白消息被排除）");
        CheckSequence(new[] { "引用" }, TextsOf(xml, "FinQuoteLabel"), "教师/docx: 仅引用消息也有「引用」标签");
        CheckSequence(new[] { "仅引用: 上一次的备课要点" }, TextsOf(xml, "FinQuote"), "教师/docx: 引用内容");
        CheckSequence(new[] { "对话记录" }, TextsOf(xml, "Heading1"), "教师/docx: IncludeResults=false 仅「对话记录」");
        Check(!text.Contains("生成结果") && !text.Contains("不应出现的结果") && !text.Contains("RESULT_SHOULD_NOT_APPEAR"), "教师/docx: Results 不输出");
        Check(!text.Contains("SECRET_SYSTEM") && !text.Contains("SECRET_TOOL") && !text.Contains("system") && !text.Contains("tool"), "教师/docx: system/tool 消息不导出");
        Check(text.Contains("教师端内容：", StringComparison.Ordinal), "教师/docx: 正文可见");
        Check(text.Contains("比较 3 < 5 且 7 > 2，符号 & \"引号\" 与 '单引号'。", StringComparison.Ordinal), "教师/docx: < > & 引号等特殊字符完整还原");
        Check(text.Contains("Emoji 😀 与生僻字 𠮷 也应保留。", StringComparison.Ordinal), "教师/docx: Emoji 与生僻字（代理对）完整保留");
        Check(!rawDoc.Contains("\uFFFD"), "教师/docx: 无替换字符 U+FFFD（编码未损坏）");

        // 列表与数学
        var items = xml.Descendants(W + "p").Select(ReadListItem).Where(x => x != null).Select(x => x!).ToList();
        CheckSequence(new[] { "目标：理解 $y = kx + b$", "重点：斜率与截距" }, items.Select(x => x.Text).ToArray(), "教师/docx: 两条列表项文本");
        Check(items.All(x => x.NumId == "1"), "教师/docx: 列表项使用 bullet 编号");
        var targetPara = xml.Descendants(W + "p").First(p => ParagraphText(p) == "目标：理解 $y = kx + b$");
        var mathRun = Runs(targetPara).Single(r => RunText(r) == "$y = kx + b$");
        Check(mathRun.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value == "Cambria Math", "教师/docx: 列表内 $y = kx + b$ 保留为数学 run");
        var keyPara = xml.Descendants(W + "p").First(p => ParagraphText(p) == "重点：斜率与截距");
        Check(Runs(keyPara).Any(r => RunText(r) == "斜率" && r.Element(W + "rPr")?.Element(W + "b") != null), "教师/docx: 列表内 **斜率** 加粗");

        ValidateDocx(bytes, "teacher");
        var core = ParseXml(parts["docProps/core.xml"], "teacher/core");
        var coreTitle = core.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value;
        Equal("备课：一次函数 & <复习> \"引号\" '单引号'", coreTitle, "教师/docx: core.xml 标题与会话标题一致");
    }

    // ------------------------------------------------------------------ 长文本 / 空文档 / null

    private static void TestLongAndEmpty()
    {
        // ---- 长文本
        var longDoc = BuildLongDocument();
        var longPara = LongPara();
        var longToken = LongToken();
        var md = StudioExport.BuildMarkdown(longDoc);
        Check(md.Contains(longPara, StringComparison.Ordinal), "长文/md: 超长中文段落完整保留");
        Check(md.Contains(longToken, StringComparison.Ordinal), "长文/md: 超长无空格 token 完整保留");
        Check(md.Contains("结尾标记_END_OF_LONG_DOC", StringComparison.Ordinal), "长文/md: 结尾标记保留");
        Check(md.Contains("# " + new string('题', 120) + "\n\n"), "长文/md: 长标题完整保留");

        var bytes = StudioExport.BuildDocx(longDoc);
        var parts = CheckPackage(bytes, "long");
        var xml = ParseXml(parts["word/document.xml"], "long");
        var text = DocumentText(xml);
        Check(text.Contains(longPara, StringComparison.Ordinal), "长文/docx: 超长中文段落完整保留");
        Check(text.Contains(longToken, StringComparison.Ordinal), "长文/docx: 超长无空格 token 完整保留");
        Check(text.Contains("结尾标记_END_OF_LONG_DOC", StringComparison.Ordinal), "长文/docx: 结尾标记保留");
        Equal(new string('题', 120), ParagraphText(OnlyParagraph(xml, "Title")), "长文/docx: 长标题完整保留");
        int maxTextNode = xml.Descendants(W + "t").Max(t => t.Value.Length);
        Check(maxTextNode <= 8000, $"长文/docx: 无超大 w:t（最大 {maxTextNode} 字符，≤ 8000，兼容 Word 单节点限制）");
        Check(xml.Descendants(W + "t").Count(t => t.Value.Length > 0) >= 10, "长文/docx: 长文本被拆分为多个 w:t 节点");
        Check(!text.Contains("\uFFFD"), "长文/docx: 无替换字符 U+FFFD");
        ValidateDocx(bytes, "long");
        Console.WriteLine($"  长文：正文 {longPara.Length + longToken.Length} 字符；最大单个 w:t = {maxTextNode} 字符；docx {bytes.Length} 字节。");

        // ---- 空文档（默认 IncludeResults=false，Results 即使传入也不导出）
        var empty = new ExportDocument
        {
            Results =
            {
                new ExportTurn
                {
                    ActionLabel = "不应出现的结果",
                    IsFollowUp = false,
                    At = "15:20",
                    Messages = { new ExportMessage { Role = "assistant", At = "15:20", Content = "EMPTY_DOC_RESULT_SHOULD_NOT_APPEAR" } },
                },
            },
        };
        var emptyMd = StudioExport.BuildMarkdown(empty);
        Check(emptyMd.StartsWith("# 未命名会话\n\n", StringComparison.Ordinal), $"空文档/md: 空标题回退「未命名会话」（实际起始：{Shorten(emptyMd)}）");
        Check(emptyMd.Contains("- 角色：用户\n"), "空文档/md: 空角色回退「用户」");
        Check(emptyMd.Contains("- 导出时间：未记录\n"), "空文档/md: 空导出时间回退「未记录」");
        Check(emptyMd.Contains("## 对话记录\n\n（暂无可导出的对话内容）\n"), "空文档/md: 对话占位说明");
        Check(emptyMd.Contains("隐私提醒："), "空文档/md: 隐私提醒存在");
        Check(!emptyMd.Contains("生成结果") && !emptyMd.Contains("EMPTY_DOC_RESULT_SHOULD_NOT_APPEAR") && !emptyMd.Contains("不应出现的结果"), "空文档/md: 默认 IncludeResults=false，不输出结果");

        var emptyBytes = StudioExport.BuildDocx(empty);
        var emptyParts = CheckPackage(emptyBytes, "empty");
        var emptyXml = ParseXml(emptyParts["word/document.xml"], "empty");
        var emptyText = DocumentText(emptyXml);
        Equal("未命名会话", ParagraphText(OnlyParagraph(emptyXml, "Title")), "空文档/docx: 标题回退");
        var emptySubtitle = ParagraphText(OnlyParagraph(emptyXml, "Subtitle"));
        Check(emptySubtitle.Contains("角色：用户") && emptySubtitle.Contains("导出时间：未记录"), $"空文档/docx: 副标题回退（实际：{emptySubtitle}）");
        CheckSequence(new[] { "对话记录" }, TextsOf(emptyXml, "Heading1"), "空文档/docx: 仅「对话记录」");
        CheckSequence(
            new[] { "导出方式：本机离线导出（不调用模型、不上传服务器）", "（暂无可导出的对话内容）" },
            TextsOf(emptyXml, "FinMeta"),
            "空文档/docx: 占位说明段落");
        Check(TextsOf(emptyXml, "FinMessage").Count == 0, "空文档/docx: 无消息标题");
        Check(emptyXml.Descendants(W + "tbl").Count() == 0 && emptyXml.Descendants(W + "numPr").Count() == 0, "空文档/docx: 无表格/列表");
        Check(!emptyText.Contains("生成结果") && !emptyText.Contains("EMPTY_DOC_RESULT_SHOULD_NOT_APPEAR"), "空文档/docx: 不输出结果");
        ValidateDocx(emptyBytes, "empty");

        // ---- null 入参
        var nullMd = StudioExport.BuildMarkdown(null!);
        Check(nullMd.Contains("# 未命名会话") && nullMd.Contains("（暂无可导出的对话内容）") && !nullMd.Contains("生成结果"), "null/md: 安全降级为空文档，无结果");
        var nullBytes = StudioExport.BuildDocx(null!);
        var nullParts = CheckPackage(nullBytes, "null-doc");
        var nullXml = ParseXml(nullParts["word/document.xml"], "null-doc");
        Equal("未命名会话", ParagraphText(OnlyParagraph(nullXml, "Title")), "null/docx: 安全降级，标题「未命名会话」");
        Check(TextsOf(nullXml, "Heading1").SequenceEqual(new[] { "对话记录" }), "null/docx: 仅「对话记录」");
        ValidateDocx(nullBytes, "null-doc");
        Check(StudioExport.PrivacyNotice(null!).Contains("隐私提醒"), "null: PrivacyNotice 仍返回隐私提醒");
        Equal("FinEdu-对话-未命名会话-20261220-1407.docx", StudioExport.SuggestFileName(null!, "docx", Now), "null: SuggestFileName 安全降级");
        var nullSave = Path.Combine(_work, "saved-null.docx");
        StudioExport.SaveDocx(null!, nullSave);
        ValidateDocx(File.ReadAllBytes(nullSave), "saved-null");
        Check(File.Exists(nullSave), "null: SaveDocx 可保存降级文档");
    }

    // ------------------------------------------------------------------ 文件名

    private static void TestFileNames()
    {
        var main = _main!;
        const string prefix = "FinEdu-对话-";
        const string stamp = "-20261220-1407";

        var docxName = StudioExport.SuggestFileName(main, "docx", Now);
        Equal(prefix + "分数乘法复习 · 第 3 次对话" + stamp + ".docx", docxName, "filename: 默认建议名（含安全标题与 yyyyMMdd-HHmm）");
        Check(!docxName.Contains("小明") && !docxName.Contains("学生", StringComparison.OrdinalIgnoreCase) && !docxName.Contains("student", StringComparison.OrdinalIgnoreCase), "filename: 不含学生姓名/学生角色名");
        Check(!docxName.Contains(Path.DirectorySeparatorChar) && !docxName.Contains(Path.AltDirectorySeparatorChar) && !docxName.Contains(':'), "filename: 只是文件名，不含目录/盘符");
        Equal(prefix + "分数乘法复习 · 第 3 次对话" + stamp + ".md", StudioExport.SuggestFileName(main, ".md", Now), "filename: .md 扩展名规范化");
        Equal(prefix + "分数乘法复习 · 第 3 次对话" + stamp + ".md", StudioExport.SuggestFileName(main, "md", Now), "filename: md 扩展名");
        Equal(docxName, StudioExport.SuggestFileName(main, ".DOCX", Now), "filename: 大写扩展名规范化为小写");
        Equal(docxName, StudioExport.SuggestFileName(main, "", Now), "filename: 空扩展名回退 docx");
        Equal(docxName, StudioExport.SuggestFileName(main, null!, Now), "filename: null 扩展名回退 docx");
        Equal(docxName, StudioExport.SuggestFileName(main, "  .docx  ", Now), "filename: 扩展名两端空白/点容错");
        Check(StudioExport.SuggestFileName(main, "docx", Now) == StudioExport.SuggestFileName(main, "docx", Now), "filename: 同一时刻结果稳定可复现");

        // 非法字符
        var illegal = StudioExport.SuggestFileName(new ExportDocument { Title = "数学/代数: \"测验\" <A|B>?*\\ 第1次" }, "docx", Now);
        Check(illegal.StartsWith(prefix, StringComparison.Ordinal) && illegal.EndsWith(stamp + ".docx", StringComparison.Ordinal), $"filename: 非法字符标题仍保留前后缀（{illegal}）");
        Check(illegal.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, $"filename: 不含 Windows 非法文件名字符（{illegal}）");
        Check(illegal.IndexOfAny(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' }) < 0, "filename: 不含 < > : \" / \\ | ? *");
        Check(illegal.Contains("数学_代数") && illegal.Contains("测验") && illegal.Contains("A_B") && illegal.Contains("第1次"), $"filename: 非法字符替换为下划线而非丢正文（{illegal}）");
        Check(!illegal.Contains("__") && !illegal.Contains("  "), $"filename: 不出现连续下划线/连续空格（{illegal}）");

        // 路径穿越
        foreach (var evil in new[] { "../../etc/passwd", "..\\..\\Windows\\System32\\config", "C:\\Users\\Public\\secret", "CON", "NUL", "a/b\\c:d*e?f\"g<h>i|j" })
        {
            var name = StudioExport.SuggestFileName(new ExportDocument { Title = evil }, "docx", Now);
            Check(name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(stamp + ".docx", StringComparison.Ordinal), $"filename: 危险标题「{evil}」仍为单一安全文件名（{name}）");
            Check(!name.Contains("..") && !name.Contains('/') && !name.Contains('\\') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, $"filename: 危险标题「{evil}」不产生路径穿越/非法字符（{name}）");
            Check(!name.Contains("小明"), $"filename: 危险标题「{evil}」中的用户名被过滤（{name}）");
        }
        Equal(prefix + "etc_passwd" + stamp + ".docx", StudioExport.SuggestFileName(new ExportDocument { Title = "../../etc/passwd" }, "docx", Now), "filename: 穿越路径仅保留安全片段");

        // 隐藏协议不得进入文件名
        var hiddenTitle = "正常标题\nFINEDU_STUDIO_META: {\"secret\":\"SECRET_NAME\"}\n<think>SECRET_THOUGHT</think>可见标题";
        var hiddenName = StudioExport.SuggestFileName(new ExportDocument { Title = hiddenTitle }, "docx", Now);
        Equal(prefix + "正常标题 可见标题" + stamp + ".docx", hiddenName, "filename: 标题中的隐藏协议行/思考标签不进入文件名");
        AssertNoHidden(hiddenName, "filename/hidden-title");
        Check(!hiddenName.Contains("SECRET_") && !hiddenName.Contains("FINEDU_"), "filename: 不含隐藏协议标记/密钥样文本");
        Check(!StudioExport.SuggestFileName(BuildHiddenDocument(), "docx", Now).Contains("SECRET_"), "filename: 隐藏示例文档文件名无秘密文本");

        // 过长标题
        var longName = StudioExport.SuggestFileName(new ExportDocument { Title = new string('题', 120) }, "docx", Now);
        Equal(prefix + new string('题', 40) + stamp + ".docx", longName, "filename: 过长标题截断为 40 字符");
        Check(longName.Length < 120, $"filename: 总长度受控（{longName.Length} 字符）");
        var longEmoji = StudioExport.SuggestFileName(new ExportDocument { Title = string.Concat(Enumerable.Repeat("😀", 60)) }, "docx", Now);
        var emojiPart = longEmoji[prefix.Length..^(stamp.Length + ".docx".Length)];
        Check(!emojiPart.Contains('\uFFFD') && emojiPart.Length % 2 == 0 && emojiPart.Length <= 40, $"filename: 截断不拆代理对（emoji 部分 {emojiPart.Length} UTF-16 单元）");
        Check(longEmoji.EndsWith(stamp + ".docx", StringComparison.Ordinal), "filename: emoji 标题仍保留后缀");
        Equal(prefix + string.Concat(Enumerable.Repeat("😀", 20)) + stamp + ".docx", longEmoji, "filename: emoji 标题按 40 个 UTF-16 单元截断为 20 个完整 emoji");

        // 回退
        foreach (var blank in new[] { "", "   ", "???", "...", "///", "\u200B\u200B", "   ...   " })
        {
            var name = StudioExport.SuggestFileName(new ExportDocument { Title = blank }, "docx", Now);
            Equal(prefix + "未命名会话" + stamp + ".docx", name, $"filename: 无有效字符标题「{Shorten(blank)}」回退未命名会话");
        }
        Equal(prefix + "未命名会话" + stamp + ".md", StudioExport.SuggestFileName(null!, "md", Now), "filename: null 文档回退");
        Equal(prefix + "标题" + stamp + ".docx", StudioExport.SuggestFileName(new ExportDocument { Title = "  标题...  \u200B" }, "docx", Now), "filename: 去除首尾空白/尾随点/不可见格式字符");

        // 自定义时间与默认当前时间
        var utc = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        Equal(prefix + "标题-20270102-0304.docx", StudioExport.SuggestFileName(new ExportDocument { Title = "标题" }, "docx", utc), "filename: 使用传入时间（按传入偏移的本地钟面）");
        var auto = StudioExport.SuggestFileName(main, "docx");
        Check(System.Text.RegularExpressions.Regex.IsMatch(auto, @"^FinEdu-对话-分数乘法复习 · 第 3 次对话-\d{8}-\d{4}\.docx$"), $"filename: now 缺省时使用当前时间（{auto}）");
        Check(!auto.Contains("小明") && !auto.Contains("student", StringComparison.OrdinalIgnoreCase), "filename: 默认时间下仍不含学生姓名");

        // 真实落盘（用返回的文件名，验证 Windows 可创建）
        var dir = Path.Combine(_work, "names");
        Directory.CreateDirectory(dir);
        var p1 = Path.Combine(dir, docxName);
        StudioExport.SaveDocx(main, p1);
        Check(File.Exists(p1), "filename: 建议文件名可真实落盘");
        var p2 = Path.Combine(dir, illegal);
        StudioExport.SaveDocx(new ExportDocument { Title = "数学/代数: \"测验\" <A|B>?*\\ 第1次" }, p2);
        Check(File.Exists(p2), "filename: 非法字符标题清洗后的文件名可真实落盘");
    }

    // ------------------------------------------------------------------ 保存与 API 边界

    private static void TestSaveAndApi()
    {
        var main = _main!;
        var dir = Path.Combine(_work, "nested", "导出 目录", "子目录", "deep");
        var docxPath = Path.Combine(dir, "main.docx");
        StudioExport.SaveDocx(main, docxPath);
        Check(File.Exists(docxPath), "save: SaveDocx 自动创建多级目录并写盘");
        var savedBytes = File.ReadAllBytes(docxPath);
        Check(savedBytes.Length > 2000 && savedBytes[0] == (byte)'P' && savedBytes[1] == (byte)'K', $"save: 落盘 docx 为非空 ZIP（{savedBytes.Length} 字节）");
        var savedParts = CheckPackage(savedBytes, "saved-main");
        var savedXml = ParseXml(savedParts["word/document.xml"], "saved-main");
        Equal(DocumentText(_mainXml!), DocumentText(savedXml), "save: 落盘 docx 与 BuildDocx 内容一致");
        ValidateDocx(savedBytes, "saved-main");

        var mdPath = Path.Combine(dir, "main.md");
        StudioExport.SaveMarkdown(main, mdPath);
        Check(File.Exists(mdPath), "save: SaveMarkdown 自动创建目录并写盘");
        var rawMd = File.ReadAllBytes(mdPath);
        Check(!(rawMd.Length >= 3 && rawMd[0] == 0xEF && rawMd[1] == 0xBB && rawMd[2] == 0xBF), "save: Markdown 为 UTF-8 无 BOM（便于跨平台）");
        Equal(_mainMd, new UTF8Encoding(false, true).GetString(rawMd), "save: 落盘 Markdown 与 BuildMarkdown 逐字符一致");
        Equal(_mainMd, File.ReadAllText(mdPath, Encoding.UTF8), "save: File.ReadAllText 读回一致");

        // 覆盖保存
        StudioExport.SaveMarkdown(main, mdPath);
        Equal(_mainMd, File.ReadAllText(mdPath, Encoding.UTF8), "save: 重复保存覆盖同名文件正常");
        StudioExport.SaveDocx(main, docxPath);
        Equal(Convert.ToBase64String(savedBytes), Convert.ToBase64String(File.ReadAllBytes(docxPath)), "save: 重复保存 docx 输出确定且可覆盖");

        // 长文落盘
        var longPath = Path.Combine(dir, "long.docx");
        StudioExport.SaveDocx(BuildLongDocument(), longPath);
        var longBytes = File.ReadAllBytes(longPath);
        var longParts = CheckPackage(longBytes, "saved-long");
        Check(DocumentText(ParseXml(longParts["word/document.xml"], "saved-long")).Contains("结尾标记_END_OF_LONG_DOC", StringComparison.Ordinal), "save: 长文落盘后可解包并读到结尾");
        ValidateDocx(longBytes, "saved-long");
        Check(new FileInfo(longPath).Length > 3000, $"save: 长文 docx 体积正常（{new FileInfo(longPath).Length} 字节）");

        // 异常路径
        ExpectThrows<ArgumentException>(() => StudioExport.SaveDocx(main, ""), "save: 空路径抛 ArgumentException");
        ExpectThrows<ArgumentException>(() => StudioExport.SaveMarkdown(main, "   "), "save: 空白路径抛 ArgumentException");
        ExpectThrows<ArgumentException>(() => StudioExport.SaveDocx(main, null!), "save: null 路径抛 ArgumentException");
        ExpectThrows<ArgumentException>(() => StudioExport.SaveMarkdown(main, "\t\n"), "save: 仅空白字符路径抛 ArgumentException");
        try
        {
            StudioExport.SaveDocx(main, "   ");
            Check(false, "save: 空路径不应静默成功");
        }
        catch (ArgumentException ex)
        {
            Check(ex.Message.Contains("导出路径"), $"save: 异常信息为可读中文提示（{ex.Message}）");
        }
        Check(!File.Exists(Path.Combine(_work, "bad")) && Directory.GetFiles(_work, "bad*").Length == 0, "save: 非法路径不会产生杂散文件");

        // 一致性：Build* 为纯函数（重复调用输出相同，不改动入参）
        var dump1 = StudioExport.BuildMarkdown(main);
        var dump2 = StudioExport.BuildMarkdown(main);
        Check(dump1 == dump2, "api: BuildMarkdown 重复调用输出一致");
        var beforeTitle = main.Title;
        var beforeDialogue = main.Dialogue.Count;
        var beforeResults = main.Results.Count;
        var b1 = StudioExport.BuildDocx(main);
        var b2 = StudioExport.BuildDocx(main);
        Check(Convert.ToBase64String(b1) == Convert.ToBase64String(b2), "api: BuildDocx 重复调用输出确定一致");
        Check(main.Title == beforeTitle && main.Dialogue.Count == beforeDialogue && main.Results.Count == beforeResults, "api: 导出不改动入参文档");
        Check(b1.Length > 3000, $"api: BuildDocx 返回完整 docx 字节（{b1.Length} 字节）");
        Check(StudioExport.PrivacyNotice(main).Contains("本地加密环境"), "api: PrivacyNotice 提示明文导出离开本地加密环境");
        Check(StudioExport.PrivacyNotice(new ExportDocument { Role = "teacher" }).Contains("隐私提醒"), "api: 教师资格也有隐私提醒");
        Check(StudioExport.PrivacyNotice(new ExportDocument { Role = "student" }) != StudioExport.PrivacyNotice(new ExportDocument { Role = "teacher" }), "api: PrivacyNotice 可按角色区分措辞");
    }

    // ------------------------------------------------------------------ 包 / XML 检查辅助

    private static string CreateWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "finedu-studio-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Dictionary<string, byte[]> CheckPackage(byte[] bytes, string label)
    {
        Check(bytes.Length > 0, $"{label}/zip: docx 字节非空");
        Check(bytes[0] == (byte)'P' && bytes[1] == (byte)'K', $"{label}/zip: 具有 ZIP 魔数 PK");
        using var ms = new MemoryStream(bytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entries = zip.Entries.ToDictionary(e => e.FullName.Replace('\\', '/'), e =>
        {
            using var s = e.Open();
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            return copy.ToArray();
        }, StringComparer.Ordinal);
        foreach (var required in new[]
        {
            "[Content_Types].xml", "_rels/.rels", "word/document.xml", "word/styles.xml", "word/numbering.xml",
            "word/_rels/document.xml.rels", "docProps/core.xml", "docProps/app.xml",
        })
        {
            Check(entries.ContainsKey(required), $"{label}/zip: 包含部件 {required}");
        }
        Check(entries.Count == entries.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count(), $"{label}/zip: 条目名无重复（大小写不敏感）");
        Check(entries.ContainsKey("word/document.xml"), $"{label}/zip: 解包后含 word/document.xml");
        foreach (var kv in entries)
        {
            Check(kv.Value.Length > 0, $"{label}/zip: 部件 {kv.Key} 非空");
        }

        // [Content_Types].xml：document 的 Override 必须存在，且默认扩展名覆盖 rels/xml
        var ct = ParseXml(entries["[Content_Types].xml"], $"{label}/[Content_Types].xml");
        Check(ct.Root?.Name == CtNs + "Types", $"{label}/ct: 根元素为 Types");
        var overrides = ct.Root!.Elements(CtNs + "Override").ToDictionary(o => (string?)o.Attribute("PartName") ?? "", o => (string?)o.Attribute("ContentType") ?? "");
        Check(overrides.TryGetValue("/word/document.xml", out var docCt) && docCt == "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml", $"{label}/ct: document.xml 的 ContentType 为 WordprocessingML main");
        Check(overrides.TryGetValue("/word/styles.xml", out var stylesCt) && stylesCt == "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml", $"{label}/ct: styles.xml 的 ContentType 正确");
        Check(overrides.TryGetValue("/word/numbering.xml", out var numCt) && numCt == "application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml", $"{label}/ct: numbering.xml 的 ContentType 正确");
        Check(overrides.TryGetValue("/docProps/core.xml", out var coreCt) && coreCt == "application/vnd.openxmlformats-package.core-properties+xml", $"{label}/ct: core.xml 的 ContentType 正确");
        Check(overrides.TryGetValue("/docProps/app.xml", out var appCt) && appCt == "application/vnd.openxmlformats-officedocument.extended-properties+xml", $"{label}/ct: app.xml 的 ContentType 正确");
        var defaults = ct.Root.Elements(CtNs + "Default").ToDictionary(d => ((string?)d.Attribute("Extension") ?? "").ToLowerInvariant(), d => (string?)d.Attribute("ContentType") ?? "");
        Check(defaults.TryGetValue("rels", out var relsCt) && relsCt == "application/vnd.openxmlformats-package.relationships+xml", $"{label}/ct: Default rels 类型正确");
        Check(defaults.TryGetValue("xml", out var xmlCt) && xmlCt == "application/xml", $"{label}/ct: Default xml 类型正确");
        foreach (var part in overrides.Keys)
        {
            Check(entries.ContainsKey(part.TrimStart('/')), $"{label}/ct: Override {part} 对应部件存在（无悬空声明）");
        }

        // 包级关系：必须指向 word/document.xml 且 Id 唯一
        var rootRels = ParseXml(entries["_rels/.rels"], $"{label}/_rels/.rels");
        Check(rootRels.Root?.Name == RelNs + "Relationships", $"{label}/rels: 根元素为 Relationships");
        var rootRelList = rootRels.Root!.Elements(RelNs + "Relationship").ToList();
        Check(rootRelList.Select(r => (string?)r.Attribute("Id")).Distinct().Count() == rootRelList.Count, $"{label}/rels: 根关系 Id 唯一");
        Check(rootRelList.Any(r => (string?)r.Attribute("Type") == "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" && (string?)r.Attribute("Target") == "word/document.xml"), $"{label}/rels: 存在指向 word/document.xml 的 officeDocument 关系");
        Check(rootRelList.Any(r => (string?)r.Attribute("Type") == "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" && (string?)r.Attribute("Target") == "docProps/core.xml"), $"{label}/rels: 存在 core-properties 关系");
        Check(rootRelList.Any(r => (string?)r.Attribute("Type") == "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" && (string?)r.Attribute("Target") == "docProps/app.xml"), $"{label}/rels: 存在 extended-properties 关系");

        // 文档关系：styles / numbering 目标存在，Id 唯一
        var docRels = ParseXml(entries["word/_rels/document.xml.rels"], $"{label}/document.xml.rels");
        Check(docRels.Root?.Name == RelNs + "Relationships", $"{label}/docrels: 根元素为 Relationships");
        var docRelList = docRels.Root!.Elements(RelNs + "Relationship").ToList();
        Check(docRelList.Select(r => (string?)r.Attribute("Id")).Distinct().Count() == docRelList.Count, $"{label}/docrels: 关系 Id 唯一");
        Check(docRelList.Any(r => (string?)r.Attribute("Type") == "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" && (string?)r.Attribute("Target") == "styles.xml"), $"{label}/docrels: styles.xml 关系存在");
        Check(docRelList.Any(r => (string?)r.Attribute("Type") == "http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering" && (string?)r.Attribute("Target") == "numbering.xml"), $"{label}/docrels: numbering.xml 关系存在");
        foreach (var rel in docRelList)
        {
            var target = (string?)rel.Attribute("Target") ?? "";
            Check(!target.StartsWith("/", StringComparison.Ordinal) && !target.Contains("..") && entries.ContainsKey("word/" + target), $"{label}/docrels: Target {target} 解析到包内部件");
        }

        // document.xml 基本结构
        var doc = ParseXml(entries["word/document.xml"], $"{label}/word/document.xml");
        Check(doc.Root?.Name == W + "document", $"{label}/doc: 根元素为 w:document");
        var body = doc.Root!.Element(W + "body");
        Check(body != null, $"{label}/doc: 含 w:body");
        Check(body!.Elements(W + "p").Any(), $"{label}/doc: body 含 w:p 段落");
        Check(body.Elements(W + "sectPr").Any(), $"{label}/doc: body 末尾含 w:sectPr 节属性");
        Check(body.Elements().Last().Name == W + "sectPr", $"{label}/doc: w:sectPr 为 body 最后一个子元素（Word 要求）");
        Check(body.Elements(W + "p").All(p => { var first = p.Elements().FirstOrDefault(); return first == null || first.Name == W + "pPr" || first.Name == W + "r"; }), $"{label}/doc: 段落子元素顺序合法（w:pPr 若存在必为首个；无 pPr 的普通段落直接以 run 开头）");
        Check(doc.Descendants(W + "r").All(r => r.Elements().First().Name == W + "rPr"), $"{label}/doc: 每个 run 以 w:rPr 开头（OOXML 架构顺序）");
        Check(doc.Descendants(W + "r").All(r => r.Elements(W + "t").Any() || r.Elements(W + "br").Any() || r.Elements(W + "tab").Any()), $"{label}/doc: 不存在空 run");
        foreach (var t in doc.Descendants(W + "t"))
        {
            if (t.Attribute(XNamespace.Xml + "space")?.Value == "preserve")
            {
                continue;
            }
            Check(t.Value == t.Value.Trim(), $"{label}/doc: 未声明 xml:space=preserve 的 w:t 无首尾空白（{Shorten(t.Value)}）");
        }
        return entries;
    }

    private static XDocument ParseXml(byte[] bytes, string label)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return XDocument.Load(ms, LoadOptions.PreserveWhitespace);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{label}: XML 解析失败：{ex.Message}", ex);
        }
    }

    private static void ValidateDocx(byte[] bytes, string label)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var doc = WordprocessingDocument.Open(ms, false);
        Check(doc.MainDocumentPart?.Document?.Body != null, $"{label}/openxml: WordprocessingDocument 可打开且含正文");
        Check(doc.MainDocumentPart?.StyleDefinitionsPart?.Styles != null, $"{label}/openxml: 样式部件可加载");
        Check(doc.MainDocumentPart?.NumberingDefinitionsPart?.Numbering != null, $"{label}/openxml: 编号部件可加载");
        var validator = new OpenXmlValidator(FileFormatVersions.Office2019);
        var errors = validator.Validate(doc).ToList();
        if (errors.Count > 0)
        {
            var details = string.Join(" | ", errors.Take(12).Select(e => $"{e.ErrorType}: {e.Description} @ {e.Path?.XPath}"));
            Check(false, $"{label}/openxml: OpenXML SDK 校验发现 {errors.Count} 个错误：{details}");
        }
        else
        {
            Check(true, $"{label}/openxml: OpenXML SDK Office2019 架构校验 0 错误");
        }
    }

    // ------------------------------------------------------------------ XML / 文本辅助

    private static string StyleOf(XElement paragraph) =>
        paragraph.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? "";

    private static List<XElement> Styled(XDocument doc, string style) =>
        doc.Descendants(W + "p").Where(p => StyleOf(p) == style).ToList();

    private static XElement OnlyParagraph(XDocument doc, string style)
    {
        var list = Styled(doc, style);
        if (list.Count != 1)
        {
            throw new InvalidOperationException($"期望恰好 1 个样式为 {style} 的段落，实际 {list.Count} 个");
        }
        return list[0];
    }

    private static List<string> TextsOf(XDocument doc, string style) =>
        Styled(doc, style).Select(ParagraphText).ToList();

    private static List<XElement> Runs(XElement container) =>
        container.Descendants(W + "r").ToList();

    private static string RunText(XElement run) =>
        string.Concat(run.Descendants(W + "t").Select(t => t.Value));

    private static string CellText(XElement cell) =>
        ParagraphText(cell.Elements(W + "p").First());

    private static string ParagraphText(XElement paragraph)
    {
        var sb = new StringBuilder();
        foreach (var node in paragraph.Descendants())
        {
            if (node.Name == W + "t")
            {
                sb.Append(node.Value);
            }
            else if (node.Name == W + "br")
            {
                sb.Append('\n');
            }
            else if (node.Name == W + "tab")
            {
                sb.Append('\t');
            }
        }
        return sb.ToString();
    }

    private static string DocumentText(XDocument doc)
    {
        var parts = doc.Descendants(W + "p").Select(ParagraphText).ToList();
        return string.Join("\n", parts);
    }

    private static string FindParagraphText(XDocument doc, string prefix)
    {
        var p = doc.Descendants(W + "p").FirstOrDefault(x => ParagraphText(x).StartsWith(prefix, StringComparison.Ordinal));
        return p == null ? throw new InvalidOperationException($"未找到以「{prefix}」开头的段落") : ParagraphText(p);
    }

    private sealed record ListItem(string NumId, string Ilvl, string Text);

    private static ListItem? ReadListItem(XElement p)
    {
        var numPr = p.Element(W + "pPr")?.Element(W + "numPr");
        if (numPr == null)
        {
            return null;
        }
        var numId = numPr.Element(W + "numId")?.Attribute(W + "val")?.Value;
        var ilvl = numPr.Element(W + "ilvl")?.Attribute(W + "val")?.Value ?? "0";
        if (numId == null)
        {
            return null;
        }
        return new ListItem(numId, ilvl, ParagraphText(p));
    }

    private static List<ListItem> FindListItems(XDocument doc, string numId) =>
        doc.Descendants(W + "p").Select(ReadListItem).Where(x => x != null && x.NumId == numId).Select(x => x!).ToList();

    // ------------------------------------------------------------------ 公式写法变体

    private const string FormulaVariants = """
独立行公式：

$$
a^2 + b^2 = c^2
$$

反斜杠公式：

\[
\int_0^1 x^2 \, dx = \frac{1}{3}
\]

LaTeX 环境：

\begin{aligned}
x &= 1 \\
y &= 2
\end{aligned}
""";

    private static void TestFormulaVariants()
    {
        var doc = new ExportDocument
        {
            Title = "公式写法变体",
            Role = "student",
            ExportedAt = "2026-12-20 14:30",
            IncludeResults = false,
            Dialogue =
            {
                new ExportTurn
                {
                    ActionLabel = "学习教练",
                    At = "14:30",
                    Messages =
                    {
                        new ExportMessage { Role = "assistant", At = "14:30", Content = FormulaVariants },
                    },
                },
            },
        };

        var md = StudioExport.BuildMarkdown(doc);
        var bytes = StudioExport.BuildDocx(doc);
        DumpArtifacts(doc, "formula-variants");
        var parts = CheckPackage(bytes, "formula-variants");
        var xml = ParseXml(parts["word/document.xml"], "formula-variants");
        ValidateDocx(bytes, "formula-variants");

        // Markdown：原始写法（独占行的 $$、\[...\]、环境）逐字保留
        Check(md.Contains("$$\na^2 + b^2 = c^2\n$$\n"), "formula/md: 独占行的多行 $$ 公式块原样保留");
        Check(md.Contains("\\[\n\\int_0^1 x^2 \\, dx = \\frac{1}{3}\n\\]\n"), "formula/md: \\[...\\] 独立公式原样保留");
        Check(md.Contains("\\begin{aligned}\nx &= 1 \\\\\ny &= 2\n\\end{aligned}\n"), "formula/md: 无 $$ 包裹的 aligned 环境原样保留");

        // Word：三种独立公式各自成为居中段落，保留定界符/换行/反斜杠，使用数学字体
        Equal("$$\na^2 + b^2 = c^2\n$$", FindParagraphText(xml, "$$"), "formula/docx: 独占行 $$ 多行公式保留 $$ 定界符与换行");
        Equal("\\[\n\\int_0^1 x^2 \\, dx = \\frac{1}{3}\n\\]", FindParagraphText(xml, "\\["), "formula/docx: \\[...\\] 独立公式保留反斜杠与换行");
        Equal("\\begin{aligned}\nx &= 1 \\\\\ny &= 2\n\\end{aligned}", FindParagraphText(xml, "\\begin{aligned}"), "formula/docx: aligned 环境保留反斜杠与换行");

        foreach (var prefix in new[] { "$$", "\\[", "\\begin{aligned}" })
        {
            var p = xml.Descendants(W + "p").First(x => ParagraphText(x).StartsWith(prefix, StringComparison.Ordinal));
            Check(p.Element(W + "pPr")?.Element(W + "jc")?.Attribute(W + "val")?.Value == "center", $"formula/docx: 以「{prefix}」开头的公式段落居中");
            var runs = Runs(p).ToList();
            Check(runs.Count == 1 && runs[0].Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value == "Cambria Math", $"formula/docx: 以「{prefix}」开头的公式为单个 Cambria Math run");
        }

        // 每段公式内换行以 w:br 呈现（Word 中可见），而不是被串联成一行
        var envPara = xml.Descendants(W + "p").First(x => ParagraphText(x).StartsWith("\\begin{aligned}", StringComparison.Ordinal));
        Check(envPara.Descendants(W + "br").Count() == 3, $"formula/docx: aligned 环境内 3 处换行保留为 w:br（实际 {envPara.Descendants(W + "br").Count()}）");
        Check(!DocumentText(xml).Contains("\\\\y"), "formula/docx: 环境内换行未被吞掉（不会出现 \\\\y 粘连）");
    }

    // ------------------------------------------------------------------ 断言辅助

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition)
        {
            Failures.Add(message);
            Console.WriteLine("  [FAIL] " + message);
        }
    }

    private static void Equal(string expected, string? actual, string message)
    {
        var ok = string.Equals(expected, actual, StringComparison.Ordinal);
        Check(ok, ok ? message : $"{message} —— 期望「{Shorten(expected, 160)}」，实际「{Shorten(actual ?? "<null>", 160)}」");
    }

    private static void CheckSequence(string[] expected, IEnumerable<string> actualValues, string message)
    {
        var actual = actualValues.ToArray();
        var ok = expected.Length == actual.Length && expected.SequenceEqual(actual, StringComparer.Ordinal);
        Check(ok, ok
            ? message
            : $"{message} —— 期望 [{string.Join(" ‖ ", expected.Select(x => Shorten(x, 60)))}]，实际 [{string.Join(" ‖ ", actual.Select(x => Shorten(x, 60)))}]");
    }

    private static void AssertNoHidden(string value, string label, bool strictMarkers = false)
    {
        var tokens = new List<string>
        {
            "FINEDU_", "<think", "</think", "SECRET_", "永远不显示的尾行", "不应出现的结果", "EMPTY_DOC_RESULT_SHOULD_NOT_APPEAR",
        };
        if (strictMarkers)
        {
            tokens.AddRange(new[] { "SUGGESTION", "STUDIO_META", "DELEGATE", "THINKING", "MEMORY", "GRADE", "STUDY" });
        }
        foreach (var token in tokens)
        {
            Check(!value.Contains(token, StringComparison.OrdinalIgnoreCase), $"{label}: 不得出现隐藏标记/内容「{token}」");
        }
    }

    private static void ExpectThrows<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
            Check(false, message + "（实际未抛出异常）");
        }
        catch (T)
        {
            Check(true, message);
        }
        catch (Exception ex)
        {
            Check(false, $"{message}（实际抛出 {ex.GetType().Name}：{ex.Message}）");
        }
    }

    private static int CountOf(string haystack, string needle)
    {
        int count = 0, index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static string Shorten(string value, int max = 80)
    {
        var oneLine = value.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
