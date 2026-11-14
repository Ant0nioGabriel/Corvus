using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Corvus.Models;

namespace Corvus.Network;

public sealed record DirectCallSignal(string Type, string CallId, string Username, string Message);

public sealed record AuthResult(
    bool Ok,
    string Message,
    string Username = "",
    string Email = "",
    string CustomStatus = "",
    string? AvatarBase64 = null,
    string? Token = null);

/// <summary>O servidor recusou a sessão (token ausente, expirado ou inválido): é preciso entrar de novo.</summary>
public sealed class SessionExpiredException : Exception
{
    public SessionExpiredException()
        : base("Sua sessão expirou. Entre novamente com seu e-mail e senha.")
    {
    }
}

public sealed class CorvusNetworkClient : IDisposable
{
    private static readonly HttpClient AuthHttpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _isSendingVideoFrame;
    private int _isSendingCameraFrame;
    private int _isSendingAudioPacket;
    private int _isSendingVoicePacket;
    private readonly DecodeSlot _screenDecodeSlot = new();
    private readonly DecodeSlot _cameraDecodeSlot = new();

    // Fila limitada: se a rede atrasar, descarta a voz mais antiga em vez de acumular latência.
    private readonly Channel<byte[]> _voiceQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(40)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public bool CanSendVideoFrame() =>
        IsConnected && Volatile.Read(ref _isSendingVideoFrame) == 0;

    public event Action<IReadOnlyList<RoomMember>>? RoomStateUpdated;
    public event Action<IReadOnlyList<FriendItem>>? FriendsStateUpdated;
    public event Action<bool, string>? FriendRequestResultReceived;
    public event Action<IReadOnlyList<string>, IReadOnlyList<string>, string, string>? ServerMetadataUpdated;
    public event Action<ChatMessage>? ChatMessageReceived;
    public event Action<string, string>? MessageEdited;
    public event Action<string>? MessageDeleted;
    public event Action<string, bool>? MessagePinned;
    public event Action<string, string>? MessageReactionsUpdated;
    public event Action<Bitmap>? RemoteScreenFrameReceived;
    public event Action<Bitmap>? RemoteCameraFrameReceived;
    public event Action<byte[], int, int>? RemoteStreamAudioReceived;
    public event Action<byte[], int, int>? RemoteVoiceReceived;
    public event Action<string?, byte[], int, int>? RemoteTaggedVoiceReceived;
    public event Action<string?, byte[], int, int>? RemoteTaggedOpusVoiceReceived;
    public event Action<IReadOnlyList<(string ServerId, string Name)>>? JoinedServersUpdated;
    public event Action<int>? PingUpdated;
    public event Action<string>? ConnectionStatusChanged;
    public event Action<DirectCallSignal>? DirectCallSignalReceived;

