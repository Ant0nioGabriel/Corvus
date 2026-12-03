using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "5050";
var adminUser = Environment.GetEnvironmentVariable("CORVUS_ADMIN_USER") ?? "Mestre";
// E-mail da conta do administrador. Se definido, SÓ essa conta é admin (recomendado).
var adminEmail = Environment.GetEnvironmentVariable("CORVUS_ADMIN_EMAIL")?.Trim().ToLowerInvariant();
// Segredo que assina as sessões. Se não for definido, as sessões caem a cada reinício do servidor.
var authSecretText = Environment.GetEnvironmentVariable("CORVUS_AUTH_SECRET");
byte[] authKey;
if (string.IsNullOrWhiteSpace(authSecretText))
{
    authKey = RandomNumberGenerator.GetBytes(32);
    Console.WriteLine("[!] CORVUS_AUTH_SECRET não definida: todos terão que entrar de novo a cada reinício do servidor.");
}
else
{
    authKey = SHA256.HashData(Encoding.UTF8.GetBytes(authSecretText));
}

if (string.IsNullOrWhiteSpace(adminEmail))
{
    Console.WriteLine($"[!] CORVUS_ADMIN_EMAIL não definida: o admin é quem entra com a conta '{adminUser}'. Defina o e-mail para mais segurança.");
}
var failedLogins = new ConcurrentDictionary<string, (int Count, DateTime Since)>();
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

var startedAtUtc = DateTime.UtcNow;
var stateFilePath = Path.Combine(AppContext.BaseDirectory, "corvus-server-state.json");
var stateLock = new object();
var stateFileLock = new object();
var dbWriteChannel = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
_ = Task.Run(async () =>
{
    await foreach (var op in dbWriteChannel.Reader.ReadAllAsync())
    {
        try
        {
            await op();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[!] Falha ao gravar no banco: {ex.Message}");
        }
    }
});

var clients = new ConcurrentDictionary<string, ConnectedClient>();
var directCalls = new Dictionary<string, DirectCallSession>();
var directCallsLock = new SemaphoreSlim(1, 1);
// Canais pertencem ao servidor (persistidos). Se não houver nenhum, cria um padrão de cada tipo.
var textChannels = new List<string>();
var voiceChannels = new List<string>();
const string DefaultTextChannel = "geral";
const string DefaultVoiceChannel = "Sala de voz";
var chatHistory = new List<StoredChatMessage>();
var friendships = new List<StoredFriendship>();
var userProfiles = new Dictionary<string, StoredUserProfile>(StringComparer.OrdinalIgnoreCase);
var persistedServers = new Dictionary<string, StoredServer>(StringComparer.OrdinalIgnoreCase);
var persistedServerMembers = new List<StoredServerMember>();
var channelsLock = new object();
var database = CorvusDatabase.TryCreateFromEnvironment();
long friendshipsVersion = 0;
long channelsVersion = 0;

await InitializePersistenceAsync();
EnsureDefaultChannels();
StartCloudKeepAliveIfConfigured();


// ---------------------------------------------------------------- sessões (login seguro)
static string B64UrlEncode(byte[] data) =>
    Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

static byte[]? B64UrlDecode(string text)
{
    try
    {
        text = text.Replace('-', '+').Replace('_', '/');
        text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
        return Convert.FromBase64String(text);
    }
    catch
    {
        return null;
    }
}

// Token = base64url("<expira>:<usuario>") + "." + base64url(HMAC-SHA256). Dura 30 dias e não precisa de banco.
string CreateSessionToken(string username)
{
    var expires = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
    var payload = B64UrlEncode(Encoding.UTF8.GetBytes($"{expires}:{username}"));
    var signature = B64UrlEncode(HMACSHA256.HashData(authKey, Encoding.UTF8.GetBytes(payload)));
    return $"{payload}.{signature}";
}

string? ValidateSessionToken(string? token)
{
    if (string.IsNullOrWhiteSpace(token))
    {
        return null;
    }

    var parts = token.Split('.');
    if (parts.Length != 2)
    {
        return null;
    }

    var expected = HMACSHA256.HashData(authKey, Encoding.UTF8.GetBytes(parts[0]));
    var given = B64UrlDecode(parts[1]);
    if (given is null || !CryptographicOperations.FixedTimeEquals(expected, given))
    {
        return null;
    }

    var payloadBytes = B64UrlDecode(parts[0]);
    if (payloadBytes is null)
    {
        return null;
    }

    var payload = Encoding.UTF8.GetString(payloadBytes);
    var sep = payload.IndexOf(':');
    if (sep <= 0 ||
        !long.TryParse(payload[..sep], out var expires) ||
        expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
    {
        return null;
    }

    var name = payload[(sep + 1)..];
    lock (stateLock)
    {
        // a conta precisa continuar existindo e ter senha
        return userProfiles.TryGetValue(name, out var profile) && !string.IsNullOrWhiteSpace(profile.PasswordHash)
            ? profile.Username
            : null;
    }
}

bool IsAdminAccount(string username)
{
    lock (stateLock)
    {
        if (!string.IsNullOrWhiteSpace(adminEmail))
        {
            return userProfiles.TryGetValue(username, out var profile) &&
                   !string.IsNullOrWhiteSpace(profile.Email) &&
                   profile.Email.Equals(adminEmail, StringComparison.OrdinalIgnoreCase);
        }
    }

    return username.Equals(adminUser, StringComparison.OrdinalIgnoreCase);
}

bool IsLoginBlocked(string key)
{
    if (!failedLogins.TryGetValue(key, out var entry))
    {
        return false;
    }

    if (DateTime.UtcNow - entry.Since >= TimeSpan.FromMinutes(10))
    {
        failedLogins.TryRemove(key, out _);
        return false;
    }

    return entry.Count >= 8;
}

void RegisterLoginFailure(string key)
{
    if (failedLogins.Count > 200)
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var kvp in failedLogins)
        {
            if (kvp.Value.Since < cutoff)
            {
                failedLogins.TryRemove(kvp.Key, out _);
            }
        }
    }

    failedLogins.AddOrUpdate(
        key,
        (1, DateTime.UtcNow),
        (_, old) => DateTime.UtcNow - old.Since > TimeSpan.FromMinutes(10)
            ? (1, DateTime.UtcNow)
            : (old.Count + 1, old.Since));
}

static string GenerateUniqueUserTagLocked(Dictionary<string, StoredUserProfile> profiles)
{
    var usedTags = profiles.Values
        .Where(p => !string.IsNullOrWhiteSpace(p.UserTag))
        .Select(p => p.UserTag)
        .ToHashSet(StringComparer.Ordinal);

    for (var attempt = 0; attempt < 250; attempt++)
    {
        var candidate = Random.Shared.Next(1000, 10000).ToString("D4");
        if (candidate != "0143" && !usedTags.Contains(candidate))
        {
            return candidate;
        }
    }

    for (var n = 1000; n <= 9999; n++)
    {
        var candidate = n.ToString("D4");
        if (candidate != "0143" && !usedTags.Contains(candidate))
        {
            return candidate;
        }
    }

    return Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
}

app.MapGet("/", () =>
{
    string[] textSnap;
    string[] voiceSnap;
    lock (channelsLock)
    {
        textSnap = textChannels.ToArray();
        voiceSnap = voiceChannels.ToArray();
    }

    int msgCount, friendCount, profileCount;
    lock (stateLock)
    {
        msgCount = chatHistory.Count;
        friendCount = friendships.Count;
        profileCount = userProfiles.Count;
    }

    return Results.Ok(new
    {
        server = "Corvus.Server (SFU WebSocket 24/7)",
        status = "online",
        port,
        uptimeMinutes = Math.Round((DateTime.UtcNow - startedAtUtc).TotalMinutes, 1),
        onlineUsers = clients.Count,
        textChannels = textSnap,
        voiceChannels = voiceSnap,
        storedMessages = msgCount,
        storedFriendships = friendCount,
        storedProfiles = profileCount
    });
});

app.MapGet("/health", () =>
{
    int channelsCount;
    lock (channelsLock)
    {
        channelsCount = textChannels.Count + voiceChannels.Count;
    }

    return Results.Ok(new
    {
        status = "online",
        service = "Corvus.Server",
        onlineUsers = clients.Count,
        channelsCount
    });
});

app.MapMethods("/baixar", new[] { "GET", "HEAD" }, () => Results.Content("""
<!DOCTYPE html>
<html lang="pt-BR">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Baixar Corvus para Windows</title>
  <style>
    body {
      margin: 0;
      min-height: 100vh;
      display: flex;
      align-items: center;
      justify-content: center;
      background: radial-gradient(circle at top, #271927 0%, #17101b 70%);
      color: #f4f4f5;
      font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif;
    }
    .card {
      background: #211725;
      border: 1.5px solid #38253a;
      border-radius: 16px;
      padding: 36px 32px;
      max-width: 420px;
      text-align: center;
      box-shadow: 0 20px 50px rgba(0,0,0,0.55);
    }
    h1 { margin: 0 0 10px; font-size: 28px; color: #f4f4f5; }
    p { margin: 0 0 24px; color: #b5bac1; font-size: 14px; line-height: 1.5; }
    .btn {
      display: inline-block;
      background: #9e293d;
      border: 1px solid #e65b6c;
      color: #ffffff;
      text-decoration: none;
      font-weight: 700;
      font-size: 16px;
      padding: 14px 28px;
      border-radius: 10px;
      transition: transform 0.15s ease, background 0.15s ease;
    }
    .btn:hover { background: #b83249; transform: translateY(-1px); }
    .hint { margin-top: 18px; font-size: 12px; color: #8a7f96; }
  </style>
</head>
<body>
  <div class="card">
    <h1>🐦‍⬛ Corvus</h1>
    <p>Voz, vídeo, transmissão de tela e mensagens diretas em tempo real.<br/>Baixe o instalador, execute e pronto — o Corvus é instalado no seu computador com atalho na Área de Trabalho e no Menu Iniciar.</p>
    <a class="btn" href="/baixar/CorvusSetup.exe">⬇ Baixar CorvusSetup.exe (Windows)</a>
    <div class="hint">Se o Windows mostrar aviso de aplicativo novo, clique em "Mais informações" &rarr; "Executar assim mesmo".</div>
  </div>
</body>
</html>
""", "text/html; charset=utf-8"));

const string GitHubRepoRawBase = "https://github.com/Ant0nioGabriel/Corvus/raw/main";
const string GitHubRawContentBase = "https://raw.githubusercontent.com/Ant0nioGabriel/Corvus/main";

