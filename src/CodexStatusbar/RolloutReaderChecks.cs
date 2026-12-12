using System.Text;

namespace CodexStatusbar;

/// <summary>Exercises only synthetic JSONL, including writes split inside a Unicode character.</summary>
internal static class RolloutReaderChecks
{
    internal static void Verify()
    {
        static void Require(bool pass, string reason)
        {
            if (!pass) throw new InvalidOperationException("Rollout reader: " + reason);
        }

        const string header = """{"type":"session_meta","payload":{"id":"test-A"}}""" + "\n";
        const string usage = """{"type":"token_usage_record","payload":{"thread_token_usage":{"input_tokens":500,"output_tokens":120,"total_tokens":620}}}""";
        const string turn = """{"type":"event_msg","payload":{"type":"task_started","turn_id":"一轮"}}""";
        var path = System.IO.Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, header + usage + "\r\n");
            var r = new RolloutReader(path);
            r.Initialize();
            var original = r.Offset;
            Require(r.HeadIdentity == "test-A" && r.State.TotalTokens == 620 && r.RecoveredFromRollout, "seed");
            Require(r.TryUpdate() == RolloutUpdateResult.Unchanged &&
                r.TryUpdate(fileChanged: true) == RolloutUpdateResult.Unchanged && r.ParsedBytes == original,
                "idle and redundant notification");
            var bytes = Encoding.UTF8.GetBytes(turn);
            var split = Array.IndexOf(bytes, (byte)0xE4) + 1;
            void Append(int start, int length)
            {
                using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                output.Write(bytes, start, length);
            }
            Append(0, split);
            r.TryUpdate(true);
            Require(r.Offset == original && r.State.LineCount == 2 &&
                r.TryUpdate() == RolloutUpdateResult.Unchanged, "pending partial UTF-8");
            Append(split, bytes.Length - split - 1);
            r.TryUpdate();
            Require(r.Offset == original && r.State.LineCount == 2, "nested closing brace is not a complete record");
            Append(bytes.Length - 1, 1);
            Require(r.TryUpdate(true) == RolloutUpdateResult.Updated && r.State.CurrentTurnId == "一轮" &&
                r.State.LineCount == 3 && r.ParsedBytes == original + bytes.Length, "completed record without newline");
            File.AppendAllText(path, "\n");
            r.TryUpdate();
            Require(r.State.LineCount == 3 && r.Offset == new FileInfo(path).Length && r.State.Warnings.Count == 0,
                "finish newline without double count");

            // Regrowth can exceed the previous length with the same session_meta line.
            File.WriteAllText(path, header + usage.Replace("120", "130").Replace("620", "630") + "\r\n" + turn + "\n\n");
            Require(r.TryUpdate(true) == RolloutUpdateResult.NeedsReinitialize, "truncate and regrow");
            r.Initialize();
            Require(r.State.TotalTokens == 630, "new usage after regrowth");
            var stamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, File.ReadAllText(path).Replace("test-A", "test-B"));
            File.SetLastWriteTimeUtc(path, stamp);
            Require(r.TryUpdate(true) == RolloutUpdateResult.NeedsReinitialize, "same-size same-stamp replacement");
            r.Initialize();
            Require(r.HeadIdentity == "test-B", "new identity");
            File.WriteAllText(path, header);
            Require(r.TryUpdate() == RolloutUpdateResult.NeedsReinitialize, "truncation");
            r.Initialize();
            Require(!r.State.HasCumulativeUsage && r.State.Carrier == "none" && r.State.CurrentTurnId is null,
                "no retained usage across reinitialization");

            // A sparse synthetic tail with no cumulative record forces backward recovery.
            using (var output = File.OpenWrite(path))
            {
                output.Write(Encoding.UTF8.GetBytes(header + usage + "\n"));
                output.SetLength(TpsRules.TailReadBytes + 1024);
            }
            r.Initialize();
            Require(r.TailWasExtended && r.TailWindowBytes > TpsRules.TailReadBytes &&
                r.State.TotalTokens == 620 && r.HeadIdentity == "test-A", "tail widening");
            File.WriteAllText(path, header);
            r.Initialize();
            Require(!r.TailWasExtended && r.TailWindowBytes == TpsRules.TailReadBytes, "reset tail flags");
        }
        finally { File.Delete(path); }
    }
}
