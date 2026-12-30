using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace CodexStatusbar;

internal enum RolloutUpdateResult
{
    Unchanged,
    Updated,
    NeedsReinitialize
}

/// <summary>
/// Incremental JSONL reader. The physical read cursor includes a pending fragment; the public
/// offset ends at the last consumed record. Only the former is used for the next file read.
/// </summary>
internal sealed class RolloutReader
{
    private const int HeadProbeBytes = 64 * 1024;
    private const long MaximumTpsRecoveryBytes = 4L * TpsRules.TailReadBytes;
    private const int ChunkBytes = 64 * 1024;
    private const int MaximumRecordBytes = 32 * 1024 * 1024;

    private ArrayBufferWriter<byte>? _pending;
    private long _readEnd;
    private bool _discardUntilNewline;
    private string? _headIdentity;
    private RolloutFileStamp? _fileStamp;
    private bool _initialized;

    public RolloutReader(string path) => Path = path;

    public string Path { get; }
    public RolloutStreamState State { get; private set; } = new();
    public long Offset => _readEnd - (_pending?.WrittenCount ?? 0);
    public long ParsedBytes { get; private set; }
    public bool RecoveredFromRollout => State.HasRolloutUsage;
    public bool IsInitialized => _initialized;
    public string? HeadIdentity => _headIdentity;
    public long TailWindowBytes { get; private set; } = TpsRules.TailReadBytes;
    public bool TailWasExtended { get; private set; }

    /// <summary>
    /// Replay the 4 MiB tail, widening when no cumulative usage has been recovered.
    /// Even a recovery window covering the whole file is streamed, not allocated as one array.
    /// </summary>
    public bool Initialize(Func<JsonElement, bool>? acceptSession = null)
    {
        TailWasExtended = false;
        TailWindowBytes = TpsRules.TailReadBytes;
        _initialized = false;
        _fileStamp = null;
        _headIdentity = null;
        ResetReplay(0);

        using var stream = OpenRead();
        if (stream is null) return false;

        // Validate the same handle we replay. Replacement can change a root into a worker
        // between discovery and opening the file, even when the pathname is unchanged.
        if (acceptSession is not null)
        {
            try
            {
                if (!ReadSessionHeader(stream, acceptSession, forDiscovery: true)) return false;
            }
            catch (JsonException) { return false; } // The header may still be in flight.
        }

        _fileStamp = RolloutFileStamp.Read(stream.SafeFileHandle);
        var length = stream.Length;
        _headIdentity = ReadHeadIdentity(stream);
        var window = (long)TpsRules.TailReadBytes;
        while (length > 0)
        {
            var start = Math.Max(0, length - window);
            ResetReplay(start);
            if (start > 0)
            {
                stream.Position = start - 1;
                _discardUntilNewline = stream.ReadByte() != '\n';
            }
            ReadThrough(stream, length);
            // A partial turn may have totals but no complete timing sample in the tail.
            var tps = State.Tps;
            var needsOlderTiming = tps.TurnId is not null && !tps.TurnItemsComplete
                && tps.DisplayTps is null && window < MaximumTpsRecoveryBytes;
            if (start == 0 || (State.HasCumulativeUsage && !needsOlderTiming))
            {
                break;
            }
            window = window > length / 2 ? length : window * 2;
            TailWasExtended = true;
        }
        if (TailWasExtended)
        {
            TailWindowBytes = Math.Min(window, length);
        }

        _initialized = true;
        return true;
    }

    public RolloutUpdateResult TryUpdate()
    {
        if (!_initialized)
        {
            return RolloutUpdateResult.NeedsReinitialize;
        }

        using var stream = OpenRead();
        if (stream is null)
        {
            return RolloutUpdateResult.Unchanged;
        }

        var stamp = RolloutFileStamp.Read(stream.SafeFileHandle);
        var length = stream.Length;
        if (length < _readEnd || length - _readEnd > TpsRules.TailReadBytes)
        {
            return RolloutUpdateResult.NeedsReinitialize;
        }

        if (_fileStamp is { } old && stamp is { } current
            && (!old.SameFile(current) || (length == _readEnd && old.LastWrite != current.LastWrite)))
        {
            // Detect atomic replacement even if length, timestamp and session id are unchanged.
            // A same-length in-place rewrite can also replace counters without changing the id.
            return RolloutUpdateResult.NeedsReinitialize;
        }

        if (length != _readEnd || stamp is null || _fileStamp is null)
        {
            // Keep detecting a truncate-and-grow on the same file handle when the header changes.
            if (!string.Equals(_headIdentity, ReadHeadIdentity(stream), StringComparison.Ordinal))
            {
                return RolloutUpdateResult.NeedsReinitialize;
            }
        }

        _fileStamp = stamp;
        if (length == _readEnd)
        {
            return RolloutUpdateResult.Unchanged;
        }

        ReadThrough(stream, length);
        return RolloutUpdateResult.Updated;
    }

