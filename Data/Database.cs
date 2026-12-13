using Microsoft.Data.Sqlite;
using AshServer.Auth;
using AshServer.Models;

namespace AshServer.Data;

/// <summary>
/// All SQLite operations for haven-server-cs.
/// Uses a single connection string; operations are async-friendly via thread-pool dispatch.
/// </summary>
public class Database
{
    private readonly string _connectionString;
    private readonly SecretProtector _secrets;
    public string DbPath { get; }
    public SecretProtector Secrets => _secrets;

    public Database(string dbPath, SecretProtector? secrets = null)
    {
        DbPath = dbPath;
        string? keyDir = null;
        if (!string.IsNullOrWhiteSpace(dbPath) && !dbPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var fullDir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (!string.IsNullOrEmpty(fullDir))
            {
                Directory.CreateDirectory(fullDir);
                keyDir = fullDir;
            }
        }
        _secrets = secrets ?? new SecretProtector(keyDir);
        _connectionString = $"Data Source={dbPath}";
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    /// <summary>
    /// Creates a 100% WAL-safe, consistent, compacted online SQLite snapshot using VACUUM INTO.
    /// </summary>
    public Task CreateOnlineBackupAsync(string destinationPath) => Task.Run(() =>
    {
        if (File.Exists(destinationPath))
            File.Delete(destinationPath);

        using var conn = Open();
        using var ckpt = conn.CreateCommand();
        ckpt.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        ckpt.ExecuteNonQuery();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "VACUUM INTO $dest;";
        cmd.Parameters.AddWithValue("$dest", destinationPath);
        cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// Flushes and truncates the WAL journal and compacts unused database pages online.
    /// </summary>
    public Task CheckpointAndCompactAsync() => Task.Run(() =>
    {
        using var conn = Open();
        using var ckpt = conn.CreateCommand();
        ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        ckpt.ExecuteNonQuery();

        using var vac = conn.CreateCommand();
        vac.CommandText = "VACUUM;";
        vac.ExecuteNonQuery();
    });

    // ── Schema ─────────────────────────────────────────────────────────────

    public void Initialize()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS users (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                username     TEXT    UNIQUE NOT NULL,
                password_hash TEXT   NOT NULL,
                email        TEXT,
                is_admin     INTEGER DEFAULT 0,
                created_at   TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS conversations (
                id           TEXT    PRIMARY KEY,
                user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                title        TEXT    DEFAULT 'New Conversation',
                created_at   TEXT    DEFAULT (datetime('now')),
                updated_at   TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS messages (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                conversation_id TEXT    NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                role            TEXT    NOT NULL,
                content         TEXT    NOT NULL,
                created_at      TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS ai_backends (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                name       TEXT    NOT NULL,
                type       TEXT    NOT NULL DEFAULT 'ollama',
                base_url   TEXT    NOT NULL,
                api_key    TEXT,
                enabled    INTEGER DEFAULT 1,
                created_at TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS roles (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT    UNIQUE NOT NULL,
                description TEXT    NOT NULL DEFAULT '',
                color       TEXT    NOT NULL DEFAULT '#6366f1',
                is_system   INTEGER NOT NULL DEFAULT 0,
                created_at  TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS role_permissions (
                role_id    INTEGER NOT NULL REFERENCES roles(id) ON DELETE CASCADE,
                permission TEXT    NOT NULL,
                PRIMARY KEY (role_id, permission)
            );

            CREATE TABLE IF NOT EXISTS user_roles (
                user_id INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                role_id INTEGER NOT NULL REFERENCES roles(id) ON DELETE CASCADE,
                PRIMARY KEY (user_id, role_id)
            );

            CREATE INDEX IF NOT EXISTS idx_conversations_user ON conversations(user_id);
            CREATE INDEX IF NOT EXISTS idx_messages_conv      ON messages(conversation_id);
            CREATE INDEX IF NOT EXISTS idx_user_roles_user    ON user_roles(user_id);

            CREATE TABLE IF NOT EXISTS mcp_servers (
                id         TEXT    PRIMARY KEY,
                name       TEXT    NOT NULL,
                type       TEXT    NOT NULL DEFAULT 'stdio',
                command    TEXT    NOT NULL DEFAULT '',
                args       TEXT    NOT NULL DEFAULT '[]',
                env        TEXT    NOT NULL DEFAULT '{}',
                url        TEXT    NOT NULL DEFAULT '',
                enabled    INTEGER NOT NULL DEFAULT 1,
                created_at TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS external_identities (
                id                INTEGER PRIMARY KEY AUTOINCREMENT,
                user_id           INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                provider          TEXT    NOT NULL,
                external_id       TEXT    NOT NULL,
                external_username TEXT,
                linked_at         TEXT    DEFAULT (datetime('now')),
                UNIQUE(provider, external_id)
            );

            CREATE TABLE IF NOT EXISTS channel_configs (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                provider         TEXT    NOT NULL,
                guild_id         TEXT,
                channel_id       TEXT    NOT NULL,
                label            TEXT,
                enabled          INTEGER NOT NULL DEFAULT 1,
                allow_unlinked   INTEGER NOT NULL DEFAULT 0,
                unlinked_role_id INTEGER REFERENCES roles(id) ON DELETE SET NULL,
                agent_enabled    INTEGER NOT NULL DEFAULT 1,
                max_turns        INTEGER NOT NULL DEFAULT 10,
                tool_allowlist   TEXT    NOT NULL DEFAULT '[]',
                created_at       TEXT    DEFAULT (datetime('now')),
                UNIQUE(provider, channel_id)
            );

            CREATE TABLE IF NOT EXISTS chat_audit_log (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                provider        TEXT    NOT NULL,
                channel_id      TEXT    NOT NULL,
                external_id     TEXT    NOT NULL,
                external_username TEXT,
                user_id         INTEGER,
                action          TEXT    NOT NULL,
                detail          TEXT,
                created_at      TEXT    DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS link_codes (
                code       TEXT    PRIMARY KEY,
                user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                provider   TEXT    NOT NULL,
                expires_at TEXT    NOT NULL,
                used       INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_ext_identities_user     ON external_identities(user_id);
            CREATE INDEX IF NOT EXISTS idx_ext_identities_provider ON external_identities(provider, external_id);
            CREATE INDEX IF NOT EXISTS idx_channel_configs_provider ON channel_configs(provider, channel_id);
            CREATE INDEX IF NOT EXISTS idx_audit_log_channel        ON chat_audit_log(provider, channel_id, created_at);

            CREATE TABLE IF NOT EXISTS external_conversations (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                provider    TEXT NOT NULL,
                channel_key TEXT NOT NULL,
                conv_id     TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                UNIQUE(provider, channel_key)
            );

            CREATE TABLE IF NOT EXISTS document_chunks (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                document_id TEXT NOT NULL,
                filename    TEXT NOT NULL,
                content     TEXT NOT NULL,
                embedding   BLOB
            );
            CREATE INDEX IF NOT EXISTS idx_document_chunks_filename ON document_chunks(filename);

            CREATE TABLE IF NOT EXISTS grid_workers (
                id          TEXT PRIMARY KEY,
                name        TEXT NOT NULL,
                secret      TEXT NOT NULL,
                created_at  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS grid_tokens (
                token       TEXT PRIMARY KEY,
                expires_at  TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS reminders (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                user_id          INTEGER NOT NULL DEFAULT 0,
                channel_provider TEXT    NOT NULL DEFAULT 'web',
                channel_target   TEXT    NOT NULL DEFAULT '',
                message          TEXT    NOT NULL,
                due_at_utc       TEXT    NOT NULL,
                interval_seconds INTEGER NOT NULL DEFAULT 0,
                status           TEXT    NOT NULL DEFAULT 'pending',
                created_at       TEXT    DEFAULT (datetime('now'))
            );
            CREATE INDEX IF NOT EXISTS idx_reminders_due ON reminders(status, due_at_utc);

            CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
                content,
                conversation_id UNINDEXED,
                content='messages',
                content_rowid='id'
            );
            CREATE TRIGGER IF NOT EXISTS messages_ai AFTER INSERT ON messages BEGIN
                INSERT INTO messages_fts(rowid, content, conversation_id) VALUES (new.id, new.content, new.conversation_id);
            END;
            CREATE TRIGGER IF NOT EXISTS messages_ad AFTER DELETE ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, content, conversation_id) VALUES('delete', old.id, old.content, old.conversation_id);
            END;
            """;

        cmd.ExecuteNonQuery();

        SeedSystemRoles(conn);
        EnsureSchemaMigrations(conn);
        MigratePlaintextBackendKeys(conn);
        MigratePlaintextGridWorkerSecrets(conn);
    }

    private static bool ColumnExists(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureSchemaMigrations(SqliteConnection conn)
    {
        if (!ColumnExists(conn, "users", "token_version"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE users ADD COLUMN token_version INTEGER NOT NULL DEFAULT 1;";
            alter.ExecuteNonQuery();
        }

        if (!ColumnExists(conn, "document_chunks", "owner_user_id"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE document_chunks ADD COLUMN owner_user_id INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }

        using var idx = conn.CreateCommand();
        idx.CommandText = "CREATE INDEX IF NOT EXISTS idx_document_chunks_owner ON document_chunks(owner_user_id);";
        idx.ExecuteNonQuery();
    }

    private void MigratePlaintextGridWorkerSecrets(SqliteConnection conn)
    {
        var toEncrypt = new List<(string Id, string Secret)>();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, secret FROM grid_workers WHERE secret IS NOT NULL AND secret != ''";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                var raw = r.GetString(1);
                if (!SecretProtector.IsProtected(raw))
                    toEncrypt.Add((id, raw));
            }
        }

        foreach (var (id, raw) in toEncrypt)
        {
            try
            {
                var enc = _secrets.Protect(raw);
                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE grid_workers SET secret = $s WHERE id = $id";
                upd.Parameters.AddWithValue("$s", enc!);
                upd.Parameters.AddWithValue("$id", id);
                upd.ExecuteNonQuery();
            }
            catch { }
        }
    }

    private void MigratePlaintextBackendKeys(SqliteConnection conn)
    {
        var toEncrypt = new List<(int Id, string Key)>();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, api_key FROM ai_backends WHERE api_key IS NOT NULL AND api_key != ''";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt32(0);
                var raw = r.GetString(1);
                if (!SecretProtector.IsProtected(raw))
                    toEncrypt.Add((id, raw));
            }
        }

        foreach (var (id, raw) in toEncrypt)
        {
            try
            {
                var enc = _secrets.Protect(raw);
                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE ai_backends SET api_key = $k WHERE id = $id";
                upd.Parameters.AddWithValue("$k", enc!);
                upd.Parameters.AddWithValue("$id", id);
                upd.ExecuteNonQuery();
            }
            catch { }
        }
    }

    private static void SeedSystemRoles(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();

        // Insert system roles (ignore if already exist)
        cmd.CommandText = """
            INSERT OR IGNORE INTO roles (id, name, description, color, is_system) VALUES
                (1, 'user',      'Default role for all users',     '#6366f1', 1),
                (2, 'moderator', 'Can manage users and content',   '#f59e0b', 1),
                (3, 'admin',     'Full administrative access',     '#ef4444', 1);
            """;
        cmd.ExecuteNonQuery();

        // Seed default permissions per system role
        cmd.CommandText = """
            INSERT OR IGNORE INTO role_permissions (role_id, permission) VALUES
                (1, 'api_access'), (1, 'agent_mode'), (1, 'file_upload'), (1, 'history_export'),
                (2, 'api_access'), (2, 'agent_mode'), (2, 'file_upload'), (2, 'history_export'), (2, 'manage_users'),
                (3, 'api_access'), (3, 'agent_mode'), (3, 'file_upload'), (3, 'history_export'),
                (3, 'system_prompt'), (3, 'manage_users'), (3, 'manage_backends'), (3, 'manage_plugins');
            """;
        cmd.ExecuteNonQuery();
    }

    // ── Users ──────────────────────────────────────────────────────────────

    public Task<User?> GetUserByUsername(string username) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, username, password_hash, email, is_admin, created_at FROM users WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapUser(r) : (User?)null;
    });

    public Task<User?> GetUserById(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, username, password_hash, email, is_admin, created_at FROM users WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapUser(r) : (User?)null;
    });

    public Task<User> CreateUser(string username, string passwordHash, string? email, bool isAdmin = false) => Task.Run(() =>
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        User user;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO users (username, password_hash, email, is_admin)
                VALUES ($u, $p, $e, $a);
                SELECT id, username, password_hash, email, is_admin, created_at FROM users WHERE id = last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$u", username);
            cmd.Parameters.AddWithValue("$p", passwordHash);
            cmd.Parameters.AddWithValue("$e", (object?)email ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$a", isAdmin ? 1 : 0);
            using var r = cmd.ExecuteReader();
            r.Read();
            user = MapUser(r)!;
        }

        // Auto-assign 'user' system role (id=1) to every new user atomically
        using (var cmd2 = conn.CreateCommand())
        {
            cmd2.Transaction = tx;
            cmd2.CommandText = "INSERT OR IGNORE INTO user_roles (user_id, role_id) VALUES ($u, 1)";
            cmd2.Parameters.AddWithValue("$u", user.Id);
            cmd2.ExecuteNonQuery();
        }

        tx.Commit();
        return user;
    });

    public sealed record UserAuthState(int Id, string Username, bool IsAdmin, int TokenVersion);

    public Task<UserAuthState?> GetUserAuthState(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, username, is_admin, token_version FROM users WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (UserAuthState?)null;
        return new UserAuthState(
            r.GetInt32(0),
            r.GetString(1),
            r.GetInt32(2) != 0,
            r.IsDBNull(3) ? 1 : r.GetInt32(3));
    });

    public int GetUserTokenVersionSync(int userId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT token_version FROM users WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", userId);
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? 1 : Convert.ToInt32(val);
    }

    public Task IncrementTokenVersion(int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE users SET token_version = COALESCE(token_version, 1) + 1 WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    });

    public Task UpdateUserPassword(int userId, string newHash) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE users SET password_hash = $h, token_version = COALESCE(token_version, 1) + 1 WHERE id = $id";
        cmd.Parameters.AddWithValue("$h", newHash);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    });

    public Task UpdateUserEmail(int userId, string email) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE users SET email = $e WHERE id = $id";
        cmd.Parameters.AddWithValue("$e", email);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    });

    public Task<List<User>> GetAllUsers() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, username, password_hash, email, is_admin, created_at FROM users WHERE id > 0 ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<User>();
        while (r.Read()) list.Add(MapUser(r)!);
        return list;
    });

    public Task DeleteUser(int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM users WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    });

    public Task ToggleAdmin(int userId, bool isAdmin) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE users SET is_admin = $a, token_version = COALESCE(token_version, 1) + 1 WHERE id = $id";
        cmd.Parameters.AddWithValue("$a", isAdmin ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", userId);
        cmd.ExecuteNonQuery();
    });

    public Task<int> CountUsers() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM users WHERE id > 0";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    public Task<int> CountRecentUsers(int days) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM users WHERE id > 0 AND created_at >= datetime('now', $d)";
        cmd.Parameters.AddWithValue("$d", $"-{days} days");
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    // ── Conversations ──────────────────────────────────────────────────────

    public Task<string> CreateConversation(int userId, string title = "New Conversation") => Task.Run(() =>
    {
        var id = Guid.NewGuid().ToString();
        using var conn = Open();
        if (userId <= 0)
        {
            userId = 0;
            using var ensureGuest = conn.CreateCommand();
            ensureGuest.CommandText = "INSERT OR IGNORE INTO users (id, username, password_hash, is_admin) VALUES (0, '_external_guest', '!locked', 0)";
            ensureGuest.ExecuteNonQuery();
        }
        else if (userId == 1)
        {
            // Support RequireAuth=false local mode on a fresh database before any user registers
            using var ensureLocal = conn.CreateCommand();
            ensureLocal.CommandText = "INSERT OR IGNORE INTO users (id, username, password_hash, is_admin) VALUES (1, 'local', '!locked', 1)";
            ensureLocal.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO conversations (id, user_id, title) VALUES ($id, $u, $t)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.Parameters.AddWithValue("$t", title);
        cmd.ExecuteNonQuery();
        return id;
    });

    public Task<List<Conversation>> GetConversations(int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, user_id, title, created_at, updated_at FROM conversations WHERE user_id = $u ORDER BY updated_at DESC";
        cmd.Parameters.AddWithValue("$u", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<Conversation>();
        while (r.Read()) list.Add(MapConversation(r));
        return list;
    });

    public Task<Conversation?> GetConversation(string id, int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, user_id, title, created_at, updated_at FROM conversations WHERE id = $id AND user_id = $u";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$u", userId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapConversation(r) : (Conversation?)null;
    });

    public Task DeleteConversation(string id, int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM conversations WHERE id = $id AND user_id = $u";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.ExecuteNonQuery();
    });

    public Task RenameConversation(string id, int userId, string title) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET title = $t, updated_at = datetime('now') WHERE id = $id AND user_id = $u";
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.ExecuteNonQuery();
    });

    public Task<List<(Conversation Conv, Message Msg)>> SearchConversations(int userId, string query, int limit = 20)
        => Task.Run(() =>
        {
            var trimmed = query?.Trim() ?? "";
            if (string.IsNullOrEmpty(trimmed))
                return new List<(Conversation, Message)>();

            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT c.id, c.user_id, c.title, c.created_at, c.updated_at,
                       m.id as msg_id, m.conversation_id, m.role, m.content, m.created_at as msg_at
                FROM messages_fts f
                JOIN messages m ON m.id = f.rowid
                JOIN conversations c ON c.id = m.conversation_id
                WHERE messages_fts MATCH @q
                  AND c.user_id = @uid
                ORDER BY rank
                LIMIT @limit
                """;
            // Sanitize FTS5 query: escape special characters then wrap in double-quotes
            // for phrase search, then add * for prefix matching.
            // FTS5 special chars: " ( ) * ^ - OR AND NOT
            var sanitizedQuery = "\"" + trimmed.Replace("\"", "\"\"") + "\"*";
            cmd.Parameters.AddWithValue("@q", sanitizedQuery);
            cmd.Parameters.AddWithValue("@uid", userId);
            cmd.Parameters.AddWithValue("@limit", limit);
            var results = new List<(Conversation, Message)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var conv = new Conversation(
                    reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4));
                var msg = new Message(
                    reader.GetInt32(5), reader.GetString(6), reader.GetString(7),
                    reader.GetString(8), reader.GetString(9));
                results.Add((conv, msg));
            }
            return results;
        });

    public Task<List<Conversation>> GetConversationsForExternalChannel(string provider, string channelKey)
        => Task.Run(() =>
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT c.id, c.user_id, c.title, c.created_at, c.updated_at
                FROM external_conversations ec
                JOIN conversations c ON c.id = ec.conv_id
                WHERE ec.provider = $p AND ec.channel_key = $k
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$p", provider);
            cmd.Parameters.AddWithValue("$k", channelKey);
            using var r = cmd.ExecuteReader();
            var list = new List<Conversation>();
            while (r.Read()) list.Add(MapConversation(r));
            return list;
        });

    public Task CreateExternalConversation(string provider, string channelKey, string convId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO external_conversations (provider, channel_key, conv_id)
            VALUES ($p, $k, $c)
            ON CONFLICT(provider, channel_key) DO UPDATE SET conv_id = excluded.conv_id
            """;
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$k", channelKey);
        cmd.Parameters.AddWithValue("$c", convId);
        cmd.ExecuteNonQuery();
    });

    public Task<int> CountConversations() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM conversations";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    // ── Messages ───────────────────────────────────────────────────────────

    public Task AddMessage(string conversationId, string role, string content) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages (conversation_id, role, content) VALUES ($c, $r, $cnt);
            UPDATE conversations SET updated_at = datetime('now') WHERE id = $c;
            """;
        cmd.Parameters.AddWithValue("$c", conversationId);
        cmd.Parameters.AddWithValue("$r", role);
        cmd.Parameters.AddWithValue("$cnt", content);
        cmd.ExecuteNonQuery();
    });

    public Task<List<Message>> GetMessages(string conversationId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, conversation_id, role, content, created_at FROM messages WHERE conversation_id = $c ORDER BY id";
        cmd.Parameters.AddWithValue("$c", conversationId);
        using var r = cmd.ExecuteReader();
        var list = new List<Message>();
        while (r.Read()) list.Add(MapMessage(r));
        return list;
    });

    public Task<int> CountMessages() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    public Task<int> CountMessagesToday() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE created_at >= date('now')";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    public Task<int> CountActiveUsersInDays(int days) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(DISTINCT c.user_id) FROM messages m
            JOIN conversations c ON m.conversation_id = c.id
            WHERE m.created_at >= datetime('now', $d) AND m.role = 'user'
            """;
        cmd.Parameters.AddWithValue("$d", $"-{days} days");
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    public Task<List<object>> GetTopActiveUsers(int limit = 10) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT u.username, COUNT(m.id) AS message_count, MAX(m.created_at) AS last_message
            FROM users u
            LEFT JOIN conversations c ON c.user_id = u.id
            LEFT JOIN messages m ON m.conversation_id = c.id AND m.role = 'user'
            GROUP BY u.id, u.username
            HAVING COUNT(m.id) > 0
            ORDER BY message_count DESC, last_message DESC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 100));
        using var r = cmd.ExecuteReader();
        var list = new List<object>();
        while (r.Read())
        {
            list.Add(new
            {
                username = r.GetString(0),
                message_count = r.GetInt32(1),
                last_message = r.IsDBNull(2) ? null : r.GetString(2)
            });
        }
        return list;
    });

    public Task<List<object>> GetDailyMessageActivity(int days = 7) => Task.Run(() =>
    {
        var window = Math.Clamp(days, 1, 90);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT substr(created_at, 1, 10) AS day, COUNT(*) AS cnt
            FROM messages
            WHERE created_at >= date('now', $d)
            GROUP BY day
            ORDER BY day ASC
            """;
        cmd.Parameters.AddWithValue("$d", $"-{window - 1} days");
        using var r = cmd.ExecuteReader();
        var byDay = new Dictionary<string, int>(StringComparer.Ordinal);
        while (r.Read())
        {
            if (!r.IsDBNull(0))
                byDay[r.GetString(0)] = r.GetInt32(1);
        }
        if (byDay.Count == 0) return new List<object>();

        var today = DateTime.UtcNow.Date;
        var result = new List<object>(window);
        for (int i = window - 1; i >= 0; i--)
        {
            var key = today.AddDays(-i).ToString("yyyy-MM-dd");
            result.Add(new { date = key, count = byDay.TryGetValue(key, out var c) ? c : 0 });
        }
        return result;
    });

    // ── AI Backends ────────────────────────────────────────────────────────

    public Task<List<AiBackend>> GetEnabledBackends() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, type, base_url, api_key, enabled, created_at FROM ai_backends WHERE enabled = 1 ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<AiBackend>();
        while (r.Read()) list.Add(MapBackend(r));
        return list;
    });

