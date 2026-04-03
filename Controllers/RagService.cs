using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LearnEmbbedingAPI;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;

public class RagService
{
    private readonly EmbbedDbContext _db;
    private readonly HttpClient _http;
    private readonly IConfiguration _configuration;

    public RagService(EmbbedDbContext dbContext, IConfiguration configuration)
    {
        _db = dbContext;
        _configuration = configuration;
        _http = new HttpClient();
    }

    public string ExtractText(string filePath)
    {
        var text = new StringBuilder();

        using var document = PdfDocument.Open(filePath);
        foreach (var page in document.GetPages())
        {
            text.AppendLine(page.Text);
        }

        return text.ToString();
    }

    public List<string> ChunkText(string text, int chunkSize = 300)
    {
        var chunks = new List<string>();

        for (var i = 0; i < text.Length; i += chunkSize)
        {
            var chunk = text.Substring(i, Math.Min(chunkSize, text.Length - i)).Trim();
            if (!string.IsNullOrWhiteSpace(chunk))
            {
                chunks.Add(chunk);
            }
        }

        return chunks;
    }

    public async Task<float[]> GetEmbedding(string text)
    {
        var request = new
        {
            model = "nomic-embed-text",
            prompt = text
        };

        var response = await _http.PostAsJsonAsync(
            "http://localhost:11434/api/embeddings",
            request);

        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<OllamaEmbeddingResponse>();
        if (result?.embedding is null || result.embedding.Length == 0)
        {
            throw new InvalidOperationException("Embedding response was empty.");
        }

        return result.embedding;
    }

    public async Task<int> ProcessDocument(string filePath, string fileName, string contentType)
    {
        var pdfBytes = await File.ReadAllBytesAsync(filePath);
        var text = ExtractText(filePath);
        var chunks = ChunkText(text);

        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("No readable text was found in the uploaded PDF.");
        }

        var document = new PdfDocuments
        {
            FileName = fileName,
            ContentType = contentType,
            UploadedAtUtc = DateTime.UtcNow,
            RawPdf = pdfBytes
        };

        _db.PdfDocuments.Add(document);
        await _db.SaveChangesAsync();

        for (var i = 0; i < chunks.Count; i++)
        {
            var embedding = await GetEmbedding(chunks[i]);

            _db.PdfChunks.Add(new PdfChunk
            {
                PdfDocumentId = document.Id,
                ChunkIndex = i,
                Text = chunks[i],
                EmbeddingJson = JsonSerializer.Serialize(embedding)
            });
        }

        await _db.SaveChangesAsync();
        return document.Id;
    }

    private double CosineSimilarity(float[] v1, float[] v2)
    {
        double dot = 0;
        double mag1 = 0;
        double mag2 = 0;

        for (var i = 0; i < v1.Length; i++)
        {
            dot += v1[i] * v2[i];
            mag1 += v1[i] * v1[i];
            mag2 += v2[i] * v2[i];
        }

        return dot / (Math.Sqrt(mag1) * Math.Sqrt(mag2));
    }

    public async Task<List<SearchResultDto>> Search(string query)
    {
        var queryEmbedding = await GetEmbedding(query);

        var chunks = await _db.PdfChunks
            .Include(x => x.PdfDocument)
            .AsNoTracking()
            .ToListAsync();

        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("No PDF data has been uploaded yet.");
        }

        return chunks
            .Select(c => new SearchResultDto
            {
                DocumentId = c.PdfDocumentId,
                FileName = c.PdfDocument.FileName,
                Text = c.Text,
                Score = CosineSimilarity(
                    queryEmbedding,
                    JsonSerializer.Deserialize<float[]>(c.EmbeddingJson) ?? Array.Empty<float>())
            })
            .Where(x => !double.IsNaN(x.Score) && !double.IsInfinity(x.Score))
            .OrderByDescending(x => x.Score)
            .Take(3)
            .ToList();
    }

    public async Task<AskResponseDto> Ask(string question)
    {
        var contextChunks = await Search(question);
        var context = string.Join("\n", contextChunks.Select(x => x.Text));

        var apiUrl = "https://openrouter.ai/api/v1/chat/completions";
        var apiKey = _configuration["OpenRouter:ApiKey"];

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("OpenRouter API key is missing. Set OpenRouter:ApiKey in configuration.");
        }

        var request = new
        {
            model = "openrouter/free",
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = $"Answer based only on context:\n\n{context}\n\nQuestion: {question}"
                }
            }
        };

        using var httpClient = new HttpClient();

        httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);

        httpClient.DefaultRequestHeaders.Add("HTTP-Referer", "http://localhost");
        httpClient.DefaultRequestHeaders.Add("X-Title", "MyRagApp");

        var content = new StringContent(
            JsonSerializer.Serialize(request),
            Encoding.UTF8,
            "application/json");

        var response = await httpClient.PostAsync(apiUrl, content);
        var responseString = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenRouter request failed: {responseString}");
        }

        var result = JsonSerializer.Deserialize<OpenRouterResponse>(responseString);

        return new AskResponseDto
        {
            Answer = result?.choices?[0]?.message?.content ?? "No response",
            Sources = contextChunks.Select(x => new SourceDto
            {
                DocumentId = x.DocumentId,
                FileName = x.FileName,
                Score = x.Score
            }).ToList()
        };
    }

    public class OllamaEmbeddingResponse
    {
        public float[] embedding { get; set; } = Array.Empty<float>();
    }

    public class OpenRouterResponse
    {
        public List<Choice> choices { get; set; } = new();
    }

    public class Choice
    {
        public Message message { get; set; } = new();
    }

    public class Message
    {
        public string content { get; set; } = string.Empty;
    }
}

public class SearchResultDto
{
    public int DocumentId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public double Score { get; set; }
}

public class AskResponseDto
{
    public string Answer { get; set; } = string.Empty;
    public List<SourceDto> Sources { get; set; } = new();
}

public class SourceDto
{
    public int DocumentId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public double Score { get; set; }
}
