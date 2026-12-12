using System.Windows.Automation;

namespace CodexStatusbar;

/// <summary>Which element the strip is currently docked against.</summary>
internal enum ComposerReferenceSource
{
    /// <summary>No usable reference; the strip cannot be docked.</summary>
    None = 0,

    /// <summary>The official Context-usage indicator itself. The preferred source.</summary>
    UiaContext = 1,

    /// <summary>The model selector: its left edge stands in for the Context indicator's.</summary>
    UiaModel = 2,

    /// <summary>The composer card: the toolbar row is derived from its bottom-right corner.</summary>
    UiaComposer = 3,

    /// <summary>Nothing but the Codex window rectangle: fixed DIP offsets from its bottom-right.</summary>
    Window = 4
}

/// <summary>
/// One measurement of the Codex composer toolbar, in physical screen pixels.
///
/// <para>Every rectangle here was read from the real UI Automation tree of the running Codex
/// Desktop window, not inferred from a window-size percentage. <see cref="ReferenceRect"/> is the
/// element the strip's right edge is placed against; <see cref="RowRect"/> is the toolbar row's own
/// box, used for vertical alignment, because the Context icon is not centred in its row (its CSS
/// <c>vertical-align: middle</c> sits it ~2.5 px low at 150%) and aligning to it would put the text
/// baseline below the model selector's.</para>
/// </summary>
internal sealed record ComposerDockSnapshot(
    ComposerReferenceSource Source,
    IntRect ReferenceRect,
    IntRect RowRect,
    IntRect ComposerRect,
    IntRect LeftClusterRect,
    string ElementName,
    string AutomationId,
    string ControlType,
    string ClassName,
    long WindowHandle,
    int ElementIndex,
    string? Failure)
{
    public static readonly ComposerDockSnapshot Empty = new(
        ComposerReferenceSource.None,
        default,
        default,
        default,
        default,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        0,
        -1,
        null);

    /// <summary>True when there is a real element rectangle to dock against.</summary>
    public bool HasReference =>
        Source is ComposerReferenceSource.UiaContext or ComposerReferenceSource.UiaModel
        && !ReferenceRect.IsEmpty;

    /// <summary>True when the toolbar row's own box is known, which is what vertical alignment uses.</summary>
    public bool HasRow => !RowRect.IsEmpty;

    /// <summary>The row's vertical centre: the row box when known, otherwise the reference box.</summary>
    public int RowCenterY => HasRow ? RowRect.Y + (RowRect.Height / 2) : ReferenceRect.Y + (ReferenceRect.Height / 2);

    public string DescribeSource() => Source switch
    {
        ComposerReferenceSource.UiaContext => "uia-context",
        ComposerReferenceSource.UiaModel => "uia-model",
        ComposerReferenceSource.UiaComposer => "uia-composer",
        ComposerReferenceSource.Window => "window-fallback",
        _ => "none"
    };
}

/// <summary>
/// Finds and tracks the official Codex composer toolbar through UI Automation.
///
/// <para><b>The ladder.</b> The Context-usage indicator is the primary reference because it is a
/// direct child of the composer card and survived every geometry change tested (resize, maximise,
/// restore, move). The model selector is the fallback: it is found the same way but React replaces
/// its DOM node on relayout, so a held reference to it goes stale and it must be re-discovered.</para>
///
/// <para><b>Why a thread.</b> UI Automation reads cross the process boundary and can block for as
/// long as the target application takes to answer. All UIA work therefore happens on one dedicated
/// background thread which publishes an immutable snapshot; the overlay's UI thread only ever reads
/// that snapshot, so a slow or wedged Codex cannot stall the strip.</para>
///
/// <para><b>Read-only.</b> Nothing here invokes a pattern, sets a value, or sends input. The only
/// operations are tree walks and property reads.</para>
/// </summary>
internal sealed class ComposerDockTracker : IDisposable
{
    /// <summary>ClassName Chromium gives the composer's contenteditable host.</summary>
    private const string ComposerEditorClass = "ProseMirror";

    /// <summary>English and Chinese labels of the Context-usage indicator, used only as a hint.</summary>
    private static readonly string[] ContextNameHints =
    {
        "上下文用量", "Context usage", "Context window", "context window"
    };

    /// <summary>Design-system class fragment on the Context indicator, a text-independent signal.</summary>
    private const string ContextClassHint = "codex-description";

