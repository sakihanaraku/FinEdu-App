using System.Text.RegularExpressions;

namespace FinEduApp;

/// <summary>学生档案页默认展示的四段通俗摘要（纯文本，不含 Markdown 标记）。</summary>
internal sealed record ProfileBrief(string Stable, string Stuck, string NextStep, string Evidence);

/// <summary>
/// 把本机已确认的画像 Markdown 归纳成学生能一眼看懂的短摘要。纯本地、纯规则、不调用模型，
/// 不改写或上传画像；完整原文仍放在「查看详细依据」中供核对。只读取已经展示给学生的画像内容。
/// </summary>
internal static class StudyBrief
{
    public const string NoStable = "暂未记录明确的优势项；可展开详细依据核对原始画像。";
    public const string NoStuck = "暂未记录明确的卡点；可展开详细依据核对原始画像。";
    public const string NoEvidence = "来自本机学习档案中你已确认的画像记录；详细依据可展开查看。";

    private static readonly Regex MasteryPair = new(
        @"(?<name>[\u4e00-\u9fffA-Za-z][\u4e00-\u9fffA-Za-z0-9+\-（）()]{1,17}?)\s*(?<value>0\.\d+|1\.0+|\d{1,3}%)(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex Link = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Image = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Html = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^(?:[-*+•·]|\d{1,2}[.)、])\s*", RegexOptions.Compiled);
    private static readonly Regex Head = new(@"^#{1,6}\s*", RegexOptions.Compiled);

    private static readonly string[] StableWords =
        ["优势", "强项", "擅长", "稳定", "扎实", "掌握较好", "掌握良好", "已掌握", "亮点", "较好", "不错", "熟练", "做得对"];
    private static readonly string[] StuckWords =
        ["薄弱", "卡点", "不足", "待提升", "待加强", "不熟", "易错", "困难", "问题", "漏", "失误", "错误", "模糊", "未掌握", "偏弱", "较弱", "提升空间", "需要加强", "易忘", "粗心", "没掌握", "不会", "混淆"];
    private static readonly string[] NextWords =
        ["下一步", "建议", "行动计划", "改进", "接下来", "优先", "后续", "提升计划", "练习安排"];
    private static readonly string[] EvidenceWords =
        ["依据", "基线", "诊断", "掌握度", "正确率", "成绩", "测试", "上次更新", "证据", "记录", "来源", "得分"];
    private static readonly string[] HeaderWords =
        ["维度", "项目", "方面", "内容", "指标", "说明", "类别", "要素"];
    private static readonly HashSet<string> GenericLabels = new(StringComparer.Ordinal)
    {
        "优势", "强项", "亮点", "哪里稳", "做得好的", "擅长", "优势与亮点",
        "薄弱点", "主要薄弱点", "薄弱环节", "哪里卡", "卡点", "不足", "待提升", "待改进", "需要加强", "问题",
        "下一步", "下一步建议", "建议", "行动建议", "行动计划", "接下来", "后续计划", "提升计划",
        "依据", "证据", "来源", "诊断依据", "数据依据", "判断依据", "依据与来源"
    };

    private sealed class Clause
    {
        public string Label = "";
        public string Value = "";
        public string Section = "";
        public string Text => Value.Length > 0 ? (Label.Length > 0 ? Label + "：" + Value : Value) : Label;
    }

