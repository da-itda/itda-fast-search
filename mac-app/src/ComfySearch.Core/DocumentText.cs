namespace ComfySearch.Core;

internal static class DocumentText
{
    public const int MaxFileChars = 32 * 1024;

    public static string Read(IndexedFile file, Span<byte> plainBuffer, CancellationToken ct) => file.Extension switch
    {
        ".docx" => WordDocument.Read(file.Path, ct),
        ".pdf" => PdfText.Read(file.Path, ct),
        _ => PlainDocument.Read(file.Path, plainBuffer)
    };

    public static string Limit(string text)
    {
        if (text.Length <= MaxFileChars)
            return text;
        int end = char.IsHighSurrogate(text[MaxFileChars - 1]) ? MaxFileChars - 1 : MaxFileChars;
        return text[..end];
    }
}
