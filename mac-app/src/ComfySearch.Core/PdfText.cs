using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace ComfySearch.Core;

internal static class PdfText
{
    private const int MaxPages = 100;

    public static void ReadPages(string path, Action<string> append, CancellationToken ct)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            using var pdf = PdfDocument.Open(file, new ParsingOptions { SkipMissingFonts = true, UseActualText = true });
            var unrecognized = new List<int>();
            for (int number = 1; number <= pdf.NumberOfPages; number++)
            {
                ct.ThrowIfCancellationRequested();
                var page = pdf.GetPage(number);
                string text = ContentOrderTextExtractor.GetText(page);
                if (string.IsNullOrWhiteSpace(text) && page.GetImages().Any())
                    unrecognized.Add(number);
                append(text);
                append("\n");
            }
            if (unrecognized.Count > 0)
                throw new PartialDocumentException($"OCR이 필요한 페이지 {string.Join(", ", unrecognized.Take(12))}" +
                    (unrecognized.Count > 12 ? $" 외 {unrecognized.Count - 12}개" : ""));
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException
            or PartialDocumentException or Microsoft.Data.Sqlite.SqliteException))
        {
            throw new InvalidDataException("PDF를 읽을 수 없습니다. 파일 손상이나 암호 설정을 확인하세요.", error);
        }
    }

    public static string Read(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        try
        {
            using var pdf = PdfDocument.Open(file, new ParsingOptions { SkipMissingFonts = true, UseActualText = true });
            var text = new StringBuilder();
            int lastPage = Math.Min(MaxPages, pdf.NumberOfPages);
            for (int number = 1; number <= lastPage && text.Length < DocumentText.MaxFileChars; number++)
            {
                ct.ThrowIfCancellationRequested();
                string page = ContentOrderTextExtractor.GetText(pdf.GetPage(number)).Trim();
                if (page.Length == 0)
                    continue;
                if (text.Length > 0)
                    text.Append('\n');
                int remaining = DocumentText.MaxFileChars + 1 - text.Length;
                text.Append(page.AsSpan(0, Math.Min(remaining, page.Length)));
            }
            ct.ThrowIfCancellationRequested();
            return DocumentText.Limit(text.ToString()).TrimEnd();
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            // A document the PDF parser cannot read must not stop indexing other files.
            throw new InvalidDataException("The PDF text could not be read.", error);
        }
    }
}
