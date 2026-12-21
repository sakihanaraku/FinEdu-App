using System.Windows;
using System.Windows.Documents;

namespace FinEduApp;

/// <summary>Link between one rendered WPF paragraph and its source Markdown block.</summary>
internal sealed class SelectionParagraphInfo
{
    public Paragraph Paragraph { get; init; } = null!;
    public string Kind { get; init; } = "";
    public string Path { get; init; } = "";
    public int TopLevelBlockIndex { get; init; }
    public int SourceStart { get; init; }
    public int SourceEnd { get; init; }
    public string SourceMarkdown { get; init; } = "";
}

/// <summary>An explicitly rendered formula, inline code pill or code fallback Run.</summary>
internal sealed class SelectionInlineAtomTag
{
    public string Kind { get; init; } = "";
    public string Content { get; init; } = "";
    public string Restorable { get; init; } = "";
    public bool Display { get; init; }
}

/// <summary>An indivisible display block (formula or table) that was explicitly selected.</summary>
internal sealed class SelectionBlockInfo
{
    public Block Block { get; init; } = null!;
    public string Kind { get; init; } = "";
    public string Path { get; init; } = "";
    public int TopLevelBlockIndex { get; init; }
    public int SourceStart { get; init; }
    public int SourceEnd { get; init; }
    public string SourceMarkdown { get; init; } = "";
    public string RestorableText { get; init; } = "";
    public string LocalImagePath { get; init; } = "";
    public string LocalImageAlt { get; init; } = "";
}

internal sealed class MarkdownSelectionMap
{
    public string RawMarkdown { get; init; } = "";
    public List<SelectionParagraphInfo> Paragraphs { get; } = new();
    public List<SelectionBlockInfo> Blocks { get; } = new();
}

internal sealed class SelectionBuildContext
{
    public string RawMarkdown { get; }
    public MarkdownSelectionMap Map { get; }
    public string PendingImagePath { get; private set; } = "";
    public string PendingImageAlt { get; private set; } = "";

    public SelectionBuildContext(string rawMarkdown)
    {
        RawMarkdown = rawMarkdown;
        Map = new MarkdownSelectionMap { RawMarkdown = rawMarkdown };
    }

    public void TagAdded(BlockCollection target, int beforeCount, string kind, string path,
        int topLevelIndex, int sourceStart, int sourceEnd)
    {
        var added = target.Skip(beforeCount).ToArray();
        if (added.Length == 0) return;
        var start = System.Math.Clamp(sourceStart, 0, RawMarkdown.Length);
        // Markdig spans are inclusive at the end; selection fragments expose an exclusive end.
        var end = System.Math.Clamp(sourceEnd + 1, start, RawMarkdown.Length);
        var source = RawMarkdown.Substring(start, end - start);
        foreach (var block in added)
        {
            if (block is Paragraph paragraph)
            {
                Map.Paragraphs.Add(new SelectionParagraphInfo
                {
                    Paragraph = paragraph,
                    Kind = kind,
                    Path = path,
                    TopLevelBlockIndex = topLevelIndex,
                    SourceStart = start,
                    SourceEnd = end,
                    SourceMarkdown = source,
                });
            }
            else if (block is BlockUIContainer container)
            {
                var effectiveKind = kind == "image" ? "image" : kind == "table" ? "table"
                    : kind == "math" || LooksLikeDisplayMath(source) ? "math" : "";
                if (effectiveKind.Length == 0) continue;
                var info = new SelectionBlockInfo
                {
                    Block = container,
                    Kind = effectiveKind,
                    Path = path,
                    TopLevelBlockIndex = topLevelIndex,
                    SourceStart = start,
                    SourceEnd = end,
                    SourceMarkdown = source,
                    RestorableText = source.Trim(),
                    LocalImagePath = kind == "image" ? PendingImagePath : "",
                    LocalImageAlt = kind == "image" ? PendingImageAlt : "",
                };
                if (info.RestorableText.Length == 0) continue;
                container.Tag = info;
                if (container.Child is FrameworkElement visual) visual.Tag = info;
                Map.Blocks.Add(info);
            }
        }
        if (kind == "image") { PendingImagePath = ""; PendingImageAlt = ""; }
    }

    public void SetPendingImage(string localPath, string alt)
    {
        PendingImagePath = localPath;
        PendingImageAlt = alt;
    }

    private static bool LooksLikeDisplayMath(string source)
    {
        var s = source.TrimStart();
        return s.StartsWith("$$", StringComparison.Ordinal) ||
               s.StartsWith("\\[", StringComparison.Ordinal);
    }
}