    public Task<List<AiBackend>> GetAllBackends() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, type, base_url, api_key, enabled, created_at FROM ai_backends ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<AiBackend>();
        while (r.Read()) list.Add(MapBackend(r));
        return list;
    });

    public Task<AiBackend> CreateBackend(string name, string type, string baseUrl, string? apiKey) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ai_backends (name, type, base_url, api_key) VALUES ($n, $t, $u, $k);
            SELECT id, name, type, base_url, api_key, enabled, created_at FROM ai_backends WHERE id = last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$u", baseUrl);
        var protectedKey = string.IsNullOrEmpty(apiKey) ? apiKey : _secrets.Protect(apiKey);
        cmd.Parameters.AddWithValue("$k", (object?)protectedKey ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        r.Read();
        return MapBackend(r);
    });

    public Task UpdateBackend(int id, string? name, string? baseUrl, string? apiKey, string? type = null) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        var sets = new List<string>();
        if (name != null) { sets.Add("name = $n"); cmd.Parameters.AddWithValue("$n", name); }
        if (type != null) { sets.Add("type = $t"); cmd.Parameters.AddWithValue("$t", type); }
        if (baseUrl != null) { sets.Add("base_url = $u"); cmd.Parameters.AddWithValue("$u", baseUrl); }
        if (apiKey != null)
        {
            var protectedKey = string.IsNullOrEmpty(apiKey) ? apiKey : _secrets.Protect(apiKey);
            sets.Add("api_key = $k");
            cmd.Parameters.AddWithValue("$k", protectedKey!);
        }
        if (sets.Count == 0) return;
        cmd.CommandText = $"UPDATE ai_backends SET {string.Join(", ", sets)} WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    public Task DeleteBackend(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM ai_backends WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    public Task ToggleBackend(int id, bool enabled) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE ai_backends SET enabled = $e WHERE id = $id";
        cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    // ── MCP Servers ──────────────────────────────────────────────────────────

    private static AshServer.Models.McpServerConfig MapMcpRow(SqliteDataReader r) => new()
    {
        Id      = r.GetString(0),
        Name    = r.GetString(1),
        Type    = r.GetString(2),
        Command = r.GetString(3),
        Args    = System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(4)) ?? [],
        Env     = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(r.GetString(5)) ?? new(),
        Url     = r.GetString(6),
        Enabled = r.GetInt32(7) == 1,
    };

    public Task<List<AshServer.Models.McpServerConfig>> GetMcpServers() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, type, command, args, env, url, enabled FROM mcp_servers ORDER BY created_at";
        using var r = cmd.ExecuteReader();
        var list = new List<AshServer.Models.McpServerConfig>();
        while (r.Read()) list.Add(MapMcpRow(r));
        return list;
    });

    public Task<AshServer.Models.McpServerConfig?> GetMcpServer(string id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, type, command, args, env, url, enabled FROM mcp_servers WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapMcpRow(r) : (AshServer.Models.McpServerConfig?)null;
    });

    public Task CreateMcpServer(AshServer.Models.McpServerConfig s) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO mcp_servers (id, name, type, command, args, env, url, enabled)
            VALUES ($id, $name, $type, $cmd, $args, $env, $url, $enabled)
            """;
        cmd.Parameters.AddWithValue("$id",      s.Id);
        cmd.Parameters.AddWithValue("$name",    s.Name);
        cmd.Parameters.AddWithValue("$type",    s.Type);
        cmd.Parameters.AddWithValue("$cmd",     s.Command ?? "");
        cmd.Parameters.AddWithValue("$args",    System.Text.Json.JsonSerializer.Serialize(s.Args));
        cmd.Parameters.AddWithValue("$env",     System.Text.Json.JsonSerializer.Serialize(s.Env));
        cmd.Parameters.AddWithValue("$url",     s.Url ?? "");
        cmd.Parameters.AddWithValue("$enabled", s.Enabled ? 1 : 0);
        cmd.ExecuteNonQuery();
    });

    public Task UpdateMcpServer(AshServer.Models.McpServerConfig s) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE mcp_servers
            SET name=$name, type=$type, command=$cmd, args=$args, env=$env, url=$url, enabled=$enabled
            WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$id",      s.Id);
        cmd.Parameters.AddWithValue("$name",    s.Name);
        cmd.Parameters.AddWithValue("$type",    s.Type);
        cmd.Parameters.AddWithValue("$cmd",     s.Command ?? "");
        cmd.Parameters.AddWithValue("$args",    System.Text.Json.JsonSerializer.Serialize(s.Args));
        cmd.Parameters.AddWithValue("$env",     System.Text.Json.JsonSerializer.Serialize(s.Env));
        cmd.Parameters.AddWithValue("$url",     s.Url ?? "");
        cmd.Parameters.AddWithValue("$enabled", s.Enabled ? 1 : 0);
        cmd.ExecuteNonQuery();
    });

    public Task DeleteMcpServer(string id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM mcp_servers WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    public Task ToggleMcpServer(string id, bool enabled) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "UPDATE mcp_servers SET enabled = $e WHERE id = $id";
        cmd.Parameters.AddWithValue("$e",  enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    // ── Roles ──────────────────────────────────────────────────────────────

    public Task<List<AshServer.Models.RoleWithPermissions>> GetRoles() => Task.Run(() =>
    {
        using var conn = Open();
        var roles = new List<AshServer.Models.RoleWithPermissions>();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, color, is_system, created_at FROM roles ORDER BY id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            roles.Add(new AshServer.Models.RoleWithPermissions(
                r.GetInt32(0), r.GetString(1), r.GetString(2),
                r.GetString(3), r.GetInt32(4) == 1, r.GetString(5), []));
        }
        r.Dispose();

        // Fetch permissions for all roles in one query
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = "SELECT role_id, permission FROM role_permissions ORDER BY role_id";
        using var r2 = cmd2.ExecuteReader();
        var permMap = new Dictionary<int, List<string>>();
        while (r2.Read())
        {
            var rid = r2.GetInt32(0);
            if (!permMap.TryGetValue(rid, out var list)) { list = []; permMap[rid] = list; }
            list.Add(r2.GetString(1));
        }

        return roles.Select(role => role with { Permissions = permMap.GetValueOrDefault(role.Id, []) }).ToList();
    });

    public Task<AshServer.Models.RoleWithPermissions?> GetRole(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, color, is_system, created_at FROM roles WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var role = new AshServer.Models.RoleWithPermissions(
            r.GetInt32(0), r.GetString(1), r.GetString(2),
            r.GetString(3), r.GetInt32(4) == 1, r.GetString(5), []);
        r.Dispose();

        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = "SELECT permission FROM role_permissions WHERE role_id = $id";
        cmd2.Parameters.AddWithValue("$id", id);
        using var r2 = cmd2.ExecuteReader();
        var perms = new List<string>();
        while (r2.Read()) perms.Add(r2.GetString(0));
        return (AshServer.Models.RoleWithPermissions?)(role with { Permissions = perms });
    });

    public Task<AshServer.Models.RoleWithPermissions> CreateRole(string name, string description, string color, List<string> permissions) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO roles (name, description, color, is_system) VALUES ($n, $d, $c, 0);
            SELECT id, name, description, color, is_system, created_at FROM roles WHERE id = last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$d", description);
        cmd.Parameters.AddWithValue("$c", color);
        using var r = cmd.ExecuteReader();
        r.Read();
        var role = new AshServer.Models.RoleWithPermissions(
            r.GetInt32(0), r.GetString(1), r.GetString(2),
            r.GetString(3), r.GetInt32(4) == 1, r.GetString(5), []);
        r.Dispose();
        cmd.Dispose();

        SetRolePermissionsSync(conn, role.Id, permissions);
        return role with { Permissions = permissions };
    });

    public Task UpdateRole(int id, string? name, string? description, string? color, List<string>? permissions) => Task.Run(() =>
    {
        using var conn = Open();
        var sets = new List<string>();
        using var cmd = conn.CreateCommand();
        if (name != null)        { sets.Add("name = $n");        cmd.Parameters.AddWithValue("$n", name); }
        if (description != null) { sets.Add("description = $d"); cmd.Parameters.AddWithValue("$d", description); }
        if (color != null)       { sets.Add("color = $c");       cmd.Parameters.AddWithValue("$c", color); }
        if (sets.Count > 0)
        {
            cmd.CommandText = $"UPDATE roles SET {string.Join(", ", sets)} WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        if (permissions != null)
            SetRolePermissionsSync(conn, id, permissions);
    });

    public Task DeleteRole(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // Prevent deleting system roles
        cmd.CommandText = "DELETE FROM roles WHERE id = $id AND is_system = 0";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    private static void SetRolePermissionsSync(SqliteConnection conn, int roleId, List<string> permissions)
    {
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM role_permissions WHERE role_id = $rid";
            del.Parameters.AddWithValue("$rid", roleId);
            del.ExecuteNonQuery();
        }

        foreach (var perm in permissions.Distinct())
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO role_permissions (role_id, permission) VALUES ($rid, $p)";
            ins.Parameters.AddWithValue("$rid", roleId);
            ins.Parameters.AddWithValue("$p", perm);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ── User ↔ Role assignments ────────────────────────────────────────────

    public Task<List<string>> GetUserRoleNames(int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.name FROM roles r
            JOIN user_roles ur ON ur.role_id = r.id
            WHERE ur.user_id = $u ORDER BY r.id
            """;
        cmd.Parameters.AddWithValue("$u", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    });

    public Task<HashSet<string>> GetUserPermissions(int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT rp.permission FROM role_permissions rp
            JOIN user_roles ur ON ur.role_id = rp.role_id
            WHERE ur.user_id = $u
            """;
        cmd.Parameters.AddWithValue("$u", userId);
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    });

    public Task<bool> UserHasPermission(int userId, string permission) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM role_permissions rp
            JOIN user_roles ur ON ur.role_id = rp.role_id
            WHERE ur.user_id = $u AND rp.permission = $p
            """;
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.Parameters.AddWithValue("$p", permission);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    });

    public Task AssignRole(int userId, int roleId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO user_roles (user_id, role_id) VALUES ($u, $r)";
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.Parameters.AddWithValue("$r", roleId);
        cmd.ExecuteNonQuery();
    });

    public Task RemoveRole(int userId, int roleId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // Don't allow removing the default 'user' role (id=1) — keeps the system sane
        cmd.CommandText = "DELETE FROM user_roles WHERE user_id = $u AND role_id = $r AND $r != 1";
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.Parameters.AddWithValue("$r", roleId);
        cmd.ExecuteNonQuery();
    });

    // ── Mappers ────────────────────────────────────────────────────────────

    private static User MapUser(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetString(1), r.GetString(2),
        r.IsDBNull(3) ? null : r.GetString(3),
        r.GetInt32(4) == 1, r.GetString(5));

    private static Conversation MapConversation(SqliteDataReader r) => new(
        r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4));

    private static Message MapMessage(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4));

    private AiBackend MapBackend(SqliteDataReader r)
    {
        string? rawKey = r.IsDBNull(4) ? null : r.GetString(4);
        string? decodedKey = null;
        if (!string.IsNullOrEmpty(rawKey))
        {
            if (!_secrets.TryUnprotect(rawKey, out decodedKey))
                Console.Error.WriteLine($"[db] Warning: failed to decrypt API key for backend #{r.GetInt32(0)} ('{r.GetString(1)}'). Re-enter key in /admin.html or restore .haven_master.key.");
        }
        return new AiBackend(
            r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
            decodedKey,
            r.GetInt32(5) == 1, r.GetString(6));
    }

    // ── External Identities ────────────────────────────────────────────────

    private static AshServer.Models.ExternalIdentity MapIdentity(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3),
        r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5));

    public Task<List<AshServer.Models.ExternalIdentity>> GetIdentitiesForUser(int userId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, user_id, provider, external_id, external_username, linked_at FROM external_identities WHERE user_id = $uid ORDER BY linked_at";
        cmd.Parameters.AddWithValue("$uid", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<AshServer.Models.ExternalIdentity>();
        while (r.Read()) list.Add(MapIdentity(r));
        return list;
    });

    public Task<AshServer.Models.ExternalIdentity?> GetIdentityByExternal(string provider, string externalId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, user_id, provider, external_id, external_username, linked_at FROM external_identities WHERE provider = $p AND external_id = $e";
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$e", externalId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapIdentity(r) : (AshServer.Models.ExternalIdentity?)null;
    });

    public Task<AshServer.Models.ExternalIdentity> AddIdentity(int userId, string provider, string externalId, string? externalUsername) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO external_identities (user_id, provider, external_id, external_username)
            VALUES ($uid, $p, $e, $un)
            ON CONFLICT(provider, external_id) DO UPDATE SET user_id=$uid, external_username=$un
            RETURNING id, user_id, provider, external_id, external_username, linked_at
            """;
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$p",   provider);
        cmd.Parameters.AddWithValue("$e",   externalId);
        cmd.Parameters.AddWithValue("$un",  (object?)externalUsername ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        r.Read();
        return MapIdentity(r);
    });

    public Task RemoveIdentity(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM external_identities WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    // ── Channel Configs ────────────────────────────────────────────────────

    private static AshServer.Models.ChannelConfig MapChannelConfig(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetString(1),
        r.IsDBNull(2) ? null : r.GetString(2),
        r.GetString(3),
        r.IsDBNull(4) ? null : r.GetString(4),
        r.GetInt32(5) == 1, r.GetInt32(6) == 1,
        r.IsDBNull(7) ? null : r.GetInt32(7),
        r.GetInt32(8) == 1, r.GetInt32(9),
        System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(10)) ?? [],
        r.GetString(11));

    public Task<List<AshServer.Models.ChannelConfig>> GetChannelConfigs() => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, provider, guild_id, channel_id, label, enabled, allow_unlinked, unlinked_role_id, agent_enabled, max_turns, tool_allowlist, created_at FROM channel_configs ORDER BY provider, channel_id";
        using var r = cmd.ExecuteReader();
        var list = new List<AshServer.Models.ChannelConfig>();
        while (r.Read()) list.Add(MapChannelConfig(r));
        return list;
    });

    public Task<AshServer.Models.ChannelConfig?> GetChannelConfig(string provider, string channelId) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "SELECT id, provider, guild_id, channel_id, label, enabled, allow_unlinked, unlinked_role_id, agent_enabled, max_turns, tool_allowlist, created_at FROM channel_configs WHERE provider = $p AND channel_id = $c";
        cmd.Parameters.AddWithValue("$p", provider);
        cmd.Parameters.AddWithValue("$c", channelId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? MapChannelConfig(r) : (AshServer.Models.ChannelConfig?)null;
    });

    public Task<AshServer.Models.ChannelConfig> UpsertChannelConfig(AshServer.Models.ChannelConfig cfg) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO channel_configs (provider, guild_id, channel_id, label, enabled, allow_unlinked, unlinked_role_id, agent_enabled, max_turns, tool_allowlist)
            VALUES ($p, $g, $c, $lbl, $en, $au, $ur, $ae, $mt, $ta)
            ON CONFLICT(provider, channel_id) DO UPDATE SET
                guild_id=$g, label=$lbl, enabled=$en, allow_unlinked=$au,
                unlinked_role_id=$ur, agent_enabled=$ae, max_turns=$mt, tool_allowlist=$ta
            RETURNING id, provider, guild_id, channel_id, label, enabled, allow_unlinked, unlinked_role_id, agent_enabled, max_turns, tool_allowlist, created_at
            """;
        cmd.Parameters.AddWithValue("$p",   cfg.Provider);
        cmd.Parameters.AddWithValue("$g",   (object?)cfg.GuildId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c",   cfg.ChannelId);
        cmd.Parameters.AddWithValue("$lbl", (object?)cfg.Label ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$en",  cfg.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$au",  cfg.AllowUnlinked ? 1 : 0);
        cmd.Parameters.AddWithValue("$ur",  (object?)cfg.UnlinkedRoleId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ae",  cfg.AgentEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$mt",  cfg.MaxTurns);
        cmd.Parameters.AddWithValue("$ta",  System.Text.Json.JsonSerializer.Serialize(cfg.ToolAllowlist));
        using var r = cmd.ExecuteReader();
        r.Read();
        return MapChannelConfig(r);
    });

    public Task DeleteChannelConfig(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM channel_configs WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    // ── Audit Log ──────────────────────────────────────────────────────────

    public Task AddAuditEntry(string provider, string channelId, string externalId, string? externalUsername, int? userId, string action, string? detail = null) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO chat_audit_log (provider, channel_id, external_id, external_username, user_id, action, detail)
            VALUES ($p, $c, $e, $un, $uid, $act, $det)
            """;
        cmd.Parameters.AddWithValue("$p",   provider);
        cmd.Parameters.AddWithValue("$c",   channelId);
        cmd.Parameters.AddWithValue("$e",   externalId);
        cmd.Parameters.AddWithValue("$un",  (object?)externalUsername ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$uid", (object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$act", action);
        cmd.Parameters.AddWithValue("$det", (object?)detail ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    public Task<List<AshServer.Models.AuditEntry>> GetAuditLog(string? provider = null, string? channelId = null, int limit = 100) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        var where = new List<string>();
        if (provider  != null) { where.Add("provider = $p");    cmd.Parameters.AddWithValue("$p", provider); }
        if (channelId != null) { where.Add("channel_id = $c");  cmd.Parameters.AddWithValue("$c", channelId); }
        cmd.CommandText = $"SELECT id, provider, channel_id, external_id, external_username, user_id, action, detail, created_at FROM chat_audit_log{(where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")} ORDER BY created_at DESC LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<AshServer.Models.AuditEntry>();
        while (r.Read()) list.Add(new AshServer.Models.AuditEntry(
            r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? null : r.GetInt32(5),
            r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetString(8)));
        return list;
    });

    // ── Link Codes ─────────────────────────────────────────────────────────

    public Task SaveLinkCode(string code, int userId, string provider, DateTime expiresAt) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd  = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO link_codes (code, user_id, provider, expires_at) VALUES ($code, $uid, $p, $exp)";
        cmd.Parameters.AddWithValue("$code", code);
        cmd.Parameters.AddWithValue("$uid",  userId);
        cmd.Parameters.AddWithValue("$p",    provider);
        cmd.Parameters.AddWithValue("$exp",  expiresAt.ToString("o"));
        cmd.ExecuteNonQuery();
    });

    public Task<(int UserId, string Provider)?> ConsumeLinkCode(string code) => Task.Run<(int, string)?>(() =>
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var sel = conn.CreateCommand();
        sel.Transaction = tx;
        sel.CommandText = "SELECT user_id, provider, expires_at, used FROM link_codes WHERE code = $code";
        sel.Parameters.AddWithValue("$code", code);
        int uid;
        string prov;
        string expiresRaw;
        using (var r = sel.ExecuteReader())
        {
            if (!r.Read()) return null;
            if (r.GetInt32(3) == 1) return null;
            uid = r.GetInt32(0);
            prov = r.GetString(1);
            expiresRaw = r.GetString(2);
        }

        if (!DateTimeOffset.TryParse(
                expiresRaw,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var expiresAtUtc) ||
            expiresAtUtc < DateTimeOffset.UtcNow)
        {
            return null;
        }

        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE link_codes SET used = 1 WHERE code = $code AND used = 0";
        upd.Parameters.AddWithValue("$code", code);
        if (upd.ExecuteNonQuery() != 1)
            return null;

        tx.Commit();
        return (uid, prov);
    });

    // ── Proactive Reminders ────────────────────────────────────────────────

    public sealed record ReminderRow(
        int Id,
        int UserId,
        string ChannelProvider,
        string ChannelTarget,
        string Message,
        DateTimeOffset DueAtUtc,
        int IntervalSeconds,
        string Status,
        string CreatedAt
    );

    public Task<ReminderRow> CreateReminder(
        int userId,
        string channelProvider,
        string channelTarget,
        string message,
        DateTimeOffset dueAtUtc,
        int intervalSeconds = 0) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO reminders (user_id, channel_provider, channel_target, message, due_at_utc, interval_seconds, status)
            VALUES ($uid, $prov, $tgt, $msg, $due, $iv, 'pending');
            SELECT id, user_id, channel_provider, channel_target, message, due_at_utc, interval_seconds, status, created_at
            FROM reminders WHERE id = last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$prov", channelProvider);
        cmd.Parameters.AddWithValue("$tgt", channelTarget);
        cmd.Parameters.AddWithValue("$msg", message);
        cmd.Parameters.AddWithValue("$due", dueAtUtc.ToUniversalTime().ToString("o"));
        cmd.Parameters.AddWithValue("$iv", Math.Max(0, intervalSeconds));
        using var r = cmd.ExecuteReader();
        r.Read();
        return ReadReminderRow(r);
    });

    public Task<List<ReminderRow>> GetPendingReminders(int? userId = null, string? channelTarget = null, int limit = 50) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        var where = new List<string> { "status = 'pending'" };
        if (userId.HasValue && userId.Value > 0)
        {
            where.Add("user_id = $uid");
            cmd.Parameters.AddWithValue("$uid", userId.Value);
        }
        if (!string.IsNullOrWhiteSpace(channelTarget))
        {
            where.Add("channel_target = $tgt");
            cmd.Parameters.AddWithValue("$tgt", channelTarget);
        }
        cmd.CommandText = $"SELECT id, user_id, channel_provider, channel_target, message, due_at_utc, interval_seconds, status, created_at FROM reminders WHERE {string.Join(" AND ", where)} ORDER BY due_at_utc ASC LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<ReminderRow>();
        while (r.Read()) list.Add(ReadReminderRow(r));
        return list;
    });

    public Task<List<ReminderRow>> GetDueReminders(DateTimeOffset nowUtc) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, user_id, channel_provider, channel_target, message, due_at_utc, interval_seconds, status, created_at FROM reminders WHERE status = 'pending' AND due_at_utc <= $now ORDER BY due_at_utc ASC LIMIT 25";
        cmd.Parameters.AddWithValue("$now", nowUtc.ToUniversalTime().ToString("o"));
        using var r = cmd.ExecuteReader();
        var list = new List<ReminderRow>();
        while (r.Read()) list.Add(ReadReminderRow(r));
        return list;
    });

    public Task MarkReminderSent(int id) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE reminders SET status = 'sent' WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    public Task RescheduleReminder(int id, DateTimeOffset nextDueUtc) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE reminders SET due_at_utc = $due WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$due", nextDueUtc.ToUniversalTime().ToString("o"));
        cmd.ExecuteNonQuery();
    });

    public Task<string?> GetExternalIdForUser(int userId, string provider) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT external_id FROM external_identities WHERE user_id = $uid AND provider = $p ORDER BY id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$p", provider);
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? null : Convert.ToString(val);
    });

    public Task<bool> CancelReminder(int id, int? userId = null, string? channelTarget = null) => Task.Run(() =>
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (userId.HasValue && userId.Value > 0)
        {
            cmd.CommandText = "UPDATE reminders SET status = 'cancelled' WHERE id = $id AND user_id = $uid AND status = 'pending'";
            cmd.Parameters.AddWithValue("$uid", userId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(channelTarget))
        {
            cmd.CommandText = "UPDATE reminders SET status = 'cancelled' WHERE id = $id AND user_id = 0 AND channel_target = $tgt AND status = 'pending'";
            cmd.Parameters.AddWithValue("$tgt", channelTarget);
        }
        else
        {
            cmd.CommandText = "UPDATE reminders SET status = 'cancelled' WHERE id = $id AND status = 'pending'";
        }
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    });

    private static ReminderRow ReadReminderRow(SqliteDataReader r) => new(
        Id: r.GetInt32(0),
        UserId: r.GetInt32(1),
        ChannelProvider: r.GetString(2),
        ChannelTarget: r.GetString(3),
        Message: r.GetString(4),
        DueAtUtc: DateTimeOffset.TryParse(r.GetString(5), out var dt) ? dt : DateTimeOffset.UtcNow,
        IntervalSeconds: r.GetInt32(6),
        Status: r.GetString(7),
        CreatedAt: r.GetString(8)
    );
}
