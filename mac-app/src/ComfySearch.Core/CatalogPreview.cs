using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Outline;

namespace ComfySearch.Core;

internal sealed record CatalogPreview(string Title, string Text, DateTime? Captured = null, string? Problem = null)
{
    private const int OfficeBudget = 2 * 1024 * 1024;
    private const int PdfBudget = 8 * 1024 * 1024;

    public static CatalogPreview Read(string path, string extension, CatalogOptions options, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return extension switch
        {
            ".pdf" => ReadPdf(file, options, ct),
            ".docx" => ReadWord(file, options, ct),
            ".jpg" or ".jpeg" or ".heic" or ".heif" => new("", "", ExifDate.Read(file, extension)),
            _ => ReadPlain(file, extension, options.PreviewBytes)
        };
    }

    private static CatalogPreview ReadPlain(Stream file, string extension, int limit)
    {
        byte[] bytes = new byte[limit];
        int length = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        string text = Decode(bytes.AsSpan(0, length), file.Length > length);
        if (text.Contains('\0'))
            throw new InvalidDataException("텍스트 형식으로 읽을 수 없습니다.");
        if (extension is ".csv" or ".tsv")
            text = FirstRecords(text, 21);
        string headings = extension is ".md" or ".markdown" ? MarkdownTitles(text) : "";
        return new(headings, text);
    }

