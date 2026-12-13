using System.Text.Json;

namespace AshServer.Personality;

public class PersonalityLoader
{
    private readonly string _personalityDir;
    private readonly object _lock = new();
    private SoulConfig? _soul;
    private string? _fallbackSoulTxt;

    public const string DefaultName = "Haven";
    public const string DefaultAvatar = "✦";
    public const string DefaultTagline = "Your local sovereign AI companion — running 100% on your hardware.";

    public PersonalityLoader(string personalityDir)
    {
        _personalityDir = personalityDir;
    }

    public string AiName
    {
        get { lock (_lock) return string.IsNullOrWhiteSpace(_soul?.Name) ? DefaultName : _soul!.Name!.Trim(); }
    }

    public string AiAvatar
    {
        get { lock (_lock) return string.IsNullOrWhiteSpace(_soul?.Avatar) ? DefaultAvatar : _soul!.Avatar!.Trim(); }
    }

    public string AiTagline
    {
        get { lock (_lock) return string.IsNullOrWhiteSpace(_soul?.Tagline) ? DefaultTagline : _soul!.Tagline!.Trim(); }
    }

    public SoulConfig GetProfile()
    {
        lock (_lock)
        {
            return new SoulConfig
            {
                Name = string.IsNullOrWhiteSpace(_soul?.Name) ? DefaultName : _soul!.Name!.Trim(),
                Avatar = string.IsNullOrWhiteSpace(_soul?.Avatar) ? DefaultAvatar : _soul!.Avatar!.Trim(),
                Tagline = string.IsNullOrWhiteSpace(_soul?.Tagline) ? DefaultTagline : _soul!.Tagline!.Trim(),
                Personality = _soul?.Personality ?? "",
                Traits = _soul?.Traits != null ? new List<string>(_soul.Traits) : new List<string>(),
                SystemPrompt = _soul?.SystemPrompt ?? _fallbackSoulTxt ?? ""
            };
        }
    }

    public void Load()
    {
        lock (_lock)
        {
            _soul = null;
            _fallbackSoulTxt = null;
            var soulPath = Path.Combine(_personalityDir, "soul.json");
            if (File.Exists(soulPath))
            {
                try
                {
                    var json = File.ReadAllText(soulPath);
                    _soul = JsonSerializer.Deserialize<SoulConfig>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[personality] Failed to load soul.json: {ex.Message}");
                }
            }

            var txtPath = Path.Combine(_personalityDir, "soul.txt");
            if (File.Exists(txtPath))
            {
                try { _fallbackSoulTxt = File.ReadAllText(txtPath).Trim(); } catch { }
            }
        }
    }

    public void Save(SoulConfig updated)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_personalityDir);
            var clean = new SoulConfig
            {
                Name = string.IsNullOrWhiteSpace(updated.Name) ? DefaultName : updated.Name.Trim(),
                Avatar = string.IsNullOrWhiteSpace(updated.Avatar) ? DefaultAvatar : updated.Avatar.Trim(),
                Tagline = string.IsNullOrWhiteSpace(updated.Tagline) ? DefaultTagline : updated.Tagline.Trim(),
                Personality = (updated.Personality ?? "").Trim(),
                Traits = (updated.Traits ?? new List<string>())
                    .Select(t => t.Trim())
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                SystemPrompt = (updated.SystemPrompt ?? "").Trim()
            };

            var soulPath = Path.Combine(_personalityDir, "soul.json");
            var json = JsonSerializer.Serialize(clean, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(soulPath, json);
            _soul = clean;
        }
    }

    public string GetSystemPrompt(string? username = null)
    {
        SoulConfig? soul;
        string? fallbackTxt;
        lock (_lock)
        {
            soul = _soul;
            fallbackTxt = _fallbackSoulTxt;
        }

        if (soul == null) return DefaultSystemPrompt(username, fallbackTxt);

        var parts = new List<string>();
        var name = string.IsNullOrWhiteSpace(soul.Name) ? DefaultName : soul.Name.Trim();
        parts.Add($"You are {name}.");

        if (!string.IsNullOrWhiteSpace(soul.Personality))
            parts.Add(soul.Personality.Trim());

        if (soul.Traits?.Count > 0)
            parts.Add("Your key traits: " + string.Join(", ", soul.Traits) + ".");

        if (!string.IsNullOrWhiteSpace(soul.SystemPrompt))
            parts.Add(soul.SystemPrompt.Trim());

        // Per-user context (strictly confined to personality/users/<safe-username>.md)
        if (!string.IsNullOrWhiteSpace(username))
        {
            var trimmedUser = username.Trim();
            if (!trimmedUser.Contains("..", StringComparison.Ordinal) &&
                !trimmedUser.Contains('/') &&
                !trimmedUser.Contains('\\') &&
                trimmedUser.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                var usersDir = Path.GetFullPath(Path.Combine(_personalityDir, "users"));
                var userFile = Path.GetFullPath(Path.Combine(usersDir, $"{trimmedUser}.md"));
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (userFile.StartsWith(usersDir + Path.DirectorySeparatorChar, cmp) && File.Exists(userFile))
                {
                    var userContext = File.ReadAllText(userFile).Trim();
                    if (!string.IsNullOrEmpty(userContext))
                        parts.Add($"\n--- User context for {trimmedUser} ---\n{userContext}");
                }
            }
        }

        return parts.Count > 0 ? string.Join("\n\n", parts) : DefaultSystemPrompt(username, fallbackTxt);
    }

    private static string DefaultSystemPrompt(string? username, string? fallbackTxt)
    {
        var basePrompt = !string.IsNullOrWhiteSpace(fallbackTxt)
            ? fallbackTxt
            : $"You are {DefaultName}, a helpful local AI companion.";
        return username != null ? $"{basePrompt}\n\nYou are speaking with {username}." : basePrompt;
    }
}

public class SoulConfig
{
    public string? Name { get; set; }
    public string? Avatar { get; set; }
    public string? Tagline { get; set; }
    public string? Personality { get; set; }
    public List<string>? Traits { get; set; }
    public string? SystemPrompt { get; set; }
}
