using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;

namespace CodexStatusbar;

internal readonly record struct SidebarSelection(string? ThreadId, bool IsNewChat = false)
{
    public static SidebarSelection NewChat => new(null, true);
}

/// <summary>Fallback for desktop builds that do not broadcast the open thread over codex-ipc.
/// Called only from the background poll. Read the selected sidebar row, never message text.</summary>
internal sealed class SidebarThreadLocator
{
    private AutomationElement? _row;
    private AutomationElement? _titleButton;
    private IntPtr _window;
    private string? _lastTitle;
    private DateTime _indexWriteTime;
    private string? _id;

    public SidebarSelection Resolve(IntPtr window, string indexPath)
    {
        if (window != _window || window == IntPtr.Zero)
        {
            _row = null;
            _titleButton = null;
            _id = null;
        }
        _window = window;
        if (window == IntPtr.Zero) return default;
        try
        {
            // Never reuse an ID just because the last poll was recent. The same window also
            // hosts the new-chat page, which has no thread ID until the first submission.
            if (_row is null || !IsSelected(_row.Current.ClassName))
            {
                _id = null;
                _titleButton = null;
                _lastTitle = null;
                _row = FindSelectedRow(AutomationElement.FromHandle(window), out var blank);
                if (_row is null) return blank ? SidebarSelection.NewChat : default;
            }

            // Revalidate the selected row every time, but do not enumerate its
            // descendants just to read an unchanged title from the same control.
            _titleButton ??= FindTitleButton(_row);
            var title = _titleButton?.Current.Name.Trim();
            var modified = File.GetLastWriteTimeUtc(indexPath);
            if (string.IsNullOrWhiteSpace(title) || modified <= DateTime.FromFileTimeUtc(0))
            {
                _titleButton = null;
                _lastTitle = null;
                _id = null;
                return default;
            }
            if (title == _lastTitle && modified == _indexWriteTime) return new(_id);
            using var stream = File.Open(indexPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var input = new StreamReader(stream);
            _id = FindUniqueThread(input, title);
            _indexWriteTime = modified;
            _lastTitle = title;
            return new(_id);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException
            or ArgumentException or COMException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            _row = null;
            _titleButton = null;
            _id = null;
            return default;
        }
    }

    private static bool IsSelected(string classes) =>
        classes.Contains("sidebar-item", StringComparison.Ordinal) &&
        classes.Contains("[--color-text:var(--color-text-emphasis)]", StringComparison.Ordinal);

    internal static bool IsBlankComposer(bool composer, bool transcript, bool selected) =>
        composer && !transcript && !selected;

    private static AutomationElement? FindSelectedRow(AutomationElement root, out bool blank)
    {
        blank = false;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ClassNameProperty);
        using var active = cache.Activate();
        // Chromium can omit the composer's layout wrapper from ControlView. The edit
        // control itself is still exposed, including when focus adds a second CSS class.
        var elements = root.FindAll(TreeScope.Descendants, new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)));
        var composer = false;
        var transcript = false;
        AutomationElement? selected = null;
        foreach (AutomationElement group in elements)
        {
            var classes = group.Cached.ClassName;
            composer |= classes.Contains("ComposerLayoutBody-", StringComparison.Ordinal)
                || (classes.Contains("ProseMirror", StringComparison.Ordinal)
                    && ComposerDockTracker.IsComposerEditorClass(classes));
            transcript |= classes.Contains("thread-scroll-container", StringComparison.Ordinal)
                || classes.Contains("group/thread-scroll-layout", StringComparison.Ordinal);
            if (!IsSelected(classes) || FindTitleButton(group) is not { } button) continue;
            // A pinned row may also appear under its project. Only accept a unique title.
            if (selected is not null && FindTitleButton(selected)?.Current.Name != button.Current.Name) return null;
            selected = group;
        }
        blank = IsBlankComposer(composer, transcript, selected is not null);
        return selected;
    }

    private static AutomationElement? FindTitleButton(AutomationElement row)
    {
        var buttons = row.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        foreach (AutomationElement button in buttons)
        {
            if (button.Current.ClassName.Contains("before:sidebar-item", StringComparison.Ordinal))
                return button;
        }
        return null;
    }

    // The index is append-only. A renamed thread's latest title supersedes earlier rows.
    // A title shared by two different threads is not a usable identifier.
    internal static string? FindUniqueThread(TextReader input, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (input.ReadLine() is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var entry = doc.RootElement;
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !id.TryGetGuid(out var guid) ||
                    !entry.TryGetProperty("thread_name", out var name) || name.ValueKind != JsonValueKind.String)
                    continue;
                var key = guid.ToString();
                if (name.GetString()?.Trim() == title) matches.Add(key);
                else matches.Remove(key);
            }
            catch (JsonException) { /* A concurrently appended record may still be incomplete. */ }
        }
        return matches.Count == 1 ? matches.Single() : null;
    }
}
