using System.IO.Compression;
using System.Text;
using System.Xml;

namespace ComfySearch.Core;

internal static class WordDocument
{
    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string StrictWordNamespace = "http://purl.oclc.org/ooxml/wordprocessingml/main";
    private const string MainDocumentRelation = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    private const string StrictMainDocumentRelation = "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument";
    private static readonly Uri PackageUri = new("https://package.invalid/");

    public static string Read(string path, CancellationToken ct)
    {
        var text = new StringBuilder(1024);
        foreach (string part in ReadBody(path, ct, full: false))
        {
            int remaining = DocumentText.MaxFileChars + 1 - text.Length;
            text.Append(part.AsSpan(0, Math.Min(part.Length, remaining)));
            if (text.Length >= DocumentText.MaxFileChars)
                break;
        }
        return DocumentText.Limit(text.ToString()).Trim();
    }

    public static IEnumerable<string> ReadBody(string path, CancellationToken ct, bool full = true)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var package = new ZipArchive(stream, ZipArchiveMode.Read);
        var document = FindMainPart(package);

        using var xml = XmlReader.Create(document.Open(), Settings(full ? 0 : 4_000_000));
        char[] buffer = new char[4096];
        int nodeCount = 0;
        int body = -1;
        int textElement = -1;
        while (xml.Read())
        {
            if ((nodeCount++ & 127) == 0)
                ct.ThrowIfCancellationRequested();

            if (textElement >= 0 &&
                xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
            {
                int length;
                while ((length = xml.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new string(buffer, 0, length);
                }
                continue;
            }
            if (xml.NamespaceURI is not (WordNamespace or StrictWordNamespace))
                continue;

            if (xml.NodeType == XmlNodeType.Element)
            {
                if (xml.LocalName == "body")
                {
                    if (xml.IsEmptyElement)
                        yield break;
                    body = xml.Depth;
                }
                else if (body >= 0)
                {
                    if (xml.LocalName == "t" && !xml.IsEmptyElement)
                        textElement = xml.Depth;
                    else if (xml.LocalName is "br" or "cr")
                        yield return "\n";
                    else if (xml.LocalName == "tab")
                        yield return "\t";
                }
            }
            else if (xml.NodeType == XmlNodeType.EndElement && body >= 0)
            {
                if (xml.Depth == body)
                    break;
                if (xml.Depth == textElement)
                    textElement = -1;
                if (xml.LocalName == "p")
                    yield return "\n";
            }
        }
    }

    internal static ZipArchiveEntry FindMainPart(ZipArchive package)
    {
        var relations = package.GetEntry("_rels/.rels");
        if (relations != null)
        {
            using var reader = XmlReader.Create(relations.Open(), Settings(64 * 1024));
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship" ||
                    reader.GetAttribute("Type") is not (MainDocumentRelation or StrictMainDocumentRelation))
                    continue;

                string? target = reader.GetAttribute("Target");
                if (string.IsNullOrEmpty(target) || reader.GetAttribute("TargetMode") == "External" ||
                    !Uri.TryCreate(PackageUri, target, out var part) || part.Scheme != PackageUri.Scheme ||
                    part.Authority != PackageUri.Authority || part.Query.Length != 0 || part.Fragment.Length != 0)
                    throw new InvalidDataException("The document relation must point to a part in the same package.");

                string name = part.AbsolutePath.TrimStart('/');
                return package.GetEntry(name) ?? package.GetEntry(Uri.UnescapeDataString(name))
                    ?? throw new InvalidDataException("The main Word document part could not be found.");
            }
        }
        return package.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("The main Word document part could not be found.");
    }

    private static XmlReaderSettings Settings(long characters) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = characters,
        IgnoreComments = true,
        CloseInput = true
    };
}
