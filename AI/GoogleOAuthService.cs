using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AshServer.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace AshServer.AI;

public sealed record GeminiAuthHeader(bool IsBearer, string Credential, string? QuotaProjectId);

public sealed record GoogleClientConfig(
    string ClientType,
    string ClientId,
    string? ClientSecret,
    string? ProjectId,
    string AuthUri,
    string TokenUri,
    string[] RedirectUris
);

public sealed class GoogleOAuthTokenState
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = "";

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = "Bearer";

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    [JsonPropertyName("expires_at_utc")]
    public DateTimeOffset ExpiresAtUtc { get; set; }

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }
}

public sealed class GoogleOAuthStoredConfig
{
    [JsonPropertyName("project_id")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("scopes")]
    public string? Scopes { get; set; }
}

public sealed record GoogleOAuthStatus(
    bool HasClientSecret,
    string? ClientType,
    string? ClientIdPreview,
    string? ProjectId,
    string Scopes,
    bool TokenConnected,
    DateTimeOffset? TokenExpiresAtUtc,
    bool HasRefreshToken,
    string? TokenEmail,
    bool AdcDetected,
    string? AdcProjectId,
    string EffectiveMode,
    bool LoopbackActive
);

public sealed record GoogleOAuthStartResult(
    string AuthUrl,
    string RedirectUri,
    string State,
    string ClientType,
    bool LoopbackActive
);

public class GoogleOAuthService : IDisposable
{
    public const string DefaultAuthUri = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";
    public const string DefaultScopes =
        "https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/generative-language.retriever";

    private sealed record PendingAuth(
        string State,
        string CodeVerifier,
        string RedirectUri,
        string Scopes,
        DateTimeOffset ExpiresAtUtc
    );

    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<GoogleOAuthService> _log;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingAuth> _pending = new();

    private CancellationTokenSource? _loopbackCts;
    private GoogleOAuthTokenState? _adcCachedToken;
    private SecretProtector? _secrets;
    private SecretProtector Secrets => _secrets ??= new SecretProtector(DataDir);

    [ActivatorUtilitiesConstructor]
    public GoogleOAuthService(IConfiguration config, IWebHostEnvironment env, ILogger<GoogleOAuthService> log)
        : this(config, env, log, null)
    {
    }

    public GoogleOAuthService(
        IConfiguration config,
        IWebHostEnvironment env,
        ILogger<GoogleOAuthService> log,
        HttpClient? httpClient)
    {
        _config = config;
        _env = env;
        _log = log;
        if (httpClient != null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _ownsHttp = true;
        }
    }

    private string DataDir
    {
        get
        {
            var configured = _config["GoogleOAuth:DataDir"] ?? Environment.GetEnvironmentVariable("ASH_GOOGLE_OAUTH_DIR");
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            return AppContext.BaseDirectory;
        }
    }

    private string ConfigFilePath => Path.Combine(DataDir, "google_oauth_config.json");

    private string TokenFilePath
    {
        get
        {
            var configured = _config["GoogleOAuth:TokenPath"] ?? Environment.GetEnvironmentVariable("ASH_GOOGLE_OAUTH_TOKEN_FILE");
            return !string.IsNullOrWhiteSpace(configured) ? configured.Trim() : Path.Combine(DataDir, "google_oauth_tokens.json");
        }
    }

    private string WritableClientSecretPath
    {
        get
        {
            var configured = _config["GoogleOAuth:ClientSecretPath"] ?? Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET_FILE");
            return !string.IsNullOrWhiteSpace(configured) ? configured.Trim() : Path.Combine(DataDir, "google_client_secret.json");
        }
    }