static bool ShouldServeLocalAssets(HttpContext ctx)
{
    if (ctx.Request.Query.ContainsKey("local"))
    {
        return true;
    }

    var env = Environment.GetEnvironmentVariable("CORVUS_SERVE_LOCAL_ASSETS");
    return string.Equals(env, "1", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(env, "true", StringComparison.OrdinalIgnoreCase);
}

static string? ResolveLocalAssetPath(params string[] relativeCandidates)
{
    var roots = new[]
    {
        AppContext.BaseDirectory,
        Directory.GetCurrentDirectory(),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
    };

    foreach (var root in roots)
    {
        foreach (var rel in relativeCandidates)
        {
            var full = Path.Combine(root, rel);
            if (File.Exists(full))
            {
                return full;
            }
        }
    }

    return null;
}

app.MapMethods("/baixar/CorvusSetup.exe", new[] { "GET", "HEAD" }, (HttpContext ctx) =>
{
    if (ShouldServeLocalAssets(ctx))
    {
        var installerPath = ResolveLocalAssetPath(
            "CorvusSetup.exe",
            Path.Combine("publish", "CorvusSetup.exe"),
            Path.Combine("Releases", "Corvus-win-Setup.exe"),
            Path.Combine("releases", "Corvus-win-Setup.exe"));
        if (installerPath is not null)
        {
            return Results.File(
                installerPath,
                "application/vnd.microsoft.portable-executable",
                "CorvusSetup.exe",
                enableRangeProcessing: true);
        }
    }

    // Fallback para o CDN do GitHub em hospedagens com franquia de banda limitada (ex: Render/Railway)
    return Results.Redirect($"{GitHubRepoRawBase}/publish/CorvusSetup.exe");
});

// Mantém links antigos funcionando.
app.MapMethods("/baixar/Corvus.exe", new[] { "GET", "HEAD" }, () => Results.Redirect("/baixar/CorvusSetup.exe"));

// Feed de atualização automática (Velopack): serve local no túnel quando CORVUS_SERVE_LOCAL_ASSETS=1, ou redireciona ao GitHub
app.MapMethods("/updates/{fileName}", new[] { "GET", "HEAD" }, (string fileName, HttpContext ctx) =>
{
    var safeName = Path.GetFileName(fileName);
    if (string.IsNullOrWhiteSpace(safeName))
    {
        return Results.NotFound();
    }

    if (ShouldServeLocalAssets(ctx))
    {
        var filePath = ResolveLocalAssetPath(
            Path.Combine("updates", safeName),
            Path.Combine("Releases", safeName),
            Path.Combine("releases", safeName));
        if (filePath is not null)
        {
            var contentType = safeName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? "application/json"
                : "application/octet-stream";
            return Results.File(filePath, contentType, safeName, enableRangeProcessing: true);
        }
    }

    var targetUrl = safeName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    safeName.Equals("RELEASES", StringComparison.OrdinalIgnoreCase)
        ? $"{GitHubRawContentBase}/releases/{Uri.EscapeDataString(safeName)}"
        : $"{GitHubRepoRawBase}/releases/{Uri.EscapeDataString(safeName)}";
    return Results.Redirect(targetUrl);
});

const int PasswordIterations = 100_000;

static string HashPassword(string password)
{
    var salt = RandomNumberGenerator.GetBytes(16);
    var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);
    return $"pbkdf2${PasswordIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
}

// Aceita o formato novo (PBKDF2 com salt) e o antigo (SHA-256 simples), sinalizando a migração do antigo.
static bool VerifyPassword(string password, string stored, out bool needsRehash)
{
    needsRehash = false;
    if (stored.StartsWith("pbkdf2$", StringComparison.Ordinal))
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    var legacy = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
    if (CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(legacy), Encoding.ASCII.GetBytes(stored.ToUpperInvariant())))
    {
        needsRehash = true;
        return true;
    }

    return false;
}

app.MapPost("/auth/register", async (HttpContext ctx) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = doc.RootElement;
        var email = root.TryGetProperty("email", out var emProp) ? emProp.GetString()?.Trim().ToLowerInvariant() ?? "" : "";
        var username = root.TryGetProperty("username", out var usProp) ? usProp.GetString()?.Trim() ?? "" : "";
        var password = root.TryGetProperty("password", out var pwProp) ? pwProp.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || !email.Contains('.'))
        {
            return Results.Json(new { ok = false, message = "Informe um endereço de e-mail válido." });
        }

        if (string.IsNullOrWhiteSpace(username) || username.Length < 2)
        {
            return Results.Json(new { ok = false, message = "O nome de usuário deve ter pelo menos 2 caracteres." });
        }

        if (string.IsNullOrWhiteSpace(password) ||
            password.Length < 8 ||
            !password.Any(char.IsUpper) ||
            !password.Any(ch => !char.IsLetterOrDigit(ch)))
        {
            return Results.Json(new
            {
                ok = false,
                message = "A senha deve ter no mínimo 8 caracteres, com pelo menos 1 letra maiúscula e 1 caractere especial."
            });
        }

        var passwordHash = HashPassword(password);
        StoredUserProfile createdProfile;
        StoredUserProfile? previousProfile;

        lock (stateLock)
        {
            var emailOwner = userProfiles.Values.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.Email) &&
                p.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

            if (emailOwner is not null && !emailOwner.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(new { ok = false, message = "Este e-mail já está vinculado a outra conta." });
            }

            static string NormalizeHandle(string u) =>
                new string((u ?? "").Trim().ToLowerInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray());

            var normalizedNew = NormalizeHandle(username);
            var handleOwner = userProfiles.Values.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.PasswordHash) &&
                NormalizeHandle(p.Username) == normalizedNew);

            if ((userProfiles.TryGetValue(username, out var existingUser) &&
                 !string.IsNullOrWhiteSpace(existingUser.PasswordHash)) ||
                handleOwner is not null)
            {
                return Results.Json(new { ok = false, message = "Este nome de usuário já está em uso." });
            }

            var generatedTag = GenerateUniqueUserTagLocked(userProfiles);

            previousProfile = existingUser;
            createdProfile = new StoredUserProfile
            {
                Username = username,
                Email = email,
                PasswordHash = passwordHash,
                CustomStatus = existingUser?.CustomStatus ?? "Disponível nas Sombras",
                AvatarBase64 = existingUser?.AvatarBase64,
                UserId = string.IsNullOrWhiteSpace(existingUser?.UserId) ? Guid.NewGuid().ToString("N") : existingUser.UserId,
                UserTag = string.IsNullOrWhiteSpace(existingUser?.UserTag) ? generatedTag : existingUser.UserTag
            };
            userProfiles[username] = createdProfile;
        }

        if (database is not null)
        {
            try
            {
                await database.UpsertUserAsync(createdProfile);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[!] Falha ao gravar conta '{username}' no banco: {ex.Message}");
                lock (stateLock)
                {
                    if (previousProfile is null)
                    {
                        userProfiles.Remove(username);
                    }
                    else
                    {
                        userProfiles[username] = previousProfile;
                    }
                }

                return Results.Json(new { ok = false, message = "Não foi possível salvar a conta agora. Tente novamente em instantes." });
            }
        }
        else
        {
            SaveServerState();
        }

        return Results.Json(new
        {
            ok = true,
            username = createdProfile.Username,
            email = createdProfile.Email,
            userId = createdProfile.UserId,
            userTag = createdProfile.UserTag,
            customStatus = createdProfile.CustomStatus,
            avatarBase64 = createdProfile.AvatarBase64,
            token = CreateSessionToken(createdProfile.Username),
            message = "Conta criada com sucesso!"
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, message = $"Erro ao criar conta: {ex.Message}" });
    }
});

