using System.Text;

namespace ComfySearch.Core;

internal static class PlainDocument
{
    public const int MaxFileBytes = 128 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Encoding Korean = CodePagesEncodingProvider.Instance.GetEncoding(949)!;

    public static string Read(string path, Span<byte> buffer)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        string text = Decode(buffer[..length], length == buffer.Length);
        if (text.AsSpan(0, Math.Min(text.Length, 1024)).Contains('\0'))
            return "";
        return DocumentText.Limit(text);
    }

    private static string Decode(ReadOnlySpan<byte> bytes, bool truncated)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xfe }))
            return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xfe, 0xff }))
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            return Encoding.UTF8.GetString(bytes[3..]);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            if (truncated && error.Index >= bytes.Length - 3)
                return StrictUtf8.GetString(bytes[..error.Index]);
            return Korean.GetString(bytes);
        }
    }
}
