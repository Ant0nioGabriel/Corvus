using Npgsql;

/// <summary>
/// Persistência em PostgreSQL (contas, amizades, canais e histórico de mensagens).
/// Configurada pela variável de ambiente DATABASE_URL.
/// </summary>
internal sealed class CorvusDatabase
{
    private const int MaxStoredMessages = 500;

    private readonly NpgsqlDataSource _dataSource;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private long _lastFriendshipsVersion;
    private long _lastChannelsVersion;

    private CorvusDatabase(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public static CorvusDatabase? TryCreateFromEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable("DATABASE_URL");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return new CorvusDatabase(NpgsqlDataSource.Create(BuildConnectionString(raw)));
    }

    private static string BuildConnectionString(string raw)
    {
        raw = raw.Trim();
        var trustCertificate = string.Equals(
            Environment.GetEnvironmentVariable("CORVUS_DB_TRUST_CERT"), "true", StringComparison.OrdinalIgnoreCase);

        NpgsqlConnectionStringBuilder builder;
        if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(raw);
            var userInfo = uri.UserInfo.Split(':', 2);
            builder = new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host,
                Port = uri.Port > 0 ? uri.Port : 5432,
                Username = Uri.UnescapeDataString(userInfo[0]),
                Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
                Database = uri.AbsolutePath.TrimStart('/')
            };

