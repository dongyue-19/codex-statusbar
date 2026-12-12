using System.Security.Cryptography;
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
/// Incremental JSONL reader. Offset is the last parsed record boundary. _observedLength
/// additionally includes a pending fragment, so a split UTF-8 character is read just once.
/// </summary>
internal sealed class RolloutReader
{
    private const int HeadProbeBytes = 64 * 1024;
    private const int BoundaryBytes = 256;
    private readonly FileInfo _file;
    private readonly byte[] _headProbe = new byte[HeadProbeBytes];
    private readonly byte[] _headHash = new byte[SHA256.HashSizeInBytes];
    private readonly byte[] _boundary = new byte[BoundaryBytes];
    private byte[] _appendBuffer = [];
    private int _pendingLength;
    private int _headLength;
    private long _observedLength;
    private DateTime _created, _modified;
    private bool _hasStamp;

    public RolloutReader(string path)
    {
        Path = path;
        _file = new FileInfo(path);
    }

    public string Path { get; }
    public RolloutStreamState State { get; private set; } = new();
    public long Offset { get; private set; }
    public long ParsedBytes { get; private set; }
    public bool RecoveredFromRollout => State.HasRolloutUsage;
    public bool IsInitialized { get; private set; }
    public string? HeadIdentity { get; private set; }
    public long TailWindowBytes { get; private set; } = TpsRules.TailReadBytes;
    public bool TailWasExtended { get; private set; }

    /// <summary>Recover a bounded tail, widening only when it contains no usage.</summary>
    public void Initialize()
    {
        if (IsInitialized || ParsedBytes != 0) State = new RolloutStreamState();
        IsInitialized = false;
        _hasStamp = false;
        _pendingLength = _headLength = 0;
        _observedLength = Offset = ParsedBytes = 0;
        HeadIdentity = null;
        TailWasExtended = false;
        TailWindowBytes = TpsRules.TailReadBytes;

        using var file = OpenRead();
        if (file is null)
        {
            IsInitialized = true;
            return;
        }
        _created = File.GetCreationTimeUtc(file);
        _modified = File.GetLastWriteTimeUtc(file);
        var length = RandomAccess.GetLength(file);
        if (length != 0)
        {
            ReadHead(file, length);
            var window = (long)TpsRules.TailReadBytes;
            while (true)
            {
                var position = Math.Max(0, length - window);
                var buffer = new byte[checked((int)(length - position))];
                ReadExactly(file, buffer, position);
                ParsedBytes += buffer.Length;
                var first = position == 0 ? 0 : buffer.AsSpan().IndexOf((byte)'\n') + 1;
                if (position == 0 || first > 0)
                {
                    ConsumeCompleteLines(buffer.AsMemory(first));
                    if (State.HasCumulativeUsage || position == 0)
                    {
                        SaveBoundary(buffer);
                        break;
                    }
                    State = new RolloutStreamState();
                    _pendingLength = 0;
                }
                window = Math.Min(window * 2, length);
                TailWindowBytes = window;
                TailWasExtended = true;
            }
        }
        _observedLength = length;
        Offset = length - _pendingLength;
        _hasStamp = true;
        IsInitialized = true;
    }

    public RolloutUpdateResult TryUpdate() => TryUpdate(fileChanged: false);

    /// <summary>
    /// An idle safety poll needs one metadata query and no file contents. A watcher
    /// notification bypasses this shortcut even if the writer has not flushed its timestamp.
    /// </summary>
    public RolloutUpdateResult TryUpdate(bool fileChanged)
    {
        if (!IsInitialized) return RolloutUpdateResult.NeedsReinitialize;
        if (!fileChanged && _hasStamp)
        {
            _file.Refresh();
            if (_file.Exists && _file.Length == _observedLength &&
                _file.LastWriteTimeUtc == _modified && _file.CreationTimeUtc == _created)
                return RolloutUpdateResult.Unchanged;
        }

        using var file = OpenRead();
        if (file is null)
        {
            _hasStamp = false;
            return RolloutUpdateResult.Unchanged;
        }

        var modified = File.GetLastWriteTimeUtc(file);
        var length = RandomAccess.GetLength(file);
        var added = length - _observedLength;
        if (!_hasStamp || File.GetCreationTimeUtc(file) != _created ||
            added < 0 || added > TpsRules.TailReadBytes ||
            (added == 0 && modified != _modified))
            return RolloutUpdateResult.NeedsReinitialize;

        // Check that the previous prefix and append boundary survived a replacement or
        // truncate-and-regrow. No UTF-16 conversion or JSON parse on the append path.
        if (!MatchesPreviousFile(file)) return RolloutUpdateResult.NeedsReinitialize;
        if (added == 0) return RolloutUpdateResult.Unchanged;
        if (_headLength == 0) return RolloutUpdateResult.NeedsReinitialize;

        var count = (int)added;
        EnsureCapacity(_pendingLength + count);
        var append = _appendBuffer.AsSpan(_pendingLength, count);
        ReadExactly(file, append, _observedLength);
        SaveBoundary(append);
        ParsedBytes += count;
        ConsumeCompleteLines(_appendBuffer.AsMemory(0, _pendingLength + count));
        _observedLength = length;
        _modified = modified;
        Offset = length - _pendingLength;
        return RolloutUpdateResult.Updated;
    }

