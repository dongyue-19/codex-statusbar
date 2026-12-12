using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexStatusbar;

/// <summary>One row of <c>~/.codex/state_5.sqlite</c>'s <c>threads</c> table.</summary>
internal sealed record StateThreadRecord(
    string Id,
    string? Title,
    string? RolloutPath,
    long TokensUsed,
    long RecencyAtMs);

/// <summary>
/// Read-only access to <c>state_5.sqlite</c> through the SQLite library that ships with Windows
/// (<c>winsqlite3.dll</c>), so the overlay needs no extra package and never writes to Codex state.
/// Used only for restart recovery / thread titles and as a fallback when the IPC route is down.
/// </summary>
internal static class StateDatabase
{
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;
    private const int SqliteOpenReadOnly = 0x00000001;

    private const string ThreadColumns = "id, title, rollout_path, tokens_used, recency_at_ms";

    public static string ResolvePath()
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".codex");
        }

        return Path.Combine(codexHome, "state_5.sqlite");
    }

    /// <summary>
    /// Resolves the database that belongs to a given sessions root, so an overridden
    /// <c>--sessions</c> path (an isolated test home, a second Codex profile) never falls back to the
    /// default home's database and reports another profile's conversation.
    /// </summary>
    public static string ResolvePathForSessionsRoot(string? sessionsRoot)
    {
        if (!string.IsNullOrWhiteSpace(sessionsRoot))
        {
            var home = Path.GetDirectoryName(sessionsRoot.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(home))
            {
                return Path.Combine(home, "state_5.sqlite");
            }
        }

        return ResolvePath();
    }

    public static StateThreadRecord? TryReadThread(string databasePath, string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return null;
        }

        return QueryFirst(
            databasePath,
            $"SELECT {ThreadColumns} FROM threads WHERE id = $id LIMIT 1",
            threadId, ReadThread);
    }

    /// <summary>
    /// The desktop persists a local route even on builds that no longer broadcast IPC
    /// changes. Multiple profiles can have different routes; do not guess between them.
    /// </summary>
    public static string? TryReadDesktopRoute(string databasePath)
    {
        var settings = Path.Combine(Path.GetDirectoryName(databasePath) ?? "", ".codex-global-state.sqlite");
        var value = QueryFirst(settings,
            "SELECT min(value) FROM settings WHERE key = 'desktop-last-route-v1' HAVING count(*) = 1",
            null, row => ReadText(row, 0));
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            const string prefix = "/local/";
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("route", out var route)
                && route.ValueKind == JsonValueKind.String && route.GetString() is { } path
                && path.StartsWith(prefix, StringComparison.Ordinal)
                && Guid.TryParseExact(path.AsSpan(prefix.Length), "D", out var id))
            {
                return id.ToString("D");
            }
        }
        catch (JsonException)
        {
            // Unknown client format: try the verified recency fallback.
        }
        return null;
    }

    // Newer state schemas can positively identify a root before its rollout exists.
    // Missing columns on an older client leave the identity unknown, not trusted.
    public static bool IsDesktopRoot(string databasePath, string id) =>
        QueryFirst(databasePath,
            "SELECT id FROM threads WHERE id = $id AND archived = 0 AND source = 'vscode' " +
            "AND originator IN ('Codex Desktop', 'codex_work_desktop') AND thread_source = 'user' " +
            "AND agent_path IS NULL AND agent_role IS NULL LIMIT 1",
            id, row => ReadText(row, 0)) is not null;

    public static StateThreadRecord? TryReadDesktopThread(
        string databasePath, string? routeId, Func<StateThreadRecord, bool> isRoot) =>
        QueryFirst(databasePath,
            $"SELECT {ThreadColumns} FROM threads WHERE archived = 0 " +
            (routeId is null ? "ORDER BY recency_at_ms DESC" : "AND id = $id LIMIT 1"),
            routeId, row =>
            {
                var record = ReadThread(row);
                return isRoot(record) ? record : null;
            });

    private static StateThreadRecord ReadThread(IntPtr statement) => new(
        ReadText(statement, 0) ?? string.Empty,
        ReadText(statement, 1),
        ReadText(statement, 2),
        sqlite3_column_int64(statement, 3),
        sqlite3_column_int64(statement, 4));

    private static T? QueryFirst<T>(string databasePath, string sql, string? parameter, Func<IntPtr, T?> read)
        where T : class
    {
        if (!File.Exists(databasePath))
        {
            return null;
        }

        IntPtr database = IntPtr.Zero;
        IntPtr statement = IntPtr.Zero;
        var databasePathPointer = IntPtr.Zero;
        var sqlPointer = IntPtr.Zero;
        var parameterPointer = IntPtr.Zero;
        try
        {
            databasePathPointer = Marshal.StringToCoTaskMemUTF8(databasePath);
            if (sqlite3_open_v2(databasePathPointer, out database, SqliteOpenReadOnly, IntPtr.Zero) != SqliteOk)
            {
                return null;
            }

            sqlPointer = Marshal.StringToCoTaskMemUTF8(sql);
            if (sqlite3_prepare_v2(database, sqlPointer, -1, out statement, IntPtr.Zero) != SqliteOk)
            {
                return null;
            }

            if (parameter is not null)
            {
                parameterPointer = Marshal.StringToCoTaskMemUTF8(parameter);
                if (sqlite3_bind_text(statement, 1, parameterPointer, -1, IntPtr.Zero) != SqliteOk)
                {
                    return null;
                }
            }

            while (sqlite3_step(statement) == SqliteRow)
            {
                if (read(statement) is { } value)
                {
                    return value;
                }
            }

            return null;
        }
        catch (Exception exception) when (exception is DllNotFoundException
            or EntryPointNotFoundException
            or BadImageFormatException
            or AccessViolationException)
        {
            // No usable SQLite on this machine: the overlay simply runs without the state-db fallback.
            return null;
        }
        finally
        {
            if (statement != IntPtr.Zero)
            {
                _ = sqlite3_finalize(statement);
            }

            if (database != IntPtr.Zero)
            {
                _ = sqlite3_close_v2(database);
            }

            FreeString(databasePathPointer);
            FreeString(sqlPointer);
            FreeString(parameterPointer);
        }
    }

    private static void FreeString(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static string? ReadText(IntPtr statement, int column)
    {
        var pointer = sqlite3_column_text(statement, column);
        return pointer == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pointer);
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(IntPtr filename, out IntPtr database, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(IntPtr database, IntPtr sql, int byteCount, out IntPtr statement, IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index, IntPtr value, int byteCount, IntPtr destructor);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close_v2(IntPtr database);
}