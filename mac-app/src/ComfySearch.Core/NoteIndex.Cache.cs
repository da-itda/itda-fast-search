using System.Text;

namespace ComfySearch.Core;

public sealed partial class NoteIndex
{
    private const int CacheVersion = 2;
    private const long MaxCacheBytes = 80L * 1024 * 1024;

    public bool SharesDocumentsWith(NoteIndex other) => ReferenceEquals(_docs, other._docs);

    public bool SharesSearchContentWith(NoteIndex other) =>
        SharesDocumentsWith(other) && ReferenceEquals(_links, other._links);

    public static NoteIndex LoadCache(string path, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxCacheBytes)
                return Empty;
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            int version = reader.ReadInt32();
            if (version is not (1 or CacheVersion))
                return Empty;
            int count = reader.ReadInt32();
            if (count is < 0 or > MaxDocuments || count > stream.Length / 30)
                return Empty;

            var documents = new Dictionary<string, NoteDocument>(count, StringComparer.Ordinal);
            int characters = 0;
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string file = reader.ReadString();
                var entry = new FileEntry(file, new DateTime(reader.ReadInt64(), DateTimeKind.Utc),
                    new DateTime(reader.ReadInt64(), DateTimeKind.Utc), reader.ReadInt64());
                string body = reader.ReadString();
                if (body.Length is 0 or > DocumentText.MaxFileChars || body.Length > MaxTotalChars - characters)
                    return Empty;
                characters += body.Length;
                string[] aliases = ReadList(reader, DocumentText.MaxFileChars);
                string[] links = ReadList(reader, 256);
                string? summary = version == CacheVersion ? reader.ReadString() : null;
                if (summary?.Length > 600)
                    return Empty;
                documents.Add(file, new NoteDocument(entry, body, aliases, links, summary));
            }
            return new NoteIndex(documents, new(StringComparer.Ordinal));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                             ArgumentException or FormatException)
        {
            return Empty;
        }
    }

    public void SaveCache(string path, CancellationToken ct)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var writer = new BinaryWriter(new FileStream(temporary, FileMode.CreateNew)))
            {
                writer.Write(CacheVersion);
                writer.Write(_docs.Count);
                foreach (NoteDocument document in _docs.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.Write(document.Entry.Path);
                    writer.Write(document.Entry.ModifiedUtc.Ticks);
                    writer.Write(document.Entry.CreatedUtc.Ticks);
                    writer.Write(document.Entry.Size);
                    writer.Write(document.Text);
                    WriteList(writer, document.Aliases);
                    WriteList(writer, document.Links);
                    writer.Write(document.Summary ?? "");
                    if (writer.BaseStream.Position > MaxCacheBytes)
                        return;
                }
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string[] ReadList(BinaryReader reader, int maximum)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > maximum)
            throw new InvalidDataException("The document cache contains an invalid list.");
        var result = new string[count];
        for (int i = 0; i < count; i++)
            result[i] = reader.ReadString();
        return result;
    }

    private static void WriteList(BinaryWriter writer, string[] values)
    {
        writer.Write(values.Length);
        foreach (string value in values)
            writer.Write(value);
    }
}
