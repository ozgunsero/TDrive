namespace TelegramDrive.Core.Persistence;

internal static class DatabaseSchema
{
    public const string InitializeSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA foreign_keys = ON;

        CREATE TABLE IF NOT EXISTS Nodes (
            Id             TEXT PRIMARY KEY,
            ParentId       TEXT NULL,
            Name           TEXT NOT NULL,
            IsFolder       INTEGER NOT NULL,
            Size           INTEGER NOT NULL,
            ContentHash    TEXT NULL,
            ThumbMsgId     INTEGER NULL,
            EncryptionKey  BLOB NULL,
            ModifiedAt     INTEGER NOT NULL,
            IsDeleted      INTEGER NOT NULL DEFAULT 0,
            LastMsgId      INTEGER NOT NULL DEFAULT 0,
            LastDeviceName TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_Nodes_Parent_Deleted
            ON Nodes (ParentId, IsDeleted, Name);

        CREATE INDEX IF NOT EXISTS IX_Nodes_ContentHash
            ON Nodes (ContentHash)
            WHERE ContentHash IS NOT NULL AND IsDeleted = 0;

        CREATE TABLE IF NOT EXISTS FileChunks (
            NodeId         TEXT NOT NULL,
            ChunkIndex     INTEGER NOT NULL,
            TelegramMsgId  INTEGER NOT NULL,
            ChunkSize      INTEGER NOT NULL,
            Nonce          BLOB NOT NULL,
            PRIMARY KEY (NodeId, ChunkIndex),
            FOREIGN KEY (NodeId) REFERENCES Nodes(Id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS SyncState (
            Key   TEXT PRIMARY KEY,
            Value TEXT NOT NULL
        );
        """;
}
