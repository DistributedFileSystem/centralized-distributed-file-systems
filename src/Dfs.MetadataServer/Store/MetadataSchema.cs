using Microsoft.Data.Sqlite;

namespace Dfs.MetadataServer.Store;

/// <summary>
/// Defines and initializes the complete SQLite schema for the Metadata Server
/// as specified in docs/data-model.md.
/// </summary>
public static class MetadataSchema
{
    /// <summary>The full DDL script for all metadata tables.</summary>
    public const string SchemaSql = """
        PRAGMA foreign_keys = ON;

        CREATE TABLE IF NOT EXISTS users (
          id TEXT PRIMARY KEY,
          username TEXT NOT NULL UNIQUE,
          password_hash TEXT NOT NULL,
          salt TEXT NOT NULL,
          disabled INTEGER NOT NULL DEFAULT 0,
          created_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS groups (
          id TEXT PRIMARY KEY,
          name TEXT NOT NULL,
          organization_id TEXT
        );

        CREATE TABLE IF NOT EXISTS group_members (
          group_id TEXT NOT NULL,
          user_id TEXT NOT NULL,
          PRIMARY KEY (group_id, user_id),
          FOREIGN KEY (group_id) REFERENCES groups(id) ON DELETE CASCADE,
          FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS roles (
          id TEXT PRIMARY KEY,
          name TEXT NOT NULL UNIQUE,
          scope TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS role_permissions (
          role_id TEXT NOT NULL,
          permission TEXT NOT NULL,
          PRIMARY KEY (role_id, permission),
          FOREIGN KEY (role_id) REFERENCES roles(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS grants (
          id TEXT PRIMARY KEY,
          role_id TEXT NOT NULL,
          subject_type TEXT NOT NULL,
          subject_id TEXT NOT NULL,
          item_id TEXT,
          FOREIGN KEY (role_id) REFERENCES roles(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS items (
          id TEXT PRIMARY KEY,
          parent_id TEXT NOT NULL,
          name TEXT NOT NULL,
          kind TEXT NOT NULL,
          owner_id TEXT NOT NULL,
          current_version INTEGER NOT NULL DEFAULT 0,
          size INTEGER NOT NULL DEFAULT 0,
          modified_at TEXT NOT NULL,
          UNIQUE (parent_id, name)
        );

        CREATE TABLE IF NOT EXISTS file_versions (
          item_id TEXT NOT NULL,
          version INTEGER NOT NULL,
          size INTEGER NOT NULL,
          created_by TEXT NOT NULL,
          created_at TEXT NOT NULL,
          PRIMARY KEY (item_id, version),
          FOREIGN KEY (item_id) REFERENCES items(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS version_chunks (
          item_id TEXT NOT NULL,
          version INTEGER NOT NULL,
          idx INTEGER NOT NULL,
          chunk_id TEXT NOT NULL,
          PRIMARY KEY (item_id, version, idx),
          FOREIGN KEY (item_id) REFERENCES items(id) ON DELETE CASCADE,
          FOREIGN KEY (chunk_id) REFERENCES chunks(id)
        );

        CREATE TABLE IF NOT EXISTS chunks (
          id TEXT PRIMARY KEY,
          size INTEGER NOT NULL,
          sha256 TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS chunk_locations (
          chunk_id TEXT NOT NULL,
          server_id TEXT NOT NULL,
          PRIMARY KEY (chunk_id, server_id),
          FOREIGN KEY (chunk_id) REFERENCES chunks(id) ON DELETE CASCADE,
          FOREIGN KEY (server_id) REFERENCES data_servers(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS data_servers (
          id TEXT PRIMARY KEY,
          address TEXT NOT NULL,
          status TEXT NOT NULL,
          capacity_bytes INTEGER NOT NULL DEFAULT 0,
          free_bytes INTEGER NOT NULL DEFAULT 0,
          chunk_count INTEGER NOT NULL DEFAULT 0,
          last_heartbeat TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS applied_seq (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          seq INTEGER NOT NULL
        );
        INSERT OR IGNORE INTO applied_seq (id, seq) VALUES (1, 0);

        CREATE TABLE IF NOT EXISTS workspaces (
          user_id TEXT PRIMARY KEY,
          root_item_id TEXT NOT NULL UNIQUE,
          home_path TEXT NOT NULL UNIQUE,
          quota_limit_bytes INTEGER NOT NULL DEFAULT 5368709120,
          used_bytes INTEGER NOT NULL DEFAULT 0,
          FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS organizations (
          id TEXT PRIMARY KEY,
          name TEXT NOT NULL,
          slug TEXT NOT NULL UNIQUE,
          root_item_id TEXT NOT NULL UNIQUE,
          created_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS organization_members (
          org_id TEXT NOT NULL,
          user_id TEXT NOT NULL,
          PRIMARY KEY (org_id, user_id),
          FOREIGN KEY (org_id) REFERENCES organizations(id) ON DELETE CASCADE,
          FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS sessions (
          token TEXT PRIMARY KEY,
          user_id TEXT NOT NULL,
          expires_at TEXT NOT NULL,
          FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS uploads (
          id TEXT PRIMARY KEY,
          item_id TEXT NOT NULL,
          parent_id TEXT NOT NULL DEFAULT '',
          name TEXT NOT NULL DEFAULT '',
          base_version INTEGER NOT NULL,
          size INTEGER NOT NULL,
          chunk_size INTEGER NOT NULL,
          created_by TEXT NOT NULL,
          created_at TEXT NOT NULL,
          chunks_json TEXT NOT NULL DEFAULT '[]',
          workspace_user_id TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS audit_log (
          seq INTEGER PRIMARY KEY AUTOINCREMENT,
          time TEXT NOT NULL,
          user_id TEXT NOT NULL,
          action TEXT NOT NULL,
          target TEXT NOT NULL,
          allowed INTEGER NOT NULL,
          details TEXT
        );
        """;

