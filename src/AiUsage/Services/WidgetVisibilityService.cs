namespace AiUsage.Services;

/// <summary>Decides whether anyone can see the widget right now. The inputs are plain flags set by the window
/// (shown, collapsed, session locked, display on, covered by other windows); the published answer follows
/// them only after they have held for <see cref="DefaultHold"/>, so a window flicking by (Alt+Tab, a short
/// screen blank) never changes how often sources are read.</summary>
public sealed class WidgetVisibilityService : IDisposable
{
    /// <summary>How long a change must hold before <see cref="IsVisible"/> follows it.</summary>
    public static readonly TimeSpan DefaultHold = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly ITimer _timer;
    private readonly TimeSpan _hold;
    private bool _windowShown = true;
    private bool _collapsed;
    private bool _sessionLocked;
    private bool _displayOn = true;
    private bool _covered;
    private bool _published = true;
    private bool _disposed;

    public WidgetVisibilityService(TimeProvider? timeProvider = null, TimeSpan? hold = null)
    {
        _hold = hold ?? DefaultHold;
        _timer = (timeProvider ?? TimeProvider.System).CreateTimer(OnHoldElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Raised with the new <see cref="IsVisible"/> once it changed. May run on a timer thread.</summary>
    public event Action<bool>? Changed;

    /// <summary>Raised at once with the undebounced answer whenever it changes, before <see cref="Changed"/> would
    /// follow (or not, when it flips back within the hold). May run on a timer thread.</summary>
    public event Action<bool>? Pending;

    /// <summary>The answer the refresh pace follows: visible unless the inputs said otherwise for the whole hold.
    /// Starts true.</summary>
    public bool IsVisible
    {
        get
        {
            lock (_gate)
                return _published;
        }
    }

    /// <summary>The answer right now, before the hold.</summary>
    public bool RawVisible
    {
        get
        {
            lock (_gate)
                return RawLocked();
        }
    }

    /// <summary>The window is on screen: not hidden into the tray, not minimized.</summary>
    public bool WindowShown
    {
        get { lock (_gate) return _windowShown; }
        set => Set(ref _windowShown, value);
    }

    /// <summary>The widget is folded down to its title bar.</summary>
    public bool Collapsed
    {
        get { lock (_gate) return _collapsed; }
        set => Set(ref _collapsed, value);
    }

    /// <summary>The Windows session is locked.</summary>
    public bool SessionLocked
    {
        get { lock (_gate) return _sessionLocked; }
        set => Set(ref _sessionLocked, value);
    }

    /// <summary>The display is on (false while it is switched off by the power plan or the user). Starts true.</summary>
    public bool DisplayOn
    {
        get { lock (_gate) return _displayOn; }
        set => Set(ref _displayOn, value);
    }

    /// <summary>Other windows together hide the whole widget.</summary>
    public bool Covered
    {
        get { lock (_gate) return _covered; }
        set => Set(ref _covered, value);
    }

    /// <summary>The rule itself: the widget is seen only when nothing hides it.</summary>
    public static bool Evaluate(bool windowShown, bool collapsed, bool sessionLocked, bool displayOn, bool covered) =>
        windowShown && !collapsed && !sessionLocked && displayOn && !covered;

    private bool RawLocked() => Evaluate(_windowShown, _collapsed, _sessionLocked, _displayOn, _covered);

    private void Set(ref bool field, bool value)
    {
        bool? raw = null;
        lock (_gate)
        {
            if (_disposed || field == value)
                return;
            var before = RawLocked();
            field = value;
            var after = RawLocked();
            if (after == before)
                return;
            raw = after;
            // Back to what is already published: whatever was counting down is moot. Otherwise the hold
            // starts over from this change.
            _timer.Change(after == _published ? Timeout.InfiniteTimeSpan : _hold, Timeout.InfiniteTimeSpan);
        }

        Pending?.Invoke(raw.Value);
    }

    private void OnHoldElapsed(object? state)
    {
        bool published;
        lock (_gate)
        {
            if (_disposed)
                return;
            var raw = RawLocked();
            if (raw == _published)
                return;
            _published = raw;
            published = raw;
        }

        Changed?.Invoke(published);
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        _timer.Dispose();
    }
}
