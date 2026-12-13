using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AshServer.Data;
using AshServer.Models;

namespace AshServer.AI;

public class DocumentChunk
{
    public int Id { get; set; }
    public string DocumentId { get; set; } = string.Empty;
    public string Filename { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public float[]? Embedding { get; set; }
    public double Similarity { get; set; }
    public int OwnerUserId { get; set; }
}

public sealed record IndexedDocumentSummary(
    string DocumentId,
    string Filename,
    int ChunkCount,
    int EmbeddedChunkCount,
    int TotalChars,
    int OwnerUserId = 0
);

/// <summary>
/// Hybrid Vector + Lexical RAG engine for haven-server-cs.
/// Supports embeddings across Haven C++ (/v1/embeddings & /embedding), OpenAI-compatible,
/// Ollama (/api/embeddings), and Gemini, and ALWAYS indexes chunks with a built-in BM25-style
/// lexical fallback so document retrieval works reliably even when an inference model does not
/// expose an embeddings endpoint.
/// </summary>
public partial class RagService
{
    private readonly Database _db;
    private readonly BackendManager _backends;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "have", "are", "was", "were",
        "not", "but", "you", "your", "can", "will", "what", "when", "where", "which", "who",
        "how", "why", "about", "into", "over", "after", "under", "then", "than", "also", "just"
    };

