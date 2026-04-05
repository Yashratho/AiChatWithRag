using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using LearnEmbbedingAPI;
using UglyToad.PdfPig;

public class RagService
{
    private readonly EmbbedDbContext _db;
    private readonly HttpClient _http;
    private readonly IConfiguration _configuration;
    private readonly string _ollamaBaseUrl;
    private readonly string _embeddingModel;
    private readonly string _qdrantBaseUrl;
    private readonly string _qdrantCollectionName;
    private readonly string? _qdrantApiKey;

    public RagService(EmbbedDbContext dbContext, IConfiguration configuration, HttpClient httpClient)
    {
        _db = dbContext;
        _configuration = configuration;
        _http = httpClient;
        _ollamaBaseUrl = (_configuration["Ollama:BaseUrl"] ?? "http://localhost:11434").TrimEnd('/');
        _embeddingModel = _configuration["Ollama:EmbeddingModel"] ?? "nomic-embed-text";
        _qdrantBaseUrl = (_configuration["Qdrant:BaseUrl"] ?? "http://localhost:6333").TrimEnd('/');
        _qdrantCollectionName = _configuration["Qdrant:CollectionName"] ?? "pdf_chunks";
        _qdrantApiKey = _configuration["Qdrant:ApiKey"];
    }

    public List<PdfChunkPayload> ExtractChunks(string filePath)
    {
        using var document = PdfDocument.Open(filePath);
        return ExtractChunks(document);
    }

    public List<PdfChunkPayload> ExtractChunks(Stream pdfStream)
    {
        using var document = PdfDocument.Open(pdfStream);
        return ExtractChunks(document);
    }

    public List<PdfChunkPayload> ChunkPageText(string pageText, int pageNumber, int maxChunkLength = 900, int overlapLines = 2)
    {
        var lines = pageText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        var chunks = new List<PdfChunkPayload>();
        if (lines.Count == 0)
        {
            return chunks;
        }

        var start = 0;
        var chunkIndex = 0;

        while (start < lines.Count)
        {
            var builder = new StringBuilder();
            var end = start;

            while (end < lines.Count)
            {
                var candidateLine = lines[end];
                if (builder.Length > 0 && builder.Length + candidateLine.Length + Environment.NewLine.Length > maxChunkLength)
                {
                    break;
                }

                builder.AppendLine(candidateLine);
                end++;
            }

            if (builder.Length == 0)
            {
                builder.AppendLine(lines[start]);
                end = start + 1;
            }

            chunks.Add(new PdfChunkPayload
            {
                PageNumber = pageNumber,
                ChunkIndex = chunkIndex++,
                Text = builder.ToString().Trim(),
                ChunkType = InferChunkType(builder.ToString())
            });

            start = end <= start + overlapLines ? end : end - overlapLines;
        }

        return chunks;
    }

    public async Task<float[]> GetEmbedding(string text)
    {
        var embedRequest = new
        {
            model = _embeddingModel,
            input = text
        };

        var response = await _http.PostAsJsonAsync(
            $"{_ollamaBaseUrl}/api/embed",
            embedRequest);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            response.Dispose();

            var legacyRequest = new
            {
                model = _embeddingModel,
                prompt = text
            };

            response = await _http.PostAsJsonAsync(
                $"{_ollamaBaseUrl}/api/embeddings",
                legacyRequest);
        }

        await EnsureSuccessWithDetailsAsync(response, "Ollama embedding request");

        var result = await response.Content.ReadFromJsonAsync<OllamaEmbeddingResponse>();
        var embedding = result?.embedding
            ?? result?.embeddings?.FirstOrDefault();

        if (embedding is null || embedding.Length == 0)
        {
            throw new InvalidOperationException("Embedding response was empty.");
        }

