namespace CodexStatusbar;

internal static class TpsMeasurementChecks
{
    public static void Verify()
    {
        static void Check(bool ok, string rule)
        {
            if (!ok) throw new InvalidOperationException("TPS measurement: " + rule);
        }

        static TpsTracker Start()
        {
            var tracker = new TpsTracker();
            tracker.BeginTurn("t", true, 0, true);
            return tracker;
        }

        var state = new RolloutStreamState();
        state.ObserveLine("""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t"}}""");
        const string message = """{"type":"event_msg","payload":{"type":"item_completed","turn_id":"t","item":{"type":"AgentMessage","id":"m"},"content_token_count":80,"started_at_ms":0,"completed_at_ms":2000}}""";
        state.ObserveLine(message);
        state.ObserveLine(message);
        Check(state.Tps.DisplayTps == 40 && state.Tps.SampleCount == 1 && state.OutputTokens == 0,
            "counted text arrives once before usage without changing official totals");
        state.ObserveLine("""{"type":"token_usage_record","payload":{"turn_id":"t","usage":{"output_tokens":380},"thread_token_usage":{"input_tokens":100,"output_tokens":380,"total_tokens":480}}}""");
        Check(state.Tps.DisplayTps == 40 && state.OutputTokens == 380 && state.TotalTokens == 480,
            "unpaired tool arguments do not inflate text speed");
        state.ObserveLine("""{"type":"event_msg","payload":{"type":"item_completed","turn_id":"t","item":{"type":"Reasoning"},"started_at_ms":3000,"completed_at_ms":5000}}""");
        state.ObserveLine("""{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"output_tokens":380},"total_token_usage":{"input_tokens":100,"output_tokens":380,"total_tokens":480}}}}""");
        Check(state.Tps.DisplayTps == 40 && state.Tps.SampleCount == 1 && state.Tps.IsHeld,
            "a replay does not consume pending reasoning or fold a partial ratio");
        state.ObserveLine("""{"type":"token_usage_record","payload":{"turn_id":"t","usage":{"output_tokens":320,"reasoning_output_tokens":120},"thread_token_usage":{"input_tokens":200,"output_tokens":700,"total_tokens":900}}}""");
        Check(state.Tps.DisplayTps == 50 && state.Tps.SampleCount == 2, "reasoning paired with own usage");
        state.Tps.ObserveTimedUsage("tool", 900, 0);
        Check(state.Tps.DisplayTps == 50 && state.Tps.SampleCount == 2, "tool-only response leaves speed intact");
        state.Tps.ObserveTimedItem(6000, 7000, false, 100);
        Check(state.Tps.DisplayTps == 65, "four seconds, with oldest boundary weighted");
        state.Tps.CompleteTurn(20000, 120);
        Check(state.Tps.DisplayTps == 60 && state.Tps.LastTurnTps == 60 && state.Tps.TtftMs == 120,
            "whole-turn average excludes tools and keeps TTFT");
        state.Tps.BeginTurn("next", true, 700, true);
        Check(state.Tps.DisplayTps is null && state.Tps.RawLastSample is null && state.Tps.SampleCount == 0,
            "new turn clears pending rates");

        var delayed = Start();
        delayed.ObserveTimedItem(0, 1000, true, null);
        delayed.ObserveTimedItem(800, 2000, true, null);
        delayed.ObserveTimedItem(2000, 3000, false, 40);
        delayed.ObserveTimedUsage("combined", 500, 80);
        Check(delayed.DisplayTps == 40 && delayed.PairedGenerationMs == 3000,
            "a combined response unions reasoning intervals and pairs delayed counts");
        delayed.ObserveTimedItem(4000, 9000, false, 100);
        Check(delayed.DisplayTps == 20, "long sample replaces stale window");

        var overlap = Start();
        overlap.ObserveTimedItem(0, 1500, true, null);
        overlap.ObserveTimedItem(1000, 2000, false, 40);
        overlap.ObserveTimedUsage("overlap", 650, 60);
        Check(overlap.DisplayTps == 50 && overlap.PairedGenerationMs == 2000,
            "late reasoning overlapping text uses the same union as the final average");
        overlap.CompleteTurn(2200, 120);
        Check(overlap.DisplayTps == 50, "completion preserves the overlapping-window average");

        var equal = new RolloutStreamState();
        equal.ObserveLine("""{"type":"event_msg","payload":{"type":"task_started","turn_id":"t"}}""");
        equal.ObserveLine("""{"type":"event_msg","payload":{"type":"item_completed","turn_id":"t","item":{"type":"Reasoning"},"started_at_ms":0,"completed_at_ms":1000}}""");
        equal.ObserveLine("""{"type":"token_usage_record","payload":{"turn_id":"t","usage":{"output_tokens":100,"reasoning_output_tokens":50},"thread_token_usage":{"output_tokens":100}}}""");
        equal.ObserveLine("""{"type":"event_msg","payload":{"type":"item_completed","turn_id":"t","item":{"type":"Reasoning"},"started_at_ms":1500,"completed_at_ms":2500}}""");
        equal.ObserveLine("""{"type":"token_usage_record","payload":{"turn_id":"t","usage":{"output_tokens":100,"reasoning_output_tokens":50},"thread_token_usage":{"output_tokens":200}}}""");
        Check(equal.Tps.PairedOutputTokens == 100 && equal.Tps.TurnOutputTokens == 200,
            "distinct responses with equal counts must both count");

        var shortItems = Start();
        shortItems.ObserveTimedItem(0, 1, false, 100);
        shortItems.ObserveTimedItem(10, 110, false, 5);
        Check(shortItems.DisplayTps is null, "tiny bursts cannot spike");
        shortItems.ObserveTimedItem(110, 310, false, 10);
        Check(shortItems.DisplayTps == 50, "short samples aggregate");

        var legacy = Start();
        legacy.ObserveTimedItem(0, 1000, false, null);
        legacy.ObserveTimedUsage("legacy", 70, 0);
        legacy.ObserveTimedItem(1100, 2100, false, null);
        legacy.RefreshMeasurement();
        Check(legacy.DisplayTps == 70 && legacy.IsHeld, "legacy one-sided time change holds speed");
        legacy.ObserveTimedUsage("legacy2", 90, 0);
        Check(legacy.DisplayTps == 80, "legacy paired readings update the cumulative rate");

        var union = new OutputIntervals();
        union.Add(700, 1000);
        union.Add(0, 200);
        union.Add(150, 800);
        for (var i = 1000; i < 6000; i++) union.Add(i, i + 1);
        Check(union.Elapsed == 6000 && union.Ranges.Count == 1, "long out-of-order interval unions");
    }
}