    /// <summary>
    /// 归纳画像摘要。任意缺失、空白或结构不规范的画像都能返回四段非空文案，不抛异常、不回显隐藏标记。
    /// </summary>
    public static ProfileBrief SummarizeProfile(string? markdown)
    {
        var stable = new List<string>();
        var stuck = new List<string>();
        var next = new List<string>();
        var evidence = new List<string>();
        var goals = new List<string>();
        var preferences = new List<string>();
        var weakForNext = new List<string>();
        var masteryEvidence = new List<string>();

        foreach (var clause in Clauses(markdown))
        {
            var label = clause.Label;
            var value = clause.Value;
            var text = clause.Text;
            var section = clause.Section;
            if (text.Length == 0)
            {
                continue;
            }

            if (label.Contains("目标") && !label.Contains("下一步"))
            {
                AddLimited(goals, Shorten(value.Length > 0 ? value : text, 60), 2);
            }
            if (label.Contains("偏好") || label.Contains("习惯"))
            {
                AddLimited(preferences, Shorten(value.Length > 0 ? value : text, 60), 2);
            }

            var isMastery = text.Contains("掌握度") || text.Contains("掌握情况") || text.Contains("正确率") || text.Contains("得分率");
            var masteryHits = isMastery ? ReadMastery(text) : [];
            foreach (var hit in masteryHits)
            {
                var percent = (int)Math.Round(hit.Value * 100);
                var item = hit.Name + "（掌握度 " + percent + "%）";
                if (hit.Value >= 0.70)
                {
                    AddLimited(stable, item, 3);
                }
                else
                {
                    AddLimited(stuck, item, 3);
                    AddLimited(weakForNext, hit.Name, 3);
                }
                AddLimited(masteryEvidence, item, 4);
            }

            var matchedStable = StableWords.Any(w => text.Contains(w, StringComparison.Ordinal));
            var matchedStuck = StuckWords.Any(w => text.Contains(w, StringComparison.Ordinal));
            var matchedNext = NextWords.Any(w => text.Contains(w, StringComparison.Ordinal));
            var matchedEvidence = EvidenceWords.Any(w => text.Contains(w, StringComparison.Ordinal));
            // 画像可以按「哪里稳 / 哪里卡 / 下一步 / 依据」这类小标题分节；分节下的条目无需重复关键词。
            if (section == "stable") matchedStable = true;
            if (section == "stuck") matchedStuck = true;
            if (section == "next") matchedNext = true;
            if (section == "evidence") matchedEvidence = true;

            if (matchedStable && !isMastery)
            {
                AddLimited(stable, Shorten(Payload(clause), 44), 3);
            }
            if (matchedStuck && !isMastery)
            {
                var item = Shorten(Payload(clause), 46);
                AddLimited(stuck, item, 3);
                AddLimited(weakForNext, item, 3);
            }
            else if (isMastery && text.Contains("薄弱", StringComparison.Ordinal))
            {
                // 例如「主要薄弱点：知识点掌握度不足」：没有可解析的分值，按卡点文案保留。
                AddLimited(stuck, Shorten(Payload(clause), 46), 3);
            }
            if (matchedNext)
            {
                AddLimited(next, Shorten(Payload(clause), 64), 2);
            }
            if (matchedEvidence)
            {
                var item = Shorten(Payload(clause), 64);
                // 掌握度已由 ReadMastery 转成面向学生的「名称（掌握度 xx%）」，这里不再重复原句。
                // 目标里的「成绩」不是支撑依据，避免目标句抢占依据摘要。
                if (masteryHits.Count == 0 && !label.Contains("目标", StringComparison.Ordinal)
                    && !item.StartsWith("知识点掌握度", StringComparison.Ordinal))
                {
                    AddLimited(evidence, item, 4);
                }
            }
        }

        // 摘要优先使用档案中明确写出的字段；没有时给出克制、可行动的默认说法，而不是把原文整段搬上来。
        var stableText = stable.Count > 0
            ? JoinBrief(stable, 3)
            : NoStable;

        var stuckText = stuck.Count > 0
            ? JoinBrief(stuck, 3)
            : NoStuck;

        string nextText;
        if (next.Count > 0)
        {
            nextText = JoinBrief(next, 1);
        }
        else if (weakForNext.Count > 0)
        {
            nextText = "先针对「" + Shorten(weakForNext[0], 38) + "」做专项练习，弄懂后试着自己复述一遍。";
        }
        else if (goals.Count > 0)
        {
            nextText = "围绕目标「" + Shorten(goals[0], 38) + "」安排下一次小练习。";
        }
        else if (preferences.Count > 0)
        {
            nextText = "按画像里的学习偏好推进：「" + Shorten(preferences[0], 38) + "」。";
        }
        else
        {
            nextText = "先做一小组练习，找出仍不确定的地方，再回来更新画像。";
        }

        string evidenceText;
        var preferredEvidence = evidence
            .Where(e => !e.StartsWith("知识点掌握度", StringComparison.Ordinal))
            .ToList();
        var evidenceBits = preferredEvidence.Take(2).Concat(masteryEvidence.Take(3)).Distinct(StringComparer.Ordinal).ToList();
        if (evidenceBits.Count > 0)
        {
            evidenceText = JoinBrief(evidenceBits, 4);
        }
        else
        {
            evidenceText = NoEvidence;
        }

        return new ProfileBrief(stableText, stuckText, nextText, evidenceText);
    }