    private void EnsureCapacity(int size)
    {
        if (size > _appendBuffer.Length)
            Array.Resize(ref _appendBuffer, Math.Max(size, Math.Max(4096, _appendBuffer.Length * 2)));
    }

    private void ConsumeCompleteLines(ReadOnlyMemory<byte> bytes)
    {
        _pendingLength = 0;
        int end;
        while ((end = bytes.Span.IndexOf((byte)'\n')) >= 0)
        {
            var line = bytes[..end];
            if (!line.IsEmpty && line.Span[^1] == (byte)'\r') line = line[..^1];
            if (!line.IsEmpty) State.ObserveUtf8(line);
            bytes = bytes[(end + 1)..];
        }
        if (bytes.IsEmpty) return;

        // A partial object can end in '}' when only its innermost field is complete.
        // Never consume it until the whole JSON value is present, even across UTF-8 splits.
        if (IsCompleteObject(bytes.Span))
        {
            State.ObserveUtf8(bytes);
            return;
        }
        if (bytes.Length > TpsRules.TailReadBytes)
        {
            State.Warnings.Add("oversized-unterminated-line");
            return;
        }
        EnsureCapacity(bytes.Length);
        bytes.Span.CopyTo(_appendBuffer);
        _pendingLength = bytes.Length;
    }

    private static bool IsCompleteObject(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty && bytes[^1] is (byte)'\r' or (byte)' ' or (byte)'\t')
            bytes = bytes[..^1];
        if (bytes.IsEmpty || bytes[^1] != (byte)'}') return false;
        try
        {
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            return reader.Read() && reader.TokenType == JsonTokenType.StartObject &&
                reader.TrySkip() && reader.BytesConsumed == bytes.Length;
        }
        catch (JsonException) { return false; }
    }

    private SafeFileHandle? OpenRead()
    {
        try
        {
            return File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void ReadHead(SafeFileHandle file, long length)
    {
        var probe = _headProbe.AsSpan(0, (int)Math.Min(length, HeadProbeBytes));
        ReadExactly(file, probe, 0);
        var newline = probe.IndexOf((byte)'\n');
        // A short unfinished header must be re-examined after the next append.
        if (newline < 0 && probe.Length < HeadProbeBytes && !IsCompleteObject(probe)) return;
        _headLength = newline < 0 ? probe.Length : newline + 1;
        SHA256.HashData(probe[.._headLength], _headHash);
        try
        {
            using var doc = JsonDocument.Parse(_headProbe.AsMemory(0, _headLength));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String || !type.ValueEquals("session_meta")) return;
            HeadIdentity = root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString() : "session_meta";
        }
        catch (JsonException) { /* Long metadata may exceed the bounded head probe. */ }
    }

    private bool MatchesPreviousFile(SafeFileHandle file)
    {
        if (_headLength > 0)
        {
            var head = _headProbe.AsSpan(0, _headLength);
            ReadExactly(file, head, 0);
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(head, hash);
            if (!hash.SequenceEqual(_headHash)) return false;
        }
        var count = (int)Math.Min(BoundaryBytes, _observedLength);
        Span<byte> last = stackalloc byte[count];
        ReadExactly(file, last, _observedLength - count);
        return last.SequenceEqual(_boundary.AsSpan(0, count));
    }

    private void SaveBoundary(ReadOnlySpan<byte> added)
    {
        var keep = (int)Math.Min(_observedLength, Math.Max(0, BoundaryBytes - added.Length));
        if (keep > 0)
        {
            var end = (int)Math.Min(_observedLength, BoundaryBytes);
            _boundary.AsSpan(end - keep, keep).CopyTo(_boundary);
        }
        added[^Math.Min(added.Length, BoundaryBytes)..].CopyTo(_boundary.AsSpan(keep));
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> bytes, long position)
    {
        while (!bytes.IsEmpty)
        {
            var n = RandomAccess.Read(file, bytes, position);
            if (n == 0) throw new EndOfStreamException("Rollout was truncated during an incremental read.");
            position += n;
            bytes = bytes[n..];
        }
    }
}