            var sslMode = System.Web.HttpUtility.ParseQueryString(uri.Query)["sslmode"];
            var isLocal = uri.Host is "localhost" or "127.0.0.1";
            if (isLocal || string.Equals(sslMode, "disable", StringComparison.OrdinalIgnoreCase))
            {
                builder.SslMode = SslMode.Prefer;
            }
            else
            {
                // Valida o certificado do banco; CORVUS_DB_TRUST_CERT=true volta a só criptografar (sem validar).
                builder.SslMode = trustCertificate ? SslMode.Require : SslMode.VerifyFull;
            }
        }
        else
        {
            builder = new NpgsqlConnectionStringBuilder(raw);
        }

        builder.Timeout = 30;
        builder.MaxPoolSize = 10;
        // Bancos gratuitos (Neon etc.) derrubam conexões ociosas; evita reutilizar conexões velhas.
        builder.ConnectionIdleLifetime = 30;
        return builder.ConnectionString;
    }

    public async Task InitializeAsync()
    {
        const string ddl = """
            CREATE TABLE IF NOT EXISTS users (
                username_key  text PRIMARY KEY,
                username      text NOT NULL,
                email         text NOT NULL DEFAULT '',
                password_hash text NOT NULL DEFAULT '',
                custom_status text NOT NULL DEFAULT '',
                avatar_base64 text,
                user_id       text NOT NULL DEFAULT '',
                user_tag      text NOT NULL DEFAULT '',
                handle_key    text NOT NULL DEFAULT '',
                created_at    timestamptz NOT NULL DEFAULT now()
            );
            ALTER TABLE users ADD COLUMN IF NOT EXISTS user_id text NOT NULL DEFAULT '';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS user_tag text NOT NULL DEFAULT '';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS handle_key text NOT NULL DEFAULT '';
            CREATE UNIQUE INDEX IF NOT EXISTS users_email_key ON users (lower(email)) WHERE email <> '';
            CREATE UNIQUE INDEX IF NOT EXISTS users_user_id_key ON users (user_id) WHERE user_id <> '';
            CREATE UNIQUE INDEX IF NOT EXISTS users_handle_key_idx ON users (handle_key) WHERE handle_key <> '';

            CREATE TABLE IF NOT EXISTS friendships (
                requester text NOT NULL,
                addressee text NOT NULL,
                status    text NOT NULL,
                PRIMARY KEY (requester, addressee)
            );

            CREATE TABLE IF NOT EXISTS channels (
                name     text NOT NULL,
                position integer NOT NULL
            );
            ALTER TABLE channels ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'voice';
            ALTER TABLE channels DROP CONSTRAINT IF EXISTS channels_pkey;
            CREATE UNIQUE INDEX IF NOT EXISTS channels_kind_name_key ON channels (kind, lower(name));

            CREATE TABLE IF NOT EXISTS chat_messages (
                id                    bigserial PRIMARY KEY,
                sender                text NOT NULL,
                role                  text NOT NULL,
                channel               text NOT NULL,
                content               text NOT NULL,
                image_base64          text,
                file_name             text,
                file_size_text        text,
                voice_base64          text,
                voice_duration        text,
                target_user           text,
                sender_avatar_base64  text,
                sent_at_text          text NOT NULL,
                message_id            text NOT NULL DEFAULT '',
                is_edited             boolean NOT NULL DEFAULT false,
                is_pinned             boolean NOT NULL DEFAULT false,
                reply_to_id           text,
                reply_to_sender       text,
                reply_to_content      text,
                is_forwarded          boolean NOT NULL DEFAULT false,
                reactions_text        text NOT NULL DEFAULT '',
                created_at            timestamptz NOT NULL DEFAULT now()
            );
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS message_id text NOT NULL DEFAULT '';
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS is_edited boolean NOT NULL DEFAULT false;
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS is_pinned boolean NOT NULL DEFAULT false;
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS reply_to_id text;
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS reply_to_sender text;
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS reply_to_content text;
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS is_forwarded boolean NOT NULL DEFAULT false;
            ALTER TABLE chat_messages ADD COLUMN IF NOT EXISTS reactions_text text NOT NULL DEFAULT '';
            CREATE TABLE IF NOT EXISTS servers (
                server_id      text PRIMARY KEY,
                name           text NOT NULL,
                owner_username text NOT NULL DEFAULT '',
                created_at     timestamptz NOT NULL DEFAULT now()
            );

            CREATE TABLE IF NOT EXISTS server_members (
                server_id text NOT NULL,
                username  text NOT NULL,
                joined_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (server_id, username)
            );
            """;

        await using var command = _dataSource.CreateCommand(ddl);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<PersistedServerState> LoadAsync()
    {
        var state = new PersistedServerState();
        await using var connection = await _dataSource.OpenConnectionAsync();

        await using (var cmd = new NpgsqlCommand(
                         "SELECT name, kind FROM channels ORDER BY position", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                if (reader.GetString(1) == "text")
                {
                    state.TextChannels.Add(reader.GetString(0));
                }
                else
                {
                    state.Channels.Add(reader.GetString(0));
                }
            }
        }

        await using (var cmd = new NpgsqlCommand(
                         "SELECT requester, addressee, status FROM friendships", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                state.Friendships.Add(new StoredFriendship
                {
                    Requester = reader.GetString(0),
                    Addressee = reader.GetString(1),
                    Status = reader.GetString(2)
                });
            }
        }

        await using (var cmd = new NpgsqlCommand(
                         "SELECT username, email, password_hash, custom_status, avatar_base64, user_id, user_tag FROM users", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                state.UserProfiles.Add(new StoredUserProfile
                {
                    Username = reader.GetString(0),
                    Email = reader.GetString(1),
                    PasswordHash = reader.GetString(2),
                    CustomStatus = reader.GetString(3),
                    AvatarBase64 = reader.IsDBNull(4) ? null : reader.GetString(4),
                    UserId = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    UserTag = reader.IsDBNull(6) ? "" : reader.GetString(6)
                });
            }
        }

        await using (var cmd = new NpgsqlCommand(
                         "SELECT server_id, name, owner_username FROM servers", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                state.Servers.Add(new StoredServer
                {
                    ServerId = reader.GetString(0),
                    Name = reader.GetString(1),
                    OwnerUsername = reader.GetString(2)
                });
            }
        }

        await using (var cmd = new NpgsqlCommand(
                         "SELECT server_id, username FROM server_members", connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                state.ServerMembers.Add(new StoredServerMember
                {
                    ServerId = reader.GetString(0),
                    Username = reader.GetString(1)
                });
            }
        }

        await using (var cmd = new NpgsqlCommand(
                         """
                         SELECT sender, role, channel, content, image_base64, file_name, file_size_text,
                                voice_base64, voice_duration, target_user, sender_avatar_base64, sent_at_text,
                                id, message_id, is_edited, is_pinned, reply_to_id, reply_to_sender, reply_to_content,
                                is_forwarded, reactions_text
                         FROM (SELECT * FROM chat_messages ORDER BY id DESC LIMIT 200) recent
                         ORDER BY id
                         """, connection))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var dbId = reader.GetInt64(12);
                var rawMsgId = reader.IsDBNull(13) ? "" : reader.GetString(13);
                state.ChatHistory.Add(new StoredChatMessage
                {
                    MessageId = string.IsNullOrWhiteSpace(rawMsgId) ? $"db-{dbId}" : rawMsgId,
                    Sender = reader.GetString(0),
                    Role = reader.GetString(1),
                    Channel = reader.GetString(2),
                    Content = reader.GetString(3),
                    ImageBase64 = reader.IsDBNull(4) ? null : reader.GetString(4),
                    FileName = reader.IsDBNull(5) ? null : reader.GetString(5),
                    FileSizeText = reader.IsDBNull(6) ? null : reader.GetString(6),
                    VoiceBase64 = reader.IsDBNull(7) ? null : reader.GetString(7),
                    VoiceDuration = reader.IsDBNull(8) ? null : reader.GetString(8),
                    TargetUser = reader.IsDBNull(9) ? null : reader.GetString(9),
                    SenderAvatarBase64 = reader.IsDBNull(10) ? null : reader.GetString(10),
                    Timestamp = reader.GetString(11),
                    IsEdited = !reader.IsDBNull(14) && reader.GetBoolean(14),
                    IsPinned = !reader.IsDBNull(15) && reader.GetBoolean(15),
                    ReplyToId = reader.IsDBNull(16) ? null : reader.GetString(16),
                    ReplyToSender = reader.IsDBNull(17) ? null : reader.GetString(17),
                    ReplyToContent = reader.IsDBNull(18) ? null : reader.GetString(18),
                    IsForwarded = !reader.IsDBNull(19) && reader.GetBoolean(19),
                    ReactionsText = reader.IsDBNull(20) ? "" : reader.GetString(20)
                });
            }
        }

        return state;
    }

    public async Task<bool> IsEmptyAsync()
    {
        await using var cmd = _dataSource.CreateCommand(
            "SELECT NOT EXISTS (SELECT 1 FROM users) AND NOT EXISTS (SELECT 1 FROM friendships) AND NOT EXISTS (SELECT 1 FROM chat_messages)");
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>Cria ou atualiza a conta completa (e-mail, senha, perfil).</summary>
    public async Task UpsertUserAsync(StoredUserProfile profile)
    {
        var handleKey = NormalizeHandleKey(profile.Username);
        var userId = string.IsNullOrWhiteSpace(profile.UserId) ? Guid.NewGuid().ToString("N") : profile.UserId;
        await using var cmd = _dataSource.CreateCommand(
            """
            INSERT INTO users (username_key, username, email, password_hash, custom_status, avatar_base64, user_id, user_tag, handle_key)
            VALUES (lower($1), $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (username_key) DO UPDATE SET
                username = EXCLUDED.username,
                email = EXCLUDED.email,
                password_hash = EXCLUDED.password_hash,
                custom_status = EXCLUDED.custom_status,
                avatar_base64 = EXCLUDED.avatar_base64,
                user_id = CASE WHEN users.user_id = '' THEN EXCLUDED.user_id ELSE users.user_id END,
                user_tag = CASE WHEN users.user_tag = '' THEN EXCLUDED.user_tag ELSE users.user_tag END,
                handle_key = EXCLUDED.handle_key
            """);
        cmd.Parameters.AddWithValue(profile.Username);
        cmd.Parameters.AddWithValue(profile.Username);
        cmd.Parameters.AddWithValue(profile.Email ?? "");
        cmd.Parameters.AddWithValue(profile.PasswordHash ?? "");
        cmd.Parameters.AddWithValue(profile.CustomStatus ?? "");
        cmd.Parameters.AddWithValue((object?)profile.AvatarBase64 ?? DBNull.Value);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(profile.UserTag ?? "");
        cmd.Parameters.AddWithValue(handleKey);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string NormalizeHandleKey(string username) =>
        new string((username ?? "").Trim().ToLowerInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray());

    public async Task UpdateAuthCredentialsAsync(string username, string passwordHash, string userId, string userTag)
    {
        await using var cmd = _dataSource.CreateCommand(
            """
            UPDATE users
            SET password_hash = CASE WHEN $2 <> '' THEN $2 ELSE password_hash END,
                user_id = CASE WHEN user_id = '' THEN $3 ELSE user_id END,
                user_tag = CASE WHEN user_tag = '' THEN $4 ELSE user_tag END
            WHERE username_key = lower($1)
            """);
        cmd.Parameters.AddWithValue(username);
        cmd.Parameters.AddWithValue(passwordHash ?? "");
        cmd.Parameters.AddWithValue(userId ?? "");
        cmd.Parameters.AddWithValue(userTag ?? "");
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Atualiza apenas status/avatar, sem tocar em e-mail e senha.</summary>
    public async Task UpdateProfileAsync(string username, string customStatus, string? avatarBase64)
    {
        await using var cmd = _dataSource.CreateCommand(
            """
            INSERT INTO users (username_key, username, custom_status, avatar_base64)
            VALUES (lower($1), $2, $3, $4)
            ON CONFLICT (username_key) DO UPDATE SET
                custom_status = EXCLUDED.custom_status,
                avatar_base64 = EXCLUDED.avatar_base64
            """);
        cmd.Parameters.AddWithValue(username);
        cmd.Parameters.AddWithValue(username);
        cmd.Parameters.AddWithValue(customStatus ?? "");
        cmd.Parameters.AddWithValue((object?)avatarBase64 ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task ReplaceFriendshipsAsync(IReadOnlyList<StoredFriendship> friendships, long version)
    {
        await _writeLock.WaitAsync();
        try
        {
            if (version < _lastFriendshipsVersion)
            {
                return;
            }

            await using var connection = await _dataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            await using (var delete = new NpgsqlCommand("DELETE FROM friendships", connection, transaction))
            {
                await delete.ExecuteNonQueryAsync();
            }

            foreach (var friendship in friendships)
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO friendships (requester, addressee, status) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING",
                    connection, transaction);
                insert.Parameters.AddWithValue(friendship.Requester);
                insert.Parameters.AddWithValue(friendship.Addressee);
                insert.Parameters.AddWithValue(friendship.Status);
                await insert.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
            _lastFriendshipsVersion = version;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ReplaceChannelsAsync(
        IReadOnlyList<string> textChannels, IReadOnlyList<string> voiceChannels, long version)
    {
        await _writeLock.WaitAsync();
        try
        {
            if (version < _lastChannelsVersion)
            {
                return;
            }

            await using var connection = await _dataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            await using (var delete = new NpgsqlCommand("DELETE FROM channels", connection, transaction))
            {
                await delete.ExecuteNonQueryAsync();
            }

            var position = 0;
            foreach (var (kind, names) in new[] { ("text", textChannels), ("voice", voiceChannels) })
            {
                foreach (var name in names)
                {
                    await using var insert = new NpgsqlCommand(
                        "INSERT INTO channels (name, kind, position) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING",
                        connection, transaction);
                    insert.Parameters.AddWithValue(name);
                    insert.Parameters.AddWithValue(kind);
                    insert.Parameters.AddWithValue(position++);
                    await insert.ExecuteNonQueryAsync();
                }
            }

            await transaction.CommitAsync();
            _lastChannelsVersion = version;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task InsertMessageAsync(StoredChatMessage message)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();

        await using (var insert = new NpgsqlCommand(
                         """
                         INSERT INTO chat_messages
                             (sender, role, channel, content, image_base64, file_name, file_size_text,
                              voice_base64, voice_duration, target_user, sender_avatar_base64, sent_at_text,
                              message_id, is_edited, is_pinned, reply_to_id, reply_to_sender, reply_to_content,
                              is_forwarded, reactions_text)
                         VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20)
                         """, connection))
        {
            insert.Parameters.AddWithValue(message.Sender);
            insert.Parameters.AddWithValue(message.Role);
            insert.Parameters.AddWithValue(message.Channel);
            insert.Parameters.AddWithValue(message.Content);
            insert.Parameters.AddWithValue((object?)message.ImageBase64 ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.FileName ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.FileSizeText ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.VoiceBase64 ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.VoiceDuration ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.TargetUser ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.SenderAvatarBase64 ?? DBNull.Value);
            insert.Parameters.AddWithValue(message.Timestamp);
            insert.Parameters.AddWithValue(message.MessageId ?? "");
            insert.Parameters.AddWithValue(message.IsEdited);
            insert.Parameters.AddWithValue(message.IsPinned);
            insert.Parameters.AddWithValue((object?)message.ReplyToId ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.ReplyToSender ?? DBNull.Value);
            insert.Parameters.AddWithValue((object?)message.ReplyToContent ?? DBNull.Value);
            insert.Parameters.AddWithValue(message.IsForwarded);
            insert.Parameters.AddWithValue(message.ReactionsText ?? "");
            await insert.ExecuteNonQueryAsync();
        }

        // Mantém o banco pequeno (planos gratuitos têm pouco espaço): só as últimas mensagens.
        await using var prune = new NpgsqlCommand(
            "DELETE FROM chat_messages WHERE id <= (SELECT id FROM chat_messages ORDER BY id DESC OFFSET $1 LIMIT 1)",
            connection);
        prune.Parameters.AddWithValue(MaxStoredMessages);
        await prune.ExecuteNonQueryAsync();
    }

    public async Task UpdateMessageContentAsync(string messageId, string content)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        var trimmed = messageId.Trim();
        if (TryParseLegacyDbRowId(trimmed, out var legacyId))
        {
            await using var legacyCmd = _dataSource.CreateCommand(
                "UPDATE chat_messages SET content = $1, is_edited = true WHERE message_id = $2 OR (COALESCE(message_id, '') = '' AND id = $3)");
            legacyCmd.Parameters.AddWithValue(content ?? "");
            legacyCmd.Parameters.AddWithValue(trimmed);
            legacyCmd.Parameters.AddWithValue(legacyId);
            await legacyCmd.ExecuteNonQueryAsync();
            return;
        }

        await using var cmd = _dataSource.CreateCommand(
            "UPDATE chat_messages SET content = $1, is_edited = true WHERE message_id = $2");
        cmd.Parameters.AddWithValue(content ?? "");
        cmd.Parameters.AddWithValue(trimmed);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteMessageAsync(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        var trimmed = messageId.Trim();
        if (TryParseLegacyDbRowId(trimmed, out var legacyId))
        {
            await using var legacyCmd = _dataSource.CreateCommand(
                "DELETE FROM chat_messages WHERE message_id = $1 OR (COALESCE(message_id, '') = '' AND id = $2)");
            legacyCmd.Parameters.AddWithValue(trimmed);
            legacyCmd.Parameters.AddWithValue(legacyId);
            await legacyCmd.ExecuteNonQueryAsync();
            return;
        }

        await using var cmd = _dataSource.CreateCommand(
            "DELETE FROM chat_messages WHERE message_id = $1");
        cmd.Parameters.AddWithValue(trimmed);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateMessagePinnedAsync(string messageId, bool isPinned)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        var trimmed = messageId.Trim();
        if (TryParseLegacyDbRowId(trimmed, out var legacyId))
        {
            await using var legacyCmd = _dataSource.CreateCommand(
                "UPDATE chat_messages SET is_pinned = $1 WHERE message_id = $2 OR (COALESCE(message_id, '') = '' AND id = $3)");
            legacyCmd.Parameters.AddWithValue(isPinned);
            legacyCmd.Parameters.AddWithValue(trimmed);
            legacyCmd.Parameters.AddWithValue(legacyId);
            await legacyCmd.ExecuteNonQueryAsync();
            return;
        }

        await using var cmd = _dataSource.CreateCommand(
            "UPDATE chat_messages SET is_pinned = $1 WHERE message_id = $2");
        cmd.Parameters.AddWithValue(isPinned);
        cmd.Parameters.AddWithValue(trimmed);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateMessageReactionsAsync(string messageId, string reactionsText)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        var trimmed = messageId.Trim();
        if (TryParseLegacyDbRowId(trimmed, out var legacyId))
        {
            await using var legacyCmd = _dataSource.CreateCommand(
                "UPDATE chat_messages SET reactions_text = $1 WHERE message_id = $2 OR (COALESCE(message_id, '') = '' AND id = $3)");
            legacyCmd.Parameters.AddWithValue(reactionsText ?? "");
            legacyCmd.Parameters.AddWithValue(trimmed);
            legacyCmd.Parameters.AddWithValue(legacyId);
            await legacyCmd.ExecuteNonQueryAsync();
            return;
        }

        await using var cmd = _dataSource.CreateCommand(
            "UPDATE chat_messages SET reactions_text = $1 WHERE message_id = $2");
        cmd.Parameters.AddWithValue(reactionsText ?? "");
        cmd.Parameters.AddWithValue(trimmed);
        await cmd.ExecuteNonQueryAsync();
    }

    private static bool TryParseLegacyDbRowId(string messageId, out long id)
    {
        id = 0;
        return messageId.StartsWith("db-", StringComparison.OrdinalIgnoreCase) &&
               long.TryParse(messageId[3..], out id) &&
               id > 0;
    }

    public async Task UpsertServerMembershipAsync(string serverId, string serverName, string username)
    {
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(username))
        {
            return;
        }

        await using var connection = await _dataSource.OpenConnectionAsync();

        await using (var cmdServer = new NpgsqlCommand(
                         """
                         INSERT INTO servers (server_id, name, owner_username)
                         VALUES ($1, $2, $3)
                         ON CONFLICT (server_id) DO UPDATE
                         SET name = CASE
                             WHEN EXCLUDED.name <> '' AND (servers.owner_username = EXCLUDED.owner_username OR servers.name = servers.server_id)
                             THEN EXCLUDED.name
                             ELSE servers.name
                         END
                         """, connection))
        {
            cmdServer.Parameters.AddWithValue(serverId.Trim());
            cmdServer.Parameters.AddWithValue(string.IsNullOrWhiteSpace(serverName) ? serverId.Trim() : serverName.Trim());
            cmdServer.Parameters.AddWithValue(username.Trim());
            await cmdServer.ExecuteNonQueryAsync();
        }

        await using (var cmdMember = new NpgsqlCommand(
                         """
                         INSERT INTO server_members (server_id, username)
                         VALUES ($1, $2)
                         ON CONFLICT (server_id, username) DO NOTHING
                         """, connection))
        {
            cmdMember.Parameters.AddWithValue(serverId.Trim());
            cmdMember.Parameters.AddWithValue(username.Trim());
            await cmdMember.ExecuteNonQueryAsync();
        }
    }

    /// <summary>Importa um estado antigo (arquivo JSON) para um banco vazio.</summary>
    public async Task ImportAsync(PersistedServerState state)
    {
        foreach (var profile in state.UserProfiles.Where(p => !string.IsNullOrWhiteSpace(p.Username)))
        {
            try
            {
                await UpsertUserAsync(profile);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[!] Importação: conta '{profile.Username}' ignorada: {ex.Message}");
            }
        }

        await ReplaceFriendshipsAsync(state.Friendships, 1);
        await ReplaceChannelsAsync(state.TextChannels, state.Channels, 1);
        foreach (var message in state.ChatHistory)
        {
            await InsertMessageAsync(message);
        }

        var serverNames = state.Servers.ToDictionary(s => s.ServerId, s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var srv in state.Servers.Where(s => !string.IsNullOrWhiteSpace(s.ServerId) && !string.IsNullOrWhiteSpace(s.OwnerUsername)))
        {
            await UpsertServerMembershipAsync(srv.ServerId, srv.Name, srv.OwnerUsername);
        }
        foreach (var member in state.ServerMembers.Where(m => !string.IsNullOrWhiteSpace(m.ServerId) && !string.IsNullOrWhiteSpace(m.Username)))
        {
            var srvName = serverNames.TryGetValue(member.ServerId, out var name) ? name : member.ServerId;
            await UpsertServerMembershipAsync(member.ServerId, srvName, member.Username);
        }
    }
}
