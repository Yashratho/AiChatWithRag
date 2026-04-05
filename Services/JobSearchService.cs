using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LearnEmbbedingAPI;
using Microsoft.EntityFrameworkCore;

public class JobSearchService
{
    private static readonly HashSet<string> StopWords =
    [
        "a", "about", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "into",
        "is", "it", "of", "on", "or", "our", "the", "to", "with", "using", "used", "use",
        "will", "work", "worked", "working", "experience", "education", "skills", "skill",
        "summary", "profile", "resume", "cv", "name", "email", "phone", "address", "project",
        "projects", "responsible", "responsibilities", "professional", "developer", "engineer"
    ];

    private static readonly string[] PreferredRolePatterns =
    [
        @"\b(?:senior|junior|lead|principal)?\s*(?:software|dotnet|\.net|backend|frontend|full stack|fullstack|web|api|data|cloud|devops|qa|test)\s+(?:developer|engineer|architect|analyst)\b",
        @"\b(?:project|product|program)\s+manager\b",
        @"\b(?:data|business)\s+analyst\b"
    ];

    private readonly EmbbedDbContext _db;
    private readonly RagService _ragService;
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly string _joobleBaseUrl;
    private readonly string? _joobleApiKey;

    public JobSearchService(
        EmbbedDbContext db,
        RagService ragService,
        HttpClient httpClient,
        IConfiguration configuration)
    {
        _db = db;
        _ragService = ragService;
        _httpClient = httpClient;
        _configuration = configuration;
        _joobleBaseUrl = (_configuration["Jooble:BaseUrl"] ?? "https://jooble.org/api").TrimEnd('/');
        _joobleApiKey = _configuration["Jooble:ApiKey"];
    }

    public async Task<JobSearchResponseDto> SearchJobsAsync(string location, int? documentId = null, string? keywords = null, int page = 1)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            throw new InvalidOperationException("Location is required.");
        }

        if (string.IsNullOrWhiteSpace(_joobleApiKey))
        {
            throw new InvalidOperationException("Jooble API key is missing. Set Jooble:ApiKey in configuration.");
        }

        var resumeDocument = await GetResumeDocumentAsync(documentId);
        var derivedKeywords = string.IsNullOrWhiteSpace(keywords)
            ? await BuildKeywordsFromResumeAsync(resumeDocument)
            : keywords.Trim();

        if (string.IsNullOrWhiteSpace(derivedKeywords))
        {
            throw new InvalidOperationException("Could not derive useful job-search keywords from the stored resume.");
        }

        var requestBody = new
        {
            keywords = derivedKeywords,
            location = location.Trim(),
            page = Math.Max(page, 1),
            ResultOnPage = 20
        };

        var response = await _httpClient.PostAsJsonAsync($"{_joobleBaseUrl}/{_joobleApiKey}", requestBody);
        var responseContent = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Jooble job search failed ({(int)response.StatusCode} {response.ReasonPhrase}): {responseContent}");
        }

        var parsed = await response.Content.ReadFromJsonAsync<JoobleSearchResponse>();
        if (parsed is null)
        {
            throw new InvalidOperationException("Jooble returned an empty response.");
        }

        return new JobSearchResponseDto
        {
            ResumeDocumentId = resumeDocument.Id,
            Location = location.Trim(),
            Keywords = derivedKeywords,
            TotalCount = parsed.TotalCount,
            Jobs = parsed.Jobs
                .Select(job => new JobResultDto
                {
                    Title = job.Title,
                    Company = job.Company,
                    Location = job.Location,
                    Link = job.Link,
                    Salary = job.Salary,
                    Type = job.Type,
                    Source = job.Source,
                    Updated = job.Updated
                })
                .ToList()
        };
    }

    private async Task<PdfDocuments> GetResumeDocumentAsync(int? documentId)
    {
        IQueryable<PdfDocuments> query = _db.PdfDocuments.AsNoTracking();

        if (documentId.HasValue)
        {
            var selected = await query.FirstOrDefaultAsync(document => document.Id == documentId.Value);
            return selected ?? throw new InvalidOperationException($"Resume document {documentId.Value} was not found.");
        }

        var latest = await query
            .OrderByDescending(document => document.UploadedAtUtc)
            .FirstOrDefaultAsync();

        return latest ?? throw new InvalidOperationException("No uploaded resume was found. Upload a PDF first.");
    }

    private async Task<string> BuildKeywordsFromResumeAsync(PdfDocuments resumeDocument)
    {
        using var stream = new MemoryStream(resumeDocument.RawPdf, writable: false);
        var chunks = _ragService.ExtractChunks(stream);

        if (chunks.Count == 0)
        {
            return string.Empty;
        }

        var relevantText = string.Join(
            "\n",
            chunks
                .OrderBy(chunk => chunk.PageNumber)
                .ThenBy(chunk => chunk.ChunkIndex)
                .Take(12)
                .Select(chunk => chunk.Text));

        var role = ExtractRolePhrase(relevantText);
        var topTokens = Regex.Matches(relevantText, @"[A-Za-z0-9\+#\.\-]{2,}")
            .Select(match => match.Value.Trim().ToLowerInvariant())
            .Where(token => token.Length > 1)
            .Where(token => !StopWords.Contains(token))
            .Where(token => token.Any(char.IsLetter))
            .GroupBy(token => token)
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Key.Length)
            .Select(group => group.Key)
            .Take(8)
            .ToList();

        var keywordParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(role))
        {
            keywordParts.Add(role);
        }

        keywordParts.AddRange(topTokens);

        return string.Join(" ", keywordParts
            .Select(NormalizeKeywordForQuery)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10));
    }

    private static string ExtractRolePhrase(string text)
    {
        foreach (var pattern in PreferredRolePatterns)
        {
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return Regex.Replace(match.Value, @"\s+", " ").Trim();
            }
        }

        return string.Empty;
    }

    private static string NormalizeKeywordForQuery(string value)
    {
        return value switch
        {
            "dotnet" => ".NET",
            "asp.net" => "ASP.NET",
            "c#" => "C#",
            _ => value
        };
    }

    private class JoobleSearchResponse
    {
        [JsonPropertyName("totalCount")]
        public int TotalCount { get; set; }

        [JsonPropertyName("jobs")]
        public List<JoobleJobDto> Jobs { get; set; } = new();
    }

    private class JoobleJobDto
    {
        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("company")]
        public string Company { get; set; } = string.Empty;

        [JsonPropertyName("location")]
        public string Location { get; set; } = string.Empty;

        [JsonPropertyName("link")]
        public string Link { get; set; } = string.Empty;

        [JsonPropertyName("salary")]
        public string Salary { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("source")]
        public string Source { get; set; } = string.Empty;

        [JsonPropertyName("updated")]
        public string Updated { get; set; } = string.Empty;
    }
}

public class JobSearchResponseDto
{
    public int ResumeDocumentId { get; set; }
    public string Location { get; set; } = string.Empty;
    public string Keywords { get; set; } = string.Empty;
    public int TotalCount { get; set; }
    public List<JobResultDto> Jobs { get; set; } = new();
}

public class JobResultDto
{
    public string Title { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string Link { get; set; } = string.Empty;
    public string Salary { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Updated { get; set; } = string.Empty;
}