app.MapPost("/auth/login", async (HttpContext ctx) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = doc.RootElement;
        var emailOrUser = root.TryGetProperty("email", out var emProp) ? emProp.GetString()?.Trim() ?? "" : "";
        var password = root.TryGetProperty("password", out var pwProp) ? pwProp.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(emailOrUser) || string.IsNullOrWhiteSpace(password))
        {
            return Results.Json(new { ok = false, message = "Preencha seu e-mail e sua senha." });
        }

        var throttleKey = emailOrUser.ToLowerInvariant();
        if (IsLoginBlocked(throttleKey))
        {
            return Results.Json(new { ok = false, message = "Muitas tentativas erradas. Aguarde alguns minutos e tente de novo." });
        }

        StoredUserProfile? matchedProfile = null;

        lock (stateLock)
        {
            matchedProfile = userProfiles.Values.FirstOrDefault(p =>
                (!string.IsNullOrWhiteSpace(p.Email) && p.Email.Equals(emailOrUser, StringComparison.OrdinalIgnoreCase)) ||
                p.Username.Equals(emailOrUser, StringComparison.OrdinalIgnoreCase));
        }

        if (matchedProfile is null || string.IsNullOrWhiteSpace(matchedProfile.PasswordHash))
        {
            RegisterLoginFailure(throttleKey);
            return Results.Json(new { ok = false, message = "Conta não encontrada. Crie sua conta na aba 'Criar Conta'." });
        }

        if (!VerifyPassword(password, matchedProfile.PasswordHash, out var needsRehash))
        {
            RegisterLoginFailure(throttleKey);
            return Results.Json(new { ok = false, message = "E-mail ou senha incorretos." });
        }

        failedLogins.TryRemove(throttleKey, out _);

        if (needsRehash || string.IsNullOrWhiteSpace(matchedProfile.UserId) || string.IsNullOrWhiteSpace(matchedProfile.UserTag))
        {
            var newHash = needsRehash ? HashPassword(password) : matchedProfile.PasswordHash;
            string updatedUsername, updatedHash, updatedUserId, updatedUserTag;
            lock (stateLock)
            {
                if (needsRehash)
                {
                    matchedProfile.PasswordHash = newHash;
                }
                if (string.IsNullOrWhiteSpace(matchedProfile.UserId))
                {
                    matchedProfile.UserId = Guid.NewGuid().ToString("N");
                }
                if (string.IsNullOrWhiteSpace(matchedProfile.UserTag))
                {
                    matchedProfile.UserTag = GenerateUniqueUserTagLocked(userProfiles);
                }

                // Sincroniza também se outro objeto de perfil foi substituído durante o hashing PBKDF2
                if (userProfiles.TryGetValue(matchedProfile.Username, out var currentProfile) &&
                    !ReferenceEquals(currentProfile, matchedProfile))
                {
                    currentProfile.PasswordHash = matchedProfile.PasswordHash;
                    if (string.IsNullOrWhiteSpace(currentProfile.UserId)) currentProfile.UserId = matchedProfile.UserId;
                    if (string.IsNullOrWhiteSpace(currentProfile.UserTag)) currentProfile.UserTag = matchedProfile.UserTag;
                    matchedProfile = currentProfile;
                }

                updatedUsername = matchedProfile.Username;
                updatedHash = matchedProfile.PasswordHash;
                updatedUserId = matchedProfile.UserId;
                updatedUserTag = matchedProfile.UserTag;
            }

            if (database is not null)
            {
                RunDatabaseWrite("credenciais", () => database.UpdateAuthCredentialsAsync(updatedUsername, updatedHash, updatedUserId, updatedUserTag));
            }
            else
            {
                SaveServerState();
            }
        }

        return Results.Json(new
        {
            ok = true,
            username = matchedProfile.Username,
            email = matchedProfile.Email,
            userId = matchedProfile.UserId,
            userTag = matchedProfile.UserTag,
            customStatus = matchedProfile.CustomStatus,
            avatarBase64 = matchedProfile.AvatarBase64,
            token = CreateSessionToken(matchedProfile.Username),
            message = "Login realizado com sucesso!"
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, message = $"Erro ao fazer login: {ex.Message}" });
    }
});

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }

    // Só entra quem fez login: o nome vem do token assinado pelo servidor, nunca da URL.
    var username = ValidateSessionToken(context.Request.Query["token"].FirstOrDefault());
    if (username is null)
    {
        context.Response.StatusCode = 401;
        await context.Response.WriteAsync("Sessão inválida ou expirada. Faça login novamente.");
        return;
    }

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    var clientId = Guid.NewGuid().ToString("N")[..8];

    var isAdmin = IsAdminAccount(username);
    var role = isAdmin ? "Mestre (Admin)" : "Acólito";

    string customStatus = "";
    string? avatarBase64 = null;
    lock (stateLock)
    {
        if (userProfiles.TryGetValue(username, out var savedProfile))
        {
            customStatus = savedProfile.CustomStatus;
            avatarBase64 = savedProfile.AvatarBase64;
        }
    }

    var forwardedFor = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();
    var remoteIp = !string.IsNullOrWhiteSpace(forwardedFor)
        ? forwardedFor.Split(',')[0].Trim()
        : context.Connection.RemoteIpAddress?.ToString();

    var client = new ConnectedClient
    {
        Id = clientId,
        Username = username,
        Role = role,
        Channel = "",
        CustomStatus = customStatus,
        AvatarBase64 = avatarBase64,
        RemoteIpAddress = remoteIp,
        Socket = ws
    };

    lock (stateLock)
    {
        foreach (var m in persistedServerMembers)
        {
            if (m.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
            {
                client.JoinedServers.Add(m.ServerId);
            }
        }
    }

    clients[clientId] = client;
    Console.WriteLine($"[+] {client.Username} ({client.Role}) entrou em '{client.Channel}'");

    var lastMsgId = context.Request.Query["lastMsgId"].FirstOrDefault();

    await BroadcastRoomStateAsync();
    await BroadcastFriendsStateToAllAsync();
    await SendJoinedServersToClientAsync(client);
    await SendChatHistoryToClientAsync(client, lastMsgId: lastMsgId);

    const int MaxWsMessageBytes = 12 * 1024 * 1024;
    var rentBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

    try
    {
        while (ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(rentBuffer), CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            byte[] messageBytes;
            if (result.EndOfMessage)
            {
                if (result.Count == 0)
                {
                    continue;
                }
                messageBytes = new byte[result.Count];
                Buffer.BlockCopy(rentBuffer, 0, messageBytes, 0, result.Count);
            }
            else
            {
                using var ms = new MemoryStream(Math.Min(result.Count * 2, 256 * 1024));
                ms.Write(rentBuffer, 0, result.Count);
                var tooBig = false;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(rentBuffer), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    if (ms.Length + result.Count > MaxWsMessageBytes)
                    {
                        tooBig = true;
                        break;
                    }
                    ms.Write(rentBuffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (tooBig)
                {
                    try
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Payload excede o limite permitido.", CancellationToken.None);
                    }
                    catch { }
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                messageBytes = ms.ToArray();
                if (messageBytes.Length == 0)
                {
                    continue;
                }
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var json = Encoding.UTF8.GetString(messageBytes);
                await HandleControlMessageAsync(client, json);
            }
            else if (result.MessageType == WebSocketMessageType.Binary && messageBytes.Length > 1)
            {
                // Byte 0: 1 = Tela (JPEG), 2 = Áudio Tela (PCM), 3/5 = Voz PCM, 4 = Câmera (JPEG), 6/7 = Voz Opus, 8 = Áudio Tela Opus
                ForwardMediaToChannelAsync(client, messageBytes);
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[!] Conexão encerrada com {client.Username}: {ex.Message}");
    }
    finally
    {
        ArrayPool<byte>.Shared.Return(rentBuffer);
        clients.TryRemove(clientId, out _);
        await CleanupDirectCallsAsync(client);
        Console.WriteLine($"[-] {client.Username} saiu.");
        await BroadcastRoomStateAsync();
        await BroadcastFriendsStateToAllAsync();
    }
});

app.Run();

async Task HandleControlMessageAsync(ConnectedClient sender, string json)
{
    try
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.GetProperty("type").GetString();

        switch (type)
        {
            case "update_profile":
            {
                var customStatus = root.TryGetProperty("customStatus", out var csProp) && csProp.ValueKind == JsonValueKind.String
                    ? csProp.GetString()?.Trim() ?? ""
                    : sender.CustomStatus;
                if (root.TryGetProperty("avatarBase64", out var avProp))
                {
                    if (avProp.ValueKind == JsonValueKind.String)
                    {
                        var avStr = avProp.GetString();
                        sender.AvatarBase64 = string.IsNullOrWhiteSpace(avStr) ? null : avStr;
                    }
                    else if (avProp.ValueKind == JsonValueKind.Null)
                    {
                        sender.AvatarBase64 = null;
                    }
                }

                sender.CustomStatus = customStatus;

                lock (stateLock)
                {
                    userProfiles.TryGetValue(sender.Username, out var existingProfile);
                    userProfiles[sender.Username] = new StoredUserProfile
                    {
                        Username = sender.Username,
                        Email = existingProfile?.Email ?? "",
                        PasswordHash = existingProfile?.PasswordHash ?? "",
                        CustomStatus = sender.CustomStatus,
                        AvatarBase64 = sender.AvatarBase64,
                        UserId = existingProfile?.UserId ?? "",
                        UserTag = existingProfile?.UserTag ?? ""
                    };
                }
                PersistProfile(sender.Username, sender.CustomStatus, sender.AvatarBase64);
                await BroadcastRoomStateAsync();
                await BroadcastFriendsStateToAllAsync();
                break;
            }

            case "friend_request":
            {
                var targetUsername = root.TryGetProperty("targetUser", out var targetProp)
                    ? targetProp.GetString()?.Trim()
                    : null;

                if (string.IsNullOrWhiteSpace(targetUsername))
                {
                    break;
                }

                if (targetUsername.Equals(sender.Username, StringComparison.OrdinalIgnoreCase))
                {
                    await SendJsonAsync(sender, new
                    {
                        type = "friend_request_result",
                        ok = false,
                        targetUser = targetUsername,
                        message = "Você não pode adicionar a si mesmo."
                    });
                    break;
                }

                string? canonicalTarget = null;
                string feedbackMsg = string.Empty;
                bool requestOk = true;
                bool stateChanged = false;

                lock (stateLock)
                {
                    var matchedProfile = userProfiles.Values.FirstOrDefault(p =>
                        p.Username.Equals(targetUsername, StringComparison.OrdinalIgnoreCase));
                    var matchedClient = clients.Values.FirstOrDefault(c =>
                        c.Username.Equals(targetUsername, StringComparison.OrdinalIgnoreCase));

                    if (matchedProfile is null && matchedClient is null)
                    {
                        requestOk = false;
                        feedbackMsg = "Este usuário não existe.";
                    }
                    else
                    {
                        canonicalTarget = matchedProfile?.Username ?? matchedClient!.Username;
                        var existing = friendships.FirstOrDefault(f =>
                            (f.Requester.Equals(sender.Username, StringComparison.OrdinalIgnoreCase) &&
                             f.Addressee.Equals(canonicalTarget, StringComparison.OrdinalIgnoreCase)) ||
                            (f.Requester.Equals(canonicalTarget, StringComparison.OrdinalIgnoreCase) &&
                             f.Addressee.Equals(sender.Username, StringComparison.OrdinalIgnoreCase)));

                        if (existing is null)
                        {
                            friendships.Add(new StoredFriendship
                            {
                                Requester = sender.Username,
                                Addressee = canonicalTarget,
                                Status = "pending"
                            });
                            stateChanged = true;
                            feedbackMsg = $"✓ Pedido de amizade enviado para {canonicalTarget}!";
                        }
                        else if (existing.Status == "pending" &&
                                 existing.Requester.Equals(canonicalTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            // Se a outra pessoa já tinha enviado pedido para mim, aceita automaticamente!
                            existing.Status = "accepted";
                            stateChanged = true;
                            feedbackMsg = $"✓ Agora você e {canonicalTarget} são amigos!";
                        }
                        else if (existing.Status == "accepted")
                        {
                            feedbackMsg = $"Você e {canonicalTarget} já são amigos.";
                        }
                        else
                        {
                            feedbackMsg = $"Pedido de amizade para {canonicalTarget} já está pendente.";
                        }
                    }
                }

                if (stateChanged)
                {
                    PersistFriendships();
                    await BroadcastFriendsStateToAllAsync();
                }

                await SendJsonAsync(sender, new
                {
                    type = "friend_request_result",
                    ok = requestOk,
                    targetUser = canonicalTarget ?? targetUsername,
                    message = feedbackMsg
                });
                break;
            }

            case "friend_response":
            {
                var requesterUsername = root.TryGetProperty("targetUser", out var targetProp)
                    ? targetProp.GetString()?.Trim()
                    : null;
                var accept = root.TryGetProperty("accept", out var accProp) && accProp.GetBoolean();

                if (string.IsNullOrWhiteSpace(requesterUsername))
                {
                    break;
                }

                lock (stateLock)
                {
                    var existing = friendships.FirstOrDefault(f =>
                        (f.Requester.Equals(requesterUsername, StringComparison.OrdinalIgnoreCase) &&
                         f.Addressee.Equals(sender.Username, StringComparison.OrdinalIgnoreCase)) ||
                        (f.Requester.Equals(sender.Username, StringComparison.OrdinalIgnoreCase) &&
                         f.Addressee.Equals(requesterUsername, StringComparison.OrdinalIgnoreCase)));

                    if (existing is not null)
                    {
                        // Somente o destinatário pode aceitar um pedido pendente; o remetente só pode cancelar
                        if (accept && existing.Addressee.Equals(sender.Username, StringComparison.OrdinalIgnoreCase))
                        {
                            existing.Status = "accepted";
                        }
                        else if (!accept)
                        {
                            friendships.Remove(existing);
                        }
                    }
                }

                PersistFriendships();
                await BroadcastFriendsStateToAllAsync();
                break;
            }

            case "friend_remove":
            {
                var targetUsername = root.TryGetProperty("targetUser", out var targetProp)
                    ? targetProp.GetString()?.Trim()
                    : null;

                if (string.IsNullOrWhiteSpace(targetUsername))
                {
                    break;
                }

                lock (stateLock)
                {
                    friendships.RemoveAll(f =>
                        (f.Requester.Equals(sender.Username, StringComparison.OrdinalIgnoreCase) &&
                         f.Addressee.Equals(targetUsername, StringComparison.OrdinalIgnoreCase)) ||
                        (f.Requester.Equals(targetUsername, StringComparison.OrdinalIgnoreCase) &&
                         f.Addressee.Equals(sender.Username, StringComparison.OrdinalIgnoreCase)));
                }

                PersistFriendships();
                await BroadcastFriendsStateToAllAsync();
                break;
            }

            case "direct_call_request":
            {
                var targetUsername = root.TryGetProperty("targetUser", out var targetProperty)
                    ? targetProperty.GetString()?.Trim()
                    : null;
                var callId = Guid.NewGuid().ToString("N");
                ConnectedClient? target = null;
                string? failure = null;

                await directCallsLock.WaitAsync();
                try
                {
                    target = clients.Values.FirstOrDefault(client =>
                        !client.Id.Equals(sender.Id, StringComparison.Ordinal) &&
                        client.Username.Equals(targetUsername, StringComparison.OrdinalIgnoreCase));

                    if (target is null)
                    {
                        failure = "Esse amigo não está conectado a este servidor.";
                    }
                    else if (sender.PendingCallId is not null || sender.ActiveCallId is not null ||
                             target.PendingCallId is not null || target.ActiveCallId is not null)
                    {
                        failure = "Você ou esse amigo já está em outra ligação.";
                    }
                    else
                    {
                        directCalls[callId] = new DirectCallSession
                        {
                            Id = callId,
                            Caller = sender,
                            Callee = target
                        };
                        sender.PendingCallId = callId;
                        target.PendingCallId = callId;
                    }
                }
                finally
                {
                    directCallsLock.Release();
                }

                if (failure is not null)
                {
                    await SendDirectCallSignalAsync(sender, "direct_call_failed", callId, message: failure);
                    break;
                }

                await SendDirectCallSignalAsync(sender, "direct_call_ringing", callId, target!.Username);
                await SendDirectCallSignalAsync(target!, "direct_call_incoming", callId, sender.Username);
                break;
            }

            case "direct_call_accept":
            {
                var callId = root.TryGetProperty("callId", out var callProperty)
                    ? callProperty.GetString()
                    : null;
                DirectCallSession? session = null;
                await directCallsLock.WaitAsync();
                try
                {
                    if (callId is not null &&
                        directCalls.TryGetValue(callId, out var pendingCall) &&
                        !pendingCall.IsActive &&
                        pendingCall.Callee.Id.Equals(sender.Id, StringComparison.Ordinal))
                    {
                        session = pendingCall;
                        session.IsActive = true;
                        session.Caller.PendingCallId = null;
                        session.Callee.PendingCallId = null;
                        session.Caller.ActiveCallId = callId;
                        session.Callee.ActiveCallId = callId;
                        session.Caller.Channel = $"direct-call:{callId}";
                        session.Callee.Channel = $"direct-call:{callId}";
                        session.Caller.IsStreaming = false;
                        session.Callee.IsStreaming = false;
                        session.Caller.IsWatchingStream = false;
                        session.Callee.IsWatchingStream = false;
                        session.Caller.IsSpeaking = false;
                        session.Callee.IsSpeaking = false;
                    }
                }
                finally
                {
                    directCallsLock.Release();
                }

                if (session is null)
                {
                    await SendDirectCallSignalAsync(sender, "direct_call_failed",
                        callId ?? "", message: "Essa ligação não está mais disponível.");
                    break;
                }

                await BroadcastRoomStateAsync();
                await BroadcastFriendsStateToAllAsync();
                await SendDirectCallSignalAsync(session.Caller, "direct_call_connected", session.Id, session.Callee.Username);
                await SendDirectCallSignalAsync(session.Callee, "direct_call_connected", session.Id, session.Caller.Username);
                break;
            }

            case "direct_call_decline":
            case "direct_call_cancel":
            {
                var callId = root.TryGetProperty("callId", out var callProperty)
                    ? callProperty.GetString()
                    : null;
                DirectCallSession? session = null;
                await directCallsLock.WaitAsync();
                try
                {
                    if (callId is not null &&
                        directCalls.TryGetValue(callId, out var pendingCall) &&
                        !pendingCall.IsActive &&
                        (pendingCall.Caller.Id.Equals(sender.Id, StringComparison.Ordinal) ||
                         pendingCall.Callee.Id.Equals(sender.Id, StringComparison.Ordinal)))
                    {
                        session = pendingCall;
                        directCalls.Remove(callId);
                        session.Caller.PendingCallId = null;
                        session.Callee.PendingCallId = null;
                    }
                }
                finally
                {
                    directCallsLock.Release();
                }

                if (session is not null)
                {
                    if (type == "direct_call_decline")
                    {
                        await SendDirectCallSignalAsync(
                            session.Caller, "direct_call_declined", session.Id, session.Callee.Username);
                    }
                    else
                    {
                        await SendDirectCallSignalAsync(
                            session.Callee, "direct_call_cancelled", session.Id, session.Caller.Username);
                    }
                }
                break;
            }

            case "direct_call_end":
            {
                var callId = root.TryGetProperty("callId", out var callProperty)
                    ? callProperty.GetString()
                    : null;
                DirectCallSession? session = null;
                await directCallsLock.WaitAsync();
                try
                {
                    if (callId is not null &&
                        directCalls.TryGetValue(callId, out var activeCall) &&
                        activeCall.IsActive &&
                        (activeCall.Caller.Id.Equals(sender.Id, StringComparison.Ordinal) ||
                         activeCall.Callee.Id.Equals(sender.Id, StringComparison.Ordinal)))
                    {
                        session = activeCall;
                        directCalls.Remove(callId);
                        ClearDirectCallState(session);
                    }
                }
                finally
                {
                    directCallsLock.Release();
                }

                if (session is not null)
                {
                    var peer = session.Caller.Id.Equals(sender.Id, StringComparison.Ordinal)
                        ? session.Callee
                        : session.Caller;
                    await SendDirectCallSignalAsync(sender, "direct_call_ended", session.Id, peer.Username);
                    await SendDirectCallSignalAsync(peer, "direct_call_ended", session.Id, sender.Username);
                    await BroadcastRoomStateAsync();
                    await BroadcastFriendsStateToAllAsync();
                }
                break;
            }

            case "join_channel":
            {
                var joinChannel = root.GetProperty("channel").GetString()?.Trim();
                if (string.IsNullOrEmpty(joinChannel) ||
                    joinChannel.StartsWith("direct-call:", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                string? canonicalChannel = null;
                lock (channelsLock)
                {
                    canonicalChannel = voiceChannels.FirstOrDefault(
                        c => c.Equals(joinChannel, StringComparison.OrdinalIgnoreCase));
                }

                if (string.IsNullOrEmpty(canonicalChannel))
                {
                    break;
                }

                // Se estava em chamada direta, encerra a sessão antes de entrar na sala de voz
                if (!string.IsNullOrWhiteSpace(sender.ActiveCallId) ||
                    !string.IsNullOrWhiteSpace(sender.PendingCallId) ||
                    sender.Channel.StartsWith("direct-call:", StringComparison.Ordinal))
                {
                    await CleanupDirectCallsAsync(sender);
                }

                sender.Channel = canonicalChannel;
                sender.IsStreaming = false;
                sender.IsWatchingStream = false;
                sender.WatchingStreamerUsername = null;
                sender.IsSpeaking = false;
                sender.IsCameraOn = false;
                Console.WriteLine($"[>] {sender.Username} mudou para '{sender.Channel}'");
                await BroadcastRoomStateAsync();
                await BroadcastFriendsStateToAllAsync();
                break;
            }

            case "leave_voice_call":
            {
                if (!string.IsNullOrWhiteSpace(sender.ActiveCallId) ||
                    !string.IsNullOrWhiteSpace(sender.PendingCallId) ||
                    sender.Channel.StartsWith("direct-call:", StringComparison.Ordinal))
                {
                    await CleanupDirectCallsAsync(sender);
                }

                sender.Channel = "";
                sender.IsStreaming = false;
                sender.IsWatchingStream = false;
                sender.WatchingStreamerUsername = null;
                sender.IsSpeaking = false;
                sender.IsCameraOn = false;
                Console.WriteLine($"[<] {sender.Username} saiu da chamada.");
                await BroadcastRoomStateAsync();
                await BroadcastFriendsStateToAllAsync();
                break;
            }

            case "stream_status":
                sender.IsStreaming = root.GetProperty("isStreaming").GetBoolean();
                if (!sender.IsStreaming)
                {
                    foreach (var c in clients.Values.Where(c => c.Channel.Equals(sender.Channel, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (string.Equals(c.WatchingStreamerUsername, sender.Username, StringComparison.OrdinalIgnoreCase) ||
                            !clients.Values.Any(other => other.Channel.Equals(sender.Channel, StringComparison.OrdinalIgnoreCase) && other.IsStreaming))
                        {
                            c.IsWatchingStream = false;
                            c.WatchingStreamerUsername = null;
                        }
                    }
                }
                else if (sender.Channel.StartsWith("direct-call:", StringComparison.Ordinal))
                {
                    // Em chamadas diretas entre amigos, habilita automaticamente a recepção de tela para o par!
                    foreach (var c in clients.Values.Where(c => c.Channel.Equals(sender.Channel, StringComparison.OrdinalIgnoreCase) && c.Id != sender.Id))
                    {
                        c.IsWatchingStream = true;
                        c.WatchingStreamerUsername = sender.Username;
                    }
                }
                Console.WriteLine($"[🖥️] {sender.Username} transmissão ativa = {sender.IsStreaming}");
                await BroadcastRoomStateAsync();
                break;

            case "watch_stream":
                sender.IsWatchingStream = root.GetProperty("watching").GetBoolean();
                sender.WatchingStreamerUsername = sender.IsWatchingStream &&
                                                  root.TryGetProperty("streamer", out var streamerProp) &&
                                                  streamerProp.ValueKind == JsonValueKind.String
                    ? streamerProp.GetString()
                    : null;
                Console.WriteLine($"[👁️] {sender.Username} assistindo transmissão = {sender.IsWatchingStream} (streamer={sender.WatchingStreamerUsername ?? "qualquer"})");
                break;

            case "camera_status":
                sender.IsCameraOn = root.TryGetProperty("isCameraOn", out var camProp) && camProp.GetBoolean();
                await BroadcastRoomStateAsync();
                break;

            case "speaking_status":
                var isSpeaking = root.GetProperty("isSpeaking").GetBoolean();
                if (sender.IsSpeaking != isSpeaking)
                {
                    sender.IsSpeaking = isSpeaking;
                    await BroadcastSpeakingStateAsync(sender.Username, isSpeaking);
                }
                break;

            case "ping":
            {
                var ts = root.TryGetProperty("ts", out var tsProp) ? tsProp.GetInt64() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var pongBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "pong", ts }));
                await SendTextBytesSafeAsync(sender, pongBytes);
                break;
            }

            case "join_server":
            {
                var srvId = root.TryGetProperty("serverId", out var sProp) ? sProp.GetString()?.Trim() : null;
                var srvName = root.TryGetProperty("serverName", out var snProp) ? snProp.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(srvId))
                {
                    bool added;
                    lock (sender.JoinedServers)
                    {
                        added = sender.JoinedServers.Add(srvId);
                    }

                    PersistServerMembership(srvId, srvName ?? srvId, sender.Username);

                    if (added)
                    {
                        await SendJoinedServersToClientAsync(sender);
                        await SendChatHistoryToClientAsync(sender, srvId);
                    }
                }
                break;
            }

            case "chat_message":
                var content = root.TryGetProperty("content", out var cProp) ? cProp.GetString()?.Trim() ?? "" : "";
                var imageBase64 = root.TryGetProperty("imageBase64", out var imgProp) ? imgProp.GetString() : null;
                var fileName = root.TryGetProperty("fileName", out var fnProp) ? fnProp.GetString() : null;
                var fileSizeText = root.TryGetProperty("fileSizeText", out var fsProp) ? fnSizeText(fsProp) : null;
                var voiceBase64 = root.TryGetProperty("voiceBase64", out var vbProp) ? vbProp.GetString() : null;
                var voiceDuration = root.TryGetProperty("voiceDuration", out var vdProp) ? vdProp.GetString() : null;
                var targetUserRaw = root.TryGetProperty("targetUser", out var tuProp) ? tuProp.GetString() : null;
                var targetUser = string.IsNullOrWhiteSpace(targetUserRaw) ? null : targetUserRaw.Trim();
                var requestedTextChannel = root.TryGetProperty("channel", out var tcProp) ? tcProp.GetString() : null;
                var clientMessageId = root.TryGetProperty("messageId", out var midProp) ? midProp.GetString() : null;
                var replyToId = root.TryGetProperty("replyToId", out var rIdProp) ? rIdProp.GetString() : null;
                var replyToSender = root.TryGetProperty("replyToSender", out var rSenProp) ? rSenProp.GetString() : null;
                var replyToContent = root.TryGetProperty("replyToContent", out var rConProp) ? rConProp.GetString() : null;
                var isForwarded = root.TryGetProperty("isForwarded", out var fwdProp) && fwdProp.ValueKind == JsonValueKind.True;

                static string? fnSizeText(JsonElement el) => el.ValueKind == JsonValueKind.String ? el.GetString() : null;

                if (!string.IsNullOrEmpty(content) ||
                    !string.IsNullOrEmpty(imageBase64) ||
                    !string.IsNullOrEmpty(fileName) ||
                    !string.IsNullOrEmpty(voiceBase64))
                {
                    var textChannel = targetUser is null ? ResolveTextChannel(requestedTextChannel) : $"dm:{targetUser}";
                    // Exige participação no servidor caso envie para canal com escopo "<serverId>:#<canal>"
                    var srvSep = targetUser is null ? textChannel.IndexOf(":#", StringComparison.Ordinal) : -1;
                    if (srvSep > 0)
                    {
                        var srvId = textChannel[..srvSep];
                        bool isMember;
                        lock (sender.JoinedServers)
                        {
                            isMember = sender.JoinedServers.Contains(srvId);
                        }
                        if (!isMember)
                        {
                            break;
                        }
                    }

                    Console.WriteLine($"[💬 {(targetUser is not null ? $"DM:{targetUser}" : textChannel)}] {sender.Username}: {content} {(fileName is not null ? $"[Anexo: {fileName}]" : "")} {(voiceBase64 is not null ? $"[Áudio: {voiceDuration}]" : "")}");
                    await BroadcastChatMessageAsync(
                        sender,
                        textChannel,
                        content,
                        imageBase64,
                        fileName,
                        fileSizeText,
                        voiceBase64,
                        voiceDuration,
                        targetUser,
                        clientMessageId,
                        replyToId,
                        replyToSender,
                        replyToContent,
                        isForwarded);
                }
                break;

            case "edit_message":
            {
                var msgId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString()?.Trim() : null;
                var newText = root.TryGetProperty("content", out var ncProp) ? ncProp.GetString()?.Trim() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(msgId) && !string.IsNullOrWhiteSpace(newText))
                {
                    StoredChatMessage? editedMsg = null;
                    lock (stateLock)
                    {
                        var targetMsg = chatHistory.FirstOrDefault(m =>
                            m.MessageId.Equals(msgId, StringComparison.OrdinalIgnoreCase) &&
                            m.Sender.Equals(sender.Username, StringComparison.OrdinalIgnoreCase));
                        if (targetMsg is not null)
                        {
                            targetMsg.Content = newText;
                            targetMsg.IsEdited = true;
                            editedMsg = targetMsg;
                        }
                    }

                    if (editedMsg is not null)
                    {
                        if (database is not null)
                        {
                            RunDatabaseWrite("editar mensagem", () => database.UpdateMessageContentAsync(msgId, newText));
                        }
                        else
                        {
                            SaveServerState();
                        }

                        await BroadcastMessageMutationAsync(editedMsg, new
                        {
                            type = "message_edited",
                            messageId = msgId,
                            content = newText
                        });
                    }
                }
                break;
            }

            case "delete_message":
            {
                var msgId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(msgId))
                {
                    StoredChatMessage? deletedMsg = null;
                    var isAdmin = sender.Role == "Mestre (Admin)";
                    lock (stateLock)
                    {
                        var targetMsg = chatHistory.FirstOrDefault(m =>
                            m.MessageId.Equals(msgId, StringComparison.OrdinalIgnoreCase) &&
                            (m.Sender.Equals(sender.Username, StringComparison.OrdinalIgnoreCase) ||
                             (isAdmin && CanClientAccessMessage(sender, m))));
                        if (targetMsg is not null)
                        {
                            chatHistory.Remove(targetMsg);
                            deletedMsg = targetMsg;
                        }
                    }

                    if (deletedMsg is not null)
                    {
                        if (database is not null)
                        {
                            RunDatabaseWrite("excluir mensagem", () => database.DeleteMessageAsync(msgId));
                        }
                        else
                        {
                            SaveServerState();
                        }

                        await BroadcastMessageMutationAsync(deletedMsg, new
                        {
                            type = "message_deleted",
                            messageId = msgId
                        });
                    }
                }
                break;
            }

            case "pin_message":
            {
                var msgId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString()?.Trim() : null;
                var isPinned = root.TryGetProperty("isPinned", out var pProp) && pProp.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrWhiteSpace(msgId))
                {
                    StoredChatMessage? pinnedMsg = null;
                    lock (stateLock)
                    {
                        var targetMsg = chatHistory.FirstOrDefault(m =>
                            m.MessageId.Equals(msgId, StringComparison.OrdinalIgnoreCase));
                        if (targetMsg is not null && CanClientAccessMessage(sender, targetMsg))
                        {
                            targetMsg.IsPinned = isPinned;
                            pinnedMsg = targetMsg;
                        }
                    }

                    if (pinnedMsg is not null)
                    {
                        if (database is not null)
                        {
                            RunDatabaseWrite("fixar mensagem", () => database.UpdateMessagePinnedAsync(msgId, isPinned));
                        }
                        else
                        {
                            SaveServerState();
                        }

                        await BroadcastMessageMutationAsync(pinnedMsg, new
                        {
                            type = "message_pinned",
                            messageId = msgId,
                            isPinned
                        });
                    }
                }
                break;
            }

            case "react_message":
            {
                var msgId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString()?.Trim() : null;
                var emoji = root.TryGetProperty("emoji", out var eProp) ? eProp.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(msgId) && !string.IsNullOrWhiteSpace(emoji))
                {
                    StoredChatMessage? reactedMsg = null;
                    string? updatedReactions = null;
                    lock (stateLock)
                    {
                        var targetMsg = chatHistory.FirstOrDefault(m =>
                            m.MessageId.Equals(msgId, StringComparison.OrdinalIgnoreCase));
                        if (targetMsg is not null && CanClientAccessMessage(sender, targetMsg))
                        {
                            updatedReactions = ToggleReactionString(targetMsg.ReactionsText, emoji, sender.Username);
                            targetMsg.ReactionsText = updatedReactions;
                            reactedMsg = targetMsg;
                        }
                    }

                    if (reactedMsg is not null && updatedReactions is not null)
                    {
                        if (database is not null)
                        {
                            RunDatabaseWrite("reagir mensagem", () => database.UpdateMessageReactionsAsync(msgId, updatedReactions));
                        }
                        else
                        {
                            SaveServerState();
                        }

                        await BroadcastMessageMutationAsync(reactedMsg, new
                        {
                            type = "message_reactions",
                            messageId = msgId,
                            reactionsText = updatedReactions
                        });
                    }
                }
                break;
            }

            case "create_channel":
                var isTextChannel = !(root.TryGetProperty("kind", out var kindProp) &&
                                      string.Equals(kindProp.GetString(), "voice", StringComparison.OrdinalIgnoreCase));
                var newChannel = NormalizeChannelName(root.GetProperty("channelName").GetString(), isTextChannel);
                if (!string.IsNullOrEmpty(newChannel))
                {
                    var added = false;
                    lock (channelsLock)
                    {
                        var targetList = isTextChannel ? textChannels : voiceChannels;
                        if (!targetList.Contains(newChannel, StringComparer.OrdinalIgnoreCase))
                        {
                            targetList.Add(newChannel);
                            added = true;
                        }
                    }

                    if (added)
                    {
                        PersistChannels();
                        Console.WriteLine($"[+] Canal de {(isTextChannel ? "texto" : "voz")} '{newChannel}' criado por {sender.Username}");
                        await BroadcastRoomStateAsync();
                    }
                }
                break;

            case "delete_channel":
                if (sender.Role == "Mestre (Admin)")
                {
                    var delIsText = !(root.TryGetProperty("kind", out var delKindProp) &&
                                      string.Equals(delKindProp.GetString(), "voice", StringComparison.OrdinalIgnoreCase));
                    var delName = root.TryGetProperty("channelName", out var delNameProp)
                        ? delNameProp.GetString()?.Trim() ?? ""
                        : "";
                    if (!string.IsNullOrEmpty(delName))
                    {
                        var removed = false;
                        lock (channelsLock)
                        {
                            var targetList = delIsText ? textChannels : voiceChannels;
                            if (targetList.Count > 1)
                            {
                                removed = targetList.RemoveAll(c => c.Equals(delName, StringComparison.OrdinalIgnoreCase)) > 0;
                            }
                        }

                        if (removed)
                        {
                            PersistChannels();
                            Console.WriteLine($"[-] Canal de {(delIsText ? "texto" : "voz")} '{delName}' removido por {sender.Username}");
                            await BroadcastRoomStateAsync();
                        }
                    }
                }
                break;

            case "rename_channel":
                if (sender.Role == "Mestre (Admin)")
                {
                    var renIsText = !(root.TryGetProperty("kind", out var renKindProp) &&
                                      string.Equals(renKindProp.GetString(), "voice", StringComparison.OrdinalIgnoreCase));
                    var oldName = root.TryGetProperty("oldName", out var oldProp) ? oldProp.GetString()?.Trim() ?? "" : "";
                    var newRaw = root.TryGetProperty("newName", out var newProp) ? newProp.GetString() : "";
                    var newName = NormalizeChannelName(newRaw, renIsText);
                    if (!string.IsNullOrEmpty(oldName) && !string.IsNullOrEmpty(newName))
                    {
                        var renamed = false;
                        lock (channelsLock)
                        {
                            var targetList = renIsText ? textChannels : voiceChannels;
                            var idx = targetList.FindIndex(c => c.Equals(oldName, StringComparison.OrdinalIgnoreCase));
                            if (idx >= 0 && !targetList.Any(c => c.Equals(newName, StringComparison.OrdinalIgnoreCase)))
                            {
                                targetList[idx] = newName;
                                renamed = true;
                            }
                        }

                        if (renamed)
                        {
                            if (!renIsText)
                            {
                                foreach (var c in clients.Values)
                                {
                                    if (c.Channel.Equals(oldName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        c.Channel = newName;
                                    }
                                }
                            }
                            PersistChannels();
                            Console.WriteLine($"[*] Canal '{oldName}' renomeado para '{newName}' por {sender.Username}");
                            await BroadcastRoomStateAsync();
                        }
                    }
                }
                break;

            case "toggle_role":
                if (sender.Role == "Mestre (Admin)")
                {
                    var targetId = root.GetProperty("targetId").GetString();
                    if (!string.IsNullOrEmpty(targetId) && clients.TryGetValue(targetId, out var target))
                    {
                        target.Role = target.Role == "Mestre (Admin)" ? "Acólito" : "Mestre (Admin)";
                        Console.WriteLine($"[👑] {sender.Username} alterou cargo de {target.Username} para {target.Role}");
                        await BroadcastRoomStateAsync();
                    }
                }
                break;

            case "p2p_endpoint":
                if (!string.IsNullOrEmpty(sender.Channel))
                {
                    var publicIp = root.TryGetProperty("publicIp", out var pip) && pip.ValueKind == JsonValueKind.String
                        ? pip.GetString()
                        : null;
                    var publicPort = root.TryGetProperty("publicPort", out var pport) && pport.TryGetInt32(out var pp)
                        ? pp
                        : 0;
                    var localIp = root.TryGetProperty("localIp", out var lip) && lip.ValueKind == JsonValueKind.String
                        ? lip.GetString()
                        : null;
                    var localPort = root.TryGetProperty("localPort", out var lport) && lport.TryGetInt32(out var lp)
                        ? lp
                        : 0;
                    var isReply = root.TryGetProperty("isReply", out var rep) && rep.ValueKind == JsonValueKind.True;

                    var remoteIpFallback = sender.RemoteIpAddress;
                    var p2pMsg = new
                    {
                        type = "p2p_endpoint",
                        username = sender.Username,
                        publicIp = string.IsNullOrWhiteSpace(publicIp) ? remoteIpFallback : publicIp,
                        publicPort,
                        localIp,
                        localPort,
                        isReply
                    };

                    var sendTasks = clients.Values
                        .Where(other => other.Id != sender.Id &&
                                        other.Channel.Equals(sender.Channel, StringComparison.OrdinalIgnoreCase) &&
                                        other.Socket.State == WebSocketState.Open)
                        .Select(other => SendJsonAsync(other, p2pMsg));
                    await Task.WhenAll(sendTasks);
                }
                break;

            case "kick_member":
                if (sender.Role == "Mestre (Admin)")
                {
                    var targetId = root.GetProperty("targetId").GetString();
                    if (!string.IsNullOrEmpty(targetId) &&
                        targetId != sender.Id &&
                        clients.TryGetValue(targetId, out var target))
                    {
                        Console.WriteLine($"[⚡] {sender.Username} desconectou {target.Username}");
                        var acquired = await target.SendLock.WaitAsync(1000);
                        try
                        {
                            if (target.Socket.State == WebSocketState.Open)
                            {
                                using var closeCts = new CancellationTokenSource(1500);
                                await target.Socket.CloseAsync(
                                    WebSocketCloseStatus.PolicyViolation,
                                    "Removido pelo Mestre (Admin)",
                                    closeCts.Token);
                            }
                        }
                        catch
                        {
                            try { target.Socket.Abort(); } catch { }
                        }
                        finally
                        {
                            if (acquired)
                            {
                                target.SendLock.Release();
                            }
                        }
                    }
                }
                break;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[!] Erro JSON de {sender.Username}: {ex.Message}");
    }
}

