using System.Text;

namespace CodexStatusbar;

internal static partial class SelfTest
{
    private static void RunRolloutReaderChecks()
    {
        WithRolloutTestDirectory(directory =>
        {
            var path = Path.Combine(directory, "rollout.jsonl");
            const string id = "first-session";
            var first = Header(id) + "\n";
            File.WriteAllText(path, first);
            var reader = new RolloutReader(path);
            reader.Initialize();
            var prefixLength = reader.Offset;
            var fragment = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\"partial}";
            AppendBytes(path, Encoding.UTF8.GetBytes(fragment));
            reader.TryUpdate();
            Check("a fragment ending inside a string is not malformed JSON", reader.State.Warnings.Count, 0);
            Check("the processed offset stops before an unfinished record", reader.Offset, prefixLength);
            Check("an unchanged fragment is not read again", reader.TryUpdate() == RolloutUpdateResult.Unchanged, true);
            var suffix = Encoding.UTF8.GetBytes("界\"}}");
            AppendBytes(path, suffix.AsSpan(0, 2));
            reader.TryUpdate();
            AppendBytes(path, suffix.AsSpan(2));
            reader.TryUpdate();
            Check("UTF-8 split across polls is decoded once", reader.State.CurrentTurnId ?? "", "partial}界");
            Check("a complete record without a newline is published once", reader.State.LineCount, 2L);
            AppendBytes(path, "\r\n"u8);
            reader.TryUpdate();
            Check("the eventual newline does not replay the record", reader.State.LineCount, 2L);
            Check("fragment polls do not reread bytes", reader.ParsedBytes, new FileInfo(path).Length);

            // #2: duplicate pending bytes used to preserve the totals but also emit malformed-json.
            File.AppendAllLines(path, [TokenCount(100, 0, 1)]);
            reader.TryUpdate();
            var next = Encoding.UTF8.GetBytes(TokenCount(200, 0, 1) + "\n");
            AppendBytes(path, next.AsSpan(0, 40));
            reader.TryUpdate();
            Check("a split token_count keeps the previous input until complete", reader.State.InputTokens, 100L);
            AppendBytes(path, next.AsSpan(40));
            reader.TryUpdate();
            Check("a split token_count updates the total", reader.State.TotalTokens, 201L);
            Check("a split token_count is parsed exactly once", reader.State.LineCount, 4L);
            Check("a valid split token_count has no malformed warning", reader.State.Warnings.Contains("malformed-json"), false);

            var appendStart = new FileInfo(path).Length;
            AppendBytes(path, "{\"type\":\"event_m"u8);
            reader.TryUpdate();
            using (var stream = File.OpenWrite(path)) stream.SetLength(appendStart + 3);
            Check("truncation into a pending record forces a reseed",
                reader.TryUpdate() == RolloutUpdateResult.NeedsReinitialize, true);

            File.WriteAllLines(path, [Header(id), CountUsage(100, 30)]);
            reader.Initialize();
            var replacement = Path.Combine(directory, "replacement");
            File.WriteAllLines(replacement, [Header(id), CountUsage(200, 30)]);
            Check("replacement fixture has the same byte size", new FileInfo(replacement).Length, new FileInfo(path).Length);
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
            File.Move(replacement, path, overwrite: true);
            Check("even a same-size, same-id replacement forces a reseed",
                reader.TryUpdate() == RolloutUpdateResult.NeedsReinitialize, true);
            reader.Initialize();
            Check("reseed sees the replacement usage", reader.State.OutputTokens, 200L);

            // Hold more than the initial tail window in a single large line. Its earlier usage and
            // a complete tool-free TPS sample must survive both a burst and a cold switch.
            using (var stream = File.AppendText(path))
            {
                stream.WriteLine(TaskStarted("before-large-record"));
                stream.WriteLine(ItemCompleted("before-large-record", "Reasoning", 1_000, 5_000));
                stream.WriteLine(CountUsage(400, 200));
                WriteWideRollout(stream, 6);
            }
            Check("an appended burst asks for bounded tail recovery",
                reader.TryUpdate() == RolloutUpdateResult.NeedsReinitialize, true);
            reader = new RolloutReader(path);
            reader.Initialize();
            Check("a large final record does not hide preceding usage", reader.State.OutputTokens, 400L);
            Check("a large final record does not hide preceding timing", reader.State.Tps.DisplayTps, 50, 1e-9);

            for (var i = 0; i < 8; i++) reader.TryUpdate();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var unchanged = true;
            for (var i = 0; i < 500; i++) unchanged &= reader.TryUpdate() == RolloutUpdateResult.Unchanged;
            var idleBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Check("500 idle polls all stay unchanged", unchanged, true);
            Check("500 idle polls allocate less than 2 MiB (actual bytes: " + idleBytes + ")",
                idleBytes < 2 * 1024 * 1024, true);

            File.WriteAllText(path, first);
            using (var stream = File.AppendText(path))
            {
                var row = "{\"type\":\"message\",\"payload\":\"" + new string('x', 32768) + "\"}";
                for (var i = 0; i < 768; i++) stream.WriteLine(row);
            }
            before = GC.GetAllocatedBytesForCurrentThread();
            reader.Initialize();
            var fallbackBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Check("no-usage recovery visits the whole window without fabricating a reading",
                reader.State.LineCount == 769 && !reader.RecoveredFromRollout, true);
            Check("24 MiB no-usage recovery allocates less than 24 MiB (actual bytes: " + fallbackBytes + ")",
                fallbackBytes < 24 * 1024 * 1024, true);
        });
    }