    private static string Decode(ReadOnlySpan<byte> bytes, bool truncated)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe }))
            return Encoding.Unicode.GetString(bytes[2..(bytes.Length & ~1)]);
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff }))
            return Encoding.BigEndianUnicode.GetString(bytes[2..(bytes.Length & ~1)]);
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            bytes = bytes[3..];
        var utf8 = new UTF8Encoding(false, true);
        try { return utf8.GetString(bytes); }
        catch (DecoderFallbackException error) when (truncated && error.Index >= 0 && error.Index >= bytes.Length - 3)
        {
            return utf8.GetString(bytes[..error.Index]);
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetString(bytes);
        }
    }

    private static string FirstRecords(string text, int limit)
    {
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
                quoted = !quoted;
            if (text[i] == '\n' && !quoted && --limit == 0)
                return text[..i];
        }
        return text;
    }

    internal static string MarkdownTitles(string text) => string.Join('\n', text.Split('\n')
        .Select(line => line.Trim()).Where(line => line.StartsWith('#') && line.TrimStart('#').StartsWith(' '))
        .Select(line => line.TrimStart('#').Trim()));

    private static CatalogPreview ReadWord(Stream stream, CatalogOptions options, CancellationToken ct)
    {
        using var zip = new ZipArchive(stream);
        XDocument? core = ReadXml(zip.GetEntry("docProps/core.xml"), 64 * 1024);
        var titles = new StringBuilder();
        var body = new StringBuilder();
        void AddTitle(string value) => Append(titles, value + "\n", options.PreviewBytes);
        foreach (var node in core?.Root?.Elements().Where(node => node.Name.LocalName is "title" or "creator") ?? [])
            AddTitle(node.Value);
        var styles = ReadXml(zip.GetEntry("word/styles.xml"), OfficeBudget);
        var headings = styles?.Descendants().Where(node => node.Name.LocalName == "style" &&
            node.Descendants().Any(item => item.Name.LocalName == "outlineLvl"))
            .Select(node => node.Attributes().FirstOrDefault(item => item.Name.LocalName == "styleId")?.Value)
            .Where(value => value != null).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var document = WordDocument.FindMainPart(zip);
        using var source = document.Open();
        using var budget = new ReadBudgetStream(source, OfficeBudget, ct);
        using var xml = XmlReader.Create(budget, XmlSettings());
        bool inBody = false;
        try
        {
            while (body.Length < options.PreviewBytes && xml.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (xml.NodeType != XmlNodeType.Element)
                    continue;
                if (xml.LocalName == "body")
                    inBody = true;
                if (inBody && xml.LocalName == "p")
                {
                    using var paragraph = xml.ReadSubtree();
                    var paragraphText = new StringBuilder();
                    bool heading = false;
                    while (paragraph.Read())
                    {
                        if (paragraph.NodeType != XmlNodeType.Element)
                            continue;
                        if (paragraph.LocalName == "pStyle")
                        {
                            string? id = paragraph.GetAttribute("val", paragraph.NamespaceURI);
                            heading |= id != null && (headings.Contains(id) || id.StartsWith("Heading", StringComparison.OrdinalIgnoreCase));
                        }
                        if (paragraph.LocalName == "outlineLvl")
                            heading = true;
                        if (paragraph.LocalName == "t" && !paragraph.IsEmptyElement)
                        {
                            using var word = paragraph.ReadSubtree();
                            while (word.Read())
                                if (word.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                                    Append(paragraphText, word.Value, options.PreviewBytes);
                        }
                    }
                    string value = paragraphText.ToString();
                    Append(body, value + "\n", options.PreviewBytes);
                    if (heading)
                        AddTitle(value);
                }
            }
        }
        catch (PreviewBudgetException)
        {
            return new(titles.ToString(), Utf8Prefix(body.ToString(), options.PreviewBytes), Problem: "Word 읽기 예산에 도달했습니다.");
        }
        return new(titles.ToString(), Utf8Prefix(body.ToString(), options.PreviewBytes));
    }

    private static XDocument? ReadXml(ZipArchiveEntry? entry, int budget)
    {
        if (entry == null || entry.Length > budget)
            return null;
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, XmlSettings());
        return XDocument.Load(reader);
    }

    private static XmlReaderSettings XmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true
    };

    private static CatalogPreview ReadPdf(Stream file, CatalogOptions options, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var stream = new ReadBudgetStream(file, PdfBudget, timeout.Token);
        var titles = new StringBuilder();
        var text = new StringBuilder();
        try
        {
            using var pdf = PdfDocument.Open(stream, new ParsingOptions { SkipMissingFonts = true, UseActualText = true });
            Append(titles, pdf.Information.Title ?? "", options.PreviewBytes);
            if (pdf.TryGetBookmarks(out var outline))
            {
                int remaining = 128;
                Visit(outline.Roots, 0, ref remaining);
            }
            for (int page = 1; page <= Math.Min(options.PdfPages, pdf.NumberOfPages); page++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                Append(text, ContentOrderTextExtractor.GetText(pdf.GetPage(page)) + "\n", options.PreviewBytes);
            }
            return new(titles.ToString(), Utf8Prefix(text.ToString(), options.PreviewBytes));

            void Visit(IEnumerable<BookmarkNode> nodes, int depth, ref int left)
            {
                if (depth >= 8) return;
                foreach (var node in nodes)
                {
                    if (left-- <= 0) return;
                    Append(titles, "\n" + node.Title, options.PreviewBytes);
                    Visit(node.Children, depth + 1, ref left);
                }
            }
        }
        catch (Exception error) when (error is PreviewBudgetException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new(titles.ToString(), Utf8Prefix(text.ToString(), options.PreviewBytes),
                Problem: "PDF 읽기 예산에 도달했습니다.");
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new InvalidDataException("PDF를 읽을 수 없습니다. 암호 설정이나 파일 손상을 확인하세요.", error);
        }
    }

    private static void Append(StringBuilder target, string value, int max) =>
        target.Append(value.AsSpan(0, Math.Min(Math.Max(0, max - target.Length), value.Length)));

    private static string Utf8Prefix(string value, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= bytes)
            return value;
        var output = new byte[bytes];
        Encoding.UTF8.GetEncoder().Convert(value.AsSpan(), output.AsSpan(), true, out int chars, out _, out _);
        return value[..chars];
    }

    private sealed class PreviewBudgetException : IOException;

    private sealed class ReadBudgetStream(Stream source, long remaining, CancellationToken ct) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ct.ThrowIfCancellationRequested();
            if (remaining <= 0 && !buffer.IsEmpty)
                throw new PreviewBudgetException();
            int read = source.Read(buffer[..(int)Math.Min(remaining, buffer.Length)]);
            remaining -= read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) { ct.ThrowIfCancellationRequested(); return source.Seek(offset, origin); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal static class ExifDate
{
    public static DateTime? Read(Stream file, string extension)
    {
        int limit = extension is ".heic" or ".heif" ? 512 * 1024 : 64 * 1024;
        var buffer = new byte[limit];
        int size = file.ReadAtLeast(buffer, limit, false);
        ReadOnlySpan<byte> data = buffer.AsSpan(0, size);
        int position = data.IndexOf("Exif\0\0"u8);
        if (position >= 0)
            return new Tiff(data[(position + 6)..]).CaptureDate();
        // HEIF Exif items may omit the JPEG signature. Try only TIFF headers within the bounded prefix.
        if (extension is ".heic" or ".heif")
        {
            int little = data.IndexOf("II*\0"u8);
            int big = data.IndexOf("MM\0*"u8);
            if (little >= 0) return new Tiff(data[little..]).CaptureDate();
            if (big >= 0) return new Tiff(data[big..]).CaptureDate();
        }
        return null;
    }

    private readonly ref struct Tiff
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly bool _little;
        private readonly bool _valid;

        public Tiff(ReadOnlySpan<byte> data)
        {
            _data = data;
            _little = data.StartsWith("II*\0"u8);
            _valid = _little || data.StartsWith("MM\0*"u8);
        }

        public DateTime? CaptureDate()
        {
            if (!_valid || _data.Length < 8) return null;
            int ifd = (int)UInt(4);
            int exif = Find(ifd, 0x8769);
            int value = Find(exif, 0x9003);
            if (value < 0 || value > _data.Length - 19) return null;
            string date = Encoding.ASCII.GetString(_data.Slice(value, 19));
            return DateTime.TryParseExact(date, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed) ? parsed : null;
        }

        private int Find(int offset, int tag)
        {
            if (offset < 0 || offset > _data.Length - 2) return -1;
            int count = Short(offset);
            for (int i = offset + 2, end = Math.Min(_data.Length - 12, offset + count * 12 + 1); i <= end; i += 12)
                if (Short(i) == tag)
                    return (int)UInt(i + 8);
            return -1;
        }
        private ushort Short(int offset) => _little ? BinaryPrimitives.ReadUInt16LittleEndian(_data[offset..]) :
            BinaryPrimitives.ReadUInt16BigEndian(_data[offset..]);
        private uint UInt(int offset) => _little ? BinaryPrimitives.ReadUInt32LittleEndian(_data[offset..]) :
            BinaryPrimitives.ReadUInt32BigEndian(_data[offset..]);
    }
}