void ForwardMediaToChannelAsync(ConnectedClient sender, byte[] payload)
{
    if (string.IsNullOrEmpty(sender.Channel))
    {
        return;
    }

    var packetType = payload[0];
    // 3/5 = Voz PCM, 6/7 = Voz Opus, 4 = Câmera; 1 = Tela JPEG, 2 = Áudio Tela PCM, 8 = Áudio Tela Opus
    var isVoiceOrCamera = packetType is 3 or 4 or 5 or 6 or 7;
    var isDirectCallChannel = sender.Channel.StartsWith("direct-call:", StringComparison.Ordinal);

    // Garante que pacotes de voz pré-etiquetados (5 ou 7) realmente carregam o username autenticado do remetente
    byte[] outgoingPayload = payload;
    if ((packetType == 3 || packetType == 6) && payload.Length > 1)
    {
        var nameBytes = Encoding.UTF8.GetBytes(sender.Username);
        var nameLen = Math.Min(nameBytes.Length, 255);
        outgoingPayload = new byte[2 + nameLen + (payload.Length - 1)];
        outgoingPayload[0] = packetType == 6 ? (byte)7 : (byte)5;
        outgoingPayload[1] = (byte)nameLen;
        Buffer.BlockCopy(nameBytes, 0, outgoingPayload, 2, nameLen);
        Buffer.BlockCopy(payload, 1, outgoingPayload, 2 + nameLen, payload.Length - 1);
    }
    else if (packetType is 5 or 7)
    {
        if (payload.Length <= 2) return;
        var claimedLen = payload[1];
        if (claimedLen == 0 || 2 + claimedLen >= payload.Length) return;
        var claimedName = Encoding.UTF8.GetString(payload, 2, claimedLen);
        if (!claimedName.Equals(sender.Username, StringComparison.OrdinalIgnoreCase))
        {
            var audioOffset = 2 + claimedLen;
            var audioLen = payload.Length - audioOffset;
            var realNameBytes = Encoding.UTF8.GetBytes(sender.Username);
            var realNameLen = Math.Min(realNameBytes.Length, 255);
            outgoingPayload = new byte[2 + realNameLen + audioLen];
            outgoingPayload[0] = packetType;
            outgoingPayload[1] = (byte)realNameLen;
            Buffer.BlockCopy(realNameBytes, 0, outgoingPayload, 2, realNameLen);
            Buffer.BlockCopy(payload, audioOffset, outgoingPayload, 2 + realNameLen, audioLen);
        }
    }

    foreach (var other in clients.Values)
    {
        if (other.Id == sender.Id ||
            !other.Channel.Equals(sender.Channel, StringComparison.OrdinalIgnoreCase) ||
            other.Socket.State != WebSocketState.Open)
        {
            continue;
        }

        // Vídeo da tela (1) e Áudio da tela (2 ou 8) vão apenas para quem está assistindo aquele transmissor específico (ou para o amigo na ligação direta);
        // Voz (3/5/6/7) e Câmera (4) vão para todos na mesma sala/ligação!
        if (!isVoiceOrCamera)
        {
            if (!other.IsWatchingStream && !isDirectCallChannel)
            {
                continue;
            }

            if (other.IsWatchingStream &&
                !string.IsNullOrWhiteSpace(other.WatchingStreamerUsername) &&
                !other.WatchingStreamerUsername.Equals(sender.Username, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
        }

        // Se o socket do destinatário já estiver ocupado, descarta quadros de vídeo imediatamente e limita enfileiramento de áudio
        if ((packetType is 1 or 4) && other.SendLock.CurrentCount == 0)
        {
            continue;
        }

        // Dispara o envio de forma independente por cliente para que a oscilação de rede
        // de um participante nunca atrase a entrega de voz para os demais da sala!
        _ = SendBinarySafeAsync(other, outgoingPayload);
    }
}

async Task SendDirectCallSignalAsync(
    ConnectedClient target,
    string type,
    string callId,
    string username = "",
    string message = "")
{
    await SendJsonAsync(target, new
    {
        type,
        callId,
        username,
        message
    });
}

void ClearDirectCallState(DirectCallSession session)
{
    session.Caller.PendingCallId = null;
    session.Callee.PendingCallId = null;
    session.Caller.ActiveCallId = null;
    session.Callee.ActiveCallId = null;
    session.Caller.Channel = "";
    session.Callee.Channel = "";
    session.Caller.IsStreaming = false;
    session.Callee.IsStreaming = false;
    session.Caller.IsWatchingStream = false;
    session.Callee.IsWatchingStream = false;
    session.Caller.WatchingStreamerUsername = null;
    session.Callee.WatchingStreamerUsername = null;
    session.Caller.IsSpeaking = false;
    session.Callee.IsSpeaking = false;
    session.Caller.IsCameraOn = false;
    session.Callee.IsCameraOn = false;
}

async Task CleanupDirectCallsAsync(ConnectedClient client)
{
    var affectedCalls = new List<(DirectCallSession Session, ConnectedClient Peer, bool WasActive)>();
    await directCallsLock.WaitAsync();
    try
    {
        foreach (var session in directCalls.Values.Where(session =>
                     session.Caller.Id.Equals(client.Id, StringComparison.Ordinal) ||
                     session.Callee.Id.Equals(client.Id, StringComparison.Ordinal)).ToArray())
        {
            var peer = session.Caller.Id.Equals(client.Id, StringComparison.Ordinal)
                ? session.Callee
                : session.Caller;
            affectedCalls.Add((session, peer, session.IsActive));
            directCalls.Remove(session.Id);
            ClearDirectCallState(session);
        }
    }
    finally
    {
        directCallsLock.Release();
    }

    foreach (var (session, peer, wasActive) in affectedCalls)
    {
        await SendDirectCallSignalAsync(
            peer,
            wasActive ? "direct_call_ended" : "direct_call_cancelled",
            session.Id,
            client.Username);
    }
}

async Task SendTextBytesSafeAsync(ConnectedClient target, byte[] bytes, int timeoutMs = 1500)
{
    if (target.Socket.State != WebSocketState.Open)
    {
        return;
    }

    var acquired = await target.SendLock.WaitAsync(timeoutMs);
    if (!acquired)
    {
        return;
    }

    try
    {
        if (target.Socket.State == WebSocketState.Open)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            await target.Socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                true,
                cts.Token);
        }
    }
    catch
    {
    }
    finally
    {
        target.SendLock.Release();
    }
}

