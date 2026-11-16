using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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

    private string _currentUsername = "";
    private byte[] _currentUsernameBytes = Array.Empty<byte>();
    private string? _lastReceivedMessageId;
    private bool _lastSentSpeakingState;
    private long _lastSpeakingSentTicks;
    private readonly ConcurrentDictionary<string, long> _remoteSpeakingLastTicks = new(StringComparer.OrdinalIgnoreCase);

    // Túnel UDP P2P direto (STUN + UDP Hole Punching com fallback automático para WebSocket)
    private UdpClient? _p2pUdp;
    private readonly ConcurrentDictionary<string, PeerP2PState> _p2pPeers = new(StringComparer.OrdinalIgnoreCase);
    private int _p2pFrameSeq;
    private readonly ConcurrentDictionary<(string Sender, ushort FrameId), P2PFrameAssembly> _p2pAssemblies = new();

    private sealed class PeerP2PState
    {
        public IPEndPoint? PublicEndPoint;
        public IPEndPoint? LocalEndPoint;
        public IPEndPoint? ActiveEndPoint;
        public long LastPongTicks;
        public bool IsDirectActive => ActiveEndPoint is not null && Environment.TickCount64 - Interlocked.Read(ref LastPongTicks) < 8000;
    }

    private sealed class P2PFrameAssembly
    {
        public byte MediaType;
        public int TotalChunks;
        public int ReceivedChunks;
        public byte[][] Chunks = Array.Empty<byte[]>();
        public long CreatedTicks = Environment.TickCount64;
    }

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

        _currentUsername = username.Trim();
        _currentUsernameBytes = Encoding.UTF8.GetBytes(_currentUsername);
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
        var deltaPart = string.IsNullOrWhiteSpace(_lastReceivedMessageId) ? "" : $"&lastMsgId={Uri.EscapeDataString(_lastReceivedMessageId)}";
        var uri = new Uri($"{scheme}://{cleanAddress}/ws?user={Uri.EscapeDataString(_currentUsername)}{tokenPart}{deltaPart}");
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
        StartP2PUdpTunnel(_cts.Token);
        _ = Task.Run(() => ReceiveLoopAsync(_ws, _cts.Token));
        _ = Task.Run(() => PingLoopAsync(_cts.Token));
        _ = Task.Run(() => SpeakingDecayLoopAsync(_cts.Token));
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
        var udp = _p2pUdp;
        _cts = null;
        _ws = null;
        _p2pUdp = null;
        _p2pPeers.Clear();
        _p2pAssemblies.Clear();

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (udp is not null)
        {
            try { udp.Dispose(); } catch { }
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
        _p2pPeers.Clear();
        var payload = JsonSerializer.Serialize(new
        {
            type = "join_channel",
            channel = channelName
        });
        await SendTextAsync(payload);
        _ = Task.Run(AnnounceP2PEndpointAsync);
    }

    public async Task LeaveVoiceCallAsync()
    {
        _p2pPeers.Clear();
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
        _p2pPeers.Clear();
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

    public async Task SetWatchingStreamAsync(bool watching, string? streamerUsername = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            type = "watch_stream",
            watching,
            streamer = streamerUsername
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
        var now = Environment.TickCount64;
        if (isSpeaking == _lastSentSpeakingState && now - _lastSpeakingSentTicks < 2500)
        {
            return;
        }

        _lastSentSpeakingState = isSpeaking;
        _lastSpeakingSentTicks = now;

        // Se já estamos conectados em P2P direto com todos os pares da chamada, não precisamos gastar CPU do servidor com speaking_status
        if (AreAllCallPeersP2PConnected())
        {
            return;
        }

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

        // Pré-empacota o nome do remetente no próprio PC do cliente (tipo 6->7 ou 3->5)
        // para que o servidor encaminhe zero-copy sem alocar memória 50x/segundo!
        var taggedPacket = TagVoicePacketForNetwork(voicePacket);
        _voiceQueue.Writer.TryWrite(taggedPacket);
        if (Interlocked.CompareExchange(ref _isSendingVoicePacket, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(DrainVoiceQueueAsync);
    }

    private byte[] TagVoicePacketForNetwork(byte[] voicePacket)
    {
        var nameBytes = _currentUsernameBytes;
        if (voicePacket.Length <= 1 || nameBytes.Length is 0 or > 120)
        {
            return voicePacket;
        }

        if (voicePacket[0] != 6 && voicePacket[0] != 3)
        {
            return voicePacket;
        }

        var audioLen = voicePacket.Length - 1;
        var tagged = new byte[2 + nameBytes.Length + audioLen];
        tagged[0] = voicePacket[0] == 6 ? (byte)7 : (byte)5;
        tagged[1] = (byte)nameBytes.Length;
        Buffer.BlockCopy(nameBytes, 0, tagged, 2, nameBytes.Length);
        Buffer.BlockCopy(voicePacket, 1, tagged, 2 + nameBytes.Length, audioLen);
        return tagged;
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
        // Se todos os participantes da chamada ativa têm túnel UDP P2P direto estabelecido,
        // envia mídia diretamente PC-a-PC (0% de CPU/RAM no servidor Render!)
        if (await TrySendMediaOverP2PUdpAsync(payload))
        {
            return;
        }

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

    private void DispatchIncomingMediaPacket(byte[] data)
    {
        if (data.Length <= 1)
        {
            return;
        }

        var kind = data[0];
        if (kind == 1)
        {
            DecodeFrameInBackground(data, _screenDecodeSlot, RemoteScreenFrameReceived);
        }
        else if (kind is 2 or 8)
        {
            // 2 = PCM legado, 8 = Opus estéreo comprimido no cliente
            RemoteStreamAudioReceived?.Invoke(data, 1, data.Length - 1);
        }
        else if (kind == 3)
        {
            RemoteVoiceReceived?.Invoke(data, 1, data.Length - 1);
            RemoteTaggedVoiceReceived?.Invoke(null, data, 1, data.Length - 1);
        }
        else if (kind == 5 && data.Length > 2)
        {
            var nameLen = data[1];
            var pcmStart = 2 + nameLen;
            if (nameLen > 0 && pcmStart < data.Length)
            {
                var senderName = Encoding.UTF8.GetString(data, 2, nameLen);
                NoteRemoteVoiceActivity(senderName);
                RemoteTaggedVoiceReceived?.Invoke(senderName, data, pcmStart, data.Length - pcmStart);
            }
        }
        else if (kind == 7 && data.Length > 2)
        {
            var nameLen = data[1];
            var opusStart = 2 + nameLen;
            if (nameLen > 0 && opusStart < data.Length)
            {
                var senderName = Encoding.UTF8.GetString(data, 2, nameLen);
                NoteRemoteVoiceActivity(senderName);
                RemoteTaggedOpusVoiceReceived?.Invoke(senderName, data, opusStart, data.Length - opusStart);
            }
        }
        else if (kind == 4)
        {
            DecodeFrameInBackground(data, _cameraDecodeSlot, RemoteCameraFrameReceived);
        }
    }

    private void NoteRemoteVoiceActivity(string senderName)
    {
        if (string.IsNullOrWhiteSpace(senderName))
        {
            return;
        }

        _remoteSpeakingLastTicks[senderName] = Environment.TickCount64;
        var snapshot = _lastRoomMembers;
        for (var i = 0; i < snapshot.Count; i++)
        {
            var m = snapshot[i];
            if (m.Username.Equals(senderName, StringComparison.OrdinalIgnoreCase))
            {
                if (!m.IsSpeaking)
                {
                    var updated = new List<RoomMember>(snapshot);
                    updated[i] = m with { IsSpeaking = true };
                    _lastRoomMembers = updated;
                    Dispatcher.UIThread.Post(() => RoomStateUpdated?.Invoke(updated));
                }
                break;
            }
        }
    }

    private async Task SpeakingDecayLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsConnected)
        {
            try
            {
                await Task.Delay(250, ct);
            }
            catch
            {
                break;
            }

            if (_remoteSpeakingLastTicks.IsEmpty)
            {
                continue;
            }

            var now = Environment.TickCount64;
            List<RoomMember>? updated = null;
            var snapshot = _lastRoomMembers;

            foreach (var kvp in _remoteSpeakingLastTicks)
            {
                if (now - kvp.Value > 650)
                {
                    _remoteSpeakingLastTicks.TryRemove(kvp.Key, out _);
                    for (var i = 0; i < snapshot.Count; i++)
                    {
                        if (snapshot[i].Username.Equals(kvp.Key, StringComparison.OrdinalIgnoreCase) &&
                            snapshot[i].IsSpeaking)
                        {
                            updated ??= new List<RoomMember>(snapshot);
                            updated[i] = updated[i] with { IsSpeaking = false };
                        }
                    }
                }
            }

            if (updated is not null)
            {
                _lastRoomMembers = updated;
                Dispatcher.UIThread.Post(() => RoomStateUpdated?.Invoke(updated));
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken token)
    {
        var rentBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(rentBuffer), token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                byte[] data;
                if (result.EndOfMessage)
                {
                    if (result.Count == 0)
                    {
                        continue;
                    }
                    data = new byte[result.Count];
                    Buffer.BlockCopy(rentBuffer, 0, data, 0, result.Count);
                }
                else
                {
                    using var ms = new MemoryStream(result.Count * 2);
                    ms.Write(rentBuffer, 0, result.Count);
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(rentBuffer), token);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            return;
                        }
                        ms.Write(rentBuffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    data = ms.ToArray();
                    if (data.Length == 0)
                    {
                        continue;
                    }
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var json = Encoding.UTF8.GetString(data);
                    HandleServerJson(json);
                }
                else if (result.MessageType == WebSocketMessageType.Binary && data.Length > 1)
                {
                    DispatchIncomingMediaPacket(data);
                }
            }
        }
        catch
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentBuffer);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ConnectionStatusChanged?.Invoke("Desconectado do servidor.");
                RoomStateUpdated?.Invoke(Array.Empty<RoomMember>());
            });
        }
    }

    private static readonly ConcurrentDictionary<(int Length, int Hash), Bitmap> AvatarCache = new();
    private static readonly ConcurrentDictionary<string, Bitmap> UserAvatarByNameCache = new(StringComparer.OrdinalIgnoreCase);
    private List<RoomMember> _lastRoomMembers = new();

    private static Bitmap? TryDecodeAvatar(JsonElement parent, string propertyName, string? usernameKey = null)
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
                    var bmp = AvatarCache.GetOrAdd(key, _ =>
                    {
                        var bytes = Convert.FromBase64String(b64);
                        using var ms = new MemoryStream(bytes);
                        return new Bitmap(ms);
                    });

                    if (!string.IsNullOrWhiteSpace(usernameKey))
                    {
                        UserAvatarByNameCache[usernameKey] = bmp;
                    }
                    return bmp;
                }
            }

            // Se o servidor omitiu avatarBase64 para economizar RAM/banda (pois o hash não mudou),
            // reutiliza o Bitmap já decodificado na memória do próprio cliente!
            if (!string.IsNullOrWhiteSpace(usernameKey) &&
                UserAvatarByNameCache.TryGetValue(usernameKey, out var cachedBmp))
            {
                return cachedBmp;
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

            if (type == "p2p_endpoint")
            {
                var peerUser = root.TryGetProperty("username", out var puProp) ? puProp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(peerUser) &&
                    !peerUser.Equals(_currentUsername, StringComparison.OrdinalIgnoreCase))
                {
                    var pubIp = root.TryGetProperty("publicIp", out var pip) ? pip.GetString() : null;
                    var pubPort = root.TryGetProperty("publicPort", out var pport) && pport.TryGetInt32(out var pp) ? pp : 0;
                    var locIp = root.TryGetProperty("localIp", out var lip) ? lip.GetString() : null;
                    var locPort = root.TryGetProperty("localPort", out var lport) && lport.TryGetInt32(out var lp) ? lp : 0;
                    var isReply = root.TryGetProperty("isReply", out var rep) && rep.ValueKind == JsonValueKind.True;

                    var state = _p2pPeers.GetOrAdd(peerUser, _ => new PeerP2PState());
                    if (!string.IsNullOrWhiteSpace(pubIp) && pubPort is > 0 and <= 65535 && IPAddress.TryParse(pubIp, out var parsedPub))
                    {
                        state.PublicEndPoint = new IPEndPoint(parsedPub, pubPort);
                    }
                    if (!string.IsNullOrWhiteSpace(locIp) && locPort is > 0 and <= 65535 && IPAddress.TryParse(locIp, out var parsedLoc))
                    {
                        state.LocalEndPoint = new IPEndPoint(parsedLoc, locPort);
                    }

                    _ = Task.Run(() => SendP2PHolePunchPingAsync(state));
                    if (!isReply)
                    {
                        _ = Task.Run(() => AnnounceP2PEndpointAsync(isReply: true));
                    }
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
                if (type == "direct_call_connected")
                {
                    _p2pPeers.Clear();
                    _ = Task.Run(() => AnnounceP2PEndpointAsync());
                }
                else if (type == "direct_call_ended")
                {
                    _p2pPeers.Clear();
                }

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
                        var fAvatar = TryDecodeAvatar(item, "avatarBase64", fUser);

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
                var senderName = root.GetProperty("sender").GetString() ?? "Sombra";
                Bitmap? attachmentBmp = TryDecodeAvatar(root, "imageBase64");
                Bitmap? senderAvatarBmp = TryDecodeAvatar(root, "senderAvatarBase64", senderName);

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
                if (!string.IsNullOrWhiteSpace(messageId))
                {
                    _lastReceivedMessageId = messageId;
                }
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
                    senderName,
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
                var memberUsername = item.GetProperty("username").GetString() ?? "Sombra";
                var isSpeaking = item.TryGetProperty("isSpeaking", out var spk) && spk.GetBoolean();
                if (!isSpeaking && _remoteSpeakingLastTicks.TryGetValue(memberUsername, out var lastSpkTick) &&
                    Environment.TickCount64 - lastSpkTick <= 650)
                {
                    isSpeaking = true;
                }
                var isCamOn = item.TryGetProperty("isCameraOn", out var cam) && cam.GetBoolean();
                var customStatus = item.TryGetProperty("customStatus", out var cs) && cs.ValueKind == JsonValueKind.String
                    ? cs.GetString() ?? ""
                    : "";
                var avatarBmp = TryDecodeAvatar(item, "avatarBase64", memberUsername);

                list.Add(new RoomMember(
                    item.GetProperty("id").GetString() ?? "",
                    memberUsername,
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

    // =========================================================================
    // TÚNEL DE MÍDIA UDP P2P DIRETO (STUN + UDP HOLE PUNCHING)
    // =========================================================================

    private void StartP2PUdpTunnel(CancellationToken ct)
    {
        try
        {
            _p2pUdp = new UdpClient(0);
            _p2pUdp.Client.SendBufferSize = 256 * 1024;
            _p2pUdp.Client.ReceiveBufferSize = 256 * 1024;
            _ = Task.Run(() => P2PReceiveLoopAsync(_p2pUdp, ct));
            _ = Task.Run(() => P2PKeepAliveLoopAsync(_p2pUdp, ct));
        }
        catch
        {
            _p2pUdp = null;
        }
    }

    private async Task AnnounceP2PEndpointAsync() => await AnnounceP2PEndpointAsync(isReply: false);

    private async Task AnnounceP2PEndpointAsync(bool isReply)
    {
        var udp = _p2pUdp;
        if (udp is null || !IsConnected)
        {
            return;
        }

        try
        {
            var localEp = (IPEndPoint?)udp.Client.LocalEndPoint;
            var localIp = GetBestLocalIPv4Address();
            var localPort = localEp?.Port ?? 0;

            var publicEp = await QueryGoogleStunAsync(udp);
            await SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "p2p_endpoint",
                publicIp = publicEp?.Address.ToString(),
                publicPort = publicEp?.Port ?? 0,
                localIp,
                localPort,
                isReply
            }));
        }
        catch
        {
        }
    }

    private static string? GetBestLocalIPv4Address()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect("8.8.8.8", 65530);
            return (probe.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<IPEndPoint?> QueryGoogleStunAsync(UdpClient udp)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync("stun.l.google.com");
            var stunIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (stunIp is null)
            {
                return null;
            }

            var stunEp = new IPEndPoint(stunIp, 19302);
            // RFC 5389 Binding Request (20 bytes)
            var req = new byte[20];
            req[0] = 0x00;
            req[1] = 0x01; // Binding Request
            req[4] = 0x21;
            req[5] = 0x12;
            req[6] = 0xA4;
            req[7] = 0x42; // Magic Cookie 0x2112A442
            Random.Shared.NextBytes(req.AsSpan(8, 12));

            await udp.SendAsync(req, req.Length, stunEp);
            return null; // A resposta STUN é lida no P2PReceiveLoopAsync
        }
        catch
        {
            return null;
        }
    }

    private IPEndPoint? _discoveredStunPublicEndpoint;

    private static IPEndPoint? TryParseStunBindingResponse(byte[] buf)
    {
        if (buf.Length < 20 || buf[0] != 0x01 || buf[1] != 0x01)
        {
            return null;
        }

        var idx = 20;
        while (idx + 4 <= buf.Length)
        {
            var attrType = (buf[idx] << 8) | buf[idx + 1];
            var attrLen = (buf[idx + 2] << 8) | buf[idx + 3];
            idx += 4;
            if (idx + attrLen > buf.Length)
            {
                break;
            }

            // 0x0020 = XOR-MAPPED-ADDRESS (RFC 5389)
            if (attrType == 0x0020 && attrLen >= 8 && buf[idx + 1] == 0x01)
            {
                var port = ((buf[idx + 2] << 8) | buf[idx + 3]) ^ 0x2112;
                var ipBytes = new byte[4];
                ipBytes[0] = (byte)(buf[idx + 4] ^ 0x21);
                ipBytes[1] = (byte)(buf[idx + 5] ^ 0x12);
                ipBytes[2] = (byte)(buf[idx + 6] ^ 0xA4);
                ipBytes[3] = (byte)(buf[idx + 7] ^ 0x42);
                return new IPEndPoint(new IPAddress(ipBytes), port);
            }

            // 0x0001 = MAPPED-ADDRESS
            if (attrType == 0x0001 && attrLen >= 8 && buf[idx + 1] == 0x01)
            {
                var port = (buf[idx + 2] << 8) | buf[idx + 3];
                var ipBytes = new byte[4];
                Buffer.BlockCopy(buf, idx + 4, ipBytes, 0, 4);
                return new IPEndPoint(new IPAddress(ipBytes), port);
            }

            idx += (attrLen + 3) & ~3;
        }

        return null;
    }

    private async Task SendP2PHolePunchPingAsync(PeerP2PState state)
    {
        var udp = _p2pUdp;
        if (udp is null || _currentUsernameBytes.Length == 0)
        {
            return;
        }

        var ping = new byte[4 + _currentUsernameBytes.Length];
        ping[0] = 0xC0;
        ping[1] = 0x56;
        ping[2] = 0x01; // P2P Ping
        ping[3] = (byte)_currentUsernameBytes.Length;
        Buffer.BlockCopy(_currentUsernameBytes, 0, ping, 4, _currentUsernameBytes.Length);

        try
        {
            if (state.LocalEndPoint is not null)
            {
                await udp.SendAsync(ping, ping.Length, state.LocalEndPoint);
            }
            if (state.PublicEndPoint is not null)
            {
                await udp.SendAsync(ping, ping.Length, state.PublicEndPoint);
            }
        }
        catch
        {
        }
    }

    private async Task P2PKeepAliveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsConnected)
        {
            try
            {
                await Task.Delay(2000, ct);
            }
            catch
            {
                break;
            }

            foreach (var kvp in _p2pPeers)
            {
                await SendP2PHolePunchPingAsync(kvp.Value);
            }

            // Limpa montagens de frames UDP antigas (> 1.5s)
            var now = Environment.TickCount64;
            foreach (var asm in _p2pAssemblies)
            {
                if (now - asm.Value.CreatedTicks > 1500)
                {
                    _p2pAssemblies.TryRemove(asm.Key, out _);
                }
            }
        }
    }

    private async Task P2PReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await udp.ReceiveAsync(ct);
                var buf = res.Buffer;
                if (buf.Length < 4)
                {
                    continue;
                }

                // Resposta STUN (0x0101)
                if (buf[0] == 0x01 && buf[1] == 0x01)
                {
                    var stunEp = TryParseStunBindingResponse(buf);
                    if (stunEp is not null)
                    {
                        var prev = _discoveredStunPublicEndpoint;
                        _discoveredStunPublicEndpoint = stunEp;
                        if (prev is null || !prev.Equals(stunEp))
                        {
                            var localEp = (IPEndPoint?)udp.Client.LocalEndPoint;
                            await SendTextAsync(JsonSerializer.Serialize(new
                            {
                                type = "p2p_endpoint",
                                publicIp = stunEp.Address.ToString(),
                                publicPort = stunEp.Port,
                                localIp = GetBestLocalIPv4Address(),
                                localPort = localEp?.Port ?? 0,
                                isReply = true
                            }));
                        }
                    }
                    continue;
                }

                if (buf[0] != 0xC0 || buf[1] != 0x56)
                {
                    continue;
                }

                var p2pKind = buf[2];
                if (p2pKind == 0x01) // P2P Ping -> responde Pong e ativa o endpoint!
                {
                    var nameLen = buf[3];
                    if (4 + nameLen <= buf.Length && nameLen > 0)
                    {
                        var peerName = Encoding.UTF8.GetString(buf, 4, nameLen);
                        var state = _p2pPeers.GetOrAdd(peerName, _ => new PeerP2PState());
                        state.ActiveEndPoint = res.RemoteEndPoint;
                        Interlocked.Exchange(ref state.LastPongTicks, Environment.TickCount64);

                        var pong = new byte[4 + _currentUsernameBytes.Length];
                        pong[0] = 0xC0;
                        pong[1] = 0x56;
                        pong[2] = 0x02; // P2P Pong
                        pong[3] = (byte)_currentUsernameBytes.Length;
                        Buffer.BlockCopy(_currentUsernameBytes, 0, pong, 4, _currentUsernameBytes.Length);
                        await udp.SendAsync(pong, pong.Length, res.RemoteEndPoint);
                    }
                }
                else if (p2pKind == 0x02) // P2P Pong
                {
                    var nameLen = buf[3];
                    if (4 + nameLen <= buf.Length && nameLen > 0)
                    {
                        var peerName = Encoding.UTF8.GetString(buf, 4, nameLen);
                        var state = _p2pPeers.GetOrAdd(peerName, _ => new PeerP2PState());
                        state.ActiveEndPoint = res.RemoteEndPoint;
                        Interlocked.Exchange(ref state.LastPongTicks, Environment.TickCount64);
                    }
                }
                else if (p2pKind == 0x10 && buf.Length > 4) // Pacote de mídia único [0xC0, 0x56, 0x10, ...mediaPayload]
                {
                    var media = new byte[buf.Length - 3];
                    Buffer.BlockCopy(buf, 3, media, 0, media.Length);
                    DispatchIncomingMediaPacket(media);
                }
                else if (p2pKind == 0x11 && buf.Length > 9) // Pacote de mídia fragmentado (frames de vídeo/tela)
                {
                    var frameId = (ushort)((buf[3] << 8) | buf[4]);
                    var chunkIdx = buf[5];
                    var chunkCount = buf[6];
                    var mediaType = buf[7];
                    if (chunkCount is > 0 and <= 64 && chunkIdx < chunkCount)
                    {
                        var senderKey = res.RemoteEndPoint.ToString();
                        var asm = _p2pAssemblies.GetOrAdd((senderKey, frameId), _ => new P2PFrameAssembly
                        {
                            MediaType = mediaType,
                            TotalChunks = chunkCount,
                            Chunks = new byte[chunkCount][]
                        });

                        lock (asm)
                        {
                            if (asm.Chunks[chunkIdx] is null)
                            {
                                var chunkData = new byte[buf.Length - 8];
                                Buffer.BlockCopy(buf, 8, chunkData, 0, chunkData.Length);
                                asm.Chunks[chunkIdx] = chunkData;
                                asm.ReceivedChunks++;

                                if (asm.ReceivedChunks == asm.TotalChunks)
                                {
                                    _p2pAssemblies.TryRemove((senderKey, frameId), out _);
                                    var totalBytes = 1;
                                    for (var i = 0; i < asm.TotalChunks; i++)
                                    {
                                        totalBytes += asm.Chunks[i].Length;
                                    }

                                    var fullPacket = new byte[totalBytes];
                                    fullPacket[0] = asm.MediaType;
                                    var dst = 1;
                                    for (var i = 0; i < asm.TotalChunks; i++)
                                    {
                                        var c = asm.Chunks[i];
                                        Buffer.BlockCopy(c, 0, fullPacket, dst, c.Length);
                                        dst += c.Length;
                                    }

                                    DispatchIncomingMediaPacket(fullPacket);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private bool AreAllCallPeersP2PConnected()
    {
        if (_p2pUdp is null || _p2pPeers.IsEmpty)
        {
            return false;
        }

        var activeCount = 0;
        foreach (var kvp in _p2pPeers)
        {
            if (!kvp.Value.IsDirectActive)
            {
                return false;
            }
            activeCount++;
        }

        return activeCount > 0;
    }

    private async Task<bool> TrySendMediaOverP2PUdpAsync(byte[] payload)
    {
        var udp = _p2pUdp;
        if (udp is null || payload.Length <= 1 || !AreAllCallPeersP2PConnected())
        {
            return false;
        }

        try
        {
            if (payload.Length <= 1300)
            {
                var dgram = new byte[3 + payload.Length];
                dgram[0] = 0xC0;
                dgram[1] = 0x56;
                dgram[2] = 0x10;
                Buffer.BlockCopy(payload, 0, dgram, 3, payload.Length);

                foreach (var kvp in _p2pPeers)
                {
                    var ep = kvp.Value.ActiveEndPoint;
                    if (ep is not null && kvp.Value.IsDirectActive)
                    {
                        await udp.SendAsync(dgram, dgram.Length, ep);
                    }
                }
                return true;
            }

            // Fragmenta quadros JPEG de câmera/tela em fatias de 1200 bytes
            const int maxSlice = 1200;
            var rawBodyLen = payload.Length - 1;
            var chunkCount = (rawBodyLen + maxSlice - 1) / maxSlice;
            if (chunkCount > 60)
            {
                return false;
            }

            var frameId = (ushort)Interlocked.Increment(ref _p2pFrameSeq);
            var mediaType = payload[0];

            for (var idx = 0; idx < chunkCount; idx++)
            {
                var srcOffset = 1 + idx * maxSlice;
                var sliceLen = Math.Min(maxSlice, payload.Length - srcOffset);
                var dgram = new byte[8 + sliceLen];
                dgram[0] = 0xC0;
                dgram[1] = 0x56;
                dgram[2] = 0x11;
                dgram[3] = (byte)(frameId >> 8);
                dgram[4] = (byte)(frameId & 0xFF);
                dgram[5] = (byte)idx;
                dgram[6] = (byte)chunkCount;
                dgram[7] = mediaType;
                Buffer.BlockCopy(payload, srcOffset, dgram, 8, sliceLen);

                foreach (var kvp in _p2pPeers)
                {
                    var ep = kvp.Value.ActiveEndPoint;
                    if (ep is not null && kvp.Value.IsDirectActive)
                    {
                        await udp.SendAsync(dgram, dgram.Length, ep);
                    }
                }
            }

            return true;
        }
        catch
        {
            return false;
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