    public async Task ConnectAsync(string serverAddress, string username)
    {
        await DisconnectAsync();

        _ws = new ClientWebSocket();
        _cts = new CancellationTokenSource();

        var raw = serverAddress.Trim();
        var useSecure = raw.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) ||
                        raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        var cleanAddress = raw
            .Replace("wss://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("ws://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

        // Se for um domínio de nuvem (sem porta explícita e não for localhost), usa wss:// por padrão
        if (!useSecure &&
            !raw.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !cleanAddress.Contains(':') &&
            !cleanAddress.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
        {
            useSecure = true;
        }

        var scheme = useSecure ? "wss" : "ws";
        var token = SessionStore.Get(serverAddress);
        var tokenPart = string.IsNullOrWhiteSpace(token) ? "" : $"&token={Uri.EscapeDataString(token)}";
        var uri = new Uri($"{scheme}://{cleanAddress}/ws?user={Uri.EscapeDataString(username.Trim())}{tokenPart}");
        try
        {
            using var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            connectTimeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            await _ws.ConnectAsync(uri, connectTimeoutCts.Token);
        }
        catch (WebSocketException ex) when (ex.Message.Contains("401", StringComparison.Ordinal))
        {
            SessionStore.Clear(serverAddress);
            throw new SessionExpiredException();
        }

        ConnectionStatusChanged?.Invoke($"Conectado a {cleanAddress}");
        _ = Task.Run(() => ReceiveLoopAsync(_ws, _cts.Token));
        _ = Task.Run(() => PingLoopAsync(_cts.Token));
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsConnected)
        {
            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await SendTextAsync(JsonSerializer.Serialize(new { type = "ping", ts }));
            }
            catch
            {
            }

            try
            {
                await Task.Delay(5000, ct);
            }
            catch
            {
                break;
            }
        }
    }

    private static string BuildHttpBaseUrl(string serverAddress)
    {
        var raw = serverAddress.Trim();
        var useSecure = raw.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) ||
                        raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        var cleanAddress = raw
            .Replace("wss://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("ws://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

        if (!useSecure &&
            !raw.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !cleanAddress.Contains(':') &&
            !cleanAddress.StartsWith("localhost", StringComparison.OrdinalIgnoreCase))
        {
            useSecure = true;
        }

        var scheme = useSecure ? "https" : "http";
        return $"{scheme}://{cleanAddress}";
    }

    public async Task<AuthResult> RegisterAccountAsync(string serverAddress, string email, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || !email.Contains('.'))
        {
            return new AuthResult(false, "Informe um endereço de e-mail válido.");
        }

        if (string.IsNullOrWhiteSpace(username) || username.Trim().Length < 2)
        {
            return new AuthResult(false, "O nome de usuário deve ter pelo menos 2 caracteres.");
        }

        if (string.IsNullOrWhiteSpace(password) || password.Length < 4)
        {
            return new AuthResult(false, "A senha deve ter pelo menos 4 caracteres.");
        }

        return await SendAuthRequestAsync(
            serverAddress,
            $"{BuildHttpBaseUrl(serverAddress)}/auth/register",
            new { email, username, password },
            fallbackUsername: username.Trim(),
            fallbackEmail: email.Trim().ToLowerInvariant());
    }

    public async Task<AuthResult> LoginAccountAsync(string serverAddress, string email, string password)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            return new AuthResult(false, "Preencha seu e-mail e sua senha.");
        }

        var fallbackUser = email.Contains('@') ? email.Split('@')[0] : email.Trim();
        return await SendAuthRequestAsync(
            serverAddress,
            $"{BuildHttpBaseUrl(serverAddress)}/auth/login",
            new { email, password },
            fallbackUsername: fallbackUser,
            fallbackEmail: email.Trim().ToLowerInvariant());
    }

    private static async Task<AuthResult> SendAuthRequestAsync(
        string serverAddress,
        string url,
        object bodyObj,
        string fallbackUsername,
        string fallbackEmail)
    {
        var payload = JsonSerializer.Serialize(bodyObj);
        var lastProblem = "";

        // O plano gratuito da nuvem "dorme": tenta até 3 vezes antes de desistir.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await AuthHttpClient.PostAsync(url, content);
                var json = (await response.Content.ReadAsStringAsync()).Trim();

                if (string.IsNullOrWhiteSpace(json) || !json.StartsWith('{'))
                {
                    lastProblem = "O servidor ainda está acordando ou respondeu algo inesperado.";
                }
                else
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    var ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
                    var message = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() ?? "" : "";
                    var username = root.TryGetProperty("username", out var usProp) ? usProp.GetString() ?? "" : fallbackUsername;
                    var email = root.TryGetProperty("email", out var emProp) ? emProp.GetString() ?? "" : fallbackEmail;
                    var customStatus = root.TryGetProperty("customStatus", out var csProp) ? csProp.GetString() ?? "" : "";
                    var avatarBase64 = root.TryGetProperty("avatarBase64", out var avProp) && avProp.ValueKind == JsonValueKind.String
                        ? avProp.GetString()
                        : null;
                    var token = root.TryGetProperty("token", out var tkProp) && tkProp.ValueKind == JsonValueKind.String
                        ? tkProp.GetString()
                        : null;

                    if (ok && !string.IsNullOrWhiteSpace(token))
                    {
                        SessionStore.Save(serverAddress, token);
                    }

                    return new AuthResult(ok, message, username, email, customStatus, avatarBase64, token);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                lastProblem = "Não foi possível falar com o servidor.";
            }

            if (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(4));
            }
        }

        // Falha de verdade: nunca finge que o login deu certo.
        return new AuthResult(false, $"{lastProblem} Tente novamente em alguns segundos.");
    }

    /// <summary>Apaga as sessões guardadas (usar ao sair da conta).</summary>
    public void ClearSessions() => SessionStore.ClearAll();

    public async Task DisconnectAsync()
    {
        var cts = _cts;
        var ws = _ws;
        _cts = null;
        _ws = null;

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Saindo", closeCts.Token);
                }
            }
            catch
            {
            }
            finally
            {
                ws.Dispose();
            }
        }
    }

    public async Task UpdateProfileAsync(string customStatus, string? avatarBase64)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "update_profile",
            customStatus,
            avatarBase64
        });
        await SendTextAsync(payload);
    }

    public async Task SendFriendRequestAsync(string targetUser)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "friend_request",
            targetUser
        }));
    }

    public async Task RespondToFriendRequestAsync(string targetUser, bool accept)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "friend_response",
            targetUser,
            accept
        }));
    }

    public async Task RemoveFriendAsync(string targetUser)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "friend_remove",
            targetUser
        }));
    }

    public async Task JoinChannelAsync(string channelName)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "join_channel",
            channel = channelName
        });
        await SendTextAsync(payload);
    }

    public async Task LeaveVoiceCallAsync()
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "leave_voice_call"
        });
        await SendTextAsync(payload);
    }

    public async Task RequestDirectCallAsync(string targetUser)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "direct_call_request",
            targetUser
        }));
    }

    public async Task RespondToDirectCallAsync(string callId, bool accept)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = accept ? "direct_call_accept" : "direct_call_decline",
            callId
        }));
    }

    public async Task CancelDirectCallAsync(string callId)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "direct_call_cancel",
            callId
        }));
    }

    public async Task EndDirectCallAsync(string callId)
    {
        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "direct_call_end",
            callId
        }));
    }

    public async Task SetStreamingStatusAsync(bool isStreaming)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "stream_status",
            isStreaming
        });
        await SendTextAsync(payload);
    }

    public async Task SetWatchingStreamAsync(bool watching)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "watch_stream",
            watching
        });
        await SendTextAsync(payload);
    }

    public async Task SetCameraStatusAsync(bool isCameraOn)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "camera_status",
            isCameraOn
        });
        await SendTextAsync(payload);
    }

    public async Task SetSpeakingStatusAsync(bool isSpeaking)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "speaking_status",
            isSpeaking
        });
        await SendTextAsync(payload);
    }

    public async Task SendChatMessageAsync(
        string content,
        string? imageBase64 = null,
        string? fileName = null,
        string? fileSizeText = null,
        string? voiceBase64 = null,
        string? voiceDuration = null,
        string? targetUser = null,
        string? channel = null,
        string? messageId = null,
        string? replyToId = null,
        string? replyToSender = null,
        string? replyToContent = null,
        bool isForwarded = false)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "chat_message",
            messageId,
            content,
            imageBase64,
            fileName,
            fileSizeText,
            voiceBase64,
            voiceDuration,
            targetUser,
            channel,
            replyToId,
            replyToSender,
            replyToContent,
            isForwarded
        });
        await SendTextAsync(payload);
    }

    public async Task EditMessageAsync(string messageId, string content)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "edit_message",
            messageId,
            content
        }));
    }

    public async Task DeleteMessageAsync(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "delete_message",
            messageId
        }));
    }

    public async Task PinMessageAsync(string messageId, bool isPinned)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "pin_message",
            messageId,
            isPinned
        }));
    }

    public async Task ReactToMessageAsync(string messageId, string emoji)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(emoji))
        {
            return;
        }

        await SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "react_message",
            messageId,
            emoji
        }));
    }

    public async Task JoinServerScopeAsync(string serverId, string? serverName = null)
    {
        if (string.IsNullOrWhiteSpace(serverId) || !IsConnected)
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            type = "join_server",
            serverId = serverId.Trim(),
            serverName = string.IsNullOrWhiteSpace(serverName) ? null : serverName.Trim()
        });
        await SendTextAsync(payload);
    }

    public async Task CreateChannelAsync(string channelName, bool isVoice = true)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "create_channel",
            channelName,
            kind = isVoice ? "voice" : "text"
        });
        await SendTextAsync(payload);
    }

    public async Task DeleteChannelAsync(string channelName, bool isVoice)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "delete_channel",
            channelName,
            kind = isVoice ? "voice" : "text"
        });
        await SendTextAsync(payload);
    }

    public async Task RenameChannelAsync(string oldName, string newName, bool isVoice)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "rename_channel",
            oldName,
            newName,
            kind = isVoice ? "voice" : "text"
        });
        await SendTextAsync(payload);
    }

    public async Task ToggleMemberRoleAsync(string targetId)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "toggle_role",
            targetId
        });
        await SendTextAsync(payload);
    }

    public async Task KickMemberAsync(string targetId)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "kick_member",
            targetId
        });
        await SendTextAsync(payload);
    }

    public void TrySendEncodedVideoPacket(byte[] jpegPacket)
    {
        if (!IsConnected || Interlocked.CompareExchange(ref _isSendingVideoFrame, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendBinaryAsync(jpegPacket);
            }
            finally
            {
                Interlocked.Exchange(ref _isSendingVideoFrame, 0);
            }
        });
    }

    public void TrySendCameraPacket(byte[] cameraPacket)
    {
        if (!IsConnected || Interlocked.CompareExchange(ref _isSendingCameraFrame, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendBinaryAsync(cameraPacket);
            }
            finally
            {
                Interlocked.Exchange(ref _isSendingCameraFrame, 0);
            }
        });
    }

    public void TrySendAudioPacket(byte[] audioPacket)
    {
        if (!IsConnected || Interlocked.CompareExchange(ref _isSendingAudioPacket, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendBinaryAsync(audioPacket);
            }
            finally
            {
                Interlocked.Exchange(ref _isSendingAudioPacket, 0);
            }
        });
    }

    public void TrySendVoicePacket(byte[] voicePacket)
    {
        if (!IsConnected)
        {
            return;
        }

        _voiceQueue.Writer.TryWrite(voicePacket);
        if (Interlocked.CompareExchange(ref _isSendingVoicePacket, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(DrainVoiceQueueAsync);
    }

    private async Task DrainVoiceQueueAsync()
    {
        try
        {
            while (_voiceQueue.Reader.TryRead(out var packet))
            {
                await SendBinaryAsync(packet);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isSendingVoicePacket, 0);
            if (IsConnected &&
                _voiceQueue.Reader.TryPeek(out _) &&
                Interlocked.CompareExchange(ref _isSendingVoicePacket, 1, 0) == 0)
            {
                _ = Task.Run(DrainVoiceQueueAsync);
            }
        }
    }

    private async Task SendTextAsync(string json)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(json);
        var ct = _cts?.Token ?? CancellationToken.None;
        try
        {
            await _sendLock.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            using var sendTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sendTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendTimeoutCts.Token);
        }
        catch
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendBinaryAsync(byte[] payload)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return;
        }

        await _sendLock.WaitAsync();
        try
        {
            await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        catch
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private sealed class DecodeSlot
    {
        public int Busy;
    }

    private void DecodeFrameInBackground(byte[] data, DecodeSlot slot, Action<Bitmap>? handler)
    {
        // Se ainda decodificando o quadro anterior, descarta este para não travar o recebimento de voz.
        if (handler is null || Interlocked.CompareExchange(ref slot.Busy, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                using var stream = new MemoryStream(data, 1, data.Length - 1, writable: false);
                var bitmap = new Bitmap(stream);
                Dispatcher.UIThread.Post(() => handler(bitmap));
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref slot.Busy, 0);
            }
        });
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken token)
    {
        var buffer = new byte[512 * 1024];

        try
        {
            while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var data = ms.ToArray();
                if (data.Length == 0)
                {
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var json = Encoding.UTF8.GetString(data);
                    HandleServerJson(json);
                }
                else if (result.MessageType == WebSocketMessageType.Binary && data.Length > 1)
                {
                    if (data[0] == 1)
                    {
                        DecodeFrameInBackground(data, _screenDecodeSlot, RemoteScreenFrameReceived);
                    }
                    else if (data[0] == 2)
                    {
                        RemoteStreamAudioReceived?.Invoke(data, 1, data.Length - 1);
                    }
                    else if (data[0] == 3)
                    {
                        RemoteVoiceReceived?.Invoke(data, 1, data.Length - 1);
                        RemoteTaggedVoiceReceived?.Invoke(null, data, 1, data.Length - 1);
                    }
                    else if (data[0] == 5 && data.Length > 2)
                    {
                        var nameLen = data[1];
                        var pcmStart = 2 + nameLen;
                        if (nameLen > 0 && pcmStart < data.Length)
                        {
                            var senderName = Encoding.UTF8.GetString(data, 2, nameLen);
                            RemoteTaggedVoiceReceived?.Invoke(senderName, data, pcmStart, data.Length - pcmStart);
                        }
                    }
                    else if (data[0] == 7 && data.Length > 2)
                    {
                        var nameLen = data[1];
                        var opusStart = 2 + nameLen;
                        if (nameLen > 0 && opusStart < data.Length)
                        {
                            var senderName = Encoding.UTF8.GetString(data, 2, nameLen);
                            RemoteTaggedOpusVoiceReceived?.Invoke(senderName, data, opusStart, data.Length - opusStart);
                        }
                    }
                    else if (data[0] == 4)
                    {
                        DecodeFrameInBackground(data, _cameraDecodeSlot, RemoteCameraFrameReceived);
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ConnectionStatusChanged?.Invoke("Desconectado do servidor.");
                RoomStateUpdated?.Invoke(Array.Empty<RoomMember>());
            });
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int Length, int Hash), Bitmap> AvatarCache = new();
    private List<RoomMember> _lastRoomMembers = new();

    private static Bitmap? TryDecodeAvatar(JsonElement parent, string propertyName)
    {
        try
        {
            if (parent.TryGetProperty(propertyName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                var b64 = prop.GetString();
                if (!string.IsNullOrWhiteSpace(b64))
                {
                    var key = (b64.Length, string.GetHashCode(b64));
                    return AvatarCache.GetOrAdd(key, _ =>
                    {
                        var bytes = Convert.FromBase64String(b64);
                        using var ms = new MemoryStream(bytes);
                        return new Bitmap(ms);
                    });
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private void HandleServerJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.GetProperty("type").GetString();

            if (type == "pong")
            {
                if (root.TryGetProperty("ts", out var tsProp) && tsProp.TryGetInt64(out var ts))
                {
                    var rtt = (int)Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts, 1, 9999);
                    Dispatcher.UIThread.Post(() => PingUpdated?.Invoke(rtt));
                }
                return;
            }

            if (type == "joined_servers")
            {
                var servers = new List<(string ServerId, string Name)>();
                if (root.TryGetProperty("servers", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in arr.EnumerateArray())
                    {
                        var srvId = s.TryGetProperty("serverId", out var idP) ? idP.GetString() ?? "" : "";
                        var srvName = s.TryGetProperty("name", out var nmP) ? nmP.GetString() ?? srvId : srvId;
                        if (!string.IsNullOrWhiteSpace(srvId))
                        {
                            servers.Add((srvId, srvName));
                        }
                    }
                }
                Dispatcher.UIThread.Post(() => JoinedServersUpdated?.Invoke(servers));
                return;
            }

            if (type is "direct_call_incoming"
                or "direct_call_ringing"
                or "direct_call_failed"
                or "direct_call_declined"
                or "direct_call_cancelled"
                or "direct_call_connected"
                or "direct_call_ended")
            {
                var signal = new DirectCallSignal(
                    type,
                    root.TryGetProperty("callId", out var callId) ? callId.GetString() ?? "" : "",
                    root.TryGetProperty("username", out var username) ? username.GetString() ?? "" : "",
                    root.TryGetProperty("message", out var message) ? message.GetString() ?? "" : "");
                Dispatcher.UIThread.Post(() => DirectCallSignalReceived?.Invoke(signal));
                return;
            }

            if (type == "friends_state")
            {
                var friends = new List<FriendItem>();
                if (root.TryGetProperty("friends", out var friendsArray) &&
                    friendsArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in friendsArray.EnumerateArray())
                    {
                        var fUser = item.TryGetProperty("username", out var uProp) ? uProp.GetString() ?? "" : "";
                        var fStatus = item.TryGetProperty("statusText", out var sProp) ? sProp.GetString() ?? "Offline" : "Offline";
                        var fOnline = item.TryGetProperty("isOnline", out var oProp) && oProp.GetBoolean();
                        var fRelation = item.TryGetProperty("relationState", out var rProp) ? rProp.GetString() ?? "accepted" : "accepted";
                        var fAvatar = TryDecodeAvatar(item, "avatarBase64");

                        if (!string.IsNullOrWhiteSpace(fUser))
                        {
                            friends.Add(new FriendItem(fUser, fStatus, fOnline, "Amigo", fRelation, fAvatar));
                        }
                    }
                }

                Dispatcher.UIThread.Post(() => FriendsStateUpdated?.Invoke(friends));
                return;
            }

            if (type == "friend_request_result")
            {
                var ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
                var msg = root.TryGetProperty("message", out var msgProp)
                    ? msgProp.GetString() ?? (ok ? "Pedido enviado." : "Este usuário não existe.")
                    : (ok ? "Pedido enviado." : "Este usuário não existe.");
                Dispatcher.UIThread.Post(() => FriendRequestResultReceived?.Invoke(ok, msg));
                return;
            }

            if (type == "message_edited")
            {
                var mId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString() : null;
                var newContent = root.TryGetProperty("content", out var cProp) ? cProp.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(mId))
                {
                    Dispatcher.UIThread.Post(() => MessageEdited?.Invoke(mId, newContent));
                }
                return;
            }

            if (type == "message_deleted")
            {
                var mId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(mId))
                {
                    Dispatcher.UIThread.Post(() => MessageDeleted?.Invoke(mId));
                }
                return;
            }

            if (type == "message_pinned")
            {
                var mId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString() : null;
                var isPin = root.TryGetProperty("isPinned", out var pProp) && pProp.ValueKind == JsonValueKind.True;
                if (!string.IsNullOrWhiteSpace(mId))
                {
                    Dispatcher.UIThread.Post(() => MessagePinned?.Invoke(mId, isPin));
                }
                return;
            }

            if (type == "message_reactions")
            {
                var mId = root.TryGetProperty("messageId", out var mProp) ? mProp.GetString() : null;
                var rText = root.TryGetProperty("reactionsText", out var rProp) ? rProp.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(mId))
                {
                    Dispatcher.UIThread.Post(() => MessageReactionsUpdated?.Invoke(mId, rText));
                }
                return;
            }

            if (type == "chat_message")
            {
                Bitmap? attachmentBmp = TryDecodeAvatar(root, "imageBase64");
                Bitmap? senderAvatarBmp = TryDecodeAvatar(root, "senderAvatarBase64");

                byte[]? voiceBytes = null;
                if (root.TryGetProperty("voiceBase64", out var vbProp) &&
                    vbProp.ValueKind == JsonValueKind.String)
                {
                    var vb64 = vbProp.GetString();
                    if (!string.IsNullOrEmpty(vb64))
                    {
                        voiceBytes = Convert.FromBase64String(vb64);
                    }
                }

                var fileName = root.TryGetProperty("fileName", out var fnProp) && fnProp.ValueKind == JsonValueKind.String
                    ? fnProp.GetString()
                    : null;
                var fileSizeText = root.TryGetProperty("fileSizeText", out var fsProp) && fsProp.ValueKind == JsonValueKind.String
                    ? fsProp.GetString()
                    : null;
                var voiceDuration = root.TryGetProperty("voiceDuration", out var vdProp) && vdProp.ValueKind == JsonValueKind.String
                    ? vdProp.GetString()
                    : null;
                var targetUser = root.TryGetProperty("targetUser", out var tuProp) && tuProp.ValueKind == JsonValueKind.String
                    ? tuProp.GetString()
                    : null;
                var messageId = root.TryGetProperty("messageId", out var midProp) && midProp.ValueKind == JsonValueKind.String
                    ? midProp.GetString()
                    : null;
                var isEdited = root.TryGetProperty("isEdited", out var edProp) && edProp.ValueKind == JsonValueKind.True;
                var isPinned = root.TryGetProperty("isPinned", out var pinProp) && pinProp.ValueKind == JsonValueKind.True;
                var replyToId = root.TryGetProperty("replyToId", out var rIdProp) && rIdProp.ValueKind == JsonValueKind.String
                    ? rIdProp.GetString()
                    : null;
                var replyToSender = root.TryGetProperty("replyToSender", out var rSenProp) && rSenProp.ValueKind == JsonValueKind.String
                    ? rSenProp.GetString()
                    : null;
                var replyToContent = root.TryGetProperty("replyToContent", out var rConProp) && rConProp.ValueKind == JsonValueKind.String
                    ? rConProp.GetString()
                    : null;
                var isForwarded = root.TryGetProperty("isForwarded", out var fwdProp) && fwdProp.ValueKind == JsonValueKind.True;
                var reactionsText = root.TryGetProperty("reactionsText", out var rxProp) && rxProp.ValueKind == JsonValueKind.String
                    ? rxProp.GetString()
                    : "";

                var msg = new ChatMessage(
                    root.GetProperty("sender").GetString() ?? "Sombra",
                    root.GetProperty("role").GetString() ?? "Acólito",
                    root.GetProperty("channel").GetString() ?? "",
                    root.GetProperty("content").GetString() ?? "",
                    root.GetProperty("timestamp").GetString() ?? "",
                    attachmentBmp,
                    fileName,
                    fileSizeText,
                    voiceBytes,
                    voiceDuration,
                    targetUser,
                    senderAvatarBmp,
                    messageId,
                    isEdited,
                    isPinned,
                    replyToId,
                    replyToSender,
                    replyToContent,
                    isForwarded,
                    reactionsText);

                Dispatcher.UIThread.Post(() => ChatMessageReceived?.Invoke(msg));
                return;
            }

            if (type == "speaking_state")
            {
                var spkUser = root.TryGetProperty("username", out var uProp) ? uProp.GetString() : null;
                var spkFlag = root.TryGetProperty("isSpeaking", out var sProp) && sProp.GetBoolean();
                if (!string.IsNullOrWhiteSpace(spkUser) && _lastRoomMembers.Count > 0)
                {
                    var updated = new List<RoomMember>(_lastRoomMembers.Count);
                    var changed = false;
                    foreach (var m in _lastRoomMembers)
                    {
                        if (m.Username.Equals(spkUser, StringComparison.OrdinalIgnoreCase))
                        {
                            updated.Add(m with { IsSpeaking = spkFlag });
                            changed = true;
                        }
                        else
                        {
                            updated.Add(m);
                        }
                    }

                    if (changed)
                    {
                        _lastRoomMembers = updated;
                        Dispatcher.UIThread.Post(() => RoomStateUpdated?.Invoke(updated));
                    }
                }
                return;
            }

            if (type != "room_state")
            {
                return;
            }

            var selfId = root.TryGetProperty("selfId", out var idProp) ? idProp.GetString() ?? "" : "";
            var selfRole = root.TryGetProperty("selfRole", out var roleProp) ? roleProp.GetString() ?? "Acólito" : "Acólito";

            var textChannelList = ReadStringArray(root, "textChannels");
            var voiceChannelList = ReadStringArray(root, "voiceChannels");
            if (voiceChannelList.Count == 0)
            {
                // Servidores antigos só enviam "channels" (canais de voz).
                voiceChannelList = ReadStringArray(root, "channels");
            }

            var list = new List<RoomMember>();
            foreach (var item in root.GetProperty("members").EnumerateArray())
            {
                var isSpeaking = item.TryGetProperty("isSpeaking", out var spk) && spk.GetBoolean();
                var isCamOn = item.TryGetProperty("isCameraOn", out var cam) && cam.GetBoolean();
                var customStatus = item.TryGetProperty("customStatus", out var cs) && cs.ValueKind == JsonValueKind.String
                    ? cs.GetString() ?? ""
                    : "";
                var avatarBmp = TryDecodeAvatar(item, "avatarBase64");

                list.Add(new RoomMember(
                    item.GetProperty("id").GetString() ?? "",
                    item.GetProperty("username").GetString() ?? "Sombra",
                    item.GetProperty("role").GetString() ?? "Acólito",
                    item.GetProperty("channel").GetString() ?? "",
                    item.GetProperty("isStreaming").GetBoolean(),
                    isSpeaking,
                    isCamOn,
                    customStatus,
                    avatarBmp));
            }

            _lastRoomMembers = list;

            Dispatcher.UIThread.Post(() =>
            {
                ServerMetadataUpdated?.Invoke(textChannelList, voiceChannelList, selfId, selfRole);
                RoomStateUpdated?.Invoke(list);
            });
        }
        catch
        {
        }
    }

    private static List<string> ReadStringArray(JsonElement root, string propertyName)
    {
        var result = new List<string>();
        if (root.TryGetProperty(propertyName, out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in array.EnumerateArray())
            {
                var value = element.GetString();
                if (!string.IsNullOrEmpty(value))
                {
                    result.Add(value);
                }
            }
        }

        return result;
    }

    public void Dispose()
    {
        _ = DisconnectAsync();
    }
}