    internal const int ForegroundIntervalMs = 56;
    internal const int MotionIntervalMs = 16;
    internal const int ConfirmAfterMs = 64;
    private const int MotionTailMs = 190;
    private const int MissingRetryMs = 240;
    private const int SafetyWalkMs = 20_000;
    private const int FallbackWalkMs = 1_500;
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>Raised on the tracker thread. The UI consumes only the latest geometry.</summary>
    internal event Action? GeometryChanged;

    private readonly object _gate = new();
    private readonly Func<IntPtr> _windowProvider;
    private Thread? _thread;
    private CancellationTokenSource? _cancellation;
    private volatile ComposerDockSnapshot _latest = ComposerDockSnapshot.Empty;
    private volatile bool _enabled = true;
    private long _walkCount;
    private long _fastReadCount;
    private long _lastWalkMilliseconds;
    private long _revision;
    private long _resyncRequestCount;
    private long _lastReadTicks;

    // The host-window scheduler can request a shorter interval on a real resize.
    // Internal Electron layouts have their own cadence even with a stationary HWND.
    private volatile int _pollIntervalMs = PositionFastPathRules.IdleAccurateIntervalMs;
    private volatile int _effectiveIntervalMs = MissingRetryMs;
    public int EffectiveIntervalMs => _effectiveIntervalMs;

    /// <summary>
    /// Whether the loop holds a live context icon, model selector or composer.
    ///
    /// <para>This is deliberately a <b>live</b> flag rather than a reading of the last published snapshot:
    /// the snapshot can still say <c>uia-context</c> for a frame or two after the element has gone, and a
    /// caller that used it to decide "the accurate path is cheap right now" would speed up a loop that is
    /// about to fall back to walking the whole tree on every poll. That is not hypothetical — it turned
    /// one drag into 8 traversals per burst before this flag existed.</para>
    /// </summary>
    private volatile bool _hasCheapPath;

    /// <summary>
    /// Set by <see cref="RequestResync"/>, consumed by the loop. A plain int driven through
    /// <c>Interlocked</c>: the interlocked exchange is the barrier, so marking it volatile as well would
    /// only make the <c>ref</c> argument stop being volatile (and warn about it).
    /// </summary>
    private int _resyncRequested;

    /// <summary>After internal motion settles, validate the toolbar once. A host drag has its own resync.</summary>
    public volatile bool WalkOnReferenceMove = true;

    public ComposerDockTracker(Func<IntPtr> windowProvider)
    {
        _windowProvider = windowProvider ?? throw new ArgumentNullException(nameof(windowProvider));
    }

