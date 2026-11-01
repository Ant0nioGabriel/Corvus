using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "5050";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

var clients = new ConcurrentDictionary<string, ConnectedClient>();
var channels = new List<string> { "Catacumba Geral", "Cripta dos Jogos" };
var channelsLock = new object();

app.MapGet("/", () => $"Corvus Server ativo na porta {port}!");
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
    var username = context.Request.Query["user"].FirstOrDefault() ?? $"Sombra-{clientId[..4]}";
    var role = clients.IsEmpty ? "Mestre (Admin)" : "Acólito";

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
            case "join_channel":
                sender.Channel = root.GetProperty("channel").GetString() ?? "Catacumba Geral";
                sender.IsStreaming = false;
                sender.IsWatchingStream = false;
                sender.IsSpeaking = false;
                Console.WriteLine($"[>] {sender.Username} mudou para '{sender.Channel}'");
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
        timestamp = DateTime.Now.ToString("HH:mm")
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

sealed class ConnectedClient
{
    public required string Id { get; init; }
    public required string Username { get; set; }
    public required string Role { get; set; }
    public required string Channel { get; set; }
    public bool IsStreaming { get; set; }
    public bool IsWatchingStream { get; set; }
    public bool IsSpeaking { get; set; }
    public required WebSocket Socket { get; init; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}
