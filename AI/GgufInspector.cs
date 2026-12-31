using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace AshServer.AI;

public sealed record GgufTensorSummary(
    string Name,
    ulong[] Dimensions,
    string QuantType,
    ulong ElementCount,
    ulong Offset);

public sealed record GgufInspectionReport(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    uint Version,
    ulong TensorCount,
    ulong KvCount,
    string Architecture,
    string ModelName,
    Dictionary<string, string> Metadata,
    Dictionary<string, int> QuantHistogram,
    ulong EstimatedParameterCount,
    int VisionTensorCount,
    int AudioTensorCount,
    List<GgufTensorSummary> SampleTensors);

/// <summary>
/// Zero-dependency, non-locking GGUF v2/v3 binary header, metadata KV, and tensor table inspector.
/// Opens with FileShare.ReadWrite | FileShare.Delete so live mmapped GGUF files in haven-cpp
/// can be inspected in &lt;5ms without ever locking or disrupting inference.
/// </summary>
public static class GgufInspector
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian

    // Skip huge vocab/merge arrays so header inspection stays sub-5ms and uses minimal RAM
    private static readonly HashSet<string> SkipLargeArrayKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tokenizer.ggml.tokens",
        "tokenizer.ggml.scores",
        "tokenizer.ggml.token_type",
        "tokenizer.ggml.merges",
        "tokenizer.ggml.added_tokens"
    };

    private sealed record CacheEntry(DateTime LastWriteUtc, long SizeBytes, GgufInspectionReport Report);
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<string> GetDefaultModelSearchDirs()
    {
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(userHome, "gemma4-turbo-family"),
            Path.Combine(userHome, "HavenSuite", "models", "llm"),
            Path.Combine(userHome, "HavenSuite", "models"),
            Path.Combine(userHome, "models"),
            Path.GetFullPath("models"),
            AppContext.BaseDirectory
        };
        return candidates.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public static string? FindModelFile(string? modelNameOrPath, IEnumerable<string>? extraSearchDirs = null)
    {
        if (string.IsNullOrWhiteSpace(modelNameOrPath)) return null;
        var trimmed = modelNameOrPath.Trim().Trim('"');
        if (File.Exists(trimmed)) return Path.GetFullPath(trimmed);

        var fileName = Path.GetFileName(trimmed);
        var withExt = fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? fileName : $"{fileName}.gguf";

        var dirs = (extraSearchDirs ?? []).Concat(GetDefaultModelSearchDirs())
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in dirs)
        {
            var direct = Path.Combine(dir, withExt);
            if (File.Exists(direct)) return Path.GetFullPath(direct);

            var exact = Path.Combine(dir, fileName);
            if (File.Exists(exact)) return Path.GetFullPath(exact);
        }

        // Case-insensitive partial stem match as fallback
        var stem = Path.GetFileNameWithoutExtension(withExt);
        foreach (var dir in dirs)
        {
            try
            {
                var hit = Directory.EnumerateFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(stem, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return Path.GetFullPath(hit);
            }
            catch { }
        }
        return null;
    }

    public static GgufInspectionReport InspectFile(string filePath)
    {
        var resolved = FindModelFile(filePath) ?? Path.GetFullPath(filePath.Trim().Trim('"'));
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"GGUF file not found: {resolved}", resolved);

        var fi = new FileInfo(resolved);
        if (Cache.TryGetValue(resolved, out var cached) &&
            cached.LastWriteUtc == fi.LastWriteTimeUtc &&
            cached.SizeBytes == fi.Length)
        {
            return cached.Report;
        }

        using var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        if (fs.Length < 24)
            throw new InvalidDataException($"File is too small to be a valid GGUF file ({fs.Length} bytes).");

        var magic = br.ReadUInt32();
        if (magic != GgufMagic)
            throw new InvalidDataException($"Not a valid GGUF binary (magic=0x{magic:X8}, expected 0x{GgufMagic:X8}).");

        var version = br.ReadUInt32();
        if (version < 2 || version > 4)
            throw new InvalidDataException($"Unsupported GGUF version: {version}");

        var tensorCount = br.ReadUInt64();
        var kvCount = br.ReadUInt64();

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (ulong i = 0; i < kvCount; i++)
        {
            var key = ReadGgufString(br, fs);
            var valType = br.ReadUInt32();

            if (valType == 9 && SkipLargeArrayKeys.Contains(key))
            {
                var elemType = br.ReadUInt32();
                var arrLen = br.ReadUInt64();
                SkipArrayElements(br, fs, elemType, arrLen);
                metadata[key] = $"[{arrLen:N0} items, type={ValueTypeName(elemType)}]";
            }
            else
            {
                var valStr = ReadValueAsString(br, fs, valType, maxArrayPreview: 12);
                metadata[key] = valStr;
            }
        }

        var quantHist = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sampleTensors = new List<GgufTensorSummary>();
        ulong totalParams = 0;
        int visionTensors = 0;
        int audioTensors = 0;

        // Parse tensor descriptor table (still pure metadata, zero weight bytes read!)
        var maxTensorsToRead = Math.Min(tensorCount, 200000UL);
        for (ulong t = 0; t < maxTensorsToRead; t++)
        {
            if (fs.Position >= fs.Length) break;
            var name = ReadGgufString(br, fs);
            var nDims = br.ReadUInt32();
            if (nDims > 8) break;
            var dims = new ulong[nDims];
            ulong elems = 1;
            for (uint d = 0; d < nDims; d++)
            {
                dims[d] = br.ReadUInt64();
                elems *= dims[d];
            }
            var ggmlType = br.ReadUInt32();
            var offset = br.ReadUInt64();

            var qName = GgmlTypeName(ggmlType);
            quantHist[qName] = quantHist.TryGetValue(qName, out var cnt) ? cnt + 1 : 1;
            totalParams += elems;

            var lower = name.ToLowerInvariant();
            if (lower.StartsWith("v.") || lower.Contains("vision") || lower.Contains("mm.") || lower.Contains("mmproj") || lower.Contains("siglip"))
                visionTensors++;
            if (lower.StartsWith("a.") || lower.Contains("audio"))
                audioTensors++;

            if (sampleTensors.Count < 16 ||
                name.StartsWith("blk.0.", StringComparison.OrdinalIgnoreCase) && sampleTensors.Count < 28 ||
                lower.Contains("mm.") && sampleTensors.Count < 32)
            {
                sampleTensors.Add(new GgufTensorSummary(name, dims, qName, elems, offset));
            }
        }

        var arch = metadata.TryGetValue("general.architecture", out var a) ? a : "unknown";
        var modelName = metadata.TryGetValue("general.name", out var mn) ? mn : Path.GetFileNameWithoutExtension(resolved);

        var report = new GgufInspectionReport(
            FilePath: resolved,
            FileName: fi.Name,
            FileSizeBytes: fi.Length,
            Version: version,
            TensorCount: tensorCount,
            KvCount: kvCount,
            Architecture: arch,
            ModelName: modelName,
            Metadata: metadata,
            QuantHistogram: quantHist,
            EstimatedParameterCount: totalParams,
            VisionTensorCount: visionTensors,
            AudioTensorCount: audioTensors,
            SampleTensors: sampleTensors);

        Cache[resolved] = new CacheEntry(fi.LastWriteTimeUtc, fi.Length, report);
        return report;
    }

    public static string FormatCompactSelfAwarenessBlock(string filePath)
    {
        var r = InspectFile(filePath);
        var arch = r.Architecture;
        string? GetMeta(params string[] suffixes)
        {
            foreach (var s in suffixes)
            {
                if (r.Metadata.TryGetValue(s, out var exact)) return exact;
                if (r.Metadata.TryGetValue($"{arch}.{s}", out var prefixed)) return prefixed;
            }
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Loaded GGUF File: {r.FilePath} ({r.FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB, GGUF v{r.Version})");
        sb.AppendLine($"Architecture: {r.Architecture} | Name: {r.ModelName} | Tensors: {r.TensorCount:N0} (~{r.EstimatedParameterCount / 1e9:F2}B params) | KV Keys: {r.KvCount:N0}");

        var specs = new List<string>();
        void AddSpec(string label, params string[] keys)
        {
            var v = GetMeta(keys);
            if (!string.IsNullOrWhiteSpace(v)) specs.Add($"{label}={v}");
        }
        AddSpec("layers", "block_count");
        AddSpec("hidden", "embedding_length");
        AddSpec("ffn", "feed_forward_length");
        AddSpec("heads", "attention.head_count");
        AddSpec("kv_heads", "attention.head_count_kv");
        AddSpec("ctx", "context_length");
        AddSpec("swa", "attention.sliding_window");
        AddSpec("rope_base", "rope.freq_base");
        AddSpec("rope_local", "rope.freq_base_swa");
        AddSpec("experts", "expert_count");
        AddSpec("active_experts", "expert_used_count");
        AddSpec("shared_kv", "attention.shared_kv_layers");
        if (specs.Count > 0)
            sb.AppendLine("Core Math/Header Specs: " + string.Join(", ", specs));

        var quants = string.Join(", ", r.QuantHistogram.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key}:{kv.Value}"));
        sb.AppendLine($"Quantization Mix: {quants} | Embedded Vision Tensors: {r.VisionTensorCount}{(r.AudioTensorCount > 0 ? $" | Audio Tensors: {r.AudioTensorCount}" : "")}");

        // Surface any custom/haven/turbo/gemma4.5 header keys automatically so she knows custom math flags!
        var customKeys = r.Metadata
            .Where(kv =>
                kv.Key.Contains("haven", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("turbo", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("hadamard", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("custom", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("gemma45", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("gemma4.5", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("version", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("quantization_version", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("file_type", StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(kv => $"{kv.Key}={Truncate(kv.Value, 60)}")
            .ToList();
        if (customKeys.Count > 0)
            sb.AppendLine("Header/Custom Tags: " + string.Join(" | ", customKeys));

        return sb.ToString().TrimEnd();
    }

    public static string FormatDetailedReport(string filePath)
    {
        var r = InspectFile(filePath);
        var sb = new StringBuilder();
        sb.AppendLine($"=== GGUF HEADER & ARCHITECTURE INSPECTION ===");
        sb.AppendLine($"File:         {r.FilePath}");
        sb.AppendLine($"Size:         {r.FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB ({r.FileSizeBytes:N0} bytes)");
        sb.AppendLine($"GGUF Version: v{r.Version}");
        sb.AppendLine($"Architecture: {r.Architecture}");
        sb.AppendLine($"Model Name:   {r.ModelName}");
        sb.AppendLine($"Tensors:      {r.TensorCount:N0} (Total params: ~{r.EstimatedParameterCount / 1e9:F3}B)");
        sb.AppendLine($"Multimodal:   Vision tensors={r.VisionTensorCount}, Audio tensors={r.AudioTensorCount}");
        sb.AppendLine($"KV Metadata:  {r.KvCount:N0} keys");
        sb.AppendLine();

        sb.AppendLine("--- Quantization Breakdown ---");
        foreach (var kv in r.QuantHistogram.OrderByDescending(x => x.Value))
            sb.AppendLine($"  {kv.Key,-12} : {kv.Value,5} tensors");
        sb.AppendLine();

        sb.AppendLine("--- Header & Architecture KV Metadata ---");
        foreach (var kv in r.Metadata.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Key.Equals("tokenizer.chat_template", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine($"  {kv.Key} = [length {kv.Value.Length} chars]");
                continue;
            }
            sb.AppendLine($"  {kv.Key} = {Truncate(kv.Value, 160)}");
        }
        sb.AppendLine();

        sb.AppendLine($"--- Sample Tensors (showing {r.SampleTensors.Count} of {r.TensorCount:N0}) ---");
        foreach (var t in r.SampleTensors)
        {
            var shape = "[" + string.Join(", ", t.Dimensions) + "]";
            sb.AppendLine($"  {t.Name,-44} {t.QuantType,-8} {shape}");
        }

        return sb.ToString().TrimEnd();
    }

    public static string CompareFiles(string pathA, string pathB)
    {
        var a = InspectFile(pathA);
        var b = InspectFile(pathB);
        var sb = new StringBuilder();
        sb.AppendLine("=== GGUF SIDE-BY-SIDE COMPARISON ===");
        sb.AppendLine($"A: {a.FileName} ({a.FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB, v{a.Version}, {a.TensorCount} tensors, ~{a.EstimatedParameterCount / 1e9:F3}B params, vision={a.VisionTensorCount})");
        sb.AppendLine($"B: {b.FileName} ({b.FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB, v{b.Version}, {b.TensorCount} tensors, ~{b.EstimatedParameterCount / 1e9:F3}B params, vision={b.VisionTensorCount})");
        sb.AppendLine();

        var allKeys = a.Metadata.Keys.Union(b.Metadata.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
        sb.AppendLine("--- Metadata Differences ---");
        int diffs = 0;
        foreach (var k in allKeys)
        {
            a.Metadata.TryGetValue(k, out var va);
            b.Metadata.TryGetValue(k, out var vb);
            if (!string.Equals(va, vb, StringComparison.Ordinal))
            {
                diffs++;
                sb.AppendLine($"  {k}:");
                sb.AppendLine($"    A: {Truncate(va ?? "<missing>", 120)}");
                sb.AppendLine($"    B: {Truncate(vb ?? "<missing>", 120)}");
            }
        }
        if (diffs == 0) sb.AppendLine("  (Metadata KV headers are identical.)");
        sb.AppendLine();

        sb.AppendLine("--- Quantization Mix Comparison ---");
        var allQuants = a.QuantHistogram.Keys.Union(b.QuantHistogram.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(q => q);
        foreach (var q in allQuants)
        {
            a.QuantHistogram.TryGetValue(q, out var ca);
            b.QuantHistogram.TryGetValue(q, out var cb);
            sb.AppendLine($"  {q,-12} : A={ca,5}  |  B={cb,5}  (delta {cb - ca:+#;-#;0})");
        }
        return sb.ToString().TrimEnd();
    }

    private static string ReadGgufString(BinaryReader br, FileStream fs)
    {
        var len = br.ReadUInt64();
        if (len == 0) return "";
        if (len > 4 * 1024 * 1024 || fs.Position + (long)len > fs.Length)
            throw new InvalidDataException($"Corrupt GGUF string length: {len}");
        var bytes = br.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string ReadValueAsString(BinaryReader br, FileStream fs, uint valType, int maxArrayPreview)
    {
        return valType switch
        {
            0 => br.ReadByte().ToString(CultureInfo.InvariantCulture),
            1 => br.ReadSByte().ToString(CultureInfo.InvariantCulture),
            2 => br.ReadUInt16().ToString(CultureInfo.InvariantCulture),
            3 => br.ReadInt16().ToString(CultureInfo.InvariantCulture),
            4 => br.ReadUInt32().ToString(CultureInfo.InvariantCulture),
            5 => br.ReadInt32().ToString(CultureInfo.InvariantCulture),
            6 => br.ReadSingle().ToString("G7", CultureInfo.InvariantCulture),
            7 => (br.ReadByte() != 0) ? "true" : "false",
            8 => ReadGgufString(br, fs),
            9 => ReadArrayPreview(br, fs, maxArrayPreview),
            10 => br.ReadUInt64().ToString(CultureInfo.InvariantCulture),
            11 => br.ReadInt64().ToString(CultureInfo.InvariantCulture),
            12 => br.ReadDouble().ToString("G10", CultureInfo.InvariantCulture),
            _ => throw new InvalidDataException($"Unknown GGUF metadata value type: {valType}")
        };
    }

    private static string ReadArrayPreview(BinaryReader br, FileStream fs, int maxPreview)
    {
        var elemType = br.ReadUInt32();
        var arrLen = br.ReadUInt64();
        var preview = new List<string>();
        var take = Math.Min(arrLen, (ulong)maxPreview);
        for (ulong i = 0; i < take; i++)
            preview.Add(ReadValueAsString(br, fs, elemType, maxArrayPreview: 4));

        if (arrLen > take)
            SkipArrayElements(br, fs, elemType, arrLen - take);

        var body = string.Join(", ", preview);
        return arrLen > take ? $"[{body}, ... ({arrLen:N0} total)]" : $"[{body}]";
    }

    private static void SkipArrayElements(BinaryReader br, FileStream fs, uint elemType, ulong count)
    {
        if (count == 0) return;
        int fixedBytes = elemType switch
        {
            0 or 1 or 7 => 1,
            2 or 3 => 2,
            4 or 5 or 6 => 4,
            10 or 11 or 12 => 8,
            _ => -1
        };
        if (fixedBytes > 0)
        {
            fs.Seek((long)(count * (ulong)fixedBytes), SeekOrigin.Current);
            return;
        }
        if (elemType == 8) // STRING
        {
            for (ulong i = 0; i < count; i++)
            {
                var slen = br.ReadUInt64();
                if (slen > 0) fs.Seek((long)slen, SeekOrigin.Current);
            }
            return;
        }
        if (elemType == 9) // Nested ARRAY
        {
            for (ulong i = 0; i < count; i++)
            {
                var nestedType = br.ReadUInt32();
                var nestedLen = br.ReadUInt64();
                SkipArrayElements(br, fs, nestedType, nestedLen);
            }
            return;
        }
        throw new InvalidDataException($"Cannot skip unknown GGUF array element type: {elemType}");
    }

    private static string ValueTypeName(uint t) => t switch
    {
        0 => "u8", 1 => "i8", 2 => "u16", 3 => "i16", 4 => "u32", 5 => "i32",
        6 => "f32", 7 => "bool", 8 => "string", 9 => "array", 10 => "u64", 11 => "i64", 12 => "f64",
        _ => $"type_{t}"
    };

    private static string GgmlTypeName(uint t) => t switch
    {
        0 => "F32", 1 => "F16", 2 => "Q4_0", 3 => "Q4_1", 6 => "Q5_0", 7 => "Q5_1",
        8 => "Q8_0", 9 => "Q8_1", 10 => "Q2_K", 11 => "Q3_K", 12 => "Q4_K", 13 => "Q5_K",
        14 => "Q6_K", 15 => "Q8_K", 16 => "IQ2_XXS", 17 => "IQ2_XS", 18 => "IQ3_XXS",
        19 => "IQ1_S", 20 => "IQ4_NL", 21 => "IQ3_S", 22 => "IQ2_S", 23 => "IQ4_XS",
        24 => "I8", 25 => "I16", 26 => "I32", 27 => "I64", 28 => "F64", 29 => "IQ1_M",
        30 => "BF16", 34 => "TQ1_0", 35 => "TQ2_0", 39 => "MXFP4",
        _ => $"GGML_{t}"
    };

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