    public ComposerDockSnapshot Latest => _latest;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            Wake();
        }
    }

    public long WalkCount => Interlocked.Read(ref _walkCount);

    public long FastReadCount => Interlocked.Read(ref _fastReadCount);

    public long LastWalkMilliseconds => Interlocked.Read(ref _lastWalkMilliseconds);

    /// <summary>Increments on every published snapshot change, so the owner can tell stale from fresh.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public long ResyncRequestCount => Interlocked.Read(ref _resyncRequestCount);

    /// <summary>True while the accurate path can re-read its held element instead of walking the tree.</summary>
    public bool HasCheapPath => _hasCheapPath;

    /// <summary>
    /// Milliseconds since the accurate path last took a measurement — a cheap rectangle re-read or a
    /// full walk. This is the age of the numbers the placement is using, which is what the position
    /// diagnostics need; the age of the last *change* would be misleading, because a stable window
    /// stops changing while it is still being measured.
    /// </summary>
    public double MillisecondsSinceLastRead
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastReadTicks);
            return ticks == 0 ? -1 : Environment.TickCount64 - ticks;
        }
    }

    /// <summary>
    /// Accurate-path cadence, in milliseconds. Clamped: a caller may ask for a faster re-read, never
    /// for a slower one than the idle default, and never for a busy loop.
    /// </summary>
    public int AccurateRefreshIntervalMs
    {
        get => _pollIntervalMs;
        set
        {
            var old = _pollIntervalMs;
            _pollIntervalMs = Math.Clamp(value, MotionIntervalMs, PositionFastPathRules.IdleAccurateIntervalMs);
            if (_pollIntervalMs < old) Wake();
        }
    }

    /// <summary>
    /// Asks for one full discovery pass on the next iteration. Used at the end of a move/resize burst:
    /// the cheap re-read keeps the reference rectangle honest during the motion, but only a traversal
    /// can confirm that the composer's *siblings* (the left cluster, the row) settled back where the
    /// layout thinks they are.
    /// </summary>
    public void RequestResync()
    {
        Interlocked.Increment(ref _resyncRequestCount);
        Interlocked.Exchange(ref _resyncRequested, 1);
        Wake();
    }

    private void Wake()
    {
        try { _wake.Set(); }
        catch (ObjectDisposedException) { } // concurrent shutdown
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;
            _thread = new Thread(() =>
            {
                try { Run(token); }
                finally { _wake.Dispose(); }
            })
            {
                IsBackground = true,
                Name = "CodexStatusbar.ComposerDock"
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    public void Dispose()
    {
        Thread? thread;
        CancellationTokenSource? cancellation;
        lock (_gate)
        {
            thread = _thread;
            cancellation = _cancellation;
            _thread = null;
            _cancellation = null;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down.
        }

        // Do not join: a UIA call inside the target process can outlive the cancel request, and the
        // thread is a background thread so it cannot keep the process alive.
        if (thread is null) _wake.Dispose();
        else Wake();
        cancellation?.Dispose();
    }

    internal static int SampleInterval(int requestedMs, bool moving, bool hasAnchor) =>
        !hasAnchor ? MissingRetryMs :
        moving ? MotionIntervalMs : Math.Min(ForegroundIntervalMs, requestedMs);

    private void Run(CancellationToken token)
    {
        AutomationElement? composer = null, context = null, model = null, left = null;
        long lastWalk = 0, confirmAt = 0, motionUntil = 0, nextCardCheck = 0;
        var window = IntPtr.Zero;
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var started = Environment.TickCount64;
            var delay = MissingRetryMs;
            try
            {
                var hwnd = _enabled ? _windowProvider() : IntPtr.Zero;
                if (hwnd != window || hwnd == IntPtr.Zero)
                {
                    window = hwnd;
                    composer = context = model = left = null;
                    lastWalk = confirmAt = motionUntil = nextCardCheck = 0;
                    failures = 0;
                    _hasCheapPath = false;
                }

                if (hwnd == IntPtr.Zero)
                {
                    Publish(ComposerDockSnapshot.Empty);
                    _wake.WaitOne(MissingRetryMs);
                    continue;
                }

                var resync = Interlocked.Exchange(ref _resyncRequested, 0) != 0;
                var prev = _latest;
                var anchor = prev.Source switch
                {
                    ComposerReferenceSource.UiaContext => context,
                    ComposerReferenceSource.UiaModel => model,
                    ComposerReferenceSource.UiaComposer => composer,
                    _ => null
                };
                var fallback = prev.Source != ComposerReferenceSource.UiaContext;
                var confirm = confirmAt > 0 && started >= confirmAt;
                var discover = resync || anchor is null || composer is null || confirm ||
                    started - lastWalk >= (fallback ? FallbackWalkMs : SafetyWalkMs);

                if (!discover)
                {
                    // Normally only one remote rectangle read. Sample the card as well when
                    // its left edge could change independently of a stationary right anchor.
                    var checkCard = started < motionUntil || started >= nextCardCheck;
                    if (checkCard) nextCardCheck = started + 105;
                    if (TryRefresh(prev, anchor!, composer!, model, left, checkCard, out var sample))
                    {
                        Interlocked.Increment(ref _fastReadCount);
                        Interlocked.Exchange(ref _lastReadTicks, Environment.TickCount64);
                        if (sample != prev)
                        {
                            // A compact selector can regain its context icon as it widens.
                            // Rediscover once at that breakpoint, not once per animation frame.
                            discover = fallback && WalkOnReferenceMove &&
                                (sample.ReferenceRect.Width != prev.ReferenceRect.Width || started >= motionUntil);
                            if (!discover)
                            {
                                Publish(sample);
                                if (WalkOnReferenceMove)
                                {
                                    motionUntil = started + MotionTailMs;
                                    confirmAt = started + ConfirmAfterMs;
                                }
                            }
                        }
                    }
                    else
                    {
                        // React may replace just the anchor or the entire editor on a chat switch.
                        discover = true;
                    }
                }

                if (discover)
                {
                    var walkStart = Environment.TickCount64;
                    var snapshot = Walk(hwnd, ref composer, ref context, ref model, out left);
                    lastWalk = Environment.TickCount64;
                    Interlocked.Increment(ref _walkCount);
                    Interlocked.Exchange(ref _lastWalkMilliseconds, lastWalk - walkStart);
                    Interlocked.Exchange(ref _lastReadTicks, lastWalk);
                    if (token.IsCancellationRequested) break;
                    if (!_enabled || _windowProvider() != hwnd) continue;
                    if (composer is null || snapshot.Source is ComposerReferenceSource.None or ComposerReferenceSource.Window)
                    {
                        // Do not jump to guessed window coordinates between two React trees.
                        // Retry briefly, then fall back at the original low discovery rate.
                        _hasCheapPath = false;
                        if (++failures < 3)
                        {
                            _wake.WaitOne(32);
                            continue;
                        }
                        confirmAt = 0;
                    }
                    else
                    {
                        failures = 0;
                        _hasCheapPath = true;
                        var changed = !SameGeometry(prev, snapshot);
                        if (changed && WalkOnReferenceMove) motionUntil = lastWalk + MotionTailMs;
                        confirmAt = changed && WalkOnReferenceMove ? lastWalk + ConfirmAfterMs : 0;
                    }
                    Publish(snapshot);
                }
                delay = SampleInterval(_pollIntervalMs, Environment.TickCount64 < motionUntil, _hasCheapPath);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _hasCheapPath = false;
                composer = context = model = left = null;
                if (++failures < 3) delay = 32;
                else Publish(ComposerDockSnapshot.Empty with { Failure = exception.GetType().Name });
            }

            // Include UIA time in the target interval. Leave a real pause after slow calls.
            _effectiveIntervalMs = delay;
            var elapsed = Environment.TickCount64 - started;
            _wake.WaitOne(_hasCheapPath ? (int)Math.Max(4, delay - elapsed) : delay);
        }
    }

    private static bool TryRefresh(ComposerDockSnapshot previous, AutomationElement anchor,
        AutomationElement composer, AutomationElement? model, AutomationElement? left,
        bool checkCard, out ComposerDockSnapshot snapshot)
    {
        snapshot = previous;
        if (!TryReadRect(anchor, out var reference)) return false;
        if (!checkCard && reference == previous.ReferenceRect) return true;
        var card = reference;
        if (!ReferenceEquals(anchor, composer) && !TryReadRect(composer, out card)) return false;
        var stationary = card == previous.ComposerRect && reference == previous.ReferenceRect;
        // Restoring a context icon can leave the model button at exactly the same X/Y.
        // Look only at the card's image children, without walking the rest of the window.
        if (stationary && previous.Source == ComposerReferenceSource.UiaModel && HasContextIcon(composer))
            return false;
        if (previous.Source == ComposerReferenceSource.UiaComposer)
        {
            if (stationary) return true;
            snapshot = previous with { ReferenceRect = card, ComposerRect = card };
            return true;
        }

        var row = reference;
        if (model is not null && !ReferenceEquals(anchor, model) && !TryReadRect(model, out row)) return false;
        var cluster = default(IntRect);
        if (left is not null)
        {
            if (!TryReadRect(left, out var control) || control.Right > reference.Left ||
                control.Right <= card.Left || control.Bottom <= row.Top || control.Top >= row.Bottom)
                return false;
            var top = Math.Min(row.Top, reference.Top);
            cluster = new IntRect(card.Left, top, control.Right - card.Left, Math.Max(row.Bottom, reference.Bottom) - top);
        }
        if (reference.Left < card.Left || reference.Right > card.Right || row.Bottom <= reference.Top ||
            row.Top >= reference.Bottom) return false;
        if (stationary && row == previous.RowRect && cluster == previous.LeftClusterRect) return true;
        snapshot = previous with
        {
            ReferenceRect = reference, RowRect = row, ComposerRect = card, LeftClusterRect = cluster
        };
        return true;
    }

    private static bool HasContextIcon(AutomationElement composer)
    {
        var images = composer.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image));
        foreach (AutomationElement image in images)
        {
            if (LooksLikeContextUsage(image.Current.Name, image.Current.ClassName) && TryReadRect(image, out _))
                return true;
        }
        return false;
    }

    internal static bool SameGeometry(ComposerDockSnapshot a, ComposerDockSnapshot b) =>
        a.Source == b.Source && a.WindowHandle == b.WindowHandle &&
        a.ReferenceRect == b.ReferenceRect && a.RowRect == b.RowRect &&
        a.ComposerRect == b.ComposerRect && a.LeftClusterRect == b.LeftClusterRect;

    private void Publish(ComposerDockSnapshot snapshot)
    {
        var previous = _latest;
        _latest = snapshot;
        if (SameGeometry(previous, snapshot)) return;
        Interlocked.Increment(ref _revision);
        GeometryChanged?.Invoke();
    }
    // ------------------------------------------------------------------ the walk

    /// <summary>
    /// One full discovery pass. Returns the best snapshot the ladder can produce, holding on to the
    /// AutomationElements so the next iterations can use the cheap fast path.
    /// </summary>
    private static ComposerDockSnapshot Walk(
        IntPtr hwnd,
        ref AutomationElement? composer,
        ref AutomationElement? reference,
        ref AutomationElement? model,
        out AutomationElement? left)
    {
        left = null;
        var walker = TreeWalker.ControlViewWalker;

        // Re-acquire the composer when the held node died.
        if (composer is not null && !TryReadRect(composer, out _))
        {
            composer = null;
        }

        if (composer is null && AutomationElement.FromHandle(hwnd) is { } root)
            composer = FindComposer(root, walker);
        if (composer is null)
        {
            reference = null;
            model = null;
            return ComposerDockSnapshot.Empty with
            {
                Source = ComposerReferenceSource.Window,
                WindowHandle = hwnd.ToInt64(),
                Failure = "no-composer"
            };
        }

        if (!TryReadRect(composer, out var composerRect))
        {
            composer = null;
            reference = null;
            model = null;
            return ComposerDockSnapshot.Empty with { WindowHandle = hwnd.ToInt64(), Failure = "composer-stale" };
        }

        // Enumerate the composer's direct children once: the Context indicator, the model selector
        // and the left control cluster are all read out of this single list.
        var children = new List<ChildInfo>(16);
        var childElement = TryFirstChild(walker, composer);
        var index = 0;
        while (childElement is not null && index < 64)
        {
            if (TryReadRect(childElement, out var rect)
                && TryReadProperties(
                    childElement,
                    out var childControlType,
                    out var childName,
                    out var childAutomationId,
                    out var childClassName))
            {
                children.Add(new ChildInfo(
                    childElement,
                    index,
                    rect,
                    childControlType,
                    childName,
                    childAutomationId,
                    childClassName));
            }

            childElement = TryNextSibling(walker, childElement);
            index++;
        }

        var contextIndex = -1;
        AutomationElement? contextElement = null;
        // Attachments can also expose images, even when there is no context indicator.
        for (var i = 0; i < children.Count; i++)
        {
            var candidate = children[i];
            if (candidate.ControlType != "Image")
            {
                continue;
            }

            if (LooksLikeContextUsage(candidate.Name, candidate.ClassName))
            {
                contextIndex = i;
                contextElement = candidate.Element;
                break;
            }
        }

        if (contextElement is not null && !TryReadRect(contextElement, out _))
        {
            contextElement = null;
            contextIndex = -1;
        }

        reference = contextElement;

        var contextRect = contextIndex >= 0 ? children[contextIndex].Rect : default;

        // Model selector: a Button (possibly one level down inside a display:contents group) that
        // exposes ExpandCollapse — i.e. it opens a menu — lying to the right of the Context icon.
        model = null;
        var modelRect = default(IntRect);
        var modelFound = false;
        foreach (var candidate in children)
        {
            if (!TryExpandableButton(candidate.Element, walker, out var button, out var buttonRect))
            {
                continue;
            }

            if (contextRect.IsEmpty
                ? buttonRect.Left + buttonRect.Width / 2 < composerRect.Left + composerRect.Width / 2
                : buttonRect.Left < contextRect.Right || buttonRect.Bottom <= contextRect.Y || buttonRect.Y >= contextRect.Bottom)
            {
                continue;   // the permission button, which also expands
            }

            if (!modelFound || buttonRect.Left < modelRect.Left)
            {
                model = button;
                modelRect = buttonRect;
                modelFound = true;
            }
        }

        if (model is not null && !TryReadRect(model, out modelRect))
        {
            model = null;
            modelFound = false;
        }

        // Left cluster: the rightmost toolbar-row control that sits left of the Context indicator.
        // Virtual desktop coordinates can be negative. Starting at zero would make a
        // toolbar on a left-hand monitor appear to extend all the way to the main screen.
        var leftClusterRight = composerRect.Left;
        var rowTop = contextRect.IsEmpty ? modelRect.Y : contextRect.Y;
        var rowBottom = contextRect.IsEmpty ? modelRect.Bottom : contextRect.Bottom;
        if (!modelRect.IsEmpty)
        {
            rowTop = Math.Min(rowTop, modelRect.Y);
            rowBottom = Math.Max(rowBottom, modelRect.Bottom);
        }

        foreach (var candidate in children)
        {
            if (candidate.Rect.Right > (contextRect.IsEmpty ? modelRect.Left : contextRect.Left))
            {
                continue;
            }

            if (candidate.Rect.IsEmpty || candidate.Rect.Height <= 1)
            {
                continue;   // the editor itself spans the whole card
            }

            // Only real controls count as the barrier. The composer's `display: contents` wrappers have
            // no layout box, so Chromium synthesises a rectangle for them that is wider than any of
            // their children — counting one would shrink the width budget by a hundred pixels or more
            // and hide a strip that had room all along.
            if (candidate.ControlType is not ("Button" or "Image"))
            {
                continue;
            }

            var overlapsRow = candidate.Rect.Bottom > rowTop && candidate.Rect.Y < rowBottom;
            if (!overlapsRow)
            {
                continue;
            }

            if (candidate.Rect.Right > leftClusterRight)
            {
                leftClusterRight = candidate.Rect.Right;
                left = candidate.Element;
            }
        }

        var source = ComposerReferenceSource.None;
        var referenceRect = default(IntRect);
        var elementName = string.Empty;
        var elementAutomationId = string.Empty;
        var elementControlType = string.Empty;
        var elementClassName = string.Empty;

        if (!contextRect.IsEmpty)
        {
            source = ComposerReferenceSource.UiaContext;
            referenceRect = contextRect;
            if (contextIndex >= 0)
            {
                elementName = children[contextIndex].Name;
                elementAutomationId = children[contextIndex].AutomationId;
                elementControlType = children[contextIndex].ControlType;
                elementClassName = children[contextIndex].ClassName;
            }
        }
        else if (!modelRect.IsEmpty)
        {
            // Level 2: the model selector's left edge, minus the measured distance from the Context
            // indicator's left edge to it. The layout adds that reservation back.
            source = ComposerReferenceSource.UiaModel;
            referenceRect = modelRect;
        }
        else
        {
            // Level 3: the composer card itself; the toolbar row is derived from its bottom edge.
            source = ComposerReferenceSource.UiaComposer;
            referenceRect = composerRect;
        }

        return new ComposerDockSnapshot(
            source,
            referenceRect,
            modelRect.IsEmpty ? contextRect : modelRect,
            composerRect,
            // The left cluster is recorded as a rectangle spanning from the card's left edge to the
            // right edge of its last toolbar-row control. Its `.Right` is what the responsive policy
            // treats as the barrier the strip must not cross.
            leftClusterRight > composerRect.Left
                ? new IntRect(
                    composerRect.Left,
                    rowTop,
                    leftClusterRight - composerRect.Left,
                    Math.Max(1, rowBottom - rowTop))
                : default,
            elementName,
            elementAutomationId,
            elementControlType,
            elementClassName,
            hwnd.ToInt64(),
            contextIndex,
            null);
    }

    private readonly record struct ChildInfo(
        AutomationElement Element,
        int Index,
        IntRect Rect,
        string ControlType,
        string Name,
        string AutomationId,
        string ClassName);

    private static bool LooksLikeContextUsage(string name, string className)
    {
        foreach (var hint in ContextNameHints)
        {
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return className.Contains(ContextClassHint, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsComposerEditorClass(string className) =>
        className.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Contains(ComposerEditorClass, StringComparer.Ordinal);

    /// <summary>
    /// The composer card: the ControlView parent of the ProseMirror contenteditable. The card has no
    /// AutomationId and no stable class of its own, but its editor does, and the relationship is
    /// structural rather than textual.
    /// </summary>
    private static AutomationElement? FindComposer(AutomationElement root, TreeWalker walker)
    {
        // Let UIA filter the conversation tree in one request. Chromium appends a
        // ProseMirror-focused class when the editor has focus.
        var edits = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
        foreach (AutomationElement edit in edits)
        {
            if (IsComposerEditorClass(edit.Current.ClassName) && TryReadRect(edit, out _)
                && TryParent(walker, edit) is { } parent)
            {
                return parent;
            }
        }

        // A chat switch can temporarily remove every editor. Batch the fallback into
        // one class-only request rather than issuing thousands of remote property reads.
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ClassNameProperty);
        using var active = cache.Activate();
        var candidates = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        foreach (AutomationElement candidate in candidates)
        {
            var name = candidate.Cached.ClassName;
            if (name.Contains(ComposerEditorClass, StringComparison.Ordinal) &&
                IsComposerEditorClass(name) && TryReadRect(candidate, out _))
                return TryParent(walker, candidate);
        }

        return null;
    }

    /// <summary>
    /// A menu-opening button inside a composer child. The model selector's AutomationId is a
    /// Radix-generated <c>radix-_r_NN_</c> that changes between renders, and its Name contains the
    /// model name, which changes when the user switches models — so neither is used. The
    /// ExpandCollapse pattern plus the geometry is the stable signal.
    /// </summary>
    private static bool TryExpandableButton(
        AutomationElement element,
        TreeWalker walker,
        out AutomationElement button,
        out IntRect rect)
    {
        button = element;
        rect = default;
        var type = TryControlType(element);
        if (type == "Button" && IsExpandable(element) && TryReadRect(element, out rect))
        {
            return true;
        }

        // One level down: the selector lives inside a `display: contents` group.
        var child = TryFirstChild(walker, element);
        var guard = 0;
        while (child is not null && guard < 8)
        {
            if (string.Equals(TryControlType(child), "Button", StringComparison.Ordinal)
                && IsExpandable(child)
                && TryReadRect(child, out rect))
            {
                button = child;
                return true;
            }

            child = TryNextSibling(walker, child);
            guard++;
        }

        return false;
    }

    private static bool IsExpandable(AutomationElement element)
    {
        try
        {
            return element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ small UIA helpers
    //
    // Every property read crosses into the target process, so each one is individually guarded: a
    // node that disappears between two calls must degrade the snapshot, not abort the walk.

    private static AutomationElement? TryFirstChild(TreeWalker walker, AutomationElement element)
    {
        try
        {
            return walker.GetFirstChild(element);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static AutomationElement? TryNextSibling(TreeWalker walker, AutomationElement element)
    {
        try
        {
            return walker.GetNextSibling(element);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static AutomationElement? TryParent(TreeWalker walker, AutomationElement element)
    {
        try
        {
            return walker.GetParent(element);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string TryControlType(AutomationElement element)
    {
        try
        {
            return element.Current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal);
        }
        catch (ElementNotAvailableException)
        {
            return string.Empty;
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static bool TryReadProperties(
        AutomationElement element,
        out string controlType,
        out string name,
        out string automationId,
        out string className)
    {
        controlType = string.Empty;
        name = string.Empty;
        automationId = string.Empty;
        className = string.Empty;
        try
        {
            var current = element.Current;
            controlType = current.ControlType.ProgrammaticName.Replace(
                "ControlType.",
                string.Empty,
                StringComparison.Ordinal);
            name = current.Name ?? string.Empty;
            automationId = current.AutomationId ?? string.Empty;
            className = current.ClassName ?? string.Empty;
            return true;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryReadRect(AutomationElement element, out IntRect rect)
    {
        rect = default;
        try
        {
            var bounds = element.Current.BoundingRectangle;
            if (double.IsNaN(bounds.X) || double.IsInfinity(bounds.X)
                || double.IsNaN(bounds.Y) || double.IsInfinity(bounds.Y)
                || double.IsNaN(bounds.Width) || double.IsInfinity(bounds.Width)
                || double.IsNaN(bounds.Height) || double.IsInfinity(bounds.Height))
            {
                return false;
            }

            rect = new IntRect(
                (int)Math.Round(bounds.X),
                (int)Math.Round(bounds.Y),
                (int)Math.Round(bounds.Width),
                (int)Math.Round(bounds.Height));

            // Windows parks a minimised or hidden window at (-32000, -32000), and Chromium lays its
            // tree out around the same sentinel. A reference there is not a reference.
            return !rect.IsEmpty && !OverlayLayoutCalculator.IsUnusableRect(rect);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