    private static string Header(string id, bool child = false) =>
        "{\"type\":\"session_meta\",\"payload\":{\"originator\":\"Codex Desktop\",\"id\":\"" + id + "\""
        + (child ? ",\"thread_source\":\"subagent\"" : "") + "}}";

    private static void RunRolloutNotificationChecks()
    {
        WithRolloutTestDirectory(directory =>
        {
            var changes = new RolloutChanges();
            using var monitor = new TokenLogMonitor(directory, Path.Combine(directory, "no-state.sqlite"), changes);
            void Offer(string name) => changes.Add(Path.Combine(directory, name));
            for (var i = 0; i < 600; i++) Offer("child-" + (i % 40) + ".jsonl");
            var batch = changes.Take();
            Check("600 writes to 40 files retain one pending notification per path", batch.Paths.Length, 40);
            Check("duplicate notices do not overflow discovery", batch.NeedsDiscovery, false);
            for (var i = 0; i < 2_000; i++) Offer("burst-" + i + ".jsonl");
            batch = changes.Take();
            Check("a distinct-path burst is capped", batch.Paths.Length <= RolloutChanges.Capacity, true);
            Check("discarded notifications require discovery", batch.NeedsDiscovery, true);
            Check("the recovery hint is consumed once", changes.Take().NeedsDiscovery, false);

            const string rootId = "desktop-root-123";
            const string childId = "desktop-child-456";
            var rootPath = Path.Combine(directory, rootId + ".jsonl");
            var childPath = Path.Combine(directory, childId + ".jsonl");
            File.WriteAllLines(rootPath, [Header(rootId), CountUsage(100, 10)]);
            File.SetLastWriteTimeUtc(rootPath, DateTime.UtcNow.AddMinutes(-1));
            File.WriteAllLines(childPath, [Header(childId, child: true), CountUsage(999, 99)]);
            changes.RequireDiscovery(); // same recovery path as a FileSystemWatcher overflow
            var snapshot = monitor.Poll();
            Check("overflow finds a root even when its notice was dropped", monitor.ActiveThreadId ?? "", rootId);
            Check("the newer child never takes over after overflow", snapshot?.OutputTokens ?? -1, 100L);

            File.AppendAllLines(rootPath, [CountUsage(220, 120)]);
            changes.RequireDiscovery();
            Check("the active reader still sees appends when a notice is dropped", monitor.Poll()?.OutputTokens ?? -1, 220L);
            const string otherId = "desktop-root-789";
            var wideHeader = Header(otherId).Replace("\"id\":", "\"notes\":\"" + new string('x', 80_000) + "\",\"id\":");
            File.WriteAllLines(Path.Combine(directory, otherId + ".jsonl"), [wideHeader, CountUsage(300, 80)]);
            monitor.PreferredThreadId = otherId;
            Check("an IPC switch still opens a root with a large header", monitor.Poll()?.OutputTokens ?? -1, 300L);
            Check("switching releases the previous reader's state", monitor.ActiveThreadId ?? "", otherId);

            // #1: an IPC-selected Work root must load even with no SQLite row for its path.
            const string workId = "work-desktop-123";
            var workPath = Path.Combine(directory, workId + ".jsonl");
            var workHeader = Header(workId).Replace("Codex Desktop", "codex_work_desktop");
            File.WriteAllLines(workPath, [
                workHeader, TaskStarted("work"), ItemCompleted("work", "Reasoning", 1000, 5000),
                TokenCount(100, 0, 200)
            ]);
            monitor.PreferredThreadId = workId;
            var work = monitor.Poll();
            Check("Work switch uses the IPC route", work?.Source ?? "", "ipc");
            Check("Work switch opens the matching rollout", work?.LogPath ?? "", workPath);
            Check("Work switch loads the thread total", work?.TotalTokens ?? -1, 300L);
            Check("Work switch restores throughput", work?.Tps, 50, 1e-9);
            monitor.PreferredThreadId = rootId;
            Check("switching back restores the original root", monitor.Poll()?.OutputTokens ?? -1, 220L);
            monitor.PreferredThreadId = workId;
            Check("returning to Work needs no restart", monitor.Poll()?.TotalTokens ?? -1, 300L);

            var replacement = Path.Combine(directory, "worker.tmp");
            File.WriteAllLines(replacement, [
                Header(workId, child: true).Replace("Codex Desktop", "codex_work_desktop"),
                workHeader, CountUsage(999, 99)
            ]);
            File.Move(replacement, workPath, overwrite: true);
            Check("a replaced rollout cannot inject worker usage", monitor.Poll()?.OutputTokens == 999, false);
            File.WriteAllLines(workPath, [workHeader, CountUsage(400, 100)]);
            Check("a valid Work root can return at the same path", monitor.Poll()?.OutputTokens ?? -1, 400L);

            using var pin = new TokenLogMonitor(directory, Path.Combine(directory, "no-state.sqlite"))
            {
                PreferredThreadId = rootId, PinActiveSession = true, IsForcedPin = true
            };
            Check("explicit pin opens its root", pin.Poll()?.OutputTokens ?? -1, 220L);
            pin.PreferredThreadId = otherId;
            Check("a pin still ignores subsequent preferences", pin.Poll()?.OutputTokens ?? -1, 220L);
        });
    }

    private static void AppendBytes(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(bytes);
    }

    private static void WriteWideRollout(StreamWriter stream, int mebibytes)
    {
        stream.Write("{\"type\":\"world_state\",\"payload\":\"");
        var chunk = new string('x', 64 * 1024);
        for (var i = 0; i < 16 * mebibytes; i++) stream.Write(chunk);
        stream.WriteLine("\"}");
    }

    private static void WithRolloutTestDirectory(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("codex-statusbar-reader-");
        try { test(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }
}