    [GeneratedRegex(@"[a-zA-Z0-9_\-\.]{2,}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    public RagService(Database db, BackendManager backends)
    {
        _db = db;
        _backends = backends;
    }

    public async Task<(string DocumentId, int ChunkCount, int EmbeddedCount)> IndexDocumentAsync(
        string filename, string content, CancellationToken ct = default, int ownerUserId = 0)
    {
        var documentId = Guid.NewGuid().ToString("N")[..12];
        var chunks = ChunkText(content, chunkSize: 800, overlap: 120);
        if (chunks.Count == 0) return (documentId, 0, 0);

        int embeddedCount = 0;
        bool embeddingsAvailable = true;
        var prepared = new List<(string Content, float[]? Embedding)>(chunks.Count);

        foreach (var chunkText in chunks)
        {
            ct.ThrowIfCancellationRequested();
            float[]? embedding = null;
            if (embeddingsAvailable)
            {
                try
                {
                    embedding = await GenerateEmbeddingAsync(chunkText, ct);
                    if (embedding != null && embedding.Length > 0)
                    {
                        embeddedCount++;
                    }
                    else
                    {
                        // Stop hammering an endpoint that doesn't support embeddings; still save lexical chunks!
                        embeddingsAvailable = false;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    embeddingsAvailable = false;
                }
            }

            prepared.Add((chunkText, embedding));
        }

        await SaveChunksBatchAsync(documentId, filename, prepared, ownerUserId);

        Console.WriteLine($"[rag] Indexed '{filename}' ({chunks.Count} chunks, {embeddedCount} vector-embedded, owner={ownerUserId}, hybrid lexical ready).");
        return (documentId, chunks.Count, embeddedCount);
    }

    public async Task<List<DocumentChunk>> SearchAsync(
        string query, string? filename = null, int limit = 4, CancellationToken ct = default,
        int? ownerUserId = null, bool isAdmin = true)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        var candidates = await GetChunksAsync(filename, ownerUserId, isAdmin);
        if (candidates.Count == 0) return [];

        var hasAnyVectors = candidates.Any(c => c.Embedding is { Length: > 0 });
        float[]? queryEmbedding = hasAnyVectors ? await GenerateEmbeddingAsync(query, ct) : null;

        var queryTerms = Tokenize(query);
        var queryLower = query.Trim().ToLowerInvariant();

        // Compute IDF weights across candidate chunks for BM25-style lexical scoring
        var docFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var chunkTermMaps = new List<Dictionary<string, int>>(candidates.Count);
        foreach (var chunk in candidates)
        {
            var tf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var tok in Tokenize(chunk.Content))
            {
                tf[tok] = tf.GetValueOrDefault(tok) + 1;
            }
            chunkTermMaps.Add(tf);
            foreach (var uniqueTok in tf.Keys)
                docFreq[uniqueTok] = docFreq.GetValueOrDefault(uniqueTok) + 1;
        }

        var avgLen = Math.Max(1.0, candidates.Average(c => c.Content.Length));
        var nDocs = candidates.Count;

        for (int i = 0; i < candidates.Count; i++)
        {
            var chunk = candidates[i];
            double vecScore = 0;
            bool usedVec = false;
            if (queryEmbedding != null && chunk.Embedding != null && chunk.Embedding.Length == queryEmbedding.Length)
            {
                vecScore = Math.Max(0, CosineSimilarity(queryEmbedding, chunk.Embedding));
                usedVec = true;
            }

            double lexScore = ComputeLexicalScore(queryLower, queryTerms, chunk.Content, chunkTermMaps[i], docFreq, nDocs, avgLen);

            chunk.Similarity = usedVec
                ? (vecScore * 0.72) + (lexScore * 0.28)
                : lexScore;
        }

        double minThreshold = queryEmbedding != null ? 0.18 : 0.05;

        return candidates
            .Where(c => c.Similarity >= minThreshold)
            .OrderByDescending(c => c.Similarity)
            .Take(Math.Clamp(limit, 1, 20))
            .ToList();
    }

    public async Task<List<IndexedDocumentSummary>> ListDocumentsAsync(int? ownerUserId = null, bool isAdmin = true)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();
            var where = "";
            if (!isAdmin)
            {
                if (ownerUserId.HasValue && ownerUserId.Value > 0)
                {
                    where = "WHERE owner_user_id = $uid OR owner_user_id = 0";
                    cmd.Parameters.AddWithValue("$uid", ownerUserId.Value);
                }
                else
                {
                    where = "WHERE owner_user_id = 0";
                }
            }
            cmd.CommandText = $"""
                SELECT document_id,
                       filename,
                       COUNT(*) AS chunk_count,
                       SUM(CASE WHEN embedding IS NOT NULL AND length(embedding) > 0 THEN 1 ELSE 0 END) AS embedded_count,
                       SUM(length(content)) AS total_chars,
                       MAX(owner_user_id) AS owner_user_id
                FROM document_chunks
                {where}
                GROUP BY document_id, filename
                ORDER BY MIN(id) DESC
                """;
            using var r = cmd.ExecuteReader();
            var list = new List<IndexedDocumentSummary>();
            while (r.Read())
            {
                list.Add(new IndexedDocumentSummary(
                    DocumentId: r.GetString(0),
                    Filename: r.GetString(1),
                    ChunkCount: r.GetInt32(2),
                    EmbeddedChunkCount: r.IsDBNull(3) ? 0 : r.GetInt32(3),
                    TotalChars: r.IsDBNull(4) ? 0 : r.GetInt32(4),
                    OwnerUserId: r.IsDBNull(5) ? 0 : r.GetInt32(5)
                ));
            }
            return list;
        });
    }

    public async Task<int> DeleteDocumentAsync(string documentIdOrFilename, int? ownerUserId = null, bool isAdmin = true)
    {
        return await Task.Run(() =>
        {
            if (!isAdmin && (!ownerUserId.HasValue || ownerUserId.Value <= 0))
                return 0;

            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();
            if (isAdmin)
            {
                cmd.CommandText = "DELETE FROM document_chunks WHERE document_id = $k OR filename = $k";
            }
            else
            {
                cmd.CommandText = "DELETE FROM document_chunks WHERE (document_id = $k OR filename = $k) AND owner_user_id = $uid";
                cmd.Parameters.AddWithValue("$uid", ownerUserId!.Value);
            }
            cmd.Parameters.AddWithValue("$k", documentIdOrFilename);
            return cmd.ExecuteNonQuery();
        });
    }

    // ── Multi-Backend Embedding Generation ───────────────────────────────────

    public async Task<float[]?> GenerateEmbeddingAsync(string text, CancellationToken ct = default)
    {
        try
        {
            var enabledBackends = await _db.GetEnabledBackends();
            if (enabledBackends.Count == 0) return null;

            foreach (var active in enabledBackends)
            {
                var baseUrl = active.BaseUrl.TrimEnd('/');
                var type = (active.Type ?? "").Trim().ToLowerInvariant();
                try
                {
                    if (type is "openai" or "openai_compat" or "haven_cpp" or "haven")
                    {
                        var vec = await TryOpenAiEmbeddingsAsync(baseUrl, active.ApiKey, text, ct);
                        if (vec != null) return vec;

                        // llama.cpp / haven-cpp native fallback: POST /embedding
                        vec = await TryLlamaNativeEmbeddingAsync(baseUrl, active.ApiKey, text, ct);
                        if (vec != null) return vec;
                    }
                    else if (type == "ollama")
                    {
                        var vec = await TryOllamaEmbeddingsAsync(baseUrl, text, ct);
                        if (vec != null) return vec;
                    }
                    else if (type == "gemini" && !string.IsNullOrWhiteSpace(active.ApiKey))
                    {
                        var vec = await TryGeminiEmbeddingAsync(baseUrl, active.ApiKey, text, ct);
                        if (vec != null) return vec;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* try next backend */ }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[rag] Embedding generation failed: {ex.Message}");
        }

        return null;
    }

    private static async Task<float[]?> TryOpenAiEmbeddingsAsync(string baseUrl, string? apiKey, string text, CancellationToken ct)
    {
        var embedUrl = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/embeddings"
            : $"{baseUrl}/v1/embeddings";
        using var req = new HttpRequestMessage(HttpMethod.Post, embedUrl);
        req.Content = JsonContent.Create(new { input = text, model = "default" });
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
        {
            var first = data[0];
            if (first.TryGetProperty("embedding", out var emb) && emb.ValueKind == JsonValueKind.Array)
                return emb.EnumerateArray().Select(e => e.GetSingle()).ToArray();
        }
        return null;
    }

    private static async Task<float[]?> TryLlamaNativeEmbeddingAsync(string baseUrl, string? apiKey, string text, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/embedding");
        req.Content = JsonContent.Create(new { content = text });
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("embedding", out var emb) && emb.ValueKind == JsonValueKind.Array)
        {
            // llama-server returns either [float...] or [[float...]]
            if (emb.GetArrayLength() > 0 && emb[0].ValueKind == JsonValueKind.Array)
                return emb[0].EnumerateArray().Select(e => e.GetSingle()).ToArray();
            return emb.EnumerateArray().Select(e => e.GetSingle()).ToArray();
        }
        return null;
    }

    private static async Task<float[]?> TryOllamaEmbeddingsAsync(string baseUrl, string text, CancellationToken ct)
    {
        // Try Ollama /api/embed (new) or /api/embeddings (legacy)
        var modelName = "nomic-embed-text";
        try
        {
            using var tagsResp = await Http.GetAsync($"{baseUrl}/api/tags", ct);
            if (tagsResp.IsSuccessStatusCode)
            {
                using var tagsDoc = await JsonDocument.ParseAsync(await tagsResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                if (tagsDoc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                {
                    var names = models.EnumerateArray()
                        .Select(m => m.TryGetProperty("name", out var n) ? n.GetString() : null)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Cast<string>()
                        .ToList();
                    var embedModel = names.FirstOrDefault(n => n.Contains("embed", StringComparison.OrdinalIgnoreCase));
                    if (embedModel != null) modelName = embedModel;
                    else if (names.Count > 0) modelName = names[0];
                }
            }
        }
        catch { }

        using var resp = await Http.PostAsJsonAsync($"{baseUrl}/api/embeddings", new { model = modelName, prompt = text }, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("embedding", out var emb) && emb.ValueKind == JsonValueKind.Array)
            return emb.EnumerateArray().Select(e => e.GetSingle()).ToArray();
        return null;
    }

    private static async Task<float[]?> TryGeminiEmbeddingAsync(string baseUrl, string apiKey, string text, CancellationToken ct)
    {
        var url = $"{baseUrl}/v1beta/models/text-embedding-004:embedContent?key={Uri.EscapeDataString(apiKey)}";
        using var resp = await Http.PostAsJsonAsync(url, new { content = new { parts = new[] { new { text } } } }, ct);
        if (!resp.IsSuccessStatusCode) return null;
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (doc.RootElement.TryGetProperty("embedding", out var emb) &&
            emb.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            return values.EnumerateArray().Select(e => e.GetSingle()).ToArray();
        }
        return null;
    }

    // ── Text Chunking & Hybrid Scoring ───────────────────────────────────────

    private static List<string> ChunkText(string text, int chunkSize, int overlap)
    {
        var chunks = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return chunks;

        var normalized = text.Replace("\r\n", "\n").Trim();
        int index = 0;
        while (index < normalized.Length)
        {
            int maxEnd = Math.Min(normalized.Length, index + chunkSize);
            int end = maxEnd;

            // Prefer splitting on paragraph or sentence boundary when not at end
            if (maxEnd < normalized.Length)
            {
                int paraBreak = normalized.LastIndexOf("\n\n", maxEnd, Math.Min(maxEnd - index, chunkSize / 2), StringComparison.Ordinal);
                if (paraBreak > index + chunkSize / 3)
                {
                    end = paraBreak + 2;
                }
                else
                {
                    int sentBreak = normalized.LastIndexOfAny(['.', '!', '?', '\n'], maxEnd - 1, Math.Min(maxEnd - index, chunkSize / 3));
                    if (sentBreak > index + chunkSize / 2)
                        end = sentBreak + 1;
                }
            }

            var piece = normalized[index..end].Trim();
            if (!string.IsNullOrEmpty(piece))
                chunks.Add(piece);

            if (end >= normalized.Length) break;
            index = Math.Max(index + 1, end - overlap);
        }

        return chunks;
    }

    private static List<string> Tokenize(string text)
    {
        var list = new List<string>();
        foreach (Match m in TokenRegex().Matches(text))
        {
            var tok = m.Value.ToLowerInvariant();
            if (!StopWords.Contains(tok))
                list.Add(tok);
        }
        return list;
    }

    private static double ComputeLexicalScore(
        string queryLower,
        List<string> queryTerms,
        string chunkContent,
        Dictionary<string, int> chunkTf,
        Dictionary<string, int> docFreq,
        int totalDocs,
        double avgLen)
    {
        if (queryTerms.Count == 0) return 0;

        const double k1 = 1.5;
        const double b = 0.75;
        double dl = Math.Max(1, chunkContent.Length);
        double score = 0;
        double maxPossible = 0;

        foreach (var term in queryTerms.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var df = docFreq.GetValueOrDefault(term, 0);
            var idf = Math.Log(1.0 + (totalDocs - df + 0.5) / (df + 0.5));
            maxPossible += idf * (k1 + 1.0);

            if (chunkTf.TryGetValue(term, out var tf) && tf > 0)
            {
                score += idf * ((tf * (k1 + 1.0)) / (tf + k1 * (1.0 - b + b * (dl / avgLen))));
            }
        }

        double normalized = maxPossible > 0 ? Math.Min(1.0, score / maxPossible) : 0;

        // Exact phrase bonus
        if (queryLower.Length >= 4 && chunkContent.Contains(queryLower, StringComparison.OrdinalIgnoreCase))
            normalized = Math.Min(1.0, normalized + 0.25);

        return normalized;
    }

    private static double CosineSimilarity(float[] vectorA, float[] vectorB)
    {
        if (vectorA.Length != vectorB.Length) return 0;

        double dotProduct = 0, normA = 0, normB = 0;
        for (int i = 0; i < vectorA.Length; i++)
        {
            dotProduct += vectorA[i] * vectorB[i];
            normA += vectorA[i] * vectorA[i];
            normB += vectorB[i] * vectorB[i];
        }

        if (normA == 0 || normB == 0) return 0;
        return dotProduct / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }

    // ── Database Operations ──────────────────────────────────────────────────

    private async Task SaveChunksBatchAsync(
        string documentId,
        string filename,
        List<(string Content, float[]? Embedding)> chunks,
        int ownerUserId = 0)
    {
        await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO document_chunks (document_id, filename, content, embedding, owner_user_id)
                VALUES ($d, $f, $c, $e, $uid)
                """;
            var pDoc = cmd.Parameters.Add("$d", Microsoft.Data.Sqlite.SqliteType.Text);
            var pFile = cmd.Parameters.Add("$f", Microsoft.Data.Sqlite.SqliteType.Text);
            var pContent = cmd.Parameters.Add("$c", Microsoft.Data.Sqlite.SqliteType.Text);
            var pEmb = cmd.Parameters.Add("$e", Microsoft.Data.Sqlite.SqliteType.Blob);
            var pUid = cmd.Parameters.Add("$uid", Microsoft.Data.Sqlite.SqliteType.Integer);

            pDoc.Value = documentId;
            pFile.Value = filename;
            pUid.Value = Math.Max(0, ownerUserId);

            foreach (var (content, embedding) in chunks)
            {
                byte[]? byteBuffer = null;
                if (embedding is { Length: > 0 })
                {
                    byteBuffer = new byte[embedding.Length * sizeof(float)];
                    Buffer.BlockCopy(embedding, 0, byteBuffer, 0, byteBuffer.Length);
                }
                pContent.Value = content;
                pEmb.Value = (object?)byteBuffer ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        });
    }

    private async Task<List<DocumentChunk>> GetChunksAsync(string? filename = null, int? ownerUserId = null, bool isAdmin = true)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();

            var conditions = new List<string>();
            if (!string.IsNullOrEmpty(filename))
            {
                conditions.Add("filename = $f");
                cmd.Parameters.AddWithValue("$f", filename);
            }
            if (!isAdmin)
            {
                if (ownerUserId.HasValue && ownerUserId.Value > 0)
                {
                    conditions.Add("(owner_user_id = $uid OR owner_user_id = 0)");
                    cmd.Parameters.AddWithValue("$uid", ownerUserId.Value);
                }
                else
                {
                    conditions.Add("owner_user_id = 0");
                }
            }

            var whereClause = conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "";
            cmd.CommandText = $"SELECT id, document_id, filename, content, embedding, owner_user_id FROM document_chunks{whereClause}";

            using var r = cmd.ExecuteReader();
            var list = new List<DocumentChunk>();
            while (r.Read())
            {
                var chunk = new DocumentChunk
                {
                    Id = r.GetInt32(0),
                    DocumentId = r.GetString(1),
                    Filename = r.GetString(2),
                    Content = r.GetString(3),
                    OwnerUserId = r.IsDBNull(5) ? 0 : r.GetInt32(5)
                };

                if (!r.IsDBNull(4))
                {
                    var bytes = (byte[])r.GetValue(4);
                    if (bytes.Length >= sizeof(float))
                    {
                        var floats = new float[bytes.Length / sizeof(float)];
                        Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * sizeof(float));
                        chunk.Embedding = floats;
                    }
                }

                list.Add(chunk);
            }
            return list;
        });
    }
}