/// <summary>A fully selected inline formula/code atom inside a fragment's restorable text.</summary>
public sealed class TextSelectionAtom
{
    public int Offset { get; init; }
    public string Kind { get; init; } = "";
    public string Content { get; init; } = "";
    public string Restorable { get; init; } = "";
    public bool Display { get; init; }
}

/// <summary>One rendered paragraph/block overlapping the selection, with Markdown provenance.</summary>
public sealed class TextSelectionFragment
{
    public string Text { get; init; } = "";
    public string RestorableText { get; init; } = "";
    public IReadOnlyList<TextSelectionAtom> Atoms { get; init; } = Array.Empty<TextSelectionAtom>();
    public string BlockKind { get; init; } = "";
    public string Path { get; init; } = "";
    public int TopLevelBlockIndex { get; init; }
    public int SourceStart { get; init; }
    public int SourceEnd { get; init; }
    public string SourceMarkdown { get; init; } = "";
    /// <summary>Offset/length of this fragment inside the rendered paragraph's plain text.</summary>
    public int RenderedStart { get; init; }
    public int RenderedLength { get; init; }
    public bool WholeParagraph { get; init; }
    public string LocalImagePath { get; init; } = "";
    public string LocalImageAlt { get; init; } = "";
}

/// <summary>
/// Reusable selection with source provenance. Source turn/message fields are populated by
/// MainWindow; MarkdownView fills the structural part. The selection is never expanded:
/// only fully covered inline atoms are restored, and only explicitly selected display blocks are mapped.
/// </summary>
public sealed class TextSelectionSnapshot
{
    public string Text { get; init; } = "";
    public string RawMarkdown { get; init; } = "";
    public IReadOnlyList<TextSelectionFragment> Fragments { get; init; } = Array.Empty<TextSelectionFragment>();
    /// <summary>True when every rendered paragraph fragment was mapped back to its Markdown block exactly.</summary>
    public bool StructureExact { get; init; }
    public string SourceConversationId { get; internal set; } = "";
    public string SourceRole { get; internal set; } = "";
    public string SourceTurnId { get; internal set; } = "";
    public string SourceActionCode { get; internal set; } = "";
    public string SourceActionLabel { get; internal set; } = "";
    public int SourceTurnOrdinal { get; internal set; }
    public int SourceMessageIndex { get; internal set; } = -1;
    public string ReplyToTurnId { get; internal set; } = "";
    public bool IsFollowUp { get; internal set; }
}

internal static class MarkdownSelectionCapture
{
    private static string Clean(string value) => (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    private sealed class Part
    {
        public SelectionParagraphInfo Info = null!;
        public string PlainRaw = "";
        public string RestRaw = "";
        public List<(SelectionInlineAtomTag Tag, int Offset)> Atoms = new();
        public int RenderedStart;
        public bool Whole;
        public TextSelectionFragment? PlainFragment;
    }

    private sealed class Built
    {
        public TextSelectionFragment Fragment = null!;
        public TextPointer Sort = null!;
    }

    public static TextSelectionSnapshot? Capture(FlowDocument? document, MarkdownSelectionMap? map,
        TextSelection? selection, string fallbackText)
    {
        if (document == null || selection == null || selection.IsEmpty) return null;
        TextPointer start = selection.Start;
        TextPointer end = selection.End;
        try
        {
            if (start.CompareTo(end) > 0) (start, end) = (end, start);
        }
        catch { return null; }

        string visible;
        try { visible = Clean(new TextRange(start, end).Text).Trim(); }
        catch { visible = ""; }
        if (visible.Length == 0) visible = Clean(fallbackText).Trim();

        var inexact = new TextSelectionSnapshot
        {
            Text = visible,
            RawMarkdown = map?.RawMarkdown ?? "",
            StructureExact = false,
        };
        if (map == null || (map.Paragraphs.Count == 0 && map.Blocks.Count == 0)) return inexact;

        var parts = new List<Part>();
        var built = new List<Built>();
        try
        {
            foreach (var info in map.Paragraphs)
            {
                var p = info.Paragraph;
                var ps = p.ContentStart;
                var pe = p.ContentEnd;
                if (end.CompareTo(ps) <= 0 || start.CompareTo(pe) >= 0) continue;
                var a = start.CompareTo(ps) > 0 ? start : ps;
                var b = end.CompareTo(pe) < 0 ? end : pe;
                var raw = Clean(new TextRange(a, b).Text).TrimEnd('\n');
                if (parts.Count > 0) raw = raw.TrimStart('\n');

                var covered = new List<(SelectionInlineAtomTag Tag, TextPointer Start, TextPointer End)>();
                foreach (var atom in InlineAtoms(p))
                {
                    if (a.CompareTo(atom.Start) <= 0 && b.CompareTo(atom.End) >= 0)
                        covered.Add(atom);
                }
                if (raw.Length == 0 && covered.Count == 0) continue;

                var part = new Part
                {
                    Info = info,
                    PlainRaw = raw,
                    Whole = a.CompareTo(ps) <= 0 && b.CompareTo(pe) >= 0,
                };
                if (covered.Count > 0)
                {
                    // Build restorable text by replacing only fully covered atoms. Anything outside
                    // the selected TextPointers is never consulted.
                    var rest = new System.Text.StringBuilder();
                    var cursor = a;
                    foreach (var atom in covered)
                    {
                        if (cursor.CompareTo(atom.Start) < 0)
                            rest.Append(Clean(new TextRange(cursor, atom.Start).Text));
                        part.Atoms.Add((atom.Tag, rest.Length));
                        rest.Append(atom.Tag.Restorable);
                        cursor = atom.End;
                    }
                    if (cursor.CompareTo(b) < 0)
                        rest.Append(Clean(new TextRange(cursor, b).Text));
                    part.RestRaw = rest.ToString().TrimEnd('\n');
                    if (parts.Count > 0) part.RestRaw = part.RestRaw.TrimStart('\n');
                }
                else
                {
                    part.RestRaw = raw;
                }
                parts.Add(part);
            }
        }
        catch { return inexact; }

        // Paragraph fragments retain the rendered-plain mapping for existing quote callers.
        var plainParts = parts.Where(p => p.PlainRaw.Length > 0).ToList();
        var plainJoined = string.Join("\n", plainParts.Select(p => p.PlainRaw));
        var plainTrimmed = plainJoined.Trim();
        if (visible.Length > 0 && plainTrimmed != visible) return inexact;
        var leadPlain = plainJoined.Length - plainJoined.TrimStart().Length;
        var trailPlain = plainJoined.Length - plainJoined.TrimEnd().Length;
        var plainCursor = 0;
        for (var i = 0; i < plainParts.Count; i++)
        {
            var p = plainParts[i];
            var rawStart = plainCursor;
            plainCursor += p.PlainRaw.Length + 1;
            var from = System.Math.Max(rawStart, leadPlain);
            var to = System.Math.Min(rawStart + p.PlainRaw.Length, plainJoined.Length - trailPlain);
            if (to <= from) continue;
            var text = plainJoined.Substring(from, to - from);
            var prefix = 0;
            try { prefix = Clean(new TextRange(p.Info.Paragraph.ContentStart, start.CompareTo(p.Info.Paragraph.ContentStart) > 0 ? start : p.Info.Paragraph.ContentStart).Text).Length; }
            catch { }
            var cut = System.Math.Max(0, from - rawStart);
            p.RenderedStart = System.Math.Max(0, prefix) + cut;
            p.PlainFragment = new TextSelectionFragment
            {
                Text = text,
                BlockKind = p.Info.Kind,
                Path = p.Info.Path,
                TopLevelBlockIndex = p.Info.TopLevelBlockIndex,
                SourceStart = p.Info.SourceStart,
                SourceEnd = p.Info.SourceEnd,
                SourceMarkdown = p.Info.SourceMarkdown,
                RenderedStart = p.RenderedStart,
                RenderedLength = text.Length,
                WholeParagraph = p.Whole,
            };
        }

        // Restorable text uses its own trim boundaries because an atom may replace padded plain text.
        var restParts = parts.Where(p => p.RestRaw.Length > 0 || p.Atoms.Count > 0).ToList();
        var restJoined = string.Join("\n", parts.Select(p => p.RestRaw));
        var restTrimmed = restJoined.Trim();
        var leadRest = restJoined.Length - restJoined.TrimStart().Length;
        var trailRest = restJoined.Length - restJoined.TrimEnd().Length;
        var restEnd = restJoined.Length - trailRest;
        var restCursor = 0;
        var buckets = new List<(TextPointer Sort, List<TextSelectionFragment> Fragments)>();
        foreach (var p in parts)
        {
            var rawStart = restCursor;
            restCursor += p.RestRaw.Length + 1;
            var from = System.Math.Max(rawStart, leadRest);
            var to = System.Math.Min(rawStart + p.RestRaw.Length, restEnd);
            var hasSlice = to > from;
            var restText = hasSlice ? restJoined.Substring(from, to - from) : "";
            var atoms = new List<TextSelectionAtom>();
            if (hasSlice)
            {
                foreach (var (tag, offset) in p.Atoms)
                {
                    var at = rawStart + offset;
                    if (at < from || at + tag.Restorable.Length > to) continue;
                    atoms.Add(new TextSelectionAtom
                    {
                        Offset = at - from, Kind = tag.Kind, Content = tag.Content,
                        Restorable = tag.Restorable, Display = tag.Display,
                    });
                }
            }
            var plain = p.PlainFragment;
            if (plain == null && restText.Length == 0) continue;
            var fragment = new TextSelectionFragment
            {
                Text = plain?.Text ?? "",
                RestorableText = restText.Length > 0 ? restText : plain?.Text ?? "",
                Atoms = atoms,
                BlockKind = p.Info.Kind,
                Path = p.Info.Path,
                TopLevelBlockIndex = p.Info.TopLevelBlockIndex,
                SourceStart = p.Info.SourceStart,
                SourceEnd = p.Info.SourceEnd,
                SourceMarkdown = p.Info.SourceMarkdown,
                RenderedStart = plain?.RenderedStart ?? 0,
                RenderedLength = plain?.RenderedLength ?? 0,
                WholeParagraph = p.Whole,
            };
            TextPointer sort;
            try
            {
                sort = start.CompareTo(p.Info.Paragraph.ContentStart) > 0 ? start : p.Info.Paragraph.ContentStart;
            }
            catch { return inexact; }
            buckets.Add((sort, new List<TextSelectionFragment> { fragment }));
        }

        try
        {
            foreach (var info in map.Blocks)
            {
                var bs = info.Block.ContentStart;
                var be = info.Block.ContentEnd;
                if (end.CompareTo(bs) <= 0 || start.CompareTo(be) >= 0) continue;
                var fallback = info.RestorableText;
                var fragment = new TextSelectionFragment
                {
                    Text = fallback,
                    RestorableText = fallback,
                    BlockKind = info.Kind,
                    Path = info.Path,
                    TopLevelBlockIndex = info.TopLevelBlockIndex,
                    SourceStart = info.SourceStart,
                    SourceEnd = info.SourceEnd,
                    SourceMarkdown = info.SourceMarkdown,
                    WholeParagraph = true,
                    LocalImagePath = info.LocalImagePath,
                    LocalImageAlt = info.LocalImageAlt,
                };
                buckets.Add((start.CompareTo(bs) > 0 ? start : bs, new List<TextSelectionFragment> { fragment }));
            }
            buckets.Sort((x, y) => x.Sort.CompareTo(y.Sort));
        }
        catch { return inexact; }

        var fragments = new List<TextSelectionFragment>();
        foreach (var bucket in buckets)
        {
            if (bucket.Fragments.Count > 0) built.Add(new Built { Fragment = bucket.Fragments[0], Sort = bucket.Sort });
        }
        fragments.AddRange(built.Select(b => b.Fragment));
        var plainJoin = string.Join("\n", fragments.Where(f => f.Text.Length > 0).Select(f => f.Text)).Trim();
        var restJoin = string.Join("\n", fragments.Where(f => f.RestorableText.Length > 0).Select(f => f.RestorableText)).Trim();
        if (fragments.Count == 0 || restJoin.Length == 0) return inexact;
        // plainTrimmed covers rendered paragraph text only. Indivisible block cards (tables/display
        // math) have no selectable text of their own, so their restorable Markdown must not be
        // compared with that paragraph-only plain text here.
        return new TextSelectionSnapshot
        {
            Text = plainJoin.Length > 0 ? plainJoin : restJoin,
            RawMarkdown = map.RawMarkdown,
            StructureExact = true,
            Fragments = fragments,
        };
    }

    private static IEnumerable<(SelectionInlineAtomTag Tag, TextPointer Start, TextPointer End)> InlineAtoms(Paragraph paragraph)
    {
        var found = new List<(SelectionInlineAtomTag, TextPointer, TextPointer)>();
        void Walk(DependencyObject node)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(node))
            {
                if (child is not DependencyObject d) continue;
                if (d is TextElement te && te.Tag is SelectionInlineAtomTag tag)
                {
                    found.Add((tag, te.ContentStart, te.ContentEnd));
                    continue;
                }
                Walk(d);
            }
        }
        Walk(paragraph);
        return found;
    }
}
