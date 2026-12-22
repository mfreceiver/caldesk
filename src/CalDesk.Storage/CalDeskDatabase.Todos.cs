using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace CalDesk.Storage;

public sealed partial class CalDeskDatabase
{
    private static Task MigrateTodoConflictsAsync(SqliteConnection conn, DbTransaction tx, CancellationToken ct) =>
        ExecAsync(conn, tx, """
            ALTER TABLE todo_resources ADD COLUMN conflict INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE todo_resources ADD COLUMN remote_data TEXT;
            ALTER TABLE todo_resources ADD COLUMN remote_etag TEXT;
            """, ct);

    private static Task MigrateTodoSafetyAsync(SqliteConnection conn, DbTransaction tx, CancellationToken ct) =>
        ExecAsync(conn, tx, """
            ALTER TABLE todo_lists ADD COLUMN is_missing INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE todo_outbox ADD COLUMN submitted_data TEXT;
            ALTER TABLE todo_outbox ADD COLUMN submitted_revision INTEGER;
            CREATE TABLE IF NOT EXISTS todo_revision_tombstones (
                account_id TEXT NOT NULL,
                list_url TEXT NOT NULL,
                href TEXT NOT NULL,
                revision INTEGER NOT NULL,
                PRIMARY KEY (account_id, list_url, href)
            );
            CREATE TRIGGER IF NOT EXISTS todo_record_deleted_revision BEFORE DELETE ON todo_resources
            BEGIN
                INSERT INTO todo_revision_tombstones(account_id, list_url, href, revision)
                VALUES (OLD.account_id, OLD.list_url, OLD.href, OLD.revision)
                ON CONFLICT(account_id, list_url, href) DO UPDATE SET revision=max(revision, excluded.revision);
            END;
            """, ct);

    private static Task MigrateTodosAsync(SqliteConnection conn, DbTransaction tx, CancellationToken ct) =>
        ExecAsync(conn, tx, """
            CREATE TABLE todo_lists (
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                remote_url TEXT NOT NULL,
                display_name TEXT NOT NULL,
                is_read_only INTEGER NOT NULL,
                PRIMARY KEY (account_id, remote_url)
            );
            CREATE TABLE todo_resources (
                account_id TEXT NOT NULL,
                list_url TEXT NOT NULL,
                href TEXT NOT NULL,
                icalendar_data TEXT NOT NULL,
                etag TEXT,
                revision INTEGER NOT NULL DEFAULT 0,
                dirty INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (account_id, list_url, href),
                FOREIGN KEY (account_id, list_url) REFERENCES todo_lists(account_id, remote_url) ON DELETE CASCADE
            );
            CREATE TABLE todo_outbox (
                account_id TEXT NOT NULL,
                list_url TEXT NOT NULL,
                href TEXT NOT NULL,
                PRIMARY KEY (account_id, list_url, href),
                FOREIGN KEY (account_id, list_url, href) REFERENCES todo_resources(account_id, list_url, href) ON DELETE CASCADE
            );
            """, ct);
}