async Task SendJsonAsync(ConnectedClient target, object payload)
{
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    await SendTextBytesSafeAsync(target, bytes);
}

async Task SendBinarySafeAsync(ConnectedClient target, byte[] payload)
{
    if (target.Socket.State != WebSocketState.Open)
    {
        return;
    }

    var acquired = await target.SendLock.WaitAsync(500);
    if (!acquired)
    {
        return;
    }

    try
    {
        if (target.Socket.State == WebSocketState.Open)
        {
            using var cts = new CancellationTokenSource(1200);
            await target.Socket.SendAsync(
                new ArraySegment<byte>(payload),
                WebSocketMessageType.Binary,
                true,
                cts.Token);
        }
    }
    catch
    {
    }
    finally
    {
        target.SendLock.Release();
    }
}

bool CanClientAccessMessage(ConnectedClient client, StoredChatMessage msg)
{
    if (!string.IsNullOrWhiteSpace(msg.TargetUser))
    {
        return msg.Sender.Equals(client.Username, StringComparison.OrdinalIgnoreCase) ||
               msg.TargetUser.Trim().Equals(client.Username, StringComparison.OrdinalIgnoreCase);
    }

    var sepIdx = msg.Channel.IndexOf(":#", StringComparison.Ordinal);
    if (sepIdx > 0)
    {
        var srvId = msg.Channel[..sepIdx];
        lock (client.JoinedServers)
        {
            return client.JoinedServers.Contains(srvId);
        }
    }

    return true;
}

