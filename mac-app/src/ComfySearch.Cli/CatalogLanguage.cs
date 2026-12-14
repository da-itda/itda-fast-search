using ComfySearch.Core;

internal static class CatalogLanguage
{
    private static readonly bool English = Environment.GetEnvironmentVariable("FAST_SEARCH_ITDA_LANGUAGE") == "en-US";
    private static readonly KeyValuePair<string, string>[] Messages = new Dictionary<string, string>
    {
        ["다운로드 대기"] = "Online only",
        ["내용 미검색"] = "Name only",
        ["내용 색인 대기"] = "Content pending",
        ["내용 확인 필요"] = "Content unavailable",
        ["내용 읽기 한도"] = "Content limit reached",
        ["빈 문서"] = "Empty document",
        ["제목·앞부분 검색"] = "Title and preview",
        ["촬영일 읽기"] = "Date taken indexed",
        ["폴더를 하나 이상 선택하세요."] = "Choose at least one search folder.",
        ["색인 범위를 읽을 수 없습니다."] = "The search settings could not be read.",
        ["색인 저장 공간이 부족합니다. 공간을 확보한 뒤 다시 시도하세요."] =
            "There is not enough space for the index. Free up disk space and try again.",
        ["로컬로 다운로드되지 않은 파일입니다."] = "This file has not been downloaded.",
        ["색인할 본문이 비어 있습니다."] = "The file has no content to index.",
        ["설치·개발용 폴더 자동 제외"] = "Development or installation folder excluded automatically.",
        ["로컬에 없는 폴더입니다. 내용 목록을 열지 않았습니다."] = "This folder is online only.",
        ["폴더 링크입니다. 실제 폴더를 색인 범위에 추가하세요."] = "Add the linked folder to your search folders.",
        ["파일 링크입니다. 원본 파일이 있는 폴더를 색인 범위에 추가하세요."] = "Add the original file's folder to your search folders.",
        ["추출 가능한 텍스트가 없습니다. 스캔된 문서는 OCR이 필요합니다."] = "No text was found. Scanned documents require OCR.",
        ["읽는 동안 파일이 바뀌었습니다. 다음 색인에서 다시 확인합니다."] = "The file changed while it was being read. It will be retried.",
        ["로컬 Ollama에서 모델을 찾을 수 없습니다."] = "The model was not found in your local Ollama installation.",
        ["Ollama에 연결할 수 없습니다. Ollama를 실행하면 AI 색인을 이어서 만듭니다."] =
            "Ollama is not running. The AI index continues when Ollama is running.",
        ["Ollama 연결 시간이 초과되었습니다."] = "The connection to Ollama timed out.",
        ["앱 안 AI 모델을 아직 받지 않았습니다. 설정에서 받을 수 있습니다."] =
            "The built-in AI model has not been downloaded. You can download it in Settings.",
        ["이 컴퓨터에서는 앱 안 AI 모델을 쓸 수 없습니다."] = "The built-in AI model is not available on this computer.",
        ["앱 안 AI 모델을 실행할 수 없습니다. 모델을 다시 받아 보세요."] = "The built-in AI model could not run. Try downloading it again.",
        ["앱 안 AI 모델을 불러올 수 없습니다. 모델을 다시 받아 보세요."] =
            "The built-in AI model could not be loaded. Try downloading it again.",
        ["받은 모델 파일이 원본과 다릅니다. 다시 받아 주세요."] = "A downloaded model file does not match the original. Download it again.",
        ["모델을 안전한 연결로 받을 수 없습니다."] = "The model could not be downloaded over a secure connection.",
        ["모델을 받는 연결이 멈췄습니다. 다시 받으면 이어서 받습니다."] =
            "The model download stalled. Downloading again continues where it stopped.",
        ["임베딩 모델의 벡터 길이가 일치하지 않습니다."] = "The embedding model returned inconsistent vector lengths.",
        ["임베딩 모델이 유효한 벡터를 반환하지 않았습니다."] = "The embedding model did not return a valid vector.",
        ["접근 권한이 없습니다."] = "Access denied.",
        ["파일 또는 폴더를 찾을 수 없습니다."] = "The file or folder could not be found.",
        ["텍스트 형식으로 읽을 수 없습니다."] = "The file could not be read as text.",
        ["Word 읽기 예산에 도달했습니다."] = "The Word preview limit was reached.",
        ["PDF 읽기 예산에 도달했습니다."] = "The PDF preview limit was reached.",
        ["PDF를 읽을 수 없습니다. 암호 설정이나 파일 손상을 확인하세요."] =
            "The PDF could not be read. It may be damaged or password-protected.",
        ["절대 경로를 지정하세요."] = "Provide an absolute path.",
    }.ToArray();

    public static string? Translate(string? text)
    {
        if (!English || text is null) return text;
        // Some messages include the path or model name as a suffix.
        foreach (var (source, target) in Messages)
            if (text == source || text.StartsWith(source + " (", StringComparison.Ordinal))
                return target + text[source.Length..];
        return text;
    }

    public static CatalogEstimate Translate(CatalogEstimate value) => !English ? value : value with
    {
        Excluded = value.Excluded.Select(Translate).ToArray(),
        Issues = value.Issues.Select(Translate).ToArray()
    };

    public static CatalogStatus Translate(CatalogStatus value) => !English ? value : value with
    {
        Error = Translate(value.Error),
        Issues = value.Issues?.Select(Translate).ToArray(),
        EmbedProblem = Translate(value.EmbedProblem)
    };

    public static SearchResponse Translate(SearchResponse value) => !English ? value : value with
    {
        Hits = value.Hits?.Select(hit => hit with { ContentStatus = Translate(hit.ContentStatus) }).ToArray()
    };

    private static CatalogIssue Translate(CatalogIssue issue) => issue with { Reason = Translate(issue.Reason)! };
}
