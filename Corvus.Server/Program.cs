using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "5050";
var adminUser = Environment.GetEnvironmentVariable("CORVUS_ADMIN_USER") ?? "Mestre";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

var startedAtUtc = DateTime.UtcNow;
var stateFilePath = Path.Combine(AppContext.BaseDirectory, "corvus-server-state.json");
var stateLock = new object();

var clients = new ConcurrentDictionary<string, ConnectedClient>();
var directCalls = new Dictionary<string, DirectCallSession>();
var directCallsLock = new SemaphoreSlim(1, 1);
var channels = new List<string> { "Catacumba Geral", "Cripta dos Jogos" };
var chatHistory = new List<StoredChatMessage>();
var channelsLock = new object();

LoadServerState();
StartCloudKeepAliveIfConfigured();

app.MapGet("/", () => Results.Ok(new
{
    server = "Corvus.Server (SFU WebSocket 24/7)",
    status = "online",
    port,
    uptimeMinutes = Math.Round((DateTime.UtcNow - startedAtUtc).TotalMinutes, 1),
    onlineUsers = clients.Count,
    channels,
    storedMessages = chatHistory.Count
}));

app.MapGet("/health", () => Results.Ok(new
{
    status = "online",
    service = "Corvus.Server",
    onlineUsers = clients.Count,
    channelsCount = channels.Count
}));

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    var clientId = Guid.NewGuid().ToString("N")[..8];
    var username = context.Request.Query["user"].FirstOrDefault()?.Trim();
    if (string.IsNullOrWhiteSpace(username))
    {
        username = $"Sombra-{clientId[..4]}";
    }

    var isAdmin = username.Equals(adminUser, StringComparison.OrdinalIgnoreCase) || clients.IsEmpty;
    var role = isAdmin ? "Mestre (Admin)" : "Acólito";

    var client = new ConnectedClient
    {
        Id = clientId,
        Username = username,
        Role = role,
        Channel = "Catacumba Geral",
        Socket = ws
    };

    clients[clientId] = client;
    Console.WriteLine($"[+] {client.Username} ({client.Role}) entrou em '{client.Channel}'");

    await BroadcastRoomStateAsync();
    await SendChatHistoryToClientAsync(client);

    var buffer = new byte[512 * 1024];

    try
    {
        while (ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            var messageBytes = ms.ToArray();
            if (messageBytes.Length == 0)
            {
                continue;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var json = Encoding.UTF8.GetString(messageBytes);
                await HandleControlMessageAsync(client, json);
            }
            else if (result.MessageType == WebSocketMessageType.Binary)
            {
                // Byte 0: 1 = Quadro de Tela (JPEG), 2 = Áudio da Transmissão (PCM), 3 = Voz do Microfone (RNNoise)
                await ForwardMediaToChannelAsync(client, messageBytes);
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[!] Conexão encerrada com {client.Username}: {ex.Message}");
    }
    finally
    {
        clients.TryRemove(clientId, out _);
        await CleanupDirectCallsAsync(client);
        Console.WriteLine($"[-] {client.Username} saiu.");
        await BroadcastRoomStateAsync();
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
                }
                break;
            }

            case "join_channel":
                sender.Channel = root.GetProperty("channel").GetString() ?? "Catacumba Geral";
                sender.IsStreaming = false;
                sender.IsWatchingStream = false;
                sender.IsSpeaking = false;
                Console.WriteLine($"[>] {sender.Username} mudou para '{sender.Channel}'");
                await BroadcastRoomStateAsync();
                break;

            case "leave_voice_call":
                sender.Channel = "";
                sender.IsStreaming = false;
                sender.IsWatchingStream = false;
                sender.IsSpeaking = false;
                Console.WriteLine($"[<] {sender.Username} saiu da chamada.");
                await BroadcastRoomStateAsync();
                break;

            case "stream_status":
                sender.IsStreaming = root.GetProperty("isStreaming").GetBoolean();
                if (!sender.IsStreaming)
                {
                    foreach (var c in clients.Values.Where(c => c.Channel == sender.Channel))
                    {
                        if (!clients.Values.Any(other => other.Channel == sender.Channel && other.IsStreaming))
                        {
                            c.IsWatchingStream = false;
                        }
                    }
                }
                Console.WriteLine($"[🖥️] {sender.Username} transmissão ativa = {sender.IsStreaming}");
                await BroadcastRoomStateAsync();
                break;

            case "watch_stream":
                sender.IsWatchingStream = root.GetProperty("watching").GetBoolean();
                Console.WriteLine($"[👁️] {sender.Username} assistindo transmissão = {sender.IsWatchingStream}");
                break;

            case "speaking_status":
                var isSpeaking = root.GetProperty("isSpeaking").GetBoolean();
                if (sender.IsSpeaking != isSpeaking)
                {
                    sender.IsSpeaking = isSpeaking;
                    await BroadcastRoomStateAsync();
                }
                break;

            case "chat_message":
                var content = root.TryGetProperty("content", out var cProp) ? cProp.GetString()?.Trim() ?? "" : "";
                var imageBase64 = root.TryGetProperty("imageBase64", out var imgProp) ? imgProp.GetString() : null;
                var fileName = root.TryGetProperty("fileName", out var fnProp) ? fnProp.GetString() : null;
                var fileSizeText = root.TryGetProperty("fileSizeText", out var fsProp) ? fsProp.GetString() : null;
                var voiceBase64 = root.TryGetProperty("voiceBase64", out var vbProp) ? vbProp.GetString() : null;
                var voiceDuration = root.TryGetProperty("voiceDuration", out var vdProp) ? vdProp.GetString() : null;
                var targetUser = root.TryGetProperty("targetUser", out var tuProp) ? tuProp.GetString() : null;

                if (!string.IsNullOrEmpty(content) ||
                    !string.IsNullOrEmpty(imageBase64) ||
                    !string.IsNullOrEmpty(fileName) ||
                    !string.IsNullOrEmpty(voiceBase64))
                {
                    Console.WriteLine($"[💬 {sender.Channel}] {sender.Username}: {content} {(fileName is not null ? $"[Anexo: {fileName}]" : "")} {(voiceBase64 is not null ? $"[Áudio: {voiceDuration}]" : "")}");
                    await BroadcastChatMessageAsync(sender, content, imageBase64, fileName, fileSizeText, voiceBase64, voiceDuration, targetUser);
                }
                break;

            case "create_channel":
                var newChannel = root.GetProperty("channelName").GetString()?.Trim();
                if (!string.IsNullOrEmpty(newChannel))
                {
                    var added = false;
                    lock (channelsLock)
                    {
                        if (!channels.Contains(newChannel, StringComparer.OrdinalIgnoreCase))
                        {
                            channels.Add(newChannel);
                            added = true;
                        }
                    }

                    if (added)
                    {
                        SaveServerState();
                        Console.WriteLine($"[+] Canal '{newChannel}' criado por {sender.Username}");
                        await BroadcastRoomStateAsync();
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

            case "kick_member":
                if (sender.Role == "Mestre (Admin)")
                {
                    var targetId = root.GetProperty("targetId").GetString();
                    if (!string.IsNullOrEmpty(targetId) &&
                        targetId != sender.Id &&
                        clients.TryGetValue(targetId, out var target))
                    {
                        Console.WriteLine($"[⚡] {sender.Username} desconectou {target.Username}");
                        await target.Socket.CloseAsync(
                            WebSocketCloseStatus.PolicyViolation,
                            "Removido pelo Mestre (Admin)",
                            CancellationToken.None);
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

async Task ForwardMediaToChannelAsync(ConnectedClient sender, byte[] payload)
{
    if (string.IsNullOrEmpty(sender.Channel))
    {
        return;
    }

    var isVoicePacket = payload[0] == 3;
    var tasks = new List<Task>();

    foreach (var other in clients.Values)
    {
        if (other.Id == sender.Id ||
            other.Channel != sender.Channel ||
            other.Socket.State != WebSocketState.Open)
        {
            continue;
        }

        // Vídeo (1) e Áudio da tela (2) só vão para quem está assistindo; Voz (3) vai para todos na sala!
        if (!isVoicePacket && !other.IsWatchingStream)
        {
            continue;
        }

        if (payload[0] == 1 && other.SendLock.CurrentCount == 0)
        {
            continue;
        }

        tasks.Add(SendBinarySafeAsync(other, payload));
    }

    if (tasks.Count > 0)
    {
        await Task.WhenAll(tasks);
    }
}

async Task SendDirectCallSignalAsync(
    ConnectedClient target,
    string type,
    string callId,
    string username = "",
    string message = "")
{
    if (target.Socket.State != WebSocketState.Open)
    {
        return;
    }

    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        type,
        callId,
        username,
        message
    }));

    await target.SendLock.WaitAsync();
    try
    {
        if (target.Socket.State == WebSocketState.Open)
        {
            await target.Socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None);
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
    session.Caller.IsSpeaking = false;
    session.Callee.IsSpeaking = false;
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

async Task SendBinarySafeAsync(ConnectedClient target, byte[] payload)
{
    await target.SendLock.WaitAsync();
    try
    {
        if (target.Socket.State == WebSocketState.Open)
        {
            await target.Socket.SendAsync(
                new ArraySegment<byte>(payload),
                WebSocketMessageType.Binary,
                true,
                CancellationToken.None);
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

async Task BroadcastChatMessageAsync(
    ConnectedClient sender,
    string content,
    string? imageBase64,
    string? fileName,
    string? fileSizeText,
    string? voiceBase64,
    string? voiceDuration,
    string? targetUser)
{
    var timestamp = DateTime.Now.ToString("HH:mm");

    // Salva no histórico persistente do servidor quando for mensagem pública de canal
    if (string.IsNullOrEmpty(targetUser))
    {
        lock (stateLock)
        {
            chatHistory.Add(new StoredChatMessage
            {
                Sender = sender.Username,
                Role = sender.Role,
                Channel = sender.Channel,
                Content = content,
                ImageBase64 = imageBase64,
                FileName = fileName,
                FileSizeText = fileSizeText,
                VoiceBase64 = voiceBase64,
                VoiceDuration = voiceDuration,
                Timestamp = timestamp
            });

            if (chatHistory.Count > 50)
            {
                chatHistory.RemoveAt(0);
            }
        }
        SaveServerState();
    }

    var msgObj = new
    {
        type = "chat_message",
        sender = sender.Username,
        role = sender.Role,
        channel = sender.Channel,
        content,
        imageBase64,
        fileName,
        fileSizeText,
        voiceBase64,
        voiceDuration,
        targetUser,
        timestamp
    };

    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msgObj));
    foreach (var client in clients.Values)
    {
        if (!string.IsNullOrEmpty(targetUser) &&
            !client.Username.Equals(targetUser, StringComparison.OrdinalIgnoreCase) &&
            client.Id != sender.Id)
        {
            continue;
        }

        if (client.Socket.State == WebSocketState.Open)
        {
            await client.SendLock.WaitAsync();
            try
            {
                await client.Socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    true,
                    CancellationToken.None);
            }
            catch
            {
            }
            finally
            {
                client.SendLock.Release();
            }
        }
    }
}

async Task SendChatHistoryToClientAsync(ConnectedClient target)
{
    StoredChatMessage[] snapshot;
    lock (stateLock)
    {
        snapshot = chatHistory.ToArray();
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
            sender = item.Sender,
            role = item.Role,
            channel = item.Channel,
            content = item.Content,
            imageBase64 = item.ImageBase64,
            fileName = item.FileName,
            fileSizeText = item.FileSizeText,
            voiceBase64 = item.VoiceBase64,
            voiceDuration = item.VoiceDuration,
            targetUser = (string?)null,
            timestamp = item.Timestamp
        };

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msgObj));
        await target.SendLock.WaitAsync();
        try
        {
            await target.Socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                true,
                CancellationToken.None);
        }
        catch
        {
        }
        finally
        {
            target.SendLock.Release();
        }
    }
}

