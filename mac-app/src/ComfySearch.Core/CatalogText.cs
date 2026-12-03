using System.Text;

namespace ComfySearch.Core;

internal sealed class PartialDocumentException(string message) : Exception(message);

internal static class CatalogText
{
    public const int Overlap = 256;
    private const int ChunkSize = 16 * 1024;

    public static void Read(string path, string extension, Action<string, string> store, Action reset,
        CancellationToken ct)
    {
        var buffer = new StringBuilder(ChunkSize);
        try
        {
            switch (extension)
            {
                case ".pdf":
                    PdfText.ReadPages(path, Append, ct);
                    break;
                case ".docx":
                    foreach (string part in WordDocument.ReadBody(path, ct))
                        Append(part);
                    break;
                default:
                    try
                    {
                        ReadPlain(new UTF8Encoding(false, true), true);
                    }
                    catch (DecoderFallbackException)
                    {
                        reset();
                        buffer.Clear();
                        ReadPlain(CodePagesEncodingProvider.Instance.GetEncoding(949)!, false);
                    }
                    break;
            }
        }
        catch (PartialDocumentException)
        {
            Flush();
            throw;
        }
        Flush();

        void ReadPlain(Encoding encoding, bool detectBom)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, encoding, detectBom);
            var chars = new char[4096];
            int read;
            while ((read = reader.Read(chars, 0, chars.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (chars.AsSpan(0, read).Contains('\0'))
                    throw new InvalidDataException("텍스트 형식으로 읽을 수 없는 파일입니다.");
                Append(new string(chars, 0, read));
            }
        }

        void Append(string value)
        {
            int offset = 0;
            while (offset < value.Length)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(ChunkSize - buffer.Length, value.Length - offset);
                buffer.Append(value.AsSpan(offset, count));
                offset += count;
                if (buffer.Length < ChunkSize)
                    continue;

                string text = buffer.ToString();
                int end = text.Length - Overlap;
                if (char.IsHighSurrogate(text[end - 1]))
                    end--;
                int indexedEnd = char.IsHighSurrogate(text[^1]) ? text.Length - 1 : text.Length;
                store(text[..end], text[..indexedEnd]);
                buffer.Remove(0, end);
            }
        }

        void Flush()
        {
            if (buffer.Length > 0)
            {
                string tail = buffer.ToString();
                store(tail, tail);
            }
        }
    }
}