    /// <summary>
    /// Executes the full schema DDL against the provided SQLite connection.
    /// </summary>
    /// <param name="connection">An open SQLite connection.</param>
    public static void Initialize(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = SchemaSql;
        cmd.ExecuteNonQuery();

        EnsureColumnExists(connection, "uploads", "workspace_user_id", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnExists(connection, "groups", "organization_id", "TEXT");
        EnsureColumnExists(connection, "audit_log", "details", "TEXT");
        MigrateGroupNameIndex(connection);
    }

    private static void MigrateGroupNameIndex(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_index_list('groups') AS i WHERE i.\"unique\" = 1 AND i.partial = 0 AND (SELECT group_concat(name, ',') FROM pragma_index_info(i.name)) = 'name'";
        var legacy = Convert.ToInt32(cmd.ExecuteScalar()) > 0;
        if (legacy)
        {
            // Preserve group IDs and their references while removing the old global UNIQUE constraint.
            cmd.CommandText = "PRAGMA foreign_keys = OFF;";
            cmd.ExecuteNonQuery();
            try
            {
                cmd.CommandText = """
                    BEGIN IMMEDIATE;
                    CREATE TABLE groups_scoped_migration (id TEXT PRIMARY KEY, name TEXT NOT NULL, organization_id TEXT);
                    INSERT INTO groups_scoped_migration SELECT id, name, organization_id FROM groups;
                    DROP TABLE groups;
                    ALTER TABLE groups_scoped_migration RENAME TO groups;
                    COMMIT;
                    """;
                cmd.ExecuteNonQuery();
            }
            catch
            {
                cmd.CommandText = "ROLLBACK;";
                cmd.ExecuteNonQuery();
                throw;
            }
            finally
            {
                cmd.CommandText = "PRAGMA foreign_keys = ON;";
                cmd.ExecuteNonQuery();
            }
        }
        cmd.CommandText = """
            CREATE UNIQUE INDEX IF NOT EXISTS groups_org_name ON groups(organization_id, name) WHERE organization_id IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS groups_global_name ON groups(name) WHERE organization_id IS NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void EnsureColumnExists(SqliteConnection connection, string tableName, string columnName, string columnDefinition)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = pragma.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        alter.ExecuteNonQuery();
    }
}