async Task BroadcastRoomStateAsync()
{
    string[] currentChannels;
    lock (channelsLock)
    {
        currentChannels = channels.ToArray();
    }

    var membersList = clients.Values.Select(c => new
    {
        id = c.Id,
        username = c.Username,
        role = c.Role,
        channel = c.Channel,
        isStreaming = c.IsStreaming,
        isSpeaking = c.IsSpeaking
    }).ToArray();

    foreach (var client in clients.Values)
    {
        if (client.Socket.State == WebSocketState.Open)
        {
            var stateObj = new
            {
                type = "room_state",
                selfId = client.Id,
                selfRole = client.Role,
                channels = currentChannels,
                members = membersList
            };

            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(stateObj));
            await client.SendLock.WaitAsync();
            try
            {
                await client.Socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    true,
                    CancellationToken.None);
            }
            catch
            {
            }
            finally
            {
                client.SendLock.Release();
            }
        }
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

        lock (channelsLock)
        {
            foreach (var ch in state.Channels)
            {
                if (!string.IsNullOrWhiteSpace(ch) &&
                    !channels.Contains(ch, StringComparer.OrdinalIgnoreCase))
                {
                    channels.Add(ch);
                }
            }
        }

        lock (stateLock)
        {
            chatHistory.Clear();
            chatHistory.AddRange(state.ChatHistory.TakeLast(50));
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[!] Aviso ao carregar estado do servidor: {ex.Message}");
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
                    Channels = channels.ToList(),
                    ChatHistory = chatHistory.TakeLast(50).ToList()
                };
            }
        }

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(stateFilePath, json);
    }
    catch
    {
    }
}

void StartCloudKeepAliveIfConfigured()
{
    var externalUrl = Environment.GetEnvironmentVariable("RENDER_EXTERNAL_URL")
                      ?? Environment.GetEnvironmentVariable("CORVUS_PUBLIC_URL")
                      ?? "https://corvus-v51b.onrender.com";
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
    public string? PendingCallId { get; set; }
    public string? ActiveCallId { get; set; }
    public bool IsStreaming { get; set; }
    public bool IsWatchingStream { get; set; }
    public bool IsSpeaking { get; set; }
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
    public string Sender { get; set; } = "";
    public string Role { get; set; } = "";
    public string Channel { get; set; } = "Catacumba Geral";
    public string Content { get; set; } = "";
    public string? ImageBase64 { get; set; }
    public string? FileName { get; set; }
    public string? FileSizeText { get; set; }
    public string? VoiceBase64 { get; set; }
    public string? VoiceDuration { get; set; }
    public string Timestamp { get; set; } = "";
}

sealed class PersistedServerState
{
    public List<string> Channels { get; set; } = new();
    public List<StoredChatMessage> ChatHistory { get; set; } = new();
}