async Task BroadcastMessageMutationAsync(StoredChatMessage msg, object payload)
{
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
    var tasks = clients.Values
        .Where(c => c.Socket.State == WebSocketState.Open && CanClientAccessMessage(c, msg))
        .Select(c => SendTextBytesSafeAsync(c, bytes));
    await Task.WhenAll(tasks);
}

static string ToggleReactionString(string? current, string emoji, string username)
{
    var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    if (!string.IsNullOrWhiteSpace(current))
    {
        foreach (var entry in current.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0) continue;
            var em = entry[..eq].Trim();
            var us = entry[(eq + 1)..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!string.IsNullOrEmpty(em) && us.Count > 0)
            {
                map[em] = us;
            }
        }
    }

    if (!map.TryGetValue(emoji, out var list))
    {
        list = new List<string>();
        map[emoji] = list;
    }

    var idx = list.FindIndex(u => u.Equals(username, StringComparison.OrdinalIgnoreCase));
    if (idx >= 0)
    {
        list.RemoveAt(idx);
        if (list.Count == 0)
        {
            map.Remove(emoji);
        }
    }
    else
    {
        list.Add(username);
    }

    return string.Join("|", map.Select(kvp => $"{kvp.Key}={string.Join(",", kvp.Value)}"));
}

async Task BroadcastChatMessageAsync(
    ConnectedClient sender,
    string textChannel,
    string content,
    string? imageBase64,
    string? fileName,
    string? fileSizeText,
    string? voiceBase64,
    string? voiceDuration,
    string? targetUser,
    string? clientMessageId = null,
    string? replyToId = null,
    string? replyToSender = null,
    string? replyToContent = null,
    bool isForwarded = false)
{
    var timestamp = DateTime.Now.ToString("HH:mm");
    var cleanTargetUser = string.IsNullOrWhiteSpace(targetUser) ? null : targetUser.Trim();

    string messageId;
    StoredChatMessage storedMessage;

    lock (stateLock)
    {
        var candidateId = string.IsNullOrWhiteSpace(clientMessageId) ? "" : clientMessageId.Trim();
        var isInvalidClientId = string.IsNullOrEmpty(candidateId) ||
                                candidateId.StartsWith("db-", StringComparison.OrdinalIgnoreCase) ||
                                chatHistory.Any(m => m.MessageId.Equals(candidateId, StringComparison.OrdinalIgnoreCase));
        messageId = isInvalidClientId
            ? $"msg-{Guid.NewGuid():N}"[..16]
            : candidateId;

        storedMessage = new StoredChatMessage
        {
            MessageId = messageId,
            Sender = sender.Username,
            Role = sender.Role,
            Channel = textChannel,
            Content = content,
            ImageBase64 = imageBase64,
            FileName = fileName,
            FileSizeText = fileSizeText,
            VoiceBase64 = voiceBase64,
            VoiceDuration = voiceDuration,
            TargetUser = cleanTargetUser,
            SenderAvatarBase64 = sender.AvatarBase64,
            Timestamp = timestamp,
            ReplyToId = replyToId,
            ReplyToSender = replyToSender,
            ReplyToContent = replyToContent,
            IsForwarded = isForwarded
        };

        chatHistory.Add(storedMessage);

        if (chatHistory.Count > 200)
        {
            chatHistory.RemoveAt(0);
        }
    }
    PersistMessage(storedMessage);

    var msgObj = new
    {
        type = "chat_message",
        messageId,
        sender = sender.Username,
        role = sender.Role,
        channel = textChannel,
        content,
        imageBase64,
        fileName,
        fileSizeText,
        voiceBase64,
        voiceDuration,
        targetUser = cleanTargetUser,
        senderAvatarBase64 = sender.AvatarBase64,
        timestamp,
        isEdited = false,
        isPinned = false,
        replyToId,
        replyToSender,
        replyToContent,
        isForwarded,
        reactionsText = ""
    };

    string? messageServerId = null;
    var sepIdx = textChannel.IndexOf(":#", StringComparison.Ordinal);
    if (sepIdx > 0)
    {
        messageServerId = textChannel[..sepIdx];
    }

    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msgObj));
    var sendTasks = new List<Task>();
    foreach (var client in clients.Values)
    {
        if (cleanTargetUser is not null &&
            !client.Username.Equals(cleanTargetUser, StringComparison.OrdinalIgnoreCase) &&
            client.Id != sender.Id)
        {
            continue;
        }

        if (cleanTargetUser is null && !string.IsNullOrEmpty(messageServerId))
        {
            bool isMember;
            lock (client.JoinedServers)
            {
                isMember = client.JoinedServers.Contains(messageServerId);
            }

            if (!isMember)
            {
                continue;
            }
        }

        if (client.Socket.State == WebSocketState.Open)
        {
            sendTasks.Add(SendTextBytesSafeAsync(client, bytes));
        }
    }
    await Task.WhenAll(sendTasks);
}

static string? GetAvatarForClient(ConnectedClient recipient, string ownerUsername, string? avatarBase64)
{
    if (string.IsNullOrWhiteSpace(ownerUsername))
    {
        return null;
    }

    if (string.IsNullOrWhiteSpace(avatarBase64))
    {
        // Se antes tinha avatar e agora foi removido, envia "" para o cliente limpar o cache local
        return recipient.SentAvatarHashes.TryRemove(ownerUsername, out _) ? "" : null;
    }

    var hash = string.GetHashCode(avatarBase64);
    if (recipient.SentAvatarHashes.TryGetValue(ownerUsername, out var prevHash) && prevHash == hash)
    {
        // O cliente já tem esse avatar em cache na RAM do computador dele!
        return null;
    }

    recipient.SentAvatarHashes[ownerUsername] = hash;
    return avatarBase64;
}

async Task SendChatHistoryToClientAsync(ConnectedClient target, string? onlyServerId = null, string? lastMsgId = null)
{
    StoredChatMessage[] snapshot;
    lock (stateLock)
    {
        var allMatching = chatHistory
            .Where(m =>
            {
                if (!string.IsNullOrWhiteSpace(onlyServerId))
                {
                    if (!string.IsNullOrEmpty(m.TargetUser))
                    {
                        return false;
                    }

                    var srvIdx = m.Channel.IndexOf(":#", StringComparison.Ordinal);
                    return srvIdx > 0 &&
                           m.Channel[..srvIdx].Equals(onlyServerId, StringComparison.OrdinalIgnoreCase);
                }

                if (!string.IsNullOrEmpty(m.TargetUser))
                {
                    return m.Sender.Equals(target.Username, StringComparison.OrdinalIgnoreCase) ||
                           m.TargetUser.Trim().Equals(target.Username, StringComparison.OrdinalIgnoreCase);
                }

                var idx = m.Channel.IndexOf(":#", StringComparison.Ordinal);
                if (idx > 0)
                {
                    var srvId = m.Channel[..idx];
                    lock (target.JoinedServers)
                    {
                        return target.JoinedServers.Contains(srvId);
                    }
                }

                return true;
            })
            .ToList();

        // Procura o cursor delta em TODA a lista antes de recortar para 80, evitando duplicatas após mensagens ocultas/removidas
        if (!string.IsNullOrWhiteSpace(lastMsgId))
        {
            var lastIdx = allMatching.FindLastIndex(m => m.MessageId.Equals(lastMsgId, StringComparison.OrdinalIgnoreCase));
            snapshot = lastIdx >= 0
                ? allMatching.Skip(lastIdx + 1).TakeLast(80).ToArray()
                : allMatching.TakeLast(80).ToArray();
        }
        else
        {
            snapshot = allMatching.TakeLast(80).ToArray();
        }
    }

    foreach (var item in snapshot)
    {
        if (target.Socket.State != WebSocketState.Open)
        {
            break;
        }

        var msgObj = new
        {
            type = "chat_message",
            messageId = item.MessageId,
            sender = item.Sender,
            role = item.Role,
            channel = item.Channel,
            content = item.Content,
            imageBase64 = item.ImageBase64,
            fileName = item.FileName,
            fileSizeText = item.FileSizeText,
            voiceBase64 = item.VoiceBase64,
            voiceDuration = item.VoiceDuration,
            targetUser = item.TargetUser,
            senderAvatarBase64 = GetAvatarForClient(target, item.Sender, item.SenderAvatarBase64),
            timestamp = item.Timestamp,
            isEdited = item.IsEdited,
            isPinned = item.IsPinned,
            replyToId = item.ReplyToId,
            replyToSender = item.ReplyToSender,
            replyToContent = item.ReplyToContent,
            isForwarded = item.IsForwarded,
            reactionsText = item.ReactionsText
        };

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msgObj));
        await SendTextBytesSafeAsync(target, bytes);
    }
}

async Task BroadcastFriendsStateToAllAsync()
{
    var tasks = clients.Values.Select(SendFriendsStateToClientAsync);
    await Task.WhenAll(tasks);
}

async Task SendFriendsStateToClientAsync(ConnectedClient target)
{
    if (target.Socket.State != WebSocketState.Open)
    {
        return;
    }

    StoredFriendship[] userFriendships;
    Dictionary<string, StoredUserProfile> profilesSnapshot;
    var removedPhantomPending = false;
    lock (stateLock)
    {
        profilesSnapshot = new Dictionary<string, StoredUserProfile>(userProfiles, StringComparer.OrdinalIgnoreCase);
        var removedCount = friendships.RemoveAll(f =>
        {
            if (f.Status != "pending")
            {
                return false;
            }
            var reqExists = profilesSnapshot.ContainsKey(f.Requester) ||
                            clients.Values.Any(c => c.Username.Equals(f.Requester, StringComparison.OrdinalIgnoreCase));
            var addrExists = profilesSnapshot.ContainsKey(f.Addressee) ||
                             clients.Values.Any(c => c.Username.Equals(f.Addressee, StringComparison.OrdinalIgnoreCase));
            return !reqExists || !addrExists;
        });
        if (removedCount > 0)
        {
            removedPhantomPending = true;
        }

        userFriendships = friendships
            .Where(f => f.Requester.Equals(target.Username, StringComparison.OrdinalIgnoreCase) ||
                        f.Addressee.Equals(target.Username, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    if (removedPhantomPending)
    {
        PersistFriendships();
    }

    var friendsPayload = userFriendships.Select(f =>
    {
        var isRequester = f.Requester.Equals(target.Username, StringComparison.OrdinalIgnoreCase);
        var peerUsername = isRequester ? f.Addressee : f.Requester;
        var onlineClient = clients.Values.FirstOrDefault(c =>
            c.Username.Equals(peerUsername, StringComparison.OrdinalIgnoreCase));
        profilesSnapshot.TryGetValue(peerUsername, out var savedProfile);

        var isOnline = onlineClient is not null;
        var relationState = f.Status == "accepted"
            ? "accepted"
            : (isRequester ? "outgoing_pending" : "incoming_pending");

        string statusText;
        if (relationState == "incoming_pending")
        {
            statusText = "Pedido de amizade recebido";
        }
        else if (relationState == "outgoing_pending")
        {
            statusText = "Pedido de amizade enviado (Pendente)";
        }
        else if (onlineClient is not null)
        {
            if (!string.IsNullOrWhiteSpace(onlineClient.CustomStatus))
            {
                statusText = onlineClient.CustomStatus;
            }
            else if (onlineClient.Channel.StartsWith("direct-call:", StringComparison.Ordinal))
            {
                statusText = "Em ligação direta";
            }
            else if (!string.IsNullOrEmpty(onlineClient.Channel))
            {
                statusText = $"Em voz ({onlineClient.Channel})";
            }
            else
            {
                statusText = "Online no servidor";
            }
        }
        else
        {
            statusText = !string.IsNullOrWhiteSpace(savedProfile?.CustomStatus)
                ? $"Offline • {savedProfile.CustomStatus}"
                : "Offline";
        }

        var rawAvatar = onlineClient?.AvatarBase64 ?? savedProfile?.AvatarBase64;
        return new
        {
            username = peerUsername,
            statusText,
            isOnline,
            relationState,
            avatarBase64 = GetAvatarForClient(target, peerUsername, rawAvatar)
        };
    }).ToArray();

    var payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        type = "friends_state",
        friends = friendsPayload
    }));

    await SendTextBytesSafeAsync(target, payloadBytes);
}

async Task BroadcastSpeakingStateAsync(string username, bool isSpeaking)
{
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        type = "speaking_state",
        username,
        isSpeaking
    }));

    var tasks = clients.Values
        .Where(c => c.Socket.State == WebSocketState.Open)
        .Select(c => SendTextBytesSafeAsync(c, bytes));
    await Task.WhenAll(tasks);
}

async Task BroadcastRoomStateAsync()
{
    string[] currentTextChannels;
    string[] currentVoiceChannels;
    lock (channelsLock)
    {
        currentTextChannels = textChannels.ToArray();
        currentVoiceChannels = voiceChannels.ToArray();
    }

    var allClients = clients.Values.ToArray();

    var tasks = new List<Task>();
    foreach (var client in allClients)
    {
        if (client.Socket.State != WebSocketState.Open)
        {
            continue;
        }

        var membersForRecipient = allClients.Select(c =>
        {
            var visibleChannel = c.Channel;
            // Oculta IDs de chamadas diretas privadas de quem não faz parte da ligação
            if (visibleChannel.StartsWith("direct-call:", StringComparison.Ordinal) &&
                !visibleChannel.Equals(client.Channel, StringComparison.Ordinal))
            {
                visibleChannel = "";
            }

            return new
            {
                id = c.Id,
                username = c.Username,
                role = c.Role,
                channel = visibleChannel,
                isStreaming = c.IsStreaming,
                isSpeaking = c.IsSpeaking,
                isCameraOn = c.IsCameraOn,
                customStatus = c.CustomStatus,
                avatarBase64 = GetAvatarForClient(client, c.Username, c.AvatarBase64)
            };
        }).ToArray();

        var stateObj = new
        {
            type = "room_state",
            selfId = client.Id,
            selfRole = client.Role,
            channels = currentVoiceChannels,
            textChannels = currentTextChannels,
            voiceChannels = currentVoiceChannels,
            members = membersForRecipient
        };

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(stateObj));
        tasks.Add(SendTextBytesSafeAsync(client, bytes));
    }
    await Task.WhenAll(tasks);
}