    private static List<Clause> Clauses(string? markdown)
    {
        var result = new List<Clause>();
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return result;
        }
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var section = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            if (Regex.IsMatch(line, @"^\|?[\s:\-|]+\|?$"))
            {
                continue;
            }
            if (line.StartsWith('|') && line.EndsWith('|') && line.Length > 2)
            {
                var cells = line.Trim('|').Split('|').Select(c => Clean(c)).Where(c => c.Length > 0).ToList();
                if (cells.Count == 0 || HeaderWords.Contains(cells[0]))
                {
                    continue;
                }
                line = cells.Count >= 2 ? cells[0] + "：" + string.Join("，", cells.Skip(1)) : cells[0];
            }
            else
            {
                line = Clean(line);
            }
            var wasHeading = Head.IsMatch(line);
            line = Head.Replace(line, "").Trim();
            line = line.TrimStart('>', ' ');
            var looksLikeHeading = wasHeading || line.StartsWith('>');
            line = line.TrimStart('>', ' ').Trim();
            // 有些画像用短行做小标题（如「哪里稳」「下一步」），或写成 Markdown 标题；
            // 它们只更新当前分节，自身不作为内容条目。
            var detected = DetectSection(line);
            if (detected.Length > 0 && (looksLikeHeading || !line.Contains('：') && !line.Contains(':') && line.Length <= 14))
            {
                section = detected;
                continue;
            }
            if (wasHeading)
            {
                // 其它小标题（如「学习目标」「学习偏好」）结束上一分节。
                section = "";
                continue;
            }
            line = Bullet.Replace(line, "").Trim();
            if (line.Length == 0)
            {
                continue;
            }
            var (baseLabel, firstValue) = SplitLabel(line);
            var parts = Regex.Split(firstValue, @"[；;]").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (parts.Count == 0)
            {
                if (baseLabel.Length > 0)
                {
                    result.Add(new Clause { Label = baseLabel, Section = section });
                }
                continue;
            }
            for (var i = 0; i < parts.Count; i++)
            {
                var (ownLabel, ownValue) = SplitLabel(parts[i]);
                if (ownLabel.Length > 0 && ownValue.Length > 0)
                {
                    result.Add(new Clause { Label = ownLabel, Value = TrimPunct(ownValue), Section = section });
                }
                else if (ownLabel.Length > 0 && i == 0 && ownLabel == baseLabel)
                {
                    result.Add(new Clause { Label = baseLabel, Value = TrimPunct(ownLabel), Section = section });
                }
                else if (i == 0 && baseLabel.Length > 0)
                {
                    result.Add(new Clause { Label = baseLabel, Value = TrimPunct(parts[i]), Section = section });
                }
                else if (ownValue.Length > 0)
                {
                    result.Add(new Clause { Label = baseLabel, Value = TrimPunct(ownValue), Section = section });
                }
                else
                {
                    result.Add(new Clause { Label = baseLabel, Value = TrimPunct(parts[i]), Section = section });
                }
            }
        }
        return result;
    }

    private static string DetectSection(string line)
    {
        if (line.Length == 0 || line.Contains('：') || line.Contains(':'))
        {
            return "";
        }
        if (line is "哪里稳" or "稳在哪里" or "优势" or "强项" or "亮点" or "做得好的" or "擅长" or "已掌握" or "掌握较好" or "优势与亮点")
        {
            return "stable";
        }
        if (line is "哪里卡" or "卡在哪里" or "薄弱点" or "主要薄弱点" or "薄弱环节" or "待提升" or "待改进" or "不足" or "需要加强" or "问题" or "卡点")
        {
            return "stuck";
        }
        if (line is "下一步" or "下一步建议" or "建议" or "行动建议" or "行动计划" or "接下来" or "后续计划" or "提升计划")
        {
            return "next";
        }
        if (line is "依据" or "证据" or "来源" or "诊断依据" or "数据依据" or "判断依据" or "依据与来源")
        {
            return "evidence";
        }
        if (line.Contains("哪里稳", StringComparison.Ordinal) || line.Contains("优势", StringComparison.Ordinal) && line.Length <= 10)
        {
            return "stable";
        }
        if (line.Contains("哪里卡", StringComparison.Ordinal) || line.Contains("薄弱", StringComparison.Ordinal) && line.Length <= 10)
        {
            return "stuck";
        }
        if (line.Contains("下一步", StringComparison.Ordinal) && line.Length <= 10)
        {
            return "next";
        }
        if (line.Contains("依据", StringComparison.Ordinal) && line.Length <= 10)
        {
            return "evidence";
        }
        return "";
    }

    private static (string Label, string Value) SplitLabel(string line)
    {
        var index = line.IndexOfAny(['：', ':']);
        if (index <= 0)
        {
            return ("", line);
        }
        var label = TrimPunct(line[..index]);
        var value = TrimPunct(line[(index + 1)..]);
        return (label, value);
    }

    private static string Payload(Clause clause)
    {
        var value = clause.Value;
        if (value.Length == 0)
        {
            value = clause.Label;
        }
        // 「主要薄弱点：…」「优势：…」这类通用字段名本身不进入摘要，保留真正的内容；
        // 但「计算仔细：…」这种有信息量的条目标题要保留，才能一眼看出优势是什么。
        if (clause.Value.Length > 0 && clause.Label.Length > 0 && !GenericLabels.Contains(clause.Label))
        {
            return TrimPunct(clause.Label + "：" + value);
        }
        return TrimPunct(value);
    }

    private static List<(string Name, double Value)> ReadMastery(string text)
    {
        var hits = new List<(string Name, double Value)>();
        foreach (Match m in MasteryPair.Matches(text))
        {
            var name = TrimPunct(m.Groups["name"].Value);
            if (name.Length < 2 || name.EndsWith("掌握度", StringComparison.Ordinal) || name.EndsWith("正确率", StringComparison.Ordinal)
                || name.EndsWith("得分率", StringComparison.Ordinal) || name.EndsWith("知识点", StringComparison.Ordinal)
                || name.StartsWith("知识点", StringComparison.Ordinal) || name.StartsWith("掌握度", StringComparison.Ordinal)
                || name.StartsWith("正确率", StringComparison.Ordinal) || name.Any(char.IsDigit) && name.Length <= 3)
            {
                continue;
            }
            var raw = m.Groups["value"].Value;
            var value = raw.EndsWith('%') ? double.Parse(raw.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture) / 100.0
                : double.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
            if (value is < 0 or > 1)
            {
                continue;
            }
            var existing = hits.FindIndex(h => h.Name == name);
            if (existing >= 0)
            {
                hits[existing] = (name, value);
            }
            else
            {
                hits.Add((name, value));
            }
        }
        return hits;
    }

    private static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        text = Image.Replace(text, "$1");
        text = Link.Replace(text, "$1");
        text = Html.Replace(text, "");
        text = text.Replace("**", "").Replace("__", "").Replace("`", "").Replace("*", "").Replace("~~", "");
        return TrimPunct(text);
    }

    private static string TrimPunct(string text) => text.Trim().Trim('。', '；', ';', '，', ',', '：', ':', ' ', '\t');

    private static string Shorten(string text, int max)
    {
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length <= max)
        {
            return text;
        }
        return text[..Math.Max(1, max - 1)].TrimEnd('，', ',', '、', '；', ';', '：', ':') + "…";
    }

    private static void AddLimited(List<string> items, string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }
        var text = TrimPunct(value);
        if (text.Length == 0 || items.Contains(text, StringComparer.Ordinal) || items.Count >= limit)
        {
            return;
        }
        items.Add(text);
    }

    private static string JoinBrief(List<string> items, int take)
    {
        var picked = items.Take(take).Select(i => TrimPunct(i)).Where(i => i.Length > 0).ToList();
        if (picked.Count == 0)
        {
            return "";
        }
        var joined = string.Join("；", picked);
        return joined.EndsWith('。') ? joined : joined + "。";
    }
}