    private void ResetReplay(long start)
    {
        State = new RolloutStreamState();
        _pending = null;
        _readEnd = start;
        // The first fragment of a nonzero tail may not be the start of a JSON record.
        _discardUntilNewline = start > 0;
        ParsedBytes = 0;
    }

    private void ReadThrough(FileStream stream, long end)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            stream.Position = _readEnd;
            while (_readEnd < end)
            {
                var count = stream.Read(chunk, 0, (int)Math.Min(end - _readEnd, ChunkBytes));
                if (count == 0)
                {
                    break;
                }

                ConsumeChunk(chunk.AsMemory(0, count));
                _readEnd += count;
                ParsedBytes += count;
            }

            if (_pending?.WrittenMemory is { IsEmpty: false } fragment
                && State.ObserveUtf8Line(fragment, atUnterminatedEnd: true))
            {
                ClearPending();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private void ConsumeChunk(ReadOnlyMemory<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var newline = bytes.Span.IndexOf((byte)'\n');
            var record = newline < 0 ? bytes : bytes[..newline];
            if (!_discardUntilNewline)
            {
                if (newline >= 0 && (_pending?.WrittenCount ?? 0) == 0)
                {
                    State.ObserveUtf8Line(record);
                }
                else if (!record.IsEmpty)
                {
                    BufferFragment(record.Span);
                }
            }

            if (newline < 0)
            {
                break;
            }

            if (!_discardUntilNewline && _pending?.WrittenMemory is { IsEmpty: false } line)
            {
                State.ObserveUtf8Line(line);
            }

            ClearPending();
            _discardUntilNewline = false;
            bytes = bytes[(newline + 1)..];
        }
    }

    private void BufferFragment(ReadOnlySpan<byte> bytes)
    {
        _pending ??= new ArrayBufferWriter<byte>(ChunkBytes);
        if (bytes.Length > MaximumRecordBytes - _pending.WrittenCount)
        {
            // A pathological field must not allocate the size of the file. Resume at the next
            // physical record rather than trying to parse a suffix of this line.
            State.Warnings.Add("oversized-rollout-record");
            _pending = null;
            _discardUntilNewline = true;
            return;
        }

        _pending.Write(bytes);
    }

    private void ClearPending()
    {
        if (_pending?.Capacity > ChunkBytes)
        {
            _pending = null;
        }
        else
        {
            _pending?.ResetWrittenCount();
        }
    }

    internal static FileStream OpenRollout(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);

    private FileStream? OpenRead()
    {
        try { return OpenRollout(Path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadHeadIdentity(FileStream stream)
    {
        try
        {
            return ReadSessionHeader(stream, payload =>
                payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString() : "session_meta");
        }
        catch (JsonException) { return null; }
    }

    // Store only a parsed header result; large payloads later in the file are never decoded here.
    internal static T? ReadSessionHeader<T>(FileStream stream, Func<JsonElement, T> select, bool forDiscovery = false)
    {
        var limit = forDiscovery ? MaximumRecordBytes : HeadProbeBytes;
        var bytes = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            stream.Position = 0;
            var count = 0;
            while (count < limit)
            {
                if (count == bytes.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(limit, bytes.Length * 2));
                    bytes.AsSpan(0, count).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(bytes);
                    bytes = larger;
                }

                var size = stream.Read(bytes, count, Math.Min(4096, Math.Min(bytes.Length, limit) - count));
                if (size == 0) break;
                var newline = bytes.AsSpan(count, size).IndexOf((byte)'\n');
                count += newline < 0 ? size : newline;
                if (newline >= 0) break;
            }

            if (count == 0) return default;
            var first = bytes.AsMemory(0, count);
            if (first.Span.StartsWith("\uFEFF"u8)) first = first[3..];
            using var document = JsonDocument.Parse(first);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.ValueEquals("session_meta"u8)
                && root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                ? select(payload)
                : default;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }
}

/// <summary>The identity and write time of the file actually opened, not a second lookup by path.</summary>
internal readonly record struct RolloutFileStamp(uint Volume, ulong FileId, ulong LastWrite)
{
    public bool SameFile(RolloutFileStamp other) => Volume == other.Volume && FileId == other.FileId;

    public static RolloutFileStamp? Read(SafeFileHandle handle) =>
        OperatingSystem.IsWindows() && GetFileInformationByHandle(handle, out var info)
            ? new(info.Volume, Join(info.IndexHigh, info.IndexLow), Join(info.WriteHigh, info.WriteLow))
            : null;

    private static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
}