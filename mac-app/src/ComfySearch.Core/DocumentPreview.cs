using System.Buffers;
using System.Xml;

namespace ComfySearch.Core;

public enum PreviewStatus { Text, Empty, Unsupported, Unavailable }

public readonly record struct PreviewMatch(int Start, int Length);

public sealed record DocumentPreview(PreviewStatus Status, string Excerpt, PreviewMatch[] Matches, string[] LinkedPaths)
{
    private const int ExcerptLength = 520;
    private const int ContextBefore = 110;

    public static DocumentPreview Read(IndexedFile file, SearchQuestion question, NoteIndex notes, CancellationToken ct,
        bool preferIndexed = false)
    {
        ct.ThrowIfCancellationRequested();
        string[] linked = notes.LinkedTo(file).Take(6).ToArray();
        if (!BodyFileFormats.All.Includes(file.Extension))
            return new DocumentPreview(PreviewStatus.Unsupported, "", [], linked);

        try
        {
            string[] terms = question.Terms.SelectMany(group => group).Where(term => term.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            NoteDocument? indexed = preferIndexed ? notes.Find(file) : null;
            string text = indexed?.Summary is { Length: > 0 } summary &&
                (terms.Length == 0 || terms.Any(term => summary.Contains(term, StringComparison.OrdinalIgnoreCase)))
                ? summary : indexed?.Text ?? SearchText.Display(ReadText(file, ct));
            ct.ThrowIfCancellationRequested();
            if (file.Extension is ".md" or ".markdown")
                text = SkipFrontMatter(text);
            text = text.Trim();
            if (text.Length == 0)
                return new DocumentPreview(PreviewStatus.Empty, "", [], linked);

            int first = text.Length;
            foreach (string term in terms)
            {
                int position = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (position >= 0)
                    first = Math.Min(first, position);
            }
            int start = first == text.Length ? 0 : Math.Max(0, first - ContextBefore);
            if (file.Extension == ".pdf" && first < text.Length)
                start = Math.Max(start, text.LastIndexOf('\n', first) + 1);
            if (start > 0 && char.IsLowSurrogate(text[start]))
                start--;
            int end = Math.Min(text.Length, start + ExcerptLength);
            if (end < text.Length && char.IsLowSurrogate(text[end]))
                end--;
            string excerpt = (start > 0 ? "… " : "") + text[start..end].Trim() + (end < text.Length ? " …" : "");
            return new DocumentPreview(PreviewStatus.Text, excerpt, Highlight(excerpt, terms), linked);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or XmlException)
        {
            return new DocumentPreview(PreviewStatus.Unavailable, "", [], linked);
        }
    }

    // The start of the document as written (original case, no front matter), for a larger preview window.
    // Cloud-only files report Unavailable instead of being opened, so a preview never starts a download.
    public static DocumentPreview ReadStart(IndexedFile file, int length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!BodyFileFormats.All.Includes(file.Extension))
            return new DocumentPreview(PreviewStatus.Unsupported, "", [], []);
        if (!FileAvailability.CanReadContent(file.Path))
            return new DocumentPreview(PreviewStatus.Unavailable, "", [], []);
        try
        {
            string text = SearchText.Display(ReadText(file, ct));
            ct.ThrowIfCancellationRequested();
            if (file.Extension is ".md" or ".markdown")
                text = SkipFrontMatter(text);
            text = text.Trim();
            if (text.Length == 0)
                return new DocumentPreview(PreviewStatus.Empty, "", [], []);
            if (text.Length > length)
            {
                int end = Math.Max(1, length);
                if (char.IsLowSurrogate(text[end]))
                    end--;
                text = text[..end].TrimEnd() + " …";
            }
            return new DocumentPreview(PreviewStatus.Text, text, [], []);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or XmlException)
        {
            return new DocumentPreview(PreviewStatus.Unavailable, "", [], []);
        }
    }

    internal static string Summarize(string text, bool markdown)
    {
        text = (markdown ? SkipFrontMatter(text) : text).Trim();
        if (text.Length <= ExcerptLength)
            return text;
        int end = ExcerptLength;
        int boundary = text.LastIndexOfAny(['\n', '.', '!', '?'], end - 1, ExcerptLength / 3);
        if (boundary >= 0)
            end = boundary + 1;
        if (char.IsLowSurrogate(text[end]))
            end--;
        return text[..end].TrimEnd() + " …";
    }

    private static string ReadText(IndexedFile file, CancellationToken ct)
    {
        if (BodyFormatSelection.ForExtension(file.Extension) is BodyFileFormats.Word or BodyFileFormats.Pdf)
            return DocumentText.Read(file, [], ct);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(PlainDocument.MaxFileBytes);
        try
        {
            return DocumentText.Read(file, bytes.AsSpan(0, PlainDocument.MaxFileBytes), ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    private static PreviewMatch[] Highlight(string excerpt, string[] terms)
    {
        var result = new List<PreviewMatch>();
        for (int cursor = 0; cursor < excerpt.Length;)
        {
            int next = excerpt.Length;
            int length = 0;
            foreach (string term in terms)
            {
                int index = excerpt.IndexOf(term, cursor, StringComparison.OrdinalIgnoreCase);
                if (index < 0 || index > next || (index == next && term.Length <= length))
                    continue;
                next = index;
                length = term.Length;
            }
            if (length == 0)
                break;
            result.Add(new PreviewMatch(next, length));
            cursor = next + length;
        }
        return [.. result];
    }

    private static string SkipFrontMatter(string text)
    {
        var remaining = text.AsSpan();
        int end = remaining.IndexOf('\n');
        if (end < 0 || !remaining[..end].Trim().SequenceEqual("---"))
            return text;
        int cursor = end + 1;
        while (cursor < text.Length)
        {
            end = text.IndexOf('\n', cursor);
            if (end < 0)
                break;
            var line = remaining[cursor..end].Trim();
            if (line.SequenceEqual("---") || line.SequenceEqual("..."))
                return text[(end + 1)..];
            cursor = end + 1;
        }
        return text;
    }
}
