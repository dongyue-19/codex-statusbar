namespace CodexStatusbar;

internal static class MetricsCadence
{
    internal const int BurstGapMs = 50;
    internal const int StreamingCheckMs = 125;

    // Negative stops the one-shot timer. If the previous read was slow, enforce a
    // pause on the safety path so an unavailable file never causes a busy loop.
    internal static int Delay(bool notified, bool streaming, long ageMs)
    {
        if (!notified && !streaming) return -1;
        if (notified) return (int)Math.Max(0, BurstGapMs - Math.Max(0, ageMs));
        return (int)Math.Max(BurstGapMs, StreamingCheckMs - Math.Max(0, ageMs));
    }

    // Timestamps, offsets and diagnostic counters can change without affecting any
    // displayed field. In particular, ignore the second carrier of the same usage.
    internal static bool SameDisplay(TokenSnapshot a, TokenSnapshot b) =>
        a.ThreadId == b.ThreadId && a.Source == b.Source && a.Streaming == b.Streaming &&
        a.Tps == b.Tps && a.TpsHeld == b.TpsHeld && a.TtftMs == b.TtftMs &&
        (a.PairedGenerationMs > 0) == (b.PairedGenerationMs > 0) &&
        a.TotalTokens == b.TotalTokens && a.InputTokens == b.InputTokens &&
        a.CachedInputTokens == b.CachedInputTokens && a.OutputTokens == b.OutputTokens &&
        a.ReasoningOutputTokens == b.ReasoningOutputTokens &&
        a.ContextUsedTokens == b.ContextUsedTokens && a.ContextWindowTokens == b.ContextWindowTokens;
}
