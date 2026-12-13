using System;
using System.IO;
using System.Threading.Tasks;
using AshServer.AI;
using AshServer.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HavenServer.Tests;

public sealed class DatabaseAndRagTests
{
    [Fact]
    public async Task Database_SeedsLocalUser1AndCreatesIntegrityVerifiedOnlineBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"haven_db_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "haven_server.db");
        var backupPath = Path.Combine(dir, "haven_server_backup.db");

        try
        {
            var db = new Database(dbPath);
            db.Initialize();

            // Regression guard: RequireAuth=false uses synthetic userId=1; must not fail FK constraint
            var convId = await db.CreateConversation(userId: 1, title: "Sovereign Test Conv");
            Assert.False(string.IsNullOrWhiteSpace(convId));
            await db.AddMessage(convId, "user", "Verify WAL-safe VACUUM INTO backup!");

            await db.CreateOnlineBackupAsync(backupPath);
            await db.CheckpointAndCompactAsync();

            Assert.True(File.Exists(backupPath));
            Assert.True(new FileInfo(backupPath).Length > 0);

            using (var conn = new SqliteConnection($"Data Source={backupPath};Mode=ReadOnly;Pooling=False"))
            {
                await conn.OpenAsync();
                using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "PRAGMA integrity_check;";
                var integrity = (string?)await checkCmd.ExecuteScalarAsync();
                Assert.Equal("ok", integrity);

                using var msgCmd = conn.CreateCommand();
                msgCmd.CommandText = "SELECT content FROM messages WHERE conversation_id = @cid;";
                msgCmd.Parameters.AddWithValue("@cid", convId);
                var savedContent = (string?)await msgCmd.ExecuteScalarAsync();
                Assert.Equal("Verify WAL-safe VACUUM INTO backup!", savedContent);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RagService_IndexesSearchesAndDeletesWithBm25LexicalFallback()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"haven_rag_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "rag.db");

        try
        {
            var db = new Database(dbPath);
            db.Initialize();
            var grid = new GridManager(db);
            var backends = new BackendManager(db, grid);
            var rag = new RagService(db, backends);

            var (doc1Id, chunks1, _) = await rag.IndexDocumentAsync(
                "mesh_networking.md",
                "NetBird and Tailscale Mesh VPN routing uses WireGuard tunnels on CGNAT 100.64.0.0/10 interfaces with zero port forwarding.");
            var (doc2Id, chunks2, _) = await rag.IndexDocumentAsync(
                "diffusion_pipeline.md",
                "Haven Diffusion executes clean-room ISO C++20 Winograd Conv2D and FlashAttention-2 with multi-LoRA weight fusion.");

            Assert.True(chunks1 >= 1);
            Assert.True(chunks2 >= 1);
            Assert.NotEqual(doc1Id, doc2Id);

            var docs = await rag.ListDocumentsAsync();
            Assert.Equal(2, docs.Count);

            var meshHits = await rag.SearchAsync("WireGuard NetBird CGNAT tunnel", limit: 2);
            Assert.NotEmpty(meshHits);
            Assert.Equal("mesh_networking.md", meshHits[0].Filename);

            var diffHits = await rag.SearchAsync("Winograd FlashAttention multi-LoRA", limit: 2);
            Assert.NotEmpty(diffHits);
            Assert.Equal("diffusion_pipeline.md", diffHits[0].Filename);

            var deleted = await rag.DeleteDocumentAsync("mesh_networking.md");
            Assert.Equal(chunks1, deleted);
            Assert.Single(await rag.ListDocumentsAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Database_EnforcesForeignKeysCascadeAndRevokesTokenVersionOnPasswordOrAdminChange()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"haven_fk_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "fk.db");

        try
        {
            var db = new Database(dbPath);
            db.Initialize();

            var user = await db.CreateUser("alice", "hash1", "alice@example.com", isAdmin: true);
            var s0 = await db.GetUserAuthState(user.Id);
            Assert.NotNull(s0);
            Assert.Equal(1, s0!.TokenVersion);
            Assert.True(s0.IsAdmin);

            // Password change must bump token_version
            await db.UpdateUserPassword(user.Id, "hash2");
            var s1 = await db.GetUserAuthState(user.Id);
            Assert.Equal(2, s1!.TokenVersion);

            // Admin demotion must bump token_version and update live IsAdmin
            await db.ToggleAdmin(user.Id, isAdmin: false);
            var s2 = await db.GetUserAuthState(user.Id);
            Assert.Equal(3, s2!.TokenVersion);
            Assert.False(s2.IsAdmin);

            // Deleting user must cascade conversations via PRAGMA foreign_keys = ON
            var convId = await db.CreateConversation(user.Id, "Alice Private Chat");
            await db.AddMessage(convId, "user", "secret note");
            Assert.Single(await db.GetConversations(user.Id));

            await db.DeleteUser(user.Id);
            Assert.Null(await db.GetUserAuthState(user.Id));
            Assert.Empty(await db.GetConversations(user.Id));
            Assert.Empty(await db.GetMessages(convId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RagService_IsolatesDocumentsPerUserAndProtectsFromCrossTenantDelete()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"haven_rag_iso_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "rag_iso.db");

        try
        {
            var db = new Database(dbPath);
            db.Initialize();
            var grid = new GridManager(db);
            var backends = new BackendManager(db, grid);
            var rag = new RagService(db, backends);

            var (docA, _, _) = await rag.IndexDocumentAsync("alice_secret.txt", "Project Orion launch coordinates 9941", ownerUserId: 10);
            var (docB, _, _) = await rag.IndexDocumentAsync("bob_notes.txt", "Bob bakery sourdough recipe hydration", ownerUserId: 20);

            // Bob cannot list, search, or delete Alice's document
            var bobDocs = await rag.ListDocumentsAsync(ownerUserId: 20, isAdmin: false);
            Assert.Single(bobDocs);
            Assert.Equal(docB, bobDocs[0].DocumentId);

            var bobSearch = await rag.SearchAsync("Orion launch coordinates 9941", ownerUserId: 20, isAdmin: false);
            Assert.Empty(bobSearch);

            Assert.Equal(0, await rag.DeleteDocumentAsync(docA, ownerUserId: 20, isAdmin: false));

            // Alice can see and search her own document; Admin sees both
            var aliceSearch = await rag.SearchAsync("Orion launch coordinates 9941", ownerUserId: 10, isAdmin: false);
            Assert.NotEmpty(aliceSearch);
            Assert.Equal(2, (await rag.ListDocumentsAsync(isAdmin: true)).Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Database_ExternalConversationUpsertsOnResetAndBlankSearchDoesNotThrow()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"haven_ext_conv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "ext.db");

        try
        {
            var db = new Database(dbPath);
            db.Initialize();
            var user = await db.CreateUser("daniel", "h", null, true);

            var conv1 = await db.CreateConversation(user.Id, "WA Thread 1");
            var conv2 = await db.CreateConversation(user.Id, "WA Thread 2");

            await db.CreateExternalConversation("whatsapp", "15551234567", conv1);
            await db.CreateExternalConversation("whatsapp", "15551234567", conv2);

            var active = await db.GetConversationsForExternalChannel("whatsapp", "15551234567");
            Assert.Single(active);
            Assert.Equal(conv2, active[0].Id);

            // Blank FTS5 search must short-circuit cleanly without throwing SQLite syntax error
            Assert.Empty(await db.SearchConversations(user.Id, "   "));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
