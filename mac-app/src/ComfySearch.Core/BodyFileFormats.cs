namespace ComfySearch.Core;

[Flags]
public enum BodyFileFormats
{
    None = 0,
    Markdown = 1 << 0,
    Text = 1 << 1,
    Word = 1 << 2,
    Pdf = 1 << 3,
    DelimitedText = 1 << 4,
    OtherNotes = 1 << 5,
    Logs = 1 << 6,
    StructuredData = 1 << 7,
    Standard = Markdown | Text | Word | Pdf | DelimitedText,
    All = Standard | OtherNotes | Logs | StructuredData
}

public static class BodyFormatSelection
{
    public static BodyFileFormats ForExtension(string extension) => extension switch
    {
        ".md" or ".markdown" => BodyFileFormats.Markdown,
        ".txt" => BodyFileFormats.Text,
        ".docx" => BodyFileFormats.Word,
        ".pdf" => BodyFileFormats.Pdf,
        ".csv" or ".tsv" => BodyFileFormats.DelimitedText,
        ".org" or ".rst" => BodyFileFormats.OtherNotes,
        ".log" => BodyFileFormats.Logs,
        ".json" or ".yaml" or ".yml" => BodyFileFormats.StructuredData,
        _ => BodyFileFormats.None
    };

    public static bool Includes(this BodyFileFormats formats, string extension) =>
        (formats & ForExtension(extension)) != 0;
}