        return embedding;
    }

    public async Task<int> ProcessDocument(string filePath, string fileName, string contentType)
    {
        var pdfBytes = await File.ReadAllBytesAsync(filePath);
        var chunks = ExtractChunks(filePath);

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

        var points = new List<object>();
        var collectionChecked = false;

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var embedding = await GetEmbedding(chunk.Text);
            if (!collectionChecked)
            {
                await EnsureCollectionExistsAsync(embedding.Length);
                collectionChecked = true;
            }

            points.Add(new
            {
                id = Guid.NewGuid().ToString(),
                vector = embedding,
                payload = new
                {
                    documentId = document.Id,
                    fileName,
                    chunkIndex = chunk.ChunkIndex,
                    pageNumber = chunk.PageNumber,
                    text = chunk.Text,
                    chunkType = chunk.ChunkType,
                    contentType,
                    uploadedAtUtc = document.UploadedAtUtc
                }
            });
        }

        await UpsertPointsAsync(points);
        return document.Id;
    }

    public async Task<List<SearchResultDto>> Search(string query)
    {
        var queryEmbedding = await GetEmbedding(query);
        await EnsureCollectionExistsAsync(queryEmbedding.Length);

        var requestBody = new Dictionary<string, object?>
        {
            ["query"] = queryEmbedding,
            ["limit"] = 20,
            ["with_payload"] = true
        };

        var response = await CreateQdrantRequestAsync(
            HttpMethod.Post,
            $"/collections/{_qdrantCollectionName}/points/query",
            requestBody);

        var searchResult = await response.Content.ReadFromJsonAsync<QdrantQueryResponse>();
        var points = searchResult?.result?.points ?? [];

        if (points.Count == 0)
        {
            throw new InvalidOperationException("No PDF data has been uploaded to Qdrant yet.");
        }

        var rankedResults = points
            .Select(point => new SearchResultDto
            {
                DocumentId = GetPayloadInt(point.payload, "documentId"),
                FileName = GetPayloadString(point.payload, "fileName"),
                Text = GetPayloadString(point.payload, "text"),
                ChunkIndex = GetPayloadInt(point.payload, "chunkIndex"),
                PageNumber = GetPayloadInt(point.payload, "pageNumber"),
                ChunkType = GetPayloadString(point.payload, "chunkType"),
                Score = point.score
            })
            .Select(result =>
            {
                result.Score = CalculateHybridScore(query, result.Text, result.Score);
                return result;
            })
            .OrderByDescending(result => result.Score)
            .Take(8)
            .ToList();

        return rankedResults;
    }

    public async Task<AskResponseDto> Ask(string question)
    {
        var contextChunks = await Search(question);
        var context = string.Join(
            "\n\n",
            contextChunks.Select(x => $"[File: {x.FileName}, Page: {x.PageNumber}, Chunk: {x.ChunkIndex}]\n{x.Text}"));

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
                    role = "system",
                    content = "You answer only from the provided document context. If the exact answer is not present, say 'I could not find that in the uploaded document.' Always prefer exact values, names, and amounts from the text and mention the source page when possible."
                },
                new
                {
                    role = "user",
                    content = $"Document context:\n\n{context}\n\nQuestion: {question}"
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
                PageNumber = x.PageNumber,
                Score = x.Score
            }).ToList()
        };
    }

    private async Task EnsureCollectionExistsAsync(int vectorSize)
    {
        using var getRequest = BuildQdrantRequest(HttpMethod.Get, $"/collections/{_qdrantCollectionName}");
        var getResponse = await _http.SendAsync(getRequest);

        if (getResponse.IsSuccessStatusCode)
        {
            return;
        }

        if (getResponse.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            var error = await getResponse.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Failed to check Qdrant collection: {error}");
        }

        var createResponse = await CreateQdrantRequestAsync(
            HttpMethod.Put,
            $"/collections/{_qdrantCollectionName}",
            new
            {
                vectors = new
                {
                    size = vectorSize,
                    distance = "Cosine"
                }
            });

        createResponse.EnsureSuccessStatusCode();
    }

    private async Task UpsertPointsAsync(List<object> points)
    {
        if (points.Count == 0)
        {
            return;
        }

        var response = await CreateQdrantRequestAsync(
            HttpMethod.Put,
            $"/collections/{_qdrantCollectionName}/points?wait=true",
            new
            {
                points
            });

        response.EnsureSuccessStatusCode();
    }

    private async Task<HttpResponseMessage> CreateQdrantRequestAsync(HttpMethod method, string path, object body)
    {
        using var request = BuildQdrantRequest(method, path);
        request.Content = JsonContent.Create(body);

        var response = await _http.SendAsync(request);
        await EnsureSuccessWithDetailsAsync(response, "Qdrant request");
        return response;
    }

    private HttpRequestMessage BuildQdrantRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"{_qdrantBaseUrl}{path}");

        if (!string.IsNullOrWhiteSpace(_qdrantApiKey))
        {
            request.Headers.Add("api-key", _qdrantApiKey);
        }

        return request;
    }

    private static int GetPayloadInt(Dictionary<string, JsonElement>? payload, string key)
    {
        if (payload is null || !payload.TryGetValue(key, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return int.TryParse(value.ToString(), out var parsed) ? parsed : 0;
    }

    private static string GetPayloadString(Dictionary<string, JsonElement>? payload, string key)
    {
        if (payload is null || !payload.TryGetValue(key, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : value.ToString();
    }

    private static string NormalizeWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalizedNewLines = value.Replace("\r\n", "\n");
        var lines = normalizedNewLines
            .Split('\n')
            .Select(line => Regex.Replace(line, @"\s+", " ").Trim())
            .Where(line => !string.IsNullOrWhiteSpace(line));

        return string.Join('\n', lines);
    }

    private static string InferChunkType(string value)
    {
        if (Regex.IsMatch(value, @"\b(total|amount|price|budget|salary|cost|revenue)\b", RegexOptions.IgnoreCase))
        {
            return "value";
        }

        if (Regex.IsMatch(value, @"\b(experience|education|skills|summary|profile)\b", RegexOptions.IgnoreCase))
        {
            return "resume-section";
        }

        return "paragraph";
    }

    private static double CalculateHybridScore(string query, string text, double vectorScore)
    {
        var queryTokens = Tokenize(query);
        if (queryTokens.Count == 0)
        {
            return vectorScore;
        }

        var textTokens = Tokenize(text);
        var overlapCount = queryTokens.Count(token => textTokens.Contains(token));
        var keywordBoost = (double)overlapCount / queryTokens.Count;
        var exactPhraseBoost = text.Contains(query, StringComparison.OrdinalIgnoreCase) ? 0.35 : 0;
        var valueBoost = Regex.IsMatch(query, @"\b(price|amount|salary|cost|budget|revenue)\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(text, @"[$€£₹]|\b\d+(?:,\d{3})*(?:\.\d{1,2})?\b")
            ? 0.2
            : 0;

        return vectorScore + keywordBoost + exactPhraseBoost + valueBoost;
    }

    private static HashSet<string> Tokenize(string value)
    {
        return Regex.Matches(value.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(match => match.Value)
            .Where(token => token.Length > 1)
            .ToHashSet();
    }

    private List<PdfChunkPayload> ExtractChunks(PdfDocument document)
    {
        var chunks = new List<PdfChunkPayload>();

        foreach (var page in document.GetPages())
        {
            var pageText = NormalizeWhitespace(page.Text);
            if (string.IsNullOrWhiteSpace(pageText))
            {
                continue;
            }

            var pageChunks = ChunkPageText(pageText, page.Number);
            chunks.AddRange(pageChunks);
        }

        return chunks;
    }

    private static async Task EnsureSuccessWithDetailsAsync(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var responseBody = await response.Content.ReadAsStringAsync();
        var errorDetails = ExtractErrorDetails(responseBody);
        var reasonPhrase = string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? "HTTP error"
            : response.ReasonPhrase;

        throw new InvalidOperationException(
            $"{operation} failed ({(int)response.StatusCode} {reasonPhrase}): {errorDetails}");
    }

    private static string ExtractErrorDetails(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return "No error details were returned by the upstream service.";
        }

        try
        {
            using var jsonDocument = JsonDocument.Parse(responseBody);
            var root = jsonDocument.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var propertyName in new[] { "error", "message", "detail" })
                {
                    if (root.TryGetProperty(propertyName, out var propertyValue))
                    {
                        var value = propertyValue.ValueKind == JsonValueKind.String
                            ? propertyValue.GetString()
                            : propertyValue.ToString();

                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            return value!;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return responseBody.Trim();
    }

    public class OllamaEmbeddingResponse
    {
        public float[]? embedding { get; set; }
        public float[][]? embeddings { get; set; }
    }

    public class OpenRouterResponse
    {
        public List<Choice> choices { get; set; } = new();
    }

    public class QdrantQueryResponse
    {
        public QdrantQueryResult? result { get; set; }
    }

    public class QdrantQueryResult
    {
        public List<QdrantPoint> points { get; set; } = new();
    }

    public class QdrantPoint
    {
        public double score { get; set; }
        public Dictionary<string, JsonElement>? payload { get; set; }
    }

    public class PdfChunkPayload
    {
        public int PageNumber { get; set; }
        public int ChunkIndex { get; set; }
        public string Text { get; set; } = string.Empty;
        public string ChunkType { get; set; } = string.Empty;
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
    public int ChunkIndex { get; set; }
    public int PageNumber { get; set; }
    public string ChunkType { get; set; } = string.Empty;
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
    public int PageNumber { get; set; }
    public double Score { get; set; }
}