    public string? FindClientSecretFile()
    {
        var explicitPath = _config["GoogleOAuth:ClientSecretPath"] ?? Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET_FILE");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add(explicitPath.Trim());

        foreach (var root in new[] { DataDir, _env.ContentRootPath, Environment.CurrentDirectory }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            candidates.Add(Path.Combine(root, "google_client_secret.json"));
            candidates.Add(Path.Combine(root, "client_secret.json"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public string? FindAdcFile()
    {
        var explicitAdc = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS");
        if (!string.IsNullOrWhiteSpace(explicitAdc) && File.Exists(explicitAdc))
            return explicitAdc;

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var p = Path.Combine(appData, "gcloud", "application_default_credentials.json");
                if (File.Exists(p)) return p;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var xdg = Environment.GetEnvironmentVariable("CLOUDSDK_CONFIG");
            var baseDir = !string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(home, ".config", "gcloud");
            var p = Path.Combine(baseDir, "application_default_credentials.json");
            if (File.Exists(p)) return p;
        }

        return null;
    }

    public GoogleClientConfig? LoadClientConfig()
    {
        var path = FindClientSecretFile();
        if (path == null) return null;

        try
        {
            var raw = File.ReadAllText(path);
            var json = Secrets.Unprotect(raw) ?? "";
            return ParseClientSecretJson(json);
        }
        catch (Exception ex)
        {
            _log.LogWarning("[google-oauth] Failed to parse client secret at {Path}: {Message}", path, ex.Message);
            return null;
        }
    }

    public static GoogleClientConfig ParseClientSecretJson(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        string clientType = "installed";
        JsonElement section = root;

        if (root.TryGetProperty("installed", out var installed))
        {
            clientType = "installed";
            section = installed;
        }
        else if (root.TryGetProperty("web", out var web))
        {
            clientType = "web";
            section = web;
        }

        var clientId = section.TryGetProperty("client_id", out var cidEl) ? cidEl.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("OAuth client JSON must contain a non-empty 'client_id'.");

        var clientSecret = section.TryGetProperty("client_secret", out var csEl) ? csEl.GetString()?.Trim() : null;
        var projectId = section.TryGetProperty("project_id", out var pidEl) ? pidEl.GetString()?.Trim() : null;
        var authUri = section.TryGetProperty("auth_uri", out var auEl) && !string.IsNullOrWhiteSpace(auEl.GetString())
            ? auEl.GetString()!.Trim() : DefaultAuthUri;
        var tokenUri = section.TryGetProperty("token_uri", out var tuEl) && !string.IsNullOrWhiteSpace(tuEl.GetString())
            ? tuEl.GetString()!.Trim() : DefaultTokenUri;

        var redirects = new List<string>();
        if (section.TryGetProperty("redirect_uris", out var ruEl) && ruEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ruEl.EnumerateArray())
            {
                var u = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(u)) redirects.Add(u);
            }
        }

        return new GoogleClientConfig(clientType, clientId, clientSecret, projectId, authUri, tokenUri, redirects.ToArray());
    }

    public GoogleOAuthStoredConfig LoadStoredConfig()
    {
        if (!File.Exists(ConfigFilePath)) return new GoogleOAuthStoredConfig();
        try
        {
            return JsonSerializer.Deserialize<GoogleOAuthStoredConfig>(File.ReadAllText(ConfigFilePath))
                   ?? new GoogleOAuthStoredConfig();
        }
        catch
        {
            return new GoogleOAuthStoredConfig();
        }
    }

    public string? ResolveEffectiveProjectId(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride)) return explicitOverride.Trim();

        var stored = LoadStoredConfig();
        if (!string.IsNullOrWhiteSpace(stored.ProjectId)) return stored.ProjectId.Trim();

        var fromCfg = _config["GoogleOAuth:ProjectId"];
        if (!string.IsNullOrWhiteSpace(fromCfg)) return fromCfg.Trim();

        var fromEnv = Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT")
                      ?? Environment.GetEnvironmentVariable("GCLOUD_PROJECT")
                      ?? Environment.GetEnvironmentVariable("GOOGLE_CLOUD_QUOTA_PROJECT");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();

        var client = LoadClientConfig();
        if (!string.IsNullOrWhiteSpace(client?.ProjectId)) return client.ProjectId.Trim();

        var token = LoadSavedToken();
        if (!string.IsNullOrWhiteSpace(token?.ProjectId)) return token.ProjectId.Trim();

