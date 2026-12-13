using Microsoft.AspNetCore.RateLimiting;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using AshServer.AI;
using AshServer.Auth;
using AshServer.Chat;
using AshServer.Data;
using AshServer.Mcp;
using AshServer.Personality;
using AshServer.Plugins;
using AshServer.Service;

namespace AshServer;

public class Program
{
    public static async Task Main(string[] args)
    {
        // Suppress default URL bindings from launchSettings/environment variables to prevent Kestrel override warnings at startup
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);

        // Clean up any leftover .old binaries and temp_update staging folder from a prior OTA restart
        UpdateManager.CleanupPreviousUpdateArtifacts();

        // ── Service management commands ─────────────────────────────────────
        if (args.Length > 0)
        {
            switch (args[0].ToLowerInvariant())
            {
                case "--install-service":
                case "install-service":
                    ServiceInstaller.Install();
                    return;
                case "--uninstall-service":
                case "uninstall-service":
                    ServiceInstaller.Uninstall();
                    return;
                case "--service-status":
                case "service-status":
                    ServiceInstaller.Status();
                    return;
            }
        }

        // Bootstrap appsettings.json from appsettings.json.example if missing
        var appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(appSettingsPath))
        {
            var examplePath = Path.Combine(AppContext.BaseDirectory, "appsettings.json.example");
            if (File.Exists(examplePath))
            {
                try
                {
                    File.Copy(examplePath, appSettingsPath);
                    Console.WriteLine("[startup] Bootstrapped appsettings.json from example template.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[startup] Warning: Failed to copy appsettings.json: {ex.Message}");
                }
            }
        }

        var cwdIsProject = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "haven-server-cs.csproj"));
        var builder = cwdIsProject
            ? WebApplication.CreateBuilder(args)
            : WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = AppContext.BaseDirectory,
                WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
            });

        // Map custom CLI flags to configuration keys
        if (args.Contains("--worker", StringComparer.OrdinalIgnoreCase))
        {
            builder.Configuration["Mode"] = "worker";
        }
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--master", StringComparison.OrdinalIgnoreCase))
            {
                builder.Configuration["Grid:MasterUrl"] = args[i + 1];
            }
            else if (args[i].Equals("--token", StringComparison.OrdinalIgnoreCase))
            {
                builder.Configuration["Grid:PairingToken"] = args[i + 1];
            }
        }

        // ── Native service hosting (auto-detects OS) ─────────────────────────
        builder.Host.UseWindowsService(opts => opts.ServiceName = "haven-server-cs");
        builder.Host.UseSystemd();

        // ── Config ──────────────────────────────────────────────────────────
        // Merge appsettings.json with optional config.json beside the exe
        var configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
        builder.Configuration.AddJsonFile(configPath, optional: true, reloadOnChange: true);

        // Configure Kestrel based on network settings in configuration
        builder.WebHost.ConfigureKestrel(options =>
        {
            var requestedPort = builder.Configuration.GetValue("Port", 18799);
            var port = FindAvailablePort(requestedPort);
            builder.Configuration["Port"] = port.ToString();

            if (port != requestedPort)
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"[startup] Notice: Port {requestedPort} is in use by another process. Auto-binding to available port {port}.");
                Console.ResetColor();
            }
            
            var bindInterface = builder.Configuration["BindInterface"]?.Trim();
            if (!string.IsNullOrEmpty(bindInterface))
            {
                var targetIp = DiscoverInterfaceIp(bindInterface);
                if (targetIp != null)
                {
                    Console.WriteLine($"[startup] BindInterface '{bindInterface}' is configured. Binding Kestrel to: {targetIp}:{port}");
                    StartupBoundSummary = $"{targetIp}:{port} (interface: {bindInterface})";
                    StartupBoundPublicly = !IsPrivateIp(targetIp);
                    StartupLocalIp = targetIp;
                    StartupLocalBaseUrl = $"http://{targetIp}:{port}";
                    options.Listen(targetIp, port);
                    return;
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[startup] ERROR: Configured BindInterface '{bindInterface}' not found or has no active IPv4! Falling back to localhost (127.0.0.1).");
                    Console.ResetColor();
                    StartupBoundSummary = $"127.0.0.1:{port} (fallback)";
                    StartupBoundPublicly = false;
                    StartupLocalIp = System.Net.IPAddress.Loopback;
                    StartupLocalBaseUrl = $"http://127.0.0.1:{port}";
                    options.ListenLocalhost(port);
                    return;
                }
            }

            var meshOnly = builder.Configuration.GetValue("MeshOnly", false) ||
                           builder.Configuration.GetValue("TailscaleOnly", false);
            var preferredMesh = builder.Configuration["MeshProvider"] ?? "auto";

            if (meshOnly)
            {
                var (meshIp, meshProvider) = MeshNetworkService.DiscoverPrimaryMeshIp(preferredMesh);
                if (meshIp != null)
                {
                    Console.WriteLine($"[startup] MeshOnly is enabled ({meshProvider}). Binding Kestrel to Mesh IP {meshIp}:{port} + localhost:{port}");
                    StartupBoundSummary = $"{meshIp}:{port} ({meshProvider}) + 127.0.0.1:{port}";
                    StartupBoundPublicly = false;
                    StartupLocalIp = System.Net.IPAddress.Loopback;
                    StartupLocalBaseUrl = $"http://127.0.0.1:{port}";
                    options.Listen(meshIp, port);
                    options.ListenLocalhost(port);
                    return;
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[startup] ERROR: MeshOnly is enabled, but no active Mesh VPN interface (NetBird/Tailscale/ZeroTier/WireGuard) was found! Falling back to localhost (127.0.0.1) for safety.");
                    Console.ResetColor();
                    StartupBoundSummary = $"127.0.0.1:{port} (mesh fallback)";
                    StartupBoundPublicly = false;
                    StartupLocalIp = System.Net.IPAddress.Loopback;
                    StartupLocalBaseUrl = $"http://127.0.0.1:{port}";
                    options.ListenLocalhost(port);
                    return;
                }
            }

            var host = builder.Configuration.GetValue("Host", "0.0.0.0")?.Trim();

            if (string.IsNullOrWhiteSpace(host) || host == "0.0.0.0" || host == "*" || host.Equals("any", StringComparison.OrdinalIgnoreCase))
            {
                StartupBoundSummary = $"0.0.0.0:{port}";
                StartupBoundPublicly = true;
                StartupLocalIp = System.Net.IPAddress.Loopback;
                StartupLocalBaseUrl = $"http://127.0.0.1:{port}";
                options.ListenAnyIP(port);
            }
            else if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "::1")
            {
                StartupBoundSummary = $"127.0.0.1:{port}";
                StartupBoundPublicly = false;
                StartupLocalIp = System.Net.IPAddress.Loopback;
                StartupLocalBaseUrl = $"http://127.0.0.1:{port}";
                options.ListenLocalhost(port);
            }
            else
            {
                if (System.Net.IPAddress.TryParse(host, out var ip))
                {
                    StartupBoundSummary = $"{ip}:{port}";
                    StartupBoundPublicly = !IsPrivateIp(ip);
                    StartupLocalIp = ip;
                    StartupLocalBaseUrl = $"http://{ip}:{port}";
                    options.Listen(ip, port);
                }
                else
                {
                    // Fallback to ListenAnyIP if host configuration is invalid or unparsed
                    Console.WriteLine($"[startup] Warning: Unrecognized Host config '{host}'. Falling back to ListenAnyIP.");
                    StartupBoundSummary = $"0.0.0.0:{port}";
                    StartupBoundPublicly = true;
                    StartupLocalIp = System.Net.IPAddress.Loopback;
                    StartupLocalBaseUrl = $"http://127.0.0.1:{port}";
                    options.ListenAnyIP(port);
                }
            }
        });

        // Auto-generate a secure JWT secret on first run and persist it to config.json
        // so it survives restarts without requiring manual configuration.
        const string defaultSecretPlaceholder = "CHANGE_THIS_TO_A_RANDOM_SECRET_AT_LEAST_32_CHARS_LONG";
        var jwtSecret = builder.Configuration["Jwt:Secret"] ?? "";
        if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret == defaultSecretPlaceholder || jwtSecret.Length < 32)
        {
            jwtSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
            // Persist to config.json so it is stable across restarts
            var genConfigPath = Path.Combine(AppContext.BaseDirectory, "config.json");
            System.Text.Json.Nodes.JsonObject cfgRoot;
            if (File.Exists(genConfigPath))
            {
                try { cfgRoot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(genConfigPath))!.AsObject(); }
                catch { cfgRoot = new System.Text.Json.Nodes.JsonObject(); }
            }
            else { cfgRoot = new System.Text.Json.Nodes.JsonObject(); }

            if (!cfgRoot.ContainsKey("Jwt")) cfgRoot["Jwt"] = new System.Text.Json.Nodes.JsonObject();
            cfgRoot["Jwt"]!.AsObject()["Secret"] = jwtSecret;
            File.WriteAllText(genConfigPath, cfgRoot.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            builder.Configuration["Jwt:Secret"] = jwtSecret; // sync in-memory config so AuthService uses same key
            Console.WriteLine("[startup] Generated new JWT secret and saved to config.json");
        }

        // ── Services ────────────────────────────────────────────────────────
        var baseRoot = cwdIsProject ? builder.Environment.ContentRootPath : AppContext.BaseDirectory;
        var configuredDb = builder.Configuration["DatabasePath"];
        string dbPath;
        if (!string.IsNullOrWhiteSpace(configuredDb))
        {
            dbPath = Path.IsPathRooted(configuredDb)
                ? configuredDb
                : Path.Combine(baseRoot, configuredDb);
        }
        else
        {
            var legacyDb = Path.Combine(baseRoot, "ash_server.db");
            var modernDb = Path.Combine(baseRoot, "haven_server.db");
            dbPath = File.Exists(legacyDb) && !File.Exists(modernDb) ? legacyDb : modernDb;
        }
        var db = new Database(dbPath);
        db.Initialize();
        builder.Services.AddSingleton(db);

        // ── CLI Command: create-admin ───────────────────────────────────────
        if (args.Length > 0 && (args[0].Equals("create-admin", StringComparison.OrdinalIgnoreCase) || args[0].Equals("--create-admin", StringComparison.OrdinalIgnoreCase)))
        {
            var auth = new AuthService(db, builder.Configuration);
            await CreateAdminCli(args, db, auth);
            return;
        }

        var configuredPersonality = builder.Configuration["PersonalityDir"] ?? "personality";
        var personalityDir = Path.IsPathRooted(configuredPersonality)
            ? configuredPersonality
            : Path.Combine(baseRoot, configuredPersonality);
        if (!Path.IsPathRooted(configuredPersonality) &&
            (!Directory.Exists(personalityDir) || !Directory.EnumerateFiles(personalityDir, "*.md").Any()))
        {
            var binFallback = Path.Combine(AppContext.BaseDirectory, configuredPersonality);
            if (Directory.Exists(binFallback) && Directory.EnumerateFiles(binFallback, "*.md").Any())
                personalityDir = binFallback;
        }
        var personality = new PersonalityLoader(personalityDir);
        personality.Load();
        builder.Services.AddSingleton(personality);
        builder.Services.AddSingleton<GoogleOAuthService>();
        builder.Services.AddSingleton<AgyCliSubsystem>();
        builder.Services.AddSingleton<BackendManager>();
        builder.Services.AddSingleton<SmartAutoRouter>();
        builder.Services.AddSingleton<VoiceService>();
        builder.Services.AddSingleton<HardwareProfiler>();
        builder.Services.AddSingleton<HavenDiffusionService>();
        builder.Services.AddSingleton<HavenHmbService>();
        builder.Services.AddSingleton<HavenModelHubService>();
        builder.Services.AddSingleton<MeshNetworkService>();

        builder.Services.AddSingleton<AshServer.Plugins.PluginManager>();
        builder.Services.AddSingleton<McpManager>();
        builder.Services.AddSingleton<HavenMcpServer>();
        builder.Services.AddSingleton<UpdateManager>();
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddSingleton<RagService>();
        builder.Services.AddSingleton<GridManager>();
        builder.Services.AddSingleton<GridWorkerService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<GridWorkerService>());
        builder.Services.AddSingleton<AshServer.Chat.IdentityResolver>();
        builder.Services.AddSingleton<AshServer.Chat.Discord.DiscordMessageRouter>();
        builder.Services.AddSingleton<AshServer.Middleware.ExternalRateLimiter>();
        builder.Services.AddSingleton<AshServer.Chat.PromptGuard>();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<ChatHandler>();
        builder.Services.AddHostedService<AshServer.Chat.Discord.DiscordBot>();
        builder.Services.AddHostedService<AshServer.Chat.Telegram.TelegramBot>();
        // SlackBot, WhatsAppBot, QR Bridge Supervisor & Proactive Reminder Scheduler
        builder.Services.AddSingleton<AshServer.Chat.Slack.SlackBot>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<AshServer.Chat.Slack.SlackBot>());
        builder.Services.AddSingleton<AshServer.Chat.WhatsApp.WhatsAppBridgeSupervisor>();
        builder.Services.AddSingleton<AshServer.Chat.WhatsApp.WhatsAppBot>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<AshServer.Chat.WhatsApp.WhatsAppBot>());
        builder.Services.AddSingleton<ReminderSchedulerService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReminderSchedulerService>());
        builder.Services.AddHttpClient();

        // ── HTTP API rate limiting ───────────────────────────────────────────
        builder.Services.AddRateLimiter(opts =>
        {
            opts.RejectionStatusCode = 429;
            opts.AddFixedWindowLimiter("api", policy =>
            {
                policy.PermitLimit = builder.Configuration.GetValue("RateLimit:Http:PermitLimit", 60);
                policy.Window = TimeSpan.FromSeconds(
                    builder.Configuration.GetValue("RateLimit:Http:WindowSeconds", 60));
                policy.QueueLimit = 0;
            });
            opts.AddFixedWindowLimiter("auth", policy =>
            {
                policy.PermitLimit = builder.Configuration.GetValue("RateLimit:Auth:PermitLimit", 20);
                policy.Window = TimeSpan.FromSeconds(
                    builder.Configuration.GetValue("RateLimit:Auth:WindowSeconds", 60));
                policy.QueueLimit = 0;
            });
        });

        builder.Services.AddControllers()
            .AddJsonOptions(opts =>
            {
                opts.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower;
            });

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(opts =>
            {
                opts.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
                    ValidateIssuer = false,
                    ValidateAudience = false,
                };
                opts.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async ctx =>
                    {
                        var uidRaw = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                        if (!int.TryParse(uidRaw, out var uid) || uid <= 0)
                        {
                            ctx.Fail("Invalid user identifier claim.");
                            return;
                        }

                        var dbSvc = ctx.HttpContext.RequestServices.GetRequiredService<Database>();
                        var state = await dbSvc.GetUserAuthState(uid);
                        if (state == null)
                        {
                            ctx.Fail("User account no longer exists.");
                            return;
                        }

                        var tvClaim = ctx.Principal?.FindFirstValue("tv");
                        if (!string.IsNullOrEmpty(tvClaim) &&
                            (!int.TryParse(tvClaim, out var tv) || tv != state.TokenVersion))
                        {
                            ctx.Fail("Token has been revoked.");
                            return;
                        }

                        if (ctx.Principal?.Identity is ClaimsIdentity identity)
                        {
                            var existingAdmin = identity.FindFirst("is_admin");
                            if (existingAdmin != null) identity.RemoveClaim(existingAdmin);
                            identity.AddClaim(new Claim("is_admin", state.IsAdmin ? "true" : "false"));
                        }
                    }
                };
            });

        builder.Services.AddAuthorization();

        // ── App ─────────────────────────────────────────────────────────────
        var app = builder.Build();

        var staticFileOptions = new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                    ctx.Context.Response.Headers["Pragma"] = "no-cache";
                    ctx.Context.Response.Headers["Expires"] = "0";
                }
            }
        };

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.UseDefaultFiles();
        app.UseStaticFiles(staticFileOptions);
        app.UseAuthentication();
        app.Use(async (ctx, next) =>
        {
            if (!builder.Configuration.GetValue("RequireAuth", true) &&
                !(ctx.User?.Identity?.IsAuthenticated ?? false))
            {
                var claims = new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "1"),
                    new Claim(ClaimTypes.Name, "local"),
                    new Claim("is_admin", "true"),
                };
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "LocalNoAuth"));
            }
            await next();
        });
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();

        // Initialize MCP servers (non-fatal — server starts even if MCP servers fail)
        var mcpManager = app.Services.GetRequiredService<McpManager>();
        await mcpManager.InitializeAsync();

        // Initialize local Haven Full-Stack engines (attaches to live haven-cpp & haven-diffusion, or launches them cleanly)
        var profiler = app.Services.GetRequiredService<HardwareProfiler>();
        await profiler.InitializeLocalBackendAsync();
        app.Lifetime.ApplicationStopping.Register(() => profiler.StopLocalBackend());

        // Auto-detect Antigravity CLI (agy) and activate optional AGY Subsystem if installed
        var agySubsystem = app.Services.GetRequiredService<AgyCliSubsystem>();
        var havenMcpServer = app.Services.GetRequiredService<HavenMcpServer>();
        StartupLocalBaseUrl = $"http://127.0.0.1:{builder.Configuration.GetValue("Port", 18799)}";
        agySubsystem.AttachHavenMcp(havenMcpServer, () => StartupLocalBaseUrl);
        await agySubsystem.InitializeAsync();
        app.Lifetime.ApplicationStopping.Register(() => agySubsystem.Dispose());

        // ── WebSocket endpoint ──────────────────────────────────────────────
        app.Map("/ws/{sessionId}", async (HttpContext ctx, string sessionId, ChatHandler chat, Database dbSvc) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }

            var requireAuth = builder.Configuration.GetValue("RequireAuth", true);
            int userId = -1;
            string username = "local";

            var ws = await ctx.WebSockets.AcceptWebSocketAsync();

            bool isAdmin = false;
            HashSet<string>? permissions = null;

            if (requireAuth)
            {
                // Read first message — it must be {"token":"..."} within 5s and 16 KB
                const int maxPreAuthBytes = 16 * 1024;
                var buf = new byte[4096];
                WebSocketReceiveResult result;
                using var ms = new MemoryStream();
                using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                authCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    do
                    {
                        result = await ws.ReceiveAsync(buf, authCts.Token);
                        if (result.MessageType == WebSocketMessageType.Close) return;
                        if (ms.Length + result.Count > maxPreAuthBytes)
                        {
                            await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "auth payload too large", CancellationToken.None);
                            return;
                        }
                        ms.Write(buf, 0, result.Count);
                    } while (!result.EndOfMessage);
                }
                catch
                {
                    try { await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "auth timeout", CancellationToken.None); } catch { }
                    return;
                }

                string? jwtToken = null;
                try
                {
                    using var doc = JsonDocument.Parse(ms.ToArray());
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("token", out var t) &&
                        t.ValueKind == JsonValueKind.String)
                        jwtToken = t.GetString();
                }
                catch { }

                if (string.IsNullOrEmpty(jwtToken))
                {
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unauthorized", CancellationToken.None);
                    return;
                }

                string? tokenVersionClaim = null;
                try
                {
                    var tokenHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
                    var principal = tokenHandler.ValidateToken(jwtToken, new TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
                        ValidateIssuer = false,
                        ValidateAudience = false,
                    }, out _);
                    userId = int.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
                    username = principal.FindFirstValue(ClaimTypes.Name)!;
                    tokenVersionClaim = principal.FindFirstValue("tv");
                }
                catch
                {
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unauthorized", CancellationToken.None);
                    return;
                }

                var authState = await dbSvc.GetUserAuthState(userId);
                if (authState == null ||
                    (!string.IsNullOrEmpty(tokenVersionClaim) &&
                     (!int.TryParse(tokenVersionClaim, out var tv) || tv != authState.TokenVersion)))
                {
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unauthorized", CancellationToken.None);
                    return;
                }

                username = authState.Username;
                isAdmin = authState.IsAdmin;
                permissions = isAdmin
                    ? [.. AshServer.Auth.Permissions.All]
                    : await dbSvc.GetUserPermissions(userId);
            }
            else
            {
                // No-auth mode: treat the local connection as having full access
                isAdmin = true;
                permissions = [.. AshServer.Auth.Permissions.All];
            }

            await chat.Handle(ctx, ws, userId, username, isAdmin, permissions);
        });

        // ── Grid Worker WebSocket endpoint ──────────────────────────────────
        app.Map("/api/grid/ws", async (HttpContext ctx, GridManager grid) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var webSocket = await ctx.WebSockets.AcceptWebSocketAsync();
            await grid.HandleWorkerConnectionAsync(webSocket, ctx);
        });

        // ── Fallback: serve chat.html for /chat and / ───────────────────────
        app.MapFallbackToFile("index.html", staticFileOptions);

        var port = builder.Configuration.GetValue("Port", 18799);
        var host = builder.Configuration.GetValue("Host", "0.0.0.0")?.Trim() ?? "0.0.0.0";
        var isMeshOnly = builder.Configuration.GetValue("MeshOnly", false) ||
                         builder.Configuration.GetValue("TailscaleOnly", false);
        var suppressed = builder.Configuration.GetValue("SuppressPublicExposureWarning", false);
        var (detectedMeshIp, detectedMeshProv) = MeshNetworkService.DiscoverPrimaryMeshIp(builder.Configuration["MeshProvider"]);
        var publicIps = MeshNetworkService.DiscoverPublicIps();

        PublicExposureDetected = !suppressed && StartupBoundPublicly && publicIps.Count > 0;
        if (PublicExposureDetected)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            if (detectedMeshIp != null)
            {
                Console.WriteLine($"""

                    ⚠️  SECURITY NOTICE: Public Network Exposure Detected ({publicIps[0]}:{port})
                       Active Mesh VPN detected: {detectedMeshProv} ({detectedMeshIp}), but config.json still binds {StartupBoundSummary}.
                       Enable "MeshOnly": true in config.json (or click "Lock to Mesh + Localhost" in Admin UI) to close public exposure.

                    """);
            }
            else
            {
                Console.WriteLine($"""

                    ⚠️  SECURITY WARNING: Public Network Exposure Detected ({publicIps[0]}:{port})!
                       Your Haven Server CS is listening on {StartupBoundSummary} with a public IP address.
                       We recommend enabling Mesh-Only mode (NetBird / Tailscale / ZeroTier / WireGuard)
                       or setting "Host": "127.0.0.1" in config.json.

                    """);
            }
            Console.ResetColor();
        }

        Console.WriteLine($"""
            ⬡ Haven Server CS v{UpdateManager.CurrentVersion} starting on http://{StartupBoundSummary}
               Database  : {dbPath}
               LLM Engine: {profiler.ActiveLlmEngine} ({profiler.ActiveLlmUrl})
               Diffusion : {profiler.ActiveDiffusionEngine} ({profiler.ActiveDiffusionUrl})
               64-bit HMB: {(string.IsNullOrEmpty(profiler.SharedHmbVaultPath) ? "auto" : profiler.SharedHmbVaultPath)}
               MCP Server: {StartupLocalBaseUrl}/mcp (Streamable HTTP)
               Mesh VPN  : {(detectedMeshIp != null ? $"{detectedMeshProv} ({detectedMeshIp}){(isMeshOnly ? " [Mesh-Only Lock]" : "")}" : "none detected")}
               Docs      : https://haven.barrersoftware.com/docs/
            """);

        app.Run();
    }

    public static DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
    public static bool PublicExposureDetected { get; private set; }
    public static bool StartupBoundPublicly { get; private set; }
    public static string StartupBoundSummary { get; private set; } = "0.0.0.0:18799";
    public static string StartupLocalBaseUrl { get; private set; } = "http://127.0.0.1:18799";
    public static System.Net.IPAddress? StartupLocalIp { get; private set; } = System.Net.IPAddress.Loopback;

    public static bool IsPublicIpExposureDetected(string host)
    {
        // If explicitly binding to loopback only, it is never exposed publicly
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "::1")
        {
            return false;
        }

        // If explicitly binding to a private IP (not wildcard), it is not exposed publicly
        if (System.Net.IPAddress.TryParse(host, out var bindIp))
        {
            if (IsPrivateIp(bindIp)) return false;
        }

        // If wildcard (0.0.0.0 / [::]) or a public IP, scan interfaces for any public IP address
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                
                // Skip loopbacks
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                var ipProps = ni.GetIPProperties();
                foreach (var addr in ipProps.UnicastAddresses)
                {
                    var ip = addr.Address;
                    
                    // Skip IPv6 Link-Local (fe80::) or loopbacks
                    if (ip.IsIPv6LinkLocal || System.Net.IPAddress.IsLoopback(ip)) continue;

                    // If we find any active IP that is NOT private, we have public exposure!
                    if (!IsPrivateIp(ip))
                    {
                        return true;
                    }
                }
            }
        }
        catch { }

        return false;
    }

    public static bool IsPrivateIp(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            int first = bytes[0];
            int second = bytes[1];

            // 10.0.0.0/8
            if (first == 10) return true;
            
            // 172.16.0.0/12
            if (first == 172 && second >= 16 && second <= 31) return true;
            
            // 192.168.0.0/16
            if (first == 192 && second == 168) return true;
            
            // 169.254.0.0/16 (Link-Local)
            if (first == 169 && second == 254) return true;

            // 100.64.0.0/10 (CGNAT / Tailscale)
            if (first == 100 && second >= 64 && second <= 127) return true;
        }
        else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
        }

        return false;
    }

    private static async Task CreateAdminCli(string[] args, Database db, AuthService auth)
    {
        Console.WriteLine("\n🌸 Ash Server — Secure CLI Administrator Bootstrap\n");

        string? username = null;
        string? password = null;
        string? email = null;

        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--username", StringComparison.OrdinalIgnoreCase) || args[i].Equals("-u", StringComparison.OrdinalIgnoreCase))
            {
                username = args[i + 1];
            }
            else if (args[i].Equals("--password", StringComparison.OrdinalIgnoreCase) || args[i].Equals("-p", StringComparison.OrdinalIgnoreCase))
            {
                password = args[i + 1];
            }
            else if (args[i].Equals("--email", StringComparison.OrdinalIgnoreCase) || args[i].Equals("-e", StringComparison.OrdinalIgnoreCase))
            {
                email = args[i + 1];
            }
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            Console.Write("Enter Administrator Username: ");
            username = Console.ReadLine()?.Trim();
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            Console.Write("Enter Administrator Email: ");
            email = Console.ReadLine()?.Trim();
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            password = ReadPasswordSecurely();
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            Console.WriteLine("[error] Username and Password cannot be empty.");
            Environment.Exit(1);
        }

        try
        {
            var existing = await db.GetUserByUsername(username);
            if (existing != null)
            {
                Console.WriteLine($"[error] A user with username '{username}' already exists.");
                Environment.Exit(1);
            }

            var passwordHash = auth.HashPassword(password);
            var user = await db.CreateUser(username, passwordHash, email, isAdmin: true);
            await db.ToggleAdmin(user.Id, true);

            Console.WriteLine($"\n[success] Administrator account '{username}' successfully created and bootstrapped!");
            Console.WriteLine("You can now securely log in to the web interface.\n");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[error] Failed to create admin account: {ex.Message}");
            Environment.Exit(1);
        }
    }

    private static string ReadPasswordSecurely()
    {
        var pass = new StringBuilder();
        ConsoleKeyInfo key;
        Console.Write("Enter Password: ");

        do
        {
            key = Console.ReadKey(true);

            if (key.Key == ConsoleKey.Backspace)
            {
                if (pass.Length > 0)
                {
                    pass.Remove(pass.Length - 1, 1);
                    Console.Write("\b \b");
                }
            }
            else if (key.Key != ConsoleKey.Enter)
            {
                pass.Append(key.KeyChar);
                Console.Write("*");
            }
        } while (key.Key != ConsoleKey.Enter);

        Console.WriteLine();
        return pass.ToString();
    }

    public static System.Net.IPAddress? DiscoverTailscaleIp() =>
        MeshNetworkService.DiscoverPrimaryMeshIp().Ip;

    public static System.Net.IPAddress? DiscoverInterfaceIp(string interfaceName)
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                
                if (ni.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) || 
                    ni.Description.Contains(interfaceName, StringComparison.OrdinalIgnoreCase))
                {
                    var ipProps = ni.GetIPProperties();
                    foreach (var addr in ipProps.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        {
                            return addr.Address;
                        }
                    }
                }
            }
        }
        catch { }

        // Also resolve mesh provider aliases (e.g. "netbird" -> wt0, "tailscale", "zerotier", "wireguard")
        var norm = interfaceName.Trim().ToLowerInvariant();
        if (norm is "netbird" or "tailscale" or "zerotier" or "wireguard" or "mesh")
        {
            var (meshIp, _) = MeshNetworkService.DiscoverPrimaryMeshIp(norm);
            if (meshIp != null) return meshIp;
        }
        return null;
    }

    public static bool IsPortAvailable(int port)
    {
        try
        {
            // 1. Query OS kernel active TCP listener table
            var globalProps = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties();
            var tcpListeners = globalProps.GetActiveTcpListeners();
            if (Array.Exists(tcpListeners, endpoint => endpoint.Port == port))
            {
                return false;
            }

            // 2. Test binding an exclusive socket
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp);
            socket.ExclusiveAddressUse = true;
            socket.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port));

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static int FindAvailablePort(int startingPort)
    {
        for (int port = startingPort; port < startingPort + 30; port++)
        {
            if (IsPortAvailable(port)) return port;
        }
        return startingPort;
    }
}