async Task InitializePersistenceAsync()
{
    if (database is null)
    {
        Console.WriteLine("[!] DATABASE_URL não definida: usando arquivo JSON local (os dados NÃO sobrevivem a deploys no Render).");
        LoadServerState();
        return;
    }

    Exception? lastError = null;
    for (var attempt = 1; attempt <= 6; attempt++)
    {
        try
        {
            await database.InitializeAsync();

            if (await database.IsEmptyAsync() && File.Exists(stateFilePath))
            {
                var legacy = JsonSerializer.Deserialize<PersistedServerState>(File.ReadAllText(stateFilePath));
                if (legacy is not null)
                {
                    Console.WriteLine("[i] Banco vazio: importando dados do arquivo JSON antigo.");
                    await database.ImportAsync(legacy);
                }
            }

            ApplyState(await database.LoadAsync());
            Console.WriteLine($"[i] Banco PostgreSQL conectado: {userProfiles.Count} conta(s), {friendships.Count} amizade(s).");
            return;
        }
        catch (Exception ex)
        {
            lastError = ex;
            Console.WriteLine($"[!] Banco indisponível (tentativa {attempt}/6): {ex.Message}");
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }

    // Prefere falhar a rodar sem persistência e perder contas silenciosamente.
    throw new InvalidOperationException("Não foi possível conectar ao banco de dados.", lastError);
}

void PersistProfile(string username, string customStatus, string? avatarBase64)
{
    if (database is null)
    {
        SaveServerState();
        return;
    }

    RunDatabaseWrite("perfil", () => database.UpdateProfileAsync(username, customStatus, avatarBase64));
}

void PersistFriendships()
{
    if (database is null)
    {
        SaveServerState();
        return;
    }

    StoredFriendship[] snapshot;
    long version;
    lock (stateLock)
    {
        snapshot = friendships.Select(f => new StoredFriendship
        {
            Requester = f.Requester,
            Addressee = f.Addressee,
            Status = f.Status
        }).ToArray();
        version = Interlocked.Increment(ref friendshipsVersion);
    }

    RunDatabaseWrite("amizades", () => database.ReplaceFriendshipsAsync(snapshot, version));
}

void PersistChannels()
{
    if (database is null)
    {
        SaveServerState();
        return;
    }

    string[] textSnapshot;
    string[] voiceSnapshot;
    long version;
    lock (channelsLock)
    {
        textSnapshot = textChannels.ToArray();
        voiceSnapshot = voiceChannels.ToArray();
        version = Interlocked.Increment(ref channelsVersion);
    }

    RunDatabaseWrite("canais", () => database.ReplaceChannelsAsync(textSnapshot, voiceSnapshot, version));
}

string ResolveTextChannel(string? requested)
{
    var clean = (requested ?? "").Trim();
    if (string.IsNullOrEmpty(clean) ||
        clean.StartsWith("dm:", StringComparison.OrdinalIgnoreCase))
    {
        return DefaultTextChannel;
    }

    if (clean.Contains(":#", StringComparison.Ordinal))
    {
        return clean;
    }

    lock (channelsLock)
    {
        var match = textChannels.FirstOrDefault(c => c.Equals(clean, StringComparison.OrdinalIgnoreCase));
        return match ?? clean;
    }
}

// Canais de texto seguem o padrão "nome-sem-espacos" em minúsculas; canais de voz mantêm o nome livre.
static string NormalizeChannelName(string? raw, bool isText)
{
    var name = (raw ?? "").Trim();
    if (isText)
    {
        name = string.Join('-', name.TrimStart('#').ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    return name.Length > 32 ? name[..32] : name;
}

void EnsureDefaultChannels()
{
    var changed = false;
    lock (channelsLock)
    {
        if (textChannels.Count == 0)
        {
            textChannels.Add(DefaultTextChannel);
            changed = true;
        }

        if (voiceChannels.Count == 0)
        {
            voiceChannels.Add(DefaultVoiceChannel);
            changed = true;
        }
    }

    if (changed)
    {
        PersistChannels();
    }
}

void PersistMessage(StoredChatMessage message)
{
    if (database is null)
    {
        SaveServerState();
        return;
    }

    RunDatabaseWrite("mensagem", () => database.InsertMessageAsync(message));
}

void PersistServerMembership(string serverId, string serverName, string username)
{
    lock (stateLock)
    {
        if (!persistedServers.ContainsKey(serverId))
        {
            persistedServers[serverId] = new StoredServer
            {
                ServerId = serverId,
                Name = string.IsNullOrWhiteSpace(serverName) ? serverId : serverName,
                OwnerUsername = username
            };
        }
        else if (!string.IsNullOrWhiteSpace(serverName) &&
                 !serverName.Equals(serverId, StringComparison.OrdinalIgnoreCase) &&
                 (persistedServers[serverId].OwnerUsername.Equals(username, StringComparison.OrdinalIgnoreCase) ||
                  persistedServers[serverId].Name.Equals(serverId, StringComparison.OrdinalIgnoreCase)))
        {
            persistedServers[serverId].Name = serverName;
        }

        if (!persistedServerMembers.Any(m =>
                m.ServerId.Equals(serverId, StringComparison.OrdinalIgnoreCase) &&
                m.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))
        {
            persistedServerMembers.Add(new StoredServerMember { ServerId = serverId, Username = username });
        }
    }

    if (database is null)
    {
        SaveServerState();
        return;
    }

    RunDatabaseWrite("servidor", () => database.UpsertServerMembershipAsync(serverId, serverName, username));
}

async Task SendJoinedServersToClientAsync(ConnectedClient target)
{
    List<object> serverList;
    lock (stateLock)
    {
        serverList = target.JoinedServers
            .Where(id => !id.Equals("CORVUS", StringComparison.OrdinalIgnoreCase))
            .Select(id =>
            {
                var name = persistedServers.TryGetValue(id, out var srv) ? srv.Name : id;
                return (object)new { serverId = id, name };
            })
            .ToList();
    }

    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        type = "joined_servers",
        servers = serverList
    }));

    await SendTextBytesSafeAsync(target, bytes);
}

void RunDatabaseWrite(string what, Func<Task> write)
{
    if (!dbWriteChannel.Writer.TryWrite(async () =>
        {
            try
            {
                await write();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[!] Falha ao gravar {what} no banco: {ex.Message}");
            }
        }))
    {
        Console.WriteLine($"[!] Fila do banco cheia ao gravar {what}.");
    }
}

void LoadServerState()
{
    try
    {
        if (!File.Exists(stateFilePath))
        {
            return;
        }

        var json = File.ReadAllText(stateFilePath);
        var state = JsonSerializer.Deserialize<PersistedServerState>(json);
        if (state is null)
        {
            return;
        }

        ApplyState(state);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[!] Aviso ao carregar estado do servidor: {ex.Message}");
    }
}

void ApplyState(PersistedServerState state)
{
    lock (channelsLock)
    {
        foreach (var ch in state.Channels)
        {
            if (!string.IsNullOrWhiteSpace(ch) &&
                !voiceChannels.Contains(ch, StringComparer.OrdinalIgnoreCase))
            {
                voiceChannels.Add(ch);
            }
        }

        foreach (var ch in state.TextChannels)
        {
            if (!string.IsNullOrWhiteSpace(ch) &&
                !textChannels.Contains(ch, StringComparer.OrdinalIgnoreCase))
            {
                textChannels.Add(ch);
            }
        }
    }

    lock (stateLock)
    {
        chatHistory.Clear();
        chatHistory.AddRange(state.ChatHistory.TakeLast(200));

        friendships.Clear();
        if (state.Friendships is not null)
        {
            friendships.AddRange(state.Friendships);
        }

        userProfiles.Clear();
        if (state.UserProfiles is not null)
        {
            foreach (var profile in state.UserProfiles)
            {
                if (!string.IsNullOrWhiteSpace(profile.Username))
                {
                    userProfiles[profile.Username] = profile;
                }
            }
        }

        persistedServers.Clear();
        if (state.Servers is not null)
        {
            foreach (var srv in state.Servers)
            {
                if (!string.IsNullOrWhiteSpace(srv.ServerId))
                {
                    persistedServers[srv.ServerId] = srv;
                }
            }
        }

        persistedServerMembers.Clear();
        if (state.ServerMembers is not null)
        {
            persistedServerMembers.AddRange(state.ServerMembers);
        }
    }
}

void SaveServerState()
{
    try
    {
        PersistedServerState snapshot;
        lock (channelsLock)
        {
            lock (stateLock)
            {
                snapshot = new PersistedServerState
                {
                    Channels = voiceChannels.ToList(),
                    TextChannels = textChannels.ToList(),
                    ChatHistory = chatHistory.TakeLast(200).ToList(),
                    Friendships = friendships.ToList(),
                    UserProfiles = userProfiles.Values.ToList(),
                    Servers = persistedServers.Values.ToList(),
                    ServerMembers = persistedServerMembers.ToList()
                };
            }
        }

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        lock (stateFileLock)
        {
            var dir = Path.GetDirectoryName(stateFilePath)!;
            Directory.CreateDirectory(dir);
            var tempPath = Path.Combine(dir, $"corvus-server-state.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, stateFilePath, overwrite: true);
        }
    }
    catch
    {
    }
}

void StartCloudKeepAliveIfConfigured()
{
    var externalUrl = Environment.GetEnvironmentVariable("RENDER_EXTERNAL_URL")
                      ?? Environment.GetEnvironmentVariable("CORVUS_PUBLIC_URL");
    if (string.IsNullOrWhiteSpace(externalUrl))
    {
        return;
    }

    _ = Task.Run(async () =>
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var healthUrl = $"{externalUrl.TrimEnd('/')}/health";
        while (true)
        {
            await Task.Delay(TimeSpan.FromMinutes(10));
            try
            {
                await http.GetStringAsync(healthUrl);
            }
            catch
            {
            }
        }
    });
}

sealed class ConnectedClient
{
    public required string Id { get; init; }
    public required string Username { get; set; }
    public required string Role { get; set; }
    public required string Channel { get; set; }
    public string CustomStatus { get; set; } = "";
    public string? AvatarBase64 { get; set; }
    public string? RemoteIpAddress { get; init; }
    public string? PendingCallId { get; set; }
    public string? ActiveCallId { get; set; }
    public bool IsStreaming { get; set; }
    public bool IsWatchingStream { get; set; }
    public string? WatchingStreamerUsername { get; set; }
    public bool IsSpeaking { get; set; }
    public bool IsCameraOn { get; set; }
    public HashSet<string> JoinedServers { get; } = new(StringComparer.OrdinalIgnoreCase) { "CORVUS" };
    public ConcurrentDictionary<string, int> SentAvatarHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public required WebSocket Socket { get; init; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}

sealed class DirectCallSession
{
    public required string Id { get; init; }
    public required ConnectedClient Caller { get; init; }
    public required ConnectedClient Callee { get; init; }
    public bool IsActive { get; set; }
}

sealed class StoredChatMessage
{
    public string MessageId { get; set; } = $"msg-{Guid.NewGuid():N}"[..16];
    public string Sender { get; set; } = "";
    public string Role { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Content { get; set; } = "";
    public string? ImageBase64 { get; set; }
    public string? FileName { get; set; }
    public string? FileSizeText { get; set; }
    public string? VoiceBase64 { get; set; }
    public string? VoiceDuration { get; set; }
    public string? TargetUser { get; set; }
    public string? SenderAvatarBase64 { get; set; }
    public string Timestamp { get; set; } = "";
    public bool IsEdited { get; set; }
    public bool IsPinned { get; set; }
    public string? ReplyToId { get; set; }
    public string? ReplyToSender { get; set; }
    public string? ReplyToContent { get; set; }
    public bool IsForwarded { get; set; }
    public string ReactionsText { get; set; } = "";
}

sealed class StoredFriendship
{
    public string Requester { get; set; } = "";
    public string Addressee { get; set; } = "";
    public string Status { get; set; } = "pending";
}

sealed class StoredUserProfile
{
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string CustomStatus { get; set; } = "";
    public string? AvatarBase64 { get; set; }
    public string UserId { get; set; } = "";
    public string UserTag { get; set; } = "";
}

sealed class PersistedServerState
{
    public List<string> Channels { get; set; } = new(); // canais de voz (nome mantido por compatibilidade)
    public List<string> TextChannels { get; set; } = new();
    public List<StoredChatMessage> ChatHistory { get; set; } = new();
    public List<StoredFriendship> Friendships { get; set; } = new();
    public List<StoredUserProfile> UserProfiles { get; set; } = new();
    public List<StoredServer> Servers { get; set; } = new();
    public List<StoredServerMember> ServerMembers { get; set; } = new();
}

sealed class StoredServer
{
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string OwnerUsername { get; set; } = "";
}

sealed class StoredServerMember
{
    public string ServerId { get; set; } = "";
    public string Username { get; set; } = "";
}