        var adc = TryReadAdcInfo();
        return adc.QuotaProjectId;
    }

    public string ResolveEffectiveScopes(string? explicitScopes = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitScopes)) return NormalizeScopes(explicitScopes);
        var stored = LoadStoredConfig();
        if (!string.IsNullOrWhiteSpace(stored.Scopes)) return NormalizeScopes(stored.Scopes);
        var cfg = _config["GoogleOAuth:Scopes"];
        if (!string.IsNullOrWhiteSpace(cfg)) return NormalizeScopes(cfg);
        return DefaultScopes;
    }

    private static string NormalizeScopes(string raw)
        => string.Join(' ', raw.Split(new[] { ' ', ',', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));

    public void SaveConfig(string? projectId, string? scopes, string? clientSecretJson, string? clientId, string? clientSecret, string? clientType = null)
    {
        Directory.CreateDirectory(DataDir);

        if (!string.IsNullOrWhiteSpace(clientSecretJson))
        {
            var parsed = ParseClientSecretJson(clientSecretJson);
            WriteProtectedFile(WritableClientSecretPath, Secrets.Protect(clientSecretJson.Trim())!);
            if (string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(parsed.ProjectId))
                projectId = parsed.ProjectId;
        }
        else if (!string.IsNullOrWhiteSpace(clientId))
        {
            var effectiveType = string.Equals(clientType, "web", StringComparison.OrdinalIgnoreCase) ? "web" : "installed";
            var payload = new Dictionary<string, object>
            {
                [effectiveType] = new Dictionary<string, object?>
                {
                    ["client_id"] = clientId.Trim(),
                    ["project_id"] = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim(),
                    ["auth_uri"] = DefaultAuthUri,
                    ["token_uri"] = DefaultTokenUri,
                    ["client_secret"] = string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim(),
                    ["redirect_uris"] = effectiveType == "installed" ? new[] { "http://localhost" } : Array.Empty<string>()
                }
            };
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            WriteProtectedFile(WritableClientSecretPath, Secrets.Protect(json)!);
        }

        var current = LoadStoredConfig();
        if (projectId != null) current.ProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        if (scopes != null) current.Scopes = string.IsNullOrWhiteSpace(scopes) ? null : NormalizeScopes(scopes);

        var cfgJson = JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true });
        WriteProtectedFile(ConfigFilePath, cfgJson);
    }

    public GoogleOAuthStatus GetStatus()
    {
        var client = LoadClientConfig();
        var token = LoadSavedToken();
        var adc = TryReadAdcInfo();
        var projectId = ResolveEffectiveProjectId();
        var scopes = ResolveEffectiveScopes();

        var tokenConnected = token != null && (!string.IsNullOrWhiteSpace(token.RefreshToken) ||
            (!string.IsNullOrWhiteSpace(token.AccessToken) && token.ExpiresAtUtc > DateTimeOffset.UtcNow));

        var effectiveMode = tokenConnected
            ? "oauth_token"
            : adc.Available
                ? "adc"
                : client != null
                    ? "awaiting_login"
                    : "unconfigured";

        var preview = client?.ClientId is { Length: > 16 } id
            ? $"{id[..8]}...{id[^12..]}"
            : client?.ClientId;

        return new GoogleOAuthStatus(
            HasClientSecret: client != null,
            ClientType: client?.ClientType,
            ClientIdPreview: preview,
            ProjectId: projectId,
            Scopes: scopes,
            TokenConnected: tokenConnected,
            TokenExpiresAtUtc: token?.ExpiresAtUtc,
            HasRefreshToken: !string.IsNullOrWhiteSpace(token?.RefreshToken),
            TokenEmail: token?.Email,
            AdcDetected: adc.Available,
            AdcProjectId: adc.QuotaProjectId,
            EffectiveMode: effectiveMode,
            LoopbackActive: _loopbackCts is { IsCancellationRequested: false }
        );
    }

    public GoogleOAuthStartResult StartAuthorization(string? scopes, string? webCallbackUrl, bool useLoopback = true)
    {
        var client = LoadClientConfig()
            ?? throw new InvalidOperationException("No Google OAuth client configured. Upload or paste client_secret.json first.");

        PruneExpiredPending();

        var state = Base64UrlRandom(24);
        var verifier = Base64UrlRandom(32);
        var challenge = ComputeS256CodeChallenge(verifier);
        var effectiveScopes = ResolveEffectiveScopes(scopes);

        string redirectUri;
        bool loopbackStarted = false;

        if (client.ClientType == "installed" && useLoopback)
        {
            var (port, cts) = StartLoopbackListener();
            redirectUri = $"http://127.0.0.1:{port}/callback";
            loopbackStarted = cts != null;
        }
        else if (!string.IsNullOrWhiteSpace(webCallbackUrl))
        {
            redirectUri = webCallbackUrl.Trim();
        }
        else if (client.RedirectUris.Length > 0)
        {
            redirectUri = client.RedirectUris[0];
        }
        else
        {
            throw new InvalidOperationException("No OAuth redirect_uri available for this client.");
        }

        _pending[state] = new PendingAuth(state, verifier, redirectUri, effectiveScopes, DateTimeOffset.UtcNow.AddMinutes(10));

        var query = new StringBuilder();
        query.Append("client_id=").Append(Uri.EscapeDataString(client.ClientId));
        query.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
        query.Append("&response_type=code");
        query.Append("&scope=").Append(Uri.EscapeDataString(effectiveScopes));
        query.Append("&state=").Append(Uri.EscapeDataString(state));
        query.Append("&code_challenge=").Append(Uri.EscapeDataString(challenge));
        query.Append("&code_challenge_method=S256");
        query.Append("&access_type=offline");
        query.Append("&prompt=consent");

        var authUrl = $"{client.AuthUri}?{query}";
        return new GoogleOAuthStartResult(authUrl, redirectUri, state, client.ClientType, loopbackStarted);
    }

    public Task<GoogleOAuthTokenState> CompleteAuthorizationAsync(
        string? codeOrRedirectUrl,
        string? state = null,
        CancellationToken ct = default) =>
        CompleteAuthorizationInternalAsync(codeOrRedirectUrl, state, stopLoopback: true, ct);

    private async Task<GoogleOAuthTokenState> CompleteAuthorizationInternalAsync(
        string? codeOrRedirectUrl,
        string? state,
        bool stopLoopback,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(codeOrRedirectUrl))
            throw new InvalidOperationException("Authorization code or callback URL is required.");

        var raw = codeOrRedirectUrl.Trim();
        var code = raw;

        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(raw);
            var qp = ParseQueryString(uri.Query);
            if (qp.TryGetValue("error", out var err) && !string.IsNullOrWhiteSpace(err))
                throw new InvalidOperationException($"Google OAuth error: {err}");
            if (!qp.TryGetValue("code", out var parsedCode) || string.IsNullOrWhiteSpace(parsedCode))
                throw new InvalidOperationException("Callback URL does not contain an authorization 'code' parameter.");
            code = parsedCode;
            if (string.IsNullOrWhiteSpace(state) && qp.TryGetValue("state", out var parsedState))
                state = parsedState;
        }

        if (string.IsNullOrWhiteSpace(state))
            throw new InvalidOperationException("Missing OAuth state token. Restart authorization and paste the full callback URL or include state.");

        if (!_pending.TryRemove(state, out var pending))
            throw new InvalidOperationException("Invalid or expired OAuth state token.");

        if (pending.ExpiresAtUtc < DateTimeOffset.UtcNow)
            throw new InvalidOperationException("OAuth session expired. Restart authorization.");

        var client = LoadClientConfig()
            ?? throw new InvalidOperationException("Google OAuth client configuration is missing.");

        var form = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId,
            ["code"] = code,
            ["code_verifier"] = pending.CodeVerifier,
            ["redirect_uri"] = pending.RedirectUri,
            ["grant_type"] = "authorization_code"
        };
        if (!string.IsNullOrWhiteSpace(client.ClientSecret))
            form["client_secret"] = client.ClientSecret;

        var token = await ExchangeTokenAsync(client.TokenUri, form, ResolveEffectiveProjectId(), null, ct);

        await _tokenLock.WaitAsync(ct);
        try
        {
            var tokenJson = JsonSerializer.Serialize(token, new JsonSerializerOptions { WriteIndented = true });
            WriteProtectedFile(TokenFilePath, Secrets.Protect(tokenJson)!);
        }
        finally
        {
            _tokenLock.Release();
        }

        if (stopLoopback)
            StopLoopbackListener();
        return token;
    }

    public async Task RevokeLocalTokensAsync(CancellationToken ct = default)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (File.Exists(TokenFilePath)) File.Delete(TokenFilePath);
            _adcCachedToken = null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Resolves Gemini authentication for either API Key (?key=...) or OAuth Bearer + x-goog-user-project.
    /// </summary>
    public async Task<GeminiAuthHeader> ResolveAuthAsync(
        string? backendType,
        string? backendApiKey,
        CancellationToken ct = default)
    {
        var key = backendApiKey?.Trim();
        var isOAuthBackend = string.Equals(backendType, "gemini_oauth", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(key))
        {
            if (key.StartsWith("ya29.", StringComparison.Ordinal) ||
                key.StartsWith("bearer:", StringComparison.OrdinalIgnoreCase))
            {
                var token = key.StartsWith("bearer:", StringComparison.OrdinalIgnoreCase)
                    ? key[7..].Trim()
                    : key;
                return new GeminiAuthHeader(true, token, ResolveEffectiveProjectId());
            }

            if (TryParseOAuthSpecifier(key, out var useAdcOnly, out var projectOverride))
            {
                return await ResolveOAuthBearerAsync(useAdcOnly, projectOverride, ct);
            }

            if (isOAuthBackend)
            {
                // In gemini_oauth backends, allow putting a raw Project ID cleanly in the key box
                return await ResolveOAuthBearerAsync(useAdcOnly: false, projectOverride: key, ct);
            }

            return new GeminiAuthHeader(false, key, null);
        }

        // Blank ApiKey on gemini or gemini_oauth defaults cleanly to OAuth / ADC
        return await ResolveOAuthBearerAsync(useAdcOnly: false, projectOverride: null, ct);
    }

    private static bool TryParseOAuthSpecifier(string raw, out bool useAdcOnly, out string? projectOverride)
    {
        useAdcOnly = false;
        projectOverride = null;

        if (raw.Equals("oauth", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("oauth:token", StringComparison.OrdinalIgnoreCase))
            return true;

        if (raw.Equals("adc", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("oauth:adc", StringComparison.OrdinalIgnoreCase))
        {
            useAdcOnly = true;
            return true;
        }

        if (raw.StartsWith("oauth:adc:", StringComparison.OrdinalIgnoreCase))
        {
            useAdcOnly = true;
            projectOverride = raw["oauth:adc:".Length..].Trim();
            return true;
        }

        if (raw.StartsWith("adc:", StringComparison.OrdinalIgnoreCase))
        {
            useAdcOnly = true;
            projectOverride = raw[4..].Trim();
            return true;
        }

        if (raw.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = raw["oauth:".Length..].Trim();
            if (rest.StartsWith("project=", StringComparison.OrdinalIgnoreCase))
                rest = rest["project=".Length..].Trim();
            projectOverride = string.IsNullOrWhiteSpace(rest) ? null : rest;
            return true;
        }

        return false;
    }

    private async Task<GeminiAuthHeader> ResolveOAuthBearerAsync(
        bool useAdcOnly,
        string? projectOverride,
        CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!useAdcOnly)
            {
                var saved = LoadSavedToken();
                if (saved != null)
                {
                    if (!string.IsNullOrWhiteSpace(saved.AccessToken) &&
                        saved.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(90))
                    {
                        var proj = ResolveEffectiveProjectId(projectOverride ?? saved.ProjectId);
                        return new GeminiAuthHeader(true, saved.AccessToken, proj);
                    }

                    if (!string.IsNullOrWhiteSpace(saved.RefreshToken))
                    {
                        var client = LoadClientConfig()
                            ?? throw new InvalidOperationException("Google OAuth client configuration is missing; cannot refresh OAuth token.");

                        var form = new Dictionary<string, string>
                        {
                            ["client_id"] = client.ClientId,
                            ["refresh_token"] = saved.RefreshToken,
                            ["grant_type"] = "refresh_token"
                        };
                        if (!string.IsNullOrWhiteSpace(client.ClientSecret))
                            form["client_secret"] = client.ClientSecret;

                        var refreshed = await ExchangeTokenAsync(
                            client.TokenUri, form, ResolveEffectiveProjectId(projectOverride ?? saved.ProjectId), saved.RefreshToken, ct);
                        var refreshedJson = JsonSerializer.Serialize(refreshed, new JsonSerializerOptions { WriteIndented = true });
                        WriteProtectedFile(TokenFilePath, Secrets.Protect(refreshedJson)!);
                        return new GeminiAuthHeader(true, refreshed.AccessToken, ResolveEffectiveProjectId(projectOverride ?? refreshed.ProjectId));
                    }
                }
            }

            var adc = await RefreshAdcTokenLockedAsync(projectOverride, ct);
            if (adc != null)
            {
                return new GeminiAuthHeader(true, adc.AccessToken, ResolveEffectiveProjectId(projectOverride ?? adc.ProjectId));
            }
        }
        finally
        {
            _tokenLock.Release();
        }

        throw new InvalidOperationException(
            "No Google OAuth token or Application Default Credentials found. Authorize via Admin -> Backends -> Google OAuth or run 'gcloud auth application-default login'.");
    }

    private async Task<GoogleOAuthTokenState?> RefreshAdcTokenLockedAsync(string? projectOverride, CancellationToken ct)
    {
        if (_adcCachedToken != null &&
            !string.IsNullOrWhiteSpace(_adcCachedToken.AccessToken) &&
            _adcCachedToken.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(90))
        {
            return _adcCachedToken;
        }

        var adcPath = FindAdcFile();
        if (adcPath == null) return null;

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(adcPath, ct));
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
        if (!string.Equals(type, "authorized_user", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsupported ADC credential type '{type ?? "unknown"}'. Expected 'authorized_user'.");
        }

        var clientId = root.GetProperty("client_id").GetString()!;
        var clientSecret = root.TryGetProperty("client_secret", out var csEl) ? csEl.GetString() : null;
        var refreshToken = root.GetProperty("refresh_token").GetString()!;
        var quotaProject = root.TryGetProperty("quota_project_id", out var qpEl) ? qpEl.GetString() : null;

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        };
        if (!string.IsNullOrWhiteSpace(clientSecret)) form["client_secret"] = clientSecret;

        var refreshed = await ExchangeTokenAsync(DefaultTokenUri, form, projectOverride ?? quotaProject, refreshToken, ct);
        _adcCachedToken = refreshed;
        return refreshed;
    }

    private (bool Available, string? QuotaProjectId) TryReadAdcInfo()
    {
        var adcPath = FindAdcFile();
        if (adcPath == null) return (false, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(adcPath));
            var root = doc.RootElement;
            var quota = root.TryGetProperty("quota_project_id", out var q) ? q.GetString() : null;
            return (true, quota);
        }
        catch
        {
            return (true, null);
        }
    }

    private GoogleOAuthTokenState? LoadSavedToken()
    {
        if (!File.Exists(TokenFilePath)) return null;
        _tokenLock.Wait();
        try
        {
            if (!File.Exists(TokenFilePath)) return null;
            var raw = File.ReadAllText(TokenFilePath);
            var json = Secrets.Unprotect(raw);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<GoogleOAuthTokenState>(json);
        }
        catch (Exception ex)
        {
            _log.LogWarning("[google-oauth] Failed reading token state: {Message}", ex.Message);
            return null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<GoogleOAuthTokenState> ExchangeTokenAsync(
        string tokenUri,
        Dictionary<string, string> form,
        string? projectId,
        string? existingRefreshToken,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenUri)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Google OAuth token exchange failed ({(int)resp.StatusCode}): {ExtractGoogleError(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Token response did not contain access_token.");
        var expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out var secs) ? secs : 3600;
        var refreshToken = root.TryGetProperty("refresh_token", out var rtEl) && !string.IsNullOrWhiteSpace(rtEl.GetString())
            ? rtEl.GetString()
            : existingRefreshToken;
        var scope = root.TryGetProperty("scope", out var scEl) ? scEl.GetString() : null;
        var tokenType = root.TryGetProperty("token_type", out var ttEl) ? (ttEl.GetString() ?? "Bearer") : "Bearer";

        string? email = null;
        if (root.TryGetProperty("id_token", out var idTokEl) && !string.IsNullOrWhiteSpace(idTokEl.GetString()))
            email = TryExtractEmailFromJwtPayload(idTokEl.GetString()!);

        return new GoogleOAuthTokenState
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            TokenType = tokenType,
            Scope = scope,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn)),
            ProjectId = projectId,
            Email = email
        };
    }

    private (int Port, CancellationTokenSource? Cts) StartLoopbackListener()
    {
        StopLoopbackListener();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _loopbackCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token);
                    using var stream = client.GetStream();
                    client.ReceiveTimeout = 10000;

                    var requestTarget = await ReadHttpRequestTargetAsync(stream, cts.Token);
                    if (requestTarget == null) continue;

                    if (requestTarget.StartsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteLoopbackHttpResponseAsync(stream, 204, "No Content", "");
                        continue;
                    }

                    if (!requestTarget.StartsWith("/callback", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteLoopbackHttpResponseAsync(stream, 404, "Not Found", "Not found.");
                        continue;
                    }

                    var qIdx = requestTarget.IndexOf('?');
                    var qs = qIdx >= 0 ? requestTarget[qIdx..] : "";
                    var paramsMap = ParseQueryString(qs);
                    paramsMap.TryGetValue("code", out var code);
                    paramsMap.TryGetValue("state", out var state);
                    paramsMap.TryGetValue("error", out var error);

                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        await WriteLoopbackHttpResponseAsync(stream, 400, "Bad Request",
                            BuildResultHtml(false, $"Google OAuth denied/failed: {error}"));
                        break;
                    }

                    try
                    {
                        await CompleteAuthorizationInternalAsync(code, state, stopLoopback: false, cts.Token);
                        await WriteLoopbackHttpResponseAsync(stream, 200, "OK",
                            BuildResultHtml(true, "Google OAuth connected cleanly to Haven Server CS. You can close this window."));
                        break;
                    }
                    catch (Exception ex)
                    {
                        await WriteLoopbackHttpResponseAsync(stream, 400, "Bad Request",
                            BuildResultHtml(false, ex.Message));
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogDebug("[google-oauth] Loopback listener closed: {Message}", ex.Message);
            }
            finally
            {
                try { listener.Stop(); } catch { }
                Interlocked.CompareExchange(ref _loopbackCts, null, cts);
                try { cts.Dispose(); } catch { }
            }
        });

        return (port, cts);
    }

    private void StopLoopbackListener()
    {
        var old = Interlocked.Exchange(ref _loopbackCts, null);
        if (old != null)
        {
            // Cancel only; the background loopback listener finally block owns Disposal.
            try { old.Cancel(); } catch { }
        }
    }

    private static async Task<string?> ReadHttpRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16384];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read <= 0) break;
            total += read;
            var str = Encoding.ASCII.GetString(buffer, 0, total);
            if (str.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var lineEnd = str.IndexOf("\r\n", StringComparison.Ordinal);
                var firstLine = lineEnd >= 0 ? str[..lineEnd] : str;
                var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return parts.Length >= 2 ? parts[1] : null;
            }
        }
        return null;
    }

    private static async Task WriteLoopbackHttpResponseAsync(NetworkStream stream, int statusCode, string reason, string html)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(html);
        var headers =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes);
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes);
        await stream.FlushAsync();
    }

    public static string BuildResultHtml(bool success, string message)
    {
        var safeMsg = WebUtility.HtmlEncode(message);
        var title = success ? "Google OAuth Connected" : "Google OAuth Error";
        var color = success ? "#22c55e" : "#ef4444";
        return $"<!doctype html><html><head><meta charset=\"utf-8\"><title>{title}</title>" +
               "<style>body{font-family:system-ui,-apple-system,sans-serif;background:#0f172a;color:#f8fafc;display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0}" +
               ".card{max-width:460px;background:#1e293b;border:1px solid #334155;border-radius:12px;padding:24px;box-shadow:0 12px 32px rgba(0,0,0,.35)}" +
               $"h1{{margin:0 0 10px;font-size:18px;color:{color}}}p{{margin:0;color:#cbd5e1;font-size:14px;line-height:1.5}}</style></head>" +
               $"<body><div class=\"card\"><h1>{title}</h1><p>{safeMsg}</p></div></body></html>";
    }

    private void PruneExpiredPending()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _pending)
        {
            if (kv.Value.ExpiresAtUtc < now) _pending.TryRemove(kv.Key, out _);
        }
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = query.TrimStart('?');
        if (string.IsNullOrEmpty(trimmed)) return dict;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0)
            {
                dict[Uri.UnescapeDataString(pair)] = "";
            }
            else
            {
                var k = Uri.UnescapeDataString(pair[..idx].Replace('+', ' '));
                var v = Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
                dict[k] = v;
            }
        }
        return dict;
    }

    private static string Base64UrlRandom(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Base64UrlEncode(bytes);
    }

    private static string ComputeS256CodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string ExtractGoogleError(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("error_description", out var desc)) return desc.GetString() ?? rawBody;
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString() ?? rawBody;
                if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? rawBody;
            }
        }
        catch { }
        return rawBody.Length > 300 ? rawBody[..300] : rawBody;
    }

    private static string? TryExtractEmailFromJwtPayload(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("email", out var em) ? em.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteProtectedFile(string path, string content) =>
        SecretProtector.WriteOwnerOnlyText(path, content);

    public void Dispose()
    {
        StopLoopbackListener();
        _tokenLock.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
