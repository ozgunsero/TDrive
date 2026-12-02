using Microsoft.Data.Sqlite;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Core.Persistence;

/// <summary>
/// SQLite repository managing Nodes, FileChunks, and SyncState with snapshot export/import support.
/// </summary>
public sealed class SqliteDriveRepository : IDriveRepository
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public SqliteDriveRepository(TelegramDriveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _databasePath = options.ResolveDatabasePath();
        string? directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DatabaseSchema.InitializeSql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DriveNode?> GetNodeByIdAsync(Guid id, bool includeDeleted = false, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = includeDeleted
                ? "SELECT Id, ParentId, Name, IsFolder, Size, ContentHash, ThumbMsgId, EncryptionKey, ModifiedAt, IsDeleted, LastMsgId, LastDeviceName FROM Nodes WHERE Id = $id;"
                : "SELECT Id, ParentId, Name, IsFolder, Size, ContentHash, ThumbMsgId, EncryptionKey, ModifiedAt, IsDeleted, LastMsgId, LastDeviceName FROM Nodes WHERE Id = $id AND IsDeleted = 0;";
            cmd.Parameters.AddWithValue("$id", id.ToString());

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadNode(reader) : null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DriveNode?> GetChildByNameAsync(Guid? parentId, string name, bool includeDeleted = false, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await GetChildByNameInternalAsync(conn, parentId, name, includeDeleted, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, bool includeDeleted = false, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT Id, ParentId, Name, IsFolder, Size, ContentHash, ThumbMsgId, EncryptionKey, ModifiedAt, IsDeleted, LastMsgId, LastDeviceName
                FROM Nodes
                WHERE {(parentId.HasValue ? "ParentId = $parentId" : "ParentId IS NULL")}
                  {(includeDeleted ? "" : "AND IsDeleted = 0")}
                ORDER BY IsFolder DESC, Name COLLATE NOCASE ASC;
                """;
            if (parentId.HasValue)
            {
                cmd.Parameters.AddWithValue("$parentId", parentId.Value.ToString());
            }

            var results = new List<DriveNode>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(ReadNode(reader));
            }

            return results;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DriveNode?> FindByContentHashAsync(string contentHash, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentHash);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Id, ParentId, Name, IsFolder, Size, ContentHash, ThumbMsgId, EncryptionKey, ModifiedAt, IsDeleted, LastMsgId, LastDeviceName
                FROM Nodes
                WHERE ContentHash = $hash AND IsDeleted = 0 AND IsFolder = 0
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$hash", contentHash);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadNode(reader) : null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DriveNode?> ResolvePathAsync(string normalizedPath, CancellationToken ct = default)
    {
        string[] segments = normalizedPath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
        {
            return null;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            Guid? currentParent = null;
            DriveNode? current = null;

            for (int i = 0; i < segments.Length; i++)
            {
                current = await GetChildByNameInternalAsync(conn, currentParent, segments[i], includeDeleted: false, ct)
                    .ConfigureAwait(false);
                if (current is null)
                {
                    return null;
                }

                if (i < segments.Length - 1 && !current.IsFolder)
                {
                    return null;
                }

                currentParent = current.Id;
            }

            return current;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpsertNodeAsync(DriveNode node, IReadOnlyList<FileChunk>? chunks = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(node);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO Nodes (Id, ParentId, Name, IsFolder, Size, ContentHash, ThumbMsgId, EncryptionKey, ModifiedAt, IsDeleted, LastMsgId, LastDeviceName)
                    VALUES ($id, $parentId, $name, $isFolder, $size, $contentHash, $thumbMsgId, $encryptionKey, $modifiedAt, $isDeleted, $lastMsgId, $lastDeviceName)
                    ON CONFLICT(Id) DO UPDATE SET
                        ParentId = excluded.ParentId,
                        Name = excluded.Name,
                        IsFolder = excluded.IsFolder,
                        Size = excluded.Size,
                        ContentHash = excluded.ContentHash,
                        ThumbMsgId = excluded.ThumbMsgId,
                        EncryptionKey = excluded.EncryptionKey,
                        ModifiedAt = excluded.ModifiedAt,
                        IsDeleted = excluded.IsDeleted,
                        LastMsgId = excluded.LastMsgId,
                        LastDeviceName = excluded.LastDeviceName;
                    """;

                cmd.Parameters.AddWithValue("$id", node.Id.ToString());
                cmd.Parameters.AddWithValue("$parentId", node.ParentId.HasValue ? node.ParentId.Value.ToString() : DBNull.Value);
                cmd.Parameters.AddWithValue("$name", node.Name);
                cmd.Parameters.AddWithValue("$isFolder", node.IsFolder ? 1 : 0);
                cmd.Parameters.AddWithValue("$size", node.Size);
                cmd.Parameters.AddWithValue("$contentHash", (object?)node.ContentHash ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$thumbMsgId", node.ThumbMsgId.HasValue ? node.ThumbMsgId.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$encryptionKey", (object?)node.EncryptionKey ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$modifiedAt", node.ModifiedAt);
                cmd.Parameters.AddWithValue("$isDeleted", node.IsDeleted ? 1 : 0);
                cmd.Parameters.AddWithValue("$lastMsgId", node.LastMsgId);
                cmd.Parameters.AddWithValue("$lastDeviceName", (object?)node.LastDeviceName ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (chunks is not null)
            {
                await ReplaceChunksInternalAsync(conn, tx, node.Id, chunks, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task MarkDeletedAsync(Guid nodeId, long modifiedAt, long msgId, string? deviceName, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Nodes
                SET IsDeleted = 1,
                    ModifiedAt = $modifiedAt,
                    LastMsgId = $msgId,
                    LastDeviceName = $deviceName
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", nodeId.ToString());
            cmd.Parameters.AddWithValue("$modifiedAt", modifiedAt);
            cmd.Parameters.AddWithValue("$msgId", msgId);
            cmd.Parameters.AddWithValue("$deviceName", (object?)deviceName ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<FileChunk>> GetChunksAsync(Guid nodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT NodeId, ChunkIndex, TelegramMsgId, ChunkSize, Nonce
                FROM FileChunks
                WHERE NodeId = $nodeId
                ORDER BY ChunkIndex ASC;
                """;
            cmd.Parameters.AddWithValue("$nodeId", nodeId.ToString());

            var chunks = new List<FileChunk>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                chunks.Add(new FileChunk
                {
                    NodeId = Guid.Parse(reader.GetString(0)),
                    ChunkIndex = reader.GetInt32(1),
                    TelegramMsgId = reader.GetInt64(2),
                    ChunkSize = reader.GetInt32(3),
                    Nonce = (byte[])reader[4]
                });
            }

            return chunks;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ReplaceChunksAsync(Guid nodeId, IReadOnlyList<FileChunk> chunks, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ReplaceChunksInternalAsync(conn, tx, nodeId, chunks, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> GetSyncStateAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM SyncState WHERE Key = $key;";
            cmd.Parameters.AddWithValue("$key", key);
            object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is DBNull or null ? null : (string)result;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SetSyncStateAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO SyncState (Key, Value) VALUES ($key, $value)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$value", value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<byte[]> ExportDatabaseSnapshotBytesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        string tempPath = Path.Combine(Path.GetTempPath(), $"td_snap_{Guid.NewGuid():N}.db");
        try
        {
            string tempConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            await using (var srcConn = await OpenConnectionAsync(ct).ConfigureAwait(false))
            await using (var destConn = new SqliteConnection(tempConnStr))
            {
                await destConn.OpenAsync(ct).ConfigureAwait(false);
                srcConn.BackupDatabase(destConn);
            }

            return await File.ReadAllBytesAsync(tempPath, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(tempPath);
            TryDeleteFile(tempPath + "-wal");
            TryDeleteFile(tempPath + "-shm");
            _lock.Release();
        }
    }

    public async Task ImportDatabaseSnapshotBytesAsync(byte[] sqliteBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sqliteBytes);
        if (sqliteBytes.Length == 0)
        {
            throw new ArgumentException("Snapshot bytes cannot be empty.", nameof(sqliteBytes));
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SqliteConnection.ClearAllPools();
            TryDeleteFile(_databasePath + "-wal");
            TryDeleteFile(_databasePath + "-shm");

            string? dir = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllBytesAsync(_databasePath, sqliteBytes, ct).ConfigureAwait(false);

            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DatabaseSchema.InitializeSql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    private static async Task<DriveNode?> GetChildByNameInternalAsync(
        SqliteConnection conn,
        Guid? parentId,
        string name,
        bool includeDeleted,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT Id, ParentId, Name, IsFolder, Size, ContentHash, ThumbMsgId, EncryptionKey, ModifiedAt, IsDeleted, LastMsgId, LastDeviceName
            FROM Nodes
            WHERE {(parentId.HasValue ? "ParentId = $parentId" : "ParentId IS NULL")}
              AND Name = $name COLLATE NOCASE
              {(includeDeleted ? "" : "AND IsDeleted = 0")}
            LIMIT 1;
            """;
        if (parentId.HasValue)
        {
            cmd.Parameters.AddWithValue("$parentId", parentId.Value.ToString());
        }

        cmd.Parameters.AddWithValue("$name", name);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadNode(reader) : null;
    }

    private static async Task ReplaceChunksInternalAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Guid nodeId,
        IReadOnlyList<FileChunk> chunks,
        CancellationToken ct)
    {
        await using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM FileChunks WHERE NodeId = $nodeId;";
            delCmd.Parameters.AddWithValue("$nodeId", nodeId.ToString());
            await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (chunks.Count == 0)
        {
            return;
        }

        await using var insCmd = conn.CreateCommand();
        insCmd.Transaction = tx;
        insCmd.CommandText = """
            INSERT INTO FileChunks (NodeId, ChunkIndex, TelegramMsgId, ChunkSize, Nonce)
            VALUES ($nodeId, $chunkIndex, $msgId, $chunkSize, $nonce);
            """;
        var pNode = insCmd.Parameters.Add("$nodeId", SqliteType.Text);
        var pIdx = insCmd.Parameters.Add("$chunkIndex", SqliteType.Integer);
        var pMsg = insCmd.Parameters.Add("$msgId", SqliteType.Integer);
        var pSize = insCmd.Parameters.Add("$chunkSize", SqliteType.Integer);
        var pNonce = insCmd.Parameters.Add("$nonce", SqliteType.Blob);

        string nodeIdStr = nodeId.ToString();
        foreach (FileChunk chunk in chunks)
        {
            pNode.Value = nodeIdStr;
            pIdx.Value = chunk.ChunkIndex;
            pMsg.Value = chunk.TelegramMsgId;
            pSize.Value = chunk.ChunkSize;
            pNonce.Value = chunk.Nonce;
            await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static DriveNode ReadNode(SqliteDataReader reader) =>
        new()
        {
            Id = Guid.Parse(reader.GetString(0)),
            ParentId = reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
            Name = reader.GetString(2),
            IsFolder = reader.GetInt64(3) != 0,
            Size = reader.GetInt64(4),
            ContentHash = reader.IsDBNull(5) ? null : reader.GetString(5),
            ThumbMsgId = reader.IsDBNull(6) ? null : reader.GetInt64(6),
            EncryptionKey = reader.IsDBNull(7) ? null : (byte[])reader[7],
            ModifiedAt = reader.GetInt64(8),
            IsDeleted = reader.GetInt64(9) != 0,
            LastMsgId = reader.GetInt64(10),
            LastDeviceName = reader.IsDBNull(11) ? null : reader.GetString(11)
        };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp/WAL files.
        }
    }
}
