using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;
using Wtile.Layouts;

namespace Wtile.Core;

/// <summary>
/// Owns the live set of manageable windows across every monitor, each monitor's own per-tag
/// layout state, and focus tracking; drives arrangement. Only ever mutated on the thread that
/// runs the WinEventHook message pump (see Program.cs), so no locking is needed. A single
/// process-wide instance is expected: native callbacks (EnumWindows, WinEventProc) reach it via
/// <see cref="Current"/> since UnmanagedCallersOnly methods can't capture instance state.
/// </summary>
internal sealed unsafe class WindowManager
{
    public static WindowManager? Current { get; private set; }

    private readonly List<ManagedWindow> _windows = [];
    private readonly HashSet<HWND> _hiddenByWtile = [];
    private readonly Dictionary<HWND, int> _expectedHideEvents = [];
    private readonly LayoutRegistry _layouts;
    private readonly string _defaultLayoutName;
    private readonly IReadOnlyDictionary<string, double> _defaultLayoutParams;
    private IReadOnlyList<CompiledWindowRule> _blacklist = [];
    private IReadOnlyList<CompiledTagRule> _tagRules = [];
    private bool _rulesNeedProcessName; // resolving one costs a syscall; skipped unless some rule reads it
    private List<Monitor> _monitors = [];
    private int _lastReportedMonitorCount = -1; // see RefreshMonitors: keeps its log to once per change
    private long _monitorFollowSuppressedUntil; // see SuppressMonitorFollow

    private HWND _dragHandle;
    private RECT _dragStartRect;
    private bool _dragDetached;
    private const int DragDetachThreshold = 10;

    /// <summary>Only non-null while Seed() is enumerating, and only when a state.json was loaded:
    /// (processName, className, originalStyle) triples from that saved state, consumed (removed)
    /// one at a time as they're matched -- see TryRecoverHidden.</summary>
    private List<(string ProcessName, string ClassName, int OriginalStyle, bool? IsHiddenByWtile)>? _recoverySignatures;

    public WindowManager(LayoutRegistry layouts, string defaultLayoutName, IReadOnlyDictionary<string, double> defaultLayoutParams, int tagCount = 9)
    {
        _layouts = layouts;
        _defaultLayoutName = defaultLayoutName;
        _defaultLayoutParams = defaultLayoutParams;
        TagCount = tagCount;
        Current = this;
    }

    /// <summary>
    /// Enumerates connected monitors and builds independent tag state for each, seeded from the
    /// same shared config. Call once at startup, before Seed(). Later display changes re-bind
    /// these same monitors to fresh handles in place (see <see cref="RefreshMonitors"/>); the
    /// list itself is never resized, so a monitor count change (true hotplug) still needs a
    /// restart to be managed.
    /// </summary>
    public void InitializeMonitors()
    {
        List<WindowInspector.MonitorInfo> infos = WindowInspector.EnumerateMonitors();
        if (infos.Count == 0)
            throw new InvalidOperationException("EnumDisplayMonitors returned no monitors.");

        _monitors = infos.ConvertAll(info => new Monitor(info.Handle, info.IsPrimary, BuildTags(TagCount, _defaultLayoutName, _defaultLayoutParams)));

        int primaryIndex = _monitors.FindIndex(m => m.IsPrimary);
        CurrentMonitorIndex = Math.Max(0, primaryIndex);
    }

    /// <summary>
    /// Re-binds every known monitor to a freshly enumerated HMONITOR, keeping all of its
    /// tag/layout state, then re-arranges. An HMONITOR is only valid until the display
    /// configuration changes: resuming from sleep (also a resolution change, or a monitor
    /// un/replugged) destroys the monitor objects the handles from InitializeMonitors point at,
    /// after which GetMonitorInfo fails on every one of them and tiling has no geometry to work
    /// with -- that was the "all my windows are stuck in the top-left corner until I restart
    /// Wtile" bug: nothing ever re-enumerated, so a restart was the only way to get fresh
    /// handles. Called from the "reload" command, same as it already recovers a stale bar/layout
    /// after connecting or disconnecting a monitor -- a sleep/wake cycle is handled the same way,
    /// press reload rather than restarting.
    ///
    /// Monitors are matched by EnumDisplayMonitors order, the same order they were first
    /// enumerated and bars were created in. The monitor list itself is never resized here:
    /// bars, window MonitorIndexes and monitor-targeting commands are all indexed by position,
    /// so a true hotplug still needs a restart (see InitializeMonitors). A monitor that is gone
    /// just gets a null handle -- its windows keep their positions untouched until it is back.
    /// </summary>
    public void RefreshMonitors()
    {
        List<WindowInspector.MonitorInfo> infos = WindowInspector.EnumerateMonitors();
        if (infos.Count == 0)
            return; // nothing enumerated (e.g. mid display-mode transition) -- next reload retries

        int shared = Math.Min(infos.Count, _monitors.Count);
        for (int i = 0; i < shared; i++)
        {
            _monitors[i].Handle = infos[i].Handle;
            _monitors[i].IsPrimary = infos[i].IsPrimary;
        }

        // Fewer monitors than we manage: null out the missing ones so ArrangeMonitor skips them
        // (their windows stay put, untouched, rather than being tiled into nothing) and so
        // ResolveMonitorIndex can't match a stale handle. They come back on the next refresh.
        for (int i = shared; i < _monitors.Count; i++)
        {
            _monitors[i].Handle = HMONITOR.Null;
            _monitors[i].IsPrimary = false;
        }

        // Logged once per change, not once per refresh: a resume can fire several refreshes.
        if (infos.Count != _monitors.Count && infos.Count != _lastReportedMonitorCount)
        {
            Console.WriteLine($"[monitors] {infos.Count} monitor(s) connected, Wtile is managing {_monitors.Count} "
                + (infos.Count < _monitors.Count
                    ? "-- windows on the disconnected monitor(s) are left in place until it's back; restart Wtile to reclaim them now."
                    : "-- restart Wtile to manage the new monitor(s)."));
        }
        _lastReportedMonitorCount = infos.Count;

        if (_monitors[CurrentMonitorIndex].Handle.IsNull)
            CurrentMonitorIndex = Math.Max(0, _monitors.FindIndex(m => !m.Handle.IsNull));

        Arrange(); // picks up real geometry now if it's available; ArrangeMonitor logs + no-ops per monitor otherwise
    }

    private static Tag[] BuildTags(int count, string layoutName, IReadOnlyDictionary<string, double> layoutParams)
    {
        var tags = new Tag[count];
        for (int i = 0; i < count; i++)
            tags[i] = new Tag(layoutName, layoutParams);
        return tags;
    }

    public IReadOnlyList<ManagedWindow> Windows => _windows;
    public IReadOnlyList<Monitor> Monitors => _monitors;

    public int TagCount { get; private set; }

    /// <summary>dwm's selmon: which monitor hotkey commands (focus-next, view-tag, adjust-mfact,
    /// ...) target. Follows the focused window's monitor (see OnForegroundChanged).</summary>
    public int CurrentMonitorIndex { get; private set; }
    private Monitor CurrentMonitor => _monitors[CurrentMonitorIndex];
    private Tag CurrentTag => CurrentMonitor.Tags[CurrentMonitor.ActiveTagIndex];

    public HWND FocusedHandle { get; private set; }
    public string FocusedTitle { get; private set; } = "";
    public bool IsFocusedFloating => Find(FocusedHandle)?.IsFloating ?? false;

    public string GetLayoutSymbol(int monitorIndex)
    {
        Monitor monitor = _monitors[monitorIndex];
        return _layouts.TryGet(monitor.Tags[monitor.ActiveTagIndex].LayoutName, out ILayout layout) ? layout.Symbol : "?";
    }

    /// <summary>True while the real Windows taskbar has been hidden via toggle-taskbar (see
    /// TaskbarController); tiling then uses full monitor bounds instead of the work area. One
    /// global flag -- toggle-taskbar hides/shows every monitor's taskbar presence together.</summary>
    public bool IsTaskbarHidden { get; private set; }

    /// <summary>Global config-driven flag (general.hideTitlebars): strips WS_CAPTION/WS_THICKFRAME
    /// from every managed window, tiled and floating alike. See <see cref="SetHideTitlebars"/>.</summary>
    public bool HideTitlebars { get; private set; }

    /// <summary>Global config-driven flag (general.rememberState): whether Program.cs should
    /// save/restore window placement via WindowStateStore at startup/quit/reload. Off by default;
    /// a plain flag with no side effects, same shape as <see cref="SetBlacklist"/>.</summary>
    public bool RememberState { get; private set; }

    /// <summary>Global config-driven flag (general.newIsMaster): whether a newly-opened window
    /// becomes the new master (dwm's attach, the default) or attaches right after the current
    /// master instead (dwm's attachaside), leaving the existing master in place -- see TryAdd.
    /// On by default, same as every other dwm-compatible default in here.</summary>
    public bool NewIsMaster { get; private set; } = true;

    /// <summary>Fires after any state change any bar might need to redraw for (arrange, focus, tag switch).</summary>
    public event Action? Changed;

    public HWND MoveSizeHandle { get; private set; }

    public bool HasWindowsOnTag(int monitorIndex, int tagIndex) =>
        _windows.Exists(w => w.MonitorIndex == monitorIndex && !w.IsHiddenByApp && (w.TagIndex == tagIndex || w.IsPinned));

    /// <summary>Call once at startup, before the first Arrange(): if the real taskbar is already
    /// hidden (e.g. a previous run hid it and exited before restoring it), recognize that instead
    /// of defaulting to "shown" and leaving its reserved space unused.</summary>
    public void SyncInitialTaskbarState() => IsTaskbarHidden = !TaskbarController.IsVisible();

    public void ToggleTaskbar()
    {
        IsTaskbarHidden = !IsTaskbarHidden;
        TaskbarController.SetVisible(!IsTaskbarHidden);
        Arrange();
    }

    /// <summary>Applies (or lifts) title-bar hiding across every currently-tracked window --
    /// called from config load/reload with general.hideTitlebars, and with false at shutdown so
    /// windows get their decorations back even if Wtile exits while the flag was on.</summary>
    /// <summary>Replaces the live set of blacklist rules (see WindowBlacklist). Only affects
    /// windows opened after this call -- one already being managed is not retroactively released
    /// (TryAdd, where the check runs, is a no-op for an already-tracked window). No lock needed:
    /// WindowManager is only ever touched on the single WinEventHook pump thread, same reasoning
    /// as SetHideTitlebars.</summary>
    public void SetBlacklist(IReadOnlyList<CompiledWindowRule> rules)
    {
        _blacklist = rules;
        UpdateRulesNeedProcessName();
    }

    /// <summary>Replaces the live set of tag rules (see WindowTagRules). Same reach as
    /// <see cref="SetBlacklist"/>: only windows first seen after this call are placed by the new
    /// rules -- a window already on some tag is not retroactively moved.</summary>
    public void SetTagRules(IReadOnlyList<CompiledTagRule> rules)
    {
        _tagRules = rules;
        UpdateRulesNeedProcessName();
    }

    private void UpdateRulesNeedProcessName() =>
        _rulesNeedProcessName = _blacklist.Any(r => r.ProcessName is not null) || _tagRules.Any(r => r.Match.ProcessName is not null);

    public void SetRememberState(bool enabled) => RememberState = enabled;

    public void SetNewIsMaster(bool enabled) => NewIsMaster = enabled;

    public void SetHideTitlebars(bool hidden)
    {
        HideTitlebars = hidden;
        foreach (ManagedWindow w in _windows)
            if (!IsTitlebarHideExempt(w.ClassName))
                WindowInspector.SetTitlebarHidden(w.Handle, w.OriginalStyle, hidden);
        Arrange(); // window rects need re-sending: the frame changed, so invisible-border insets did too
    }

    /// <summary>Called once at shutdown: makes every window Wtile is currently hiding for a tag
    /// switch (any tag other than the one being viewed on its monitor, minus pinned windows)
    /// visible again. Without this, quitting while sat on tag 2 leaves every window on tags 1 and
    /// 3-9 invisible with no way back short of relaunching Wtile to switch to their tag.</summary>
    public void RestoreAllWindows()
    {
        foreach (HWND handle in _hiddenByWtile)
            ShowManagedWindow(handle);
        _hiddenByWtile.Clear();
    }

    private void HideForTag(HWND handle)
    {
        _hiddenByWtile.Add(handle);
        if (WindowInspector.IsWindowVisible(handle)) // hiding an already-hidden window fires no event
            _expectedHideEvents[handle] = _expectedHideEvents.GetValueOrDefault(handle) + 1;
        PInvoke.ShowWindow(handle, SHOW_WINDOW_CMD.SW_HIDE);
    }

    private bool ConsumeExpectedHideEvent(HWND handle)
    {
        if (!_expectedHideEvents.TryGetValue(handle, out int expected))
            return false;
        if (expected <= 1)
            _expectedHideEvents.Remove(handle);
        else
            _expectedHideEvents[handle] = expected - 1;
        return true;
    }

    private void MarkHiddenByApp(ManagedWindow window)
    {
        window.IsHiddenByApp = true;
        _hiddenByWtile.Remove(window.Handle);
        Console.WriteLine($"[hide] '{window.Title}' hid itself; tag switches will leave it hidden");
    }

    // Its tag no longer shows it as occupied, so it opens like a new window instead.
    private void ReopenOnCurrentTag(ManagedWindow window)
    {
        window.MonitorIndex = CurrentMonitorIndex;
        window.TagIndex = CurrentMonitor.ActiveTagIndex;
        _windows.Remove(window);
        _windows.Insert(0, window);
        Arrange();
    }

    /// <summary>Un-hides a window Wtile previously hid for a tag/pin/monitor change. Plain
    /// SW_SHOWNOACTIVATE doesn't reliably stick for every app right away after a hide -- observed
    /// live with a real, non-minimized/non-maximized window that stayed Win32-invisible straight
    /// through an SW_SHOW call and only actually reappeared once re-issued as SW_RESTORE. Verifies
    /// the plain call actually took and falls back to SW_RESTORE if not, so a tag switch can't
    /// silently strand a window invisible even though Wtile's own bookkeeping already considers it
    /// shown again.</summary>
    private static void ShowManagedWindow(HWND handle)
    {
        PInvoke.ShowWindow(handle, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
        if (!WindowInspector.IsWindowVisible(handle))
            PInvoke.ShowWindow(handle, SHOW_WINDOW_CMD.SW_RESTORE);
    }

    /// <summary>Legacy console host windows (cmd.exe/powershell.exe under conhost.exe, class
    /// "ConsoleWindowClass" -- not Windows Terminal, which is a normal window) compute their
    /// buffer/window size relative to their own non-client frame internally; stripping
    /// WS_CAPTION/WS_THICKFRAME externally leaves them sized or positioned wrong (observed:
    /// window shifted off to one side). Excluded from title-bar hiding unconditionally rather
    /// than working around conhost's own layout math.</summary>
    private static bool IsTitlebarHideExempt(string className) => className == "ConsoleWindowClass";

    /// <summary>Resets every monitor's every tag layout to the given name/params from a reloaded
    /// config, discarding any per-tag runtime divergence (e.g. from adjust-mfact) -- consistent
    /// with how reload overwrites every other piece of live state. Tag count/default layout are
    /// shared config across monitors; each monitor's own occupancy/active-tag stays untouched.</summary>
    public void ResetAllTagLayoutParams(string layoutName, IReadOnlyDictionary<string, double> layoutParams)
    {
        foreach (Monitor monitor in _monitors)
        {
            foreach (Tag tag in monitor.Tags)
            {
                tag.LayoutName = layoutName;
                tag.LayoutParams = new Dictionary<string, double>(layoutParams);
                tag.RememberedGap = layoutParams.TryGetValue("gap", out double g) && g > 0 ? g : null;
            }
        }
        Arrange();
    }

    /// <summary>
    /// Applies a new tag count (shared across every monitor) from a reloaded config. Windows
    /// whose tag is no longer valid are clamped onto the last tag rather than orphaned.
    /// </summary>
    public void UpdateTagCount(int tagCount)
    {
        if (tagCount == TagCount || tagCount < 1)
            return;
        TagCount = tagCount;

        foreach (Monitor monitor in _monitors)
        {
            Tag template = monitor.Tags[0];
            var newTags = new Tag[tagCount];
            for (int i = 0; i < tagCount; i++)
                newTags[i] = i < monitor.Tags.Length ? monitor.Tags[i] : new Tag(template.LayoutName, template.LayoutParams);
            monitor.Tags = newTags;

            if (monitor.ActiveTagIndex >= tagCount)
                monitor.ActiveTagIndex = tagCount - 1;
        }

        foreach (ManagedWindow w in _windows)
        {
            if (w.TagIndex >= tagCount)
                w.TagIndex = tagCount - 1;
        }

        // A window clamped onto a tag it wasn't tracked as hidden-for (e.g. it was self-hidden on
        // the old tag 7, which no longer exists, and lands on the new last tag 4 -- currently
        // active) needs an actual ShowWindow to match: Arrange() alone only repositions the
        // already-visible set, it doesn't show/hide anything.
        ResyncVisibility();
        Arrange();
    }

    /// <summary>Populates the initial window set from already-open windows, then arranges. When
    /// <paramref name="savedState"/> is given (a loaded state.json -- always attempted regardless
    /// of general.rememberState, see Program.cs), a window that's currently OS-hidden but matches
    /// one of its records is un-hidden, and any window (hidden or not) with a stripped titlebar
    /// gets its true original style back too -- see TryRecoverHidden -- rather than being silently
    /// adopted as-is like an ordinary freshly-seen window. Caller applies the rest of
    /// <paramref name="savedState"/> (tag/monitor/floating/pinned) afterwards via ApplySavedState,
    /// gated on rememberState same as always.</summary>
    public void Seed(SavedState? savedState = null)
    {
        _recoverySignatures = savedState?.Windows
            .Where(w => !string.IsNullOrEmpty(w.ProcessName))
            .Select(w => (w.ProcessName, w.ClassName, w.OriginalStyle, w.IsHiddenByWtile))
            .ToList();
        PInvoke.EnumWindows(&EnumWindowsProc, 0);
        _recoverySignatures = null;
        Arrange();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static BOOL EnumWindowsProc(HWND hwnd, LPARAM lParam)
    {
        Current?.TryAdd(hwnd, arrange: false);
        return true;
    }

    /// <summary>Snapshots which monitor/tag every currently-tracked window is on, for
    /// WindowStateStore to write to state.json. Called at quit/reload and from a debounced timer
    /// on every WindowManager.Changed (see ScheduleSafetySave) -- never synchronously on the hot
    /// add/remove/arrange path itself, so resolving each window's process name here (a syscall per
    /// window) stays cheap enough at realistic window counts.</summary>
    public SavedState CaptureState()
    {
        var state = new SavedState { IsTaskbarHidden = IsTaskbarHidden };

        for (int i = 0; i < _monitors.Count; i++)
        {
            Monitor monitor = _monitors[i];
            state.Monitors.Add(new SavedMonitorState
            {
                Index = i,
                ActiveTagIndex = monitor.ActiveTagIndex,
                IsViewingAllTags = monitor.IsViewingAllTags,
            });
        }

        foreach (ManagedWindow w in _windows)
        {
            WindowInspector.TryGetProcessName(w.Handle, out string processName);
            state.Windows.Add(new SavedWindowState
            {
                ProcessName = processName,
                ClassName = w.ClassName,
                Handle = (long)(nint)w.Handle.Value,
                Title = w.Title,
                MonitorIndex = w.MonitorIndex,
                TagIndex = w.TagIndex,
                OriginalStyle = w.OriginalStyle,
                IsFloating = w.IsFloating,
                IsPinned = w.IsPinned,
                IsHiddenByWtile = _hiddenByWtile.Contains(w.Handle),
            });
        }

        return state;
    }

    /// <summary>Restores monitor/tag placement from a previously captured state (see
    /// <see cref="CaptureState"/>), matching saved windows to currently-tracked live ones since
    /// HWNDs aren't reliably stable across a restart. Matching is delegated to
    /// <see cref="WindowStateMatcher"/>'s three-tier precedence (exact handle, then title
    /// tie-break, then process+class FIFO -- see its doc comment); saved windows are walked in
    /// saved order and applied in the order they resolve, against not-yet-claimed live windows.
    /// An unmatched saved record is dropped, and a live window with no matching record just keeps
    /// whatever placement Seed()/TryAdd already gave it -- for a window that matched a tag rule in
    /// TryAdd that means the rule's placement, so rules are the fallback for a window with no
    /// record while state.json wins for one that has one: state is about windows already open,
    /// rules about where a window *opens* (see TagRule). Called at startup and from ReloadCommand
    /// -- never on the hot path.</summary>
    public void ApplySavedState(SavedState state)
    {
        if (IsTaskbarHidden != state.IsTaskbarHidden)
        {
            IsTaskbarHidden = state.IsTaskbarHidden;
            TaskbarController.SetVisible(!IsTaskbarHidden);
        }

        foreach (SavedMonitorState saved in state.Monitors)
        {
            if (saved.Index < 0 || saved.Index >= _monitors.Count)
                continue;
            Monitor monitor = _monitors[saved.Index];
            monitor.ActiveTagIndex = Math.Clamp(saved.ActiveTagIndex, 0, TagCount - 1);
            monitor.IsViewingAllTags = saved.IsViewingAllTags;
        }

        var liveSnapshots = new List<LiveWindowSnapshot>(_windows.Count);
        var liveByHandle = new Dictionary<long, ManagedWindow>();
        foreach (ManagedWindow w in _windows)
        {
            WindowInspector.TryGetProcessName(w.Handle, out string processName);
            long handle = (long)(nint)w.Handle.Value;
            liveSnapshots.Add(new LiveWindowSnapshot(handle, processName, w.ClassName, w.Title));
            liveByHandle[handle] = w;
        }

        Dictionary<int, long> matches = WindowStateMatcher.Match(state.Windows, liveSnapshots);

        var claimed = new HashSet<HWND>();
        var restored = new List<ManagedWindow>();
        for (int i = 0; i < state.Windows.Count; i++)
        {
            if (!matches.TryGetValue(i, out long liveHandle))
                continue;

            ManagedWindow match = liveByHandle[liveHandle];
            SavedWindowState saved = state.Windows[i];

            claimed.Add(match.Handle);
            match.MonitorIndex = Math.Clamp(saved.MonitorIndex, 0, _monitors.Count - 1);
            match.TagIndex = Math.Clamp(saved.TagIndex, 0, TagCount - 1);
            match.IsFloating = saved.IsFloating;
            match.IsPinned = saved.IsPinned;
            restored.Add(match);
        }

        foreach (ManagedWindow w in _windows)
        {
            if (!claimed.Contains(w.Handle))
                restored.Add(w);
        }

        _windows.Clear();
        _windows.AddRange(restored);

        ResyncVisibility();
        Arrange();
    }

    /// <summary>Shows/hides every tracked window to match what IsVisibleOn now says for its
    /// (possibly just-reassigned) monitor/tag -- Arrange() alone only repositions the tiled set,
    /// it doesn't show/hide anything, and every window ApplySavedState touches was already
    /// OS-visible (WindowFilter.IsManageable requires that). Same per-window show/hide + _hiddenByWtile
    /// bookkeeping ActivateTag already does, just generalized across every monitor at once.</summary>
    private void ResyncVisibility()
    {
        foreach (ManagedWindow w in _windows)
        {
            if (w.IsHiddenByApp)
                continue;

            Monitor monitor = _monitors[w.MonitorIndex];
            if (IsVisibleOn(w, monitor, w.MonitorIndex))
            {
                _hiddenByWtile.Remove(w.Handle);
                ShowManagedWindow(w.Handle);
            }
            else
            {
                HideForTag(w.Handle);
            }
        }

        // Same as every other path that hides the focused window: hand focus on, don't leave it.
        ManagedWindow? focused = Find(FocusedHandle);
        if (focused is not null && !IsVisibleOn(focused, _monitors[focused.MonitorIndex], focused.MonitorIndex))
            FocusSomethingOnCurrentMonitor();
    }

    /// <summary>An already-tracked window we're deliberately keeping hidden for a tag switch (see
    /// <see cref="_hiddenByWtile"/>) can still un-hide itself against our wishes -- e.g. a browser
    /// reusing its existing window to open a link clicked in another app typically does
    /// ShowWindow(SW_SHOW) + SetForegroundWindow() on itself regardless of which tag Wtile
    /// currently has it parked on. Left alone, TryAdd's already-tracked early-return would leave
    /// it visibly leaking over whatever tag is currently being viewed while Wtile's own
    /// bookkeeping still thinks it's hidden. Instead, follow it: switch its monitor's view to its
    /// own tag, same as clicking that tag yourself, so it reappears in its rightful place rather
    /// than looking like it got dragged onto whatever tag you happened to be viewing.</summary>
    public void OnWindowShown(HWND hwnd)
    {
        // Covers both a window we deliberately hid for a tag switch coming back on its own (the
        // browser-reusing-a-window case in the doc comment above), and one that went genuinely
        // OS-hidden without us (see OnWindowHidden) reappearing -- e.g. an app restored from a
        // tray icon it minimized itself to. Either way it's still tracked with its placement
        // intact, so just follow it into view rather than falling through to TryAdd, which would
        // no-op on an already-tracked window and leave it stuck.
        if (Find(hwnd) is { } window)
        {
            // EVENT_OBJECT_SHOW is delivered out-of-context (see WinEventTracker), i.e.
            // asynchronously -- real Win32 visibility flips the instant ShowWindow/SetWindowPos
            // runs, but the notification can arrive noticeably later, especially under load (e.g.
            // several tag switches fired in quick succession). By the time a stale one is
            // processed here, a later tag switch may have already hidden this same window again
            // for real. Trusting the stale event and "following" it back to its tag would hide/
            // show a whole new wave of windows, generating more events that can trigger the same
            // thing again -- a self-sustaining storm of tag switches that pins the message pump
            // and looks like windows switching on their own. Bail out if it isn't actually visible
            // right now; a genuine external show (the browser case) always still reads visible.
            if (!WindowInspector.IsWindowVisible(hwnd))
                return;

            _hiddenByWtile.Remove(hwnd);
            if (window.IsHiddenByApp)
            {
                window.IsHiddenByApp = false;
                ReopenOnCurrentTag(window);
                return;
            }

            Monitor monitor = _monitors[window.MonitorIndex];
            if (!window.IsPinned && !monitor.IsViewingAllTags && window.TagIndex != monitor.ActiveTagIndex)
            {
                CurrentMonitorIndex = window.MonitorIndex;
                ActivateTag(window.TagIndex); // arranges + refreshes the bar
            }
            else
            {
                Arrange();
            }
            return;
        }

        TryAdd(hwnd, arrange: true);
    }

    private const nuint RearrangeTimerId = 1;

    /// <summary>Schedules a one-shot re-arrange after delayMs, coalescing repeated calls (same
    /// hWnd/id resets the pending timer rather than stacking). Used right after adding a window
    /// via EVENT_OBJECT_UNCLOAKED (see WinEventTracker): that first Arrange() can race ahead of
    /// the app settling its own geometry, or of DWM's extended-frame-bounds (used to compensate
    /// for the invisible resize border, see GetInvisibleBorderInsets) catching up to the
    /// just-uncloaked window -- observed as Firefox opening at the wrong size/position, spilling
    /// under the bar, until something else (e.g. switching layouts) forces a fresh Arrange().
    /// This follow-up corrects it automatically instead of requiring that manual nudge.</summary>
    public void ScheduleRearrange(uint delayMs) =>
        PInvoke.SetTimer(HWND.Null, RearrangeTimerId, delayMs, &RearrangeTimerProc);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void RearrangeTimerProc(HWND hwnd, uint msg, nuint idEvent, uint dwTime)
    {
        PInvoke.KillTimer(HWND.Null, idEvent);
        Current?.Arrange();
    }

    private const nuint SafetySaveTimerId = 2;

    /// <summary>Fired (debounced) whenever <see cref="Changed"/> fires, so Program.cs can flush
    /// state.json well before a crash rather than only at quit/reload -- see
    /// ScheduleSafetySave.</summary>
    public event Action? SafetySaveRequested;

    /// <summary>Schedules a safety-net state.json save ~1s from now, coalescing repeated calls the
    /// same way ScheduleRearrange does (same hWnd/id resets the pending timer rather than
    /// stacking) -- a burst of changes (e.g. a tag switch hiding several windows at once) costs
    /// one write, not one per window, and this never lands on the hot path despite being wired to
    /// fire on every Changed.</summary>
    public void ScheduleSafetySave() =>
        PInvoke.SetTimer(HWND.Null, SafetySaveTimerId, 1000, &SafetySaveTimerProc);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void SafetySaveTimerProc(HWND hwnd, uint msg, nuint idEvent, uint dwTime)
    {
        PInvoke.KillTimer(HWND.Null, idEvent);
        Current?.SafetySaveRequested?.Invoke();
    }

    public void OnWindowHidden(HWND hwnd)
    {
        if (ConsumeExpectedHideEvent(hwnd))
            return;

        // EVENT_OBJECT_HIDE also fires for real hides we didn't cause -- most commonly an app
        // that "closes" to a tray icon rather than actually quitting (observed with Outlook/
        // Firefox-with-a-tray-extension). That's not a close: EVENT_OBJECT_DESTROY is the only
        // signal that actually means the window is gone (see OnWindowDestroyed). Untracking here
        // used to orphan exactly that window -- still running (visible in Task Manager), still
        // OS-hidden, but no longer known to Wtile, so nothing ever showed it again, on any tag.
        // Keep tracking it instead (mirrors OnWindowCloaked, which never untracks either); just
        // re-arrange so it stops eating a layout slot while genuinely hidden. Its own real
        // OS-visibility (see WindowInspector.IsWindowVisible) already excludes it from
        // TiledWindowsOn/VisibleWindowsOnCurrentMonitor, and OnWindowShown will find it still
        // tracked and restore it in place if it ever reappears.
        if (Find(hwnd) is { } window)
        {
            if (!WindowInspector.IsWindowVisible(hwnd)) // skips a late event for a window that's visible again
                MarkHiddenByApp(window);
            Arrange();
            if (window.IsHiddenByApp && hwnd == FocusedHandle)
            {
                SuppressMonitorFollow(); // the focus target vanished, same as a close
                FocusSomethingOnCurrentMonitor();
            }
        }
    }

    public void OnWindowDestroyed(HWND hwnd)
    {
        // Closing the currently-focused window makes Windows immediately hand foreground to some
        // other window -- often on a different monitor (e.g. the last-used one) -- which would
        // otherwise drag selmon along via OnForegroundChanged below.
        bool wasFocused = hwnd == FocusedHandle;
        if (wasFocused)
            SuppressMonitorFollow();

        _hiddenByWtile.Remove(hwnd);
        _expectedHideEvents.Remove(hwnd);
        if (hwnd == _dragHandle)
            EndDrag();
        if (hwnd == MoveSizeHandle)
            MoveSizeHandle = HWND.Null;
        if (!Remove(hwnd))
            return;
        Arrange();

        // dwm's unmanage() -> focus(NULL): Windows' own pick can be a window on another monitor,
        // so choose the replacement here (this monitor's stack, or the desktop if it's empty).
        if (wasFocused)
            FocusSomethingOnCurrentMonitor();
    }

    public void OnMinimizeChanged(HWND hwnd, bool minimized)
    {
        ManagedWindow? window = Find(hwnd);
        if (window is null || window.IsMinimized == minimized)
            return;
        window.IsMinimized = minimized;
        Arrange();
    }

    /// <summary>DWM can cloak a tracked window -- a virtual-desktop switch away from it, or (some
    /// shell flyouts, like the clipboard-history/emoji panel opened via Win+V/Win+.) it being
    /// dismissed -- without ever firing EVENT_OBJECT_HIDE or EVENT_OBJECT_DESTROY, since
    /// IsWindowVisible stays true the whole time. Left unhandled, a cloaked window stays counted
    /// as tiled forever: an invisible gap in the layout that nothing ever fills. Re-arranging here
    /// makes TiledWindowsOn's IsCloaked check (which already excludes it) take effect immediately,
    /// rather than waiting for some unrelated future Arrange() to happen to skip it. Deliberately
    /// does NOT untrack the window (unlike OnWindowHidden/OnWindowDestroyed) -- a virtual-desktop
    /// cloak is not a close, and EVENT_OBJECT_UNCLOAKED already re-surfaces it (via OnWindowShown)
    /// with its placement intact when it uncloaks again.</summary>
    public void OnWindowCloaked(HWND hwnd)
    {
        if (Find(hwnd) is not null)
            Arrange();
    }


    /// <summary>Windows to skip when tracking focus, e.g. Wtile's own bars (they can briefly
    /// report foreground on creation despite WS_EX_NOACTIVATE).</summary>
    public HashSet<HWND> IgnoredFocusHandles { get; } = [];

    public void OnForegroundChanged(HWND hwnd)
    {
        if (IgnoredFocusHandles.Contains(hwnd))
            return;

        // The focused window went away (closed, or hid itself) and this is Windows' own pick of
        // what to focus next -- often a window on another monitor, and it reaches us before the
        // window's own destroy event. Unless the pick is already on this monitor's active tag,
        // choose the replacement ourselves (see OnWindowDestroyed).
        ManagedWindow? previous = Find(FocusedHandle);
        if (previous is not null && hwnd != FocusedHandle && !WindowInspector.IsWindowVisible(previous.Handle))
        {
            ManagedWindow? picked = Find(hwnd);
            if (picked is null || !IsVisibleOn(picked, CurrentMonitor, CurrentMonitorIndex))
            {
                SuppressMonitorFollow(); // Windows' pick beat the destroy event here; guard anyway
                if (PInvoke.IsWindow(previous.Handle))
                    FocusSomethingOnCurrentMonitor();
                else
                    OnWindowDestroyed(previous.Handle); // its destroy event is still queued behind this one
                return;
            }
        }

        if (!MoveSizeHandle.IsNull && hwnd != MoveSizeHandle)
            AbandonStaleMoveSize();

        // Desktop focused = no client selected (dwm's root window), not a window called
        // "Program Manager".
        if (hwnd == PInvoke.GetShellWindow())
        {
            FocusedHandle = HWND.Null;
            FocusedTitle = "";
            Changed?.Invoke();
            return;
        }

        // Belt-and-suspenders fallback for WinEventTracker's EVENT_OBJECT_UNCLOAKED handler
        // (the correctly-timed fix for apps whose main window appears via a DWM "uncloak" rather
        // than a fresh SW_SHOW, e.g. Firefox): if a window somehow still isn't tracked by the
        // time it's focused, give it one more chance here rather than leaving it stuck forever
        // (subject to the same manageable-window filter as everything else). Idempotent -- TryAdd
        // is a no-op if EVENT_OBJECT_UNCLOAKED already picked it up, which is the common case.
        if (Find(hwnd) is null)
            TryAdd(hwnd, arrange: true);

        FocusedHandle = hwnd;
        FocusedTitle = WindowInspector.GetWindowText(hwnd);

        // dwm's selmon follows focus: hotkey commands should target whichever monitor the
        // window you just focused is actually on -- except while a vanished focus target is still
        // being replaced, where this foreground change is just Windows (or us) picking *something*
        // to focus next rather than real user intent to switch monitors (see
        // SuppressMonitorFollow). Deliberately not consumed here: the guard runs on a deadline, so
        // every event in that burst is covered, not just the first.
        ManagedWindow? window = Find(hwnd);
        if (window is not null)
        {
            if (!MonitorFollowSuppressed)
                CurrentMonitorIndex = window.MonitorIndex;

            // dwm's per-tag "sel": remember this as the tag's own last-focused window regardless
            // of general.rememberState, so coming back to this tag later (see ActivateTag) can
            // restore it instead of always landing on the top of the stack.
            _monitors[window.MonitorIndex].Tags[window.TagIndex].LastFocusedHandle = hwnd;
        }

        Changed?.Invoke();
    }

    public void OnTitleChanged(HWND hwnd)
    {
        ManagedWindow? window = Find(hwnd);
        if (window is not null)
            window.Title = WindowInspector.GetWindowText(hwnd);

        if (hwnd == FocusedHandle)
        {
            FocusedTitle = WindowInspector.GetWindowText(hwnd);
            Changed?.Invoke();
        }
    }

    public void OnMoveSizeStart(HWND hwnd)
    {
        AbandonStaleMoveSize();
        ManagedWindow? window = Find(hwnd);
        if (window is null)
            return;
        MoveSizeHandle = hwnd;
        Changed?.Invoke();

        if (!IsTiled(window, _monitors[window.MonitorIndex], window.MonitorIndex))
            return;
        if (!PInvoke.GetWindowRect(hwnd, out _dragStartRect))
            return;
        _dragHandle = hwnd;
        _dragDetached = false;
    }

    public void OnLocationChanged(HWND hwnd)
    {
        if (hwnd != _dragHandle || _dragDetached || !PInvoke.GetWindowRect(hwnd, out RECT rect))
            return;
        if (!IsMovedWithoutResize(_dragStartRect, rect))
            return;

        _dragDetached = true;
        Arrange();
    }

    private static bool IsMovedWithoutResize(RECT start, RECT now)
    {
        bool sameSize = now.right - now.left == start.right - start.left && now.bottom - now.top == start.bottom - start.top;
        int dx = now.left - start.left;
        int dy = now.top - start.top;
        return sameSize && dx * dx + dy * dy >= DragDetachThreshold * DragDetachThreshold;
    }

    public void OnMoveSizeEnd(HWND hwnd)
    {
        if (hwnd == MoveSizeHandle)
        {
            MoveSizeHandle = HWND.Null;
            Changed?.Invoke();
        }
        if (hwnd != _dragHandle)
            return;
        bool detached = _dragDetached;
        EndDrag();

        if (detached && !IsDragCancelled(hwnd) && Find(hwnd) is { } window)
            DropAtCursor(window);
        Arrange();
    }

    // Escape puts the window back where the drag started before the end event fires.
    private bool IsDragCancelled(HWND hwnd) =>
        PInvoke.GetWindowRect(hwnd, out RECT rect) && rect.Equals(_dragStartRect);

    // The end event can go missing (e.g. the app hangs mid-drag); don't leave its window untiled.
    private void AbandonStaleMoveSize()
    {
        if (MoveSizeHandle.IsNull && _dragHandle.IsNull)
            return;
        bool wasDetached = _dragDetached;
        MoveSizeHandle = HWND.Null;
        EndDrag();
        if (wasDetached)
            Arrange();
        else
            Changed?.Invoke();
    }

    private void EndDrag()
    {
        _dragHandle = HWND.Null;
        _dragDetached = false;
    }

    private void DropAtCursor(ManagedWindow window)
    {
        if (!PInvoke.GetCursorPos(out var cursor))
            return;

        HMONITOR cursorMonitor = PInvoke.MonitorFromPoint(cursor, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        int monitorIndex = _monitors.FindIndex(m => m.Handle == cursorMonitor);
        if (monitorIndex < 0)
            monitorIndex = window.MonitorIndex;
        Monitor monitor = _monitors[monitorIndex];

        if (monitorIndex != window.MonitorIndex)
        {
            window.IsPinned = false;
            window.MonitorIndex = monitorIndex;
            window.TagIndex = monitor.ActiveTagIndex;
            CurrentMonitorIndex = monitorIndex;
        }

        ManagedWindow? target = null;
        LayoutRect targetRect = default;
        long bestDistance = long.MaxValue;
        foreach (ManagedWindow tile in TiledWindowsOn(monitor, monitorIndex))
        {
            if (ReferenceEquals(tile, window))
                continue;
            RECT b = WindowInspector.GetVisibleBounds(tile.Handle);
            var rect = new LayoutRect(b.left, b.top, b.right - b.left, b.bottom - b.top);
            long distance = DropTarget.DistanceSquaredToRect(rect, cursor.X, cursor.Y);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                target = tile;
                targetRect = rect;
            }
        }

        if (target is null)
            return; // nothing else tiled there: it simply becomes the monitor's only tile

        _windows.Remove(window);
        int index = _windows.IndexOf(target) + (DropTarget.DropsAfterTile(targetRect, cursor.X, cursor.Y) ? 1 : 0);
        _windows.Insert(index, window);
    }

    /// <summary>Moves focus to the next/previous window in stack order (dwm's focusstack), on the
    /// current monitor -- tiled and floating alike, same as dwm/bug.n/MangoWM: floating a window
    /// takes it out of the tiling, not out of the focus cycle.</summary>
    public void FocusNext() => FocusRelative(+1);
    public void FocusPrev() => FocusRelative(-1);

    private void FocusRelative(int direction)
    {
        List<ManagedWindow> visible = VisibleWindowsOnCurrentMonitor();
        if (visible.Count == 0)
            return;
        int currentIndex = visible.FindIndex(w => w.Handle == FocusedHandle);
        int nextIndex = currentIndex < 0 ? 0 : ((currentIndex + direction) % visible.Count + visible.Count) % visible.Count;
        WindowInspector.ForceSetForegroundWindow(visible[nextIndex].Handle);
    }

    /// <summary>dwm's zoom: master swaps with the next window; anything else becomes the new
    /// master. Focus always ends up on whichever window took the master slot: promoting the
    /// focused window keeps focus on it (it *is* the new master), and swapping away from master
    /// hands focus to the window that replaced it rather than chasing the old master down into
    /// the stack -- so mod+x reads as "focus the master" either way, like bug.n/MangoWM.</summary>
    public void SwapMaster()
    {
        ManagedWindow? focused = Find(FocusedHandle);
        if (focused is null || focused.IsFloating || !IsVisibleOn(focused, CurrentMonitor, CurrentMonitorIndex))
            return;

        List<ManagedWindow> tiled = TiledWindowsOnCurrentMonitor();
        if (tiled.Count < 2)
            return;

        ManagedWindow master = tiled[0];
        ManagedWindow target = ReferenceEquals(focused, master) ? tiled[1] : focused;

        int i = _windows.IndexOf(master);
        int j = _windows.IndexOf(target);
        (_windows[i], _windows[j]) = (_windows[j], _windows[i]);

        Arrange();

        // After the swap `target` is tiled[0]. Focus it last, after Arrange() has moved the
        // rectangles: Arrange preserves z-order (SWP_NOZORDER), so the focus change is also what
        // raises the new master in the layouts that overlap windows (monocle/deck).
        WindowInspector.ForceSetForegroundWindow(target.Handle);
    }

    /// <summary>bug.n's shuffleWindow: swaps the focused window with its immediate neighbor in
    /// stack order (direction +1/-1), letting you reorder the whole stack incrementally rather
    /// than just jumping to/from master like <see cref="SwapMaster"/>.</summary>
    public void ShuffleWindow(int direction)
    {
        ManagedWindow? focused = Find(FocusedHandle);
        if (focused is null || focused.IsFloating || !IsVisibleOn(focused, CurrentMonitor, CurrentMonitorIndex))
            return;

        List<ManagedWindow> tiled = TiledWindowsOnCurrentMonitor();
        int index = tiled.IndexOf(focused);
        int swapWith = index + direction;
        if (index < 0 || swapWith < 0 || swapWith >= tiled.Count)
            return;

        ManagedWindow other = tiled[swapWith];
        int i = _windows.IndexOf(focused);
        int j = _windows.IndexOf(other);
        (_windows[i], _windows[j]) = (_windows[j], _windows[i]);

        Arrange();
    }

    /// <summary>Moves the focused window to another tag on its own monitor, dropping it there;
    /// hides it if that tag isn't the active one. Always unpins first -- moving a pinned window
    /// to a tag is how you "drop" it out of pin mode onto that tag, rather than it staying
    /// pinned everywhere.</summary>
    public void MoveWindowToTag(int tagIndex)
    {
        if (tagIndex < 0 || tagIndex >= TagCount)
            return;
        ManagedWindow? window = Find(FocusedHandle);
        if (window is null || (!window.IsPinned && window.TagIndex == tagIndex))
            return;

        window.IsPinned = false;
        window.TagIndex = tagIndex;
        if (tagIndex == _monitors[window.MonitorIndex].ActiveTagIndex)
        {
            _hiddenByWtile.Remove(window.Handle);
            ShowManagedWindow(window.Handle);
        }
        else
        {
            HideForTag(window.Handle);
        }

        Arrange();

        // dwm's tag(): the view stays put, so the window that left must hand focus over.
        if (!IsVisibleOn(window, _monitors[window.MonitorIndex], window.MonitorIndex))
            FocusSomethingOnCurrentMonitor();
    }

    /// <summary>Excludes/re-includes the focused window from tiling; it keeps whatever rect it had.</summary>
    public void ToggleFloating()
    {
        ManagedWindow? window = Find(FocusedHandle);
        if (window is null)
        {
            Console.WriteLine($"[float] toggle ignored: focused window {FocusedHandle} ('{FocusedTitle}') isn't managed");
            return;
        }
        window.IsFloating = !window.IsFloating;
        Console.WriteLine($"[float] '{window.Title}' -> {(window.IsFloating ? "floating" : "tiled")}");
        Arrange();
    }

    /// <summary>Nudges the active tag's mfact by <paramref name="delta"/>, clamped to [0.05, 0.95].
    /// Only affects the current monitor's active tag -- other tags keep whatever mfact they last
    /// had. With master on the right (master-stack's fixed edge flips sides), the sign is
    /// flipped so the hotkey keeps the same spatial feel either way -- growing master always
    /// visually pushes the master/stack divider the same direction its key suggests, not
    /// backwards once master's on the other side.</summary>
    public void AdjustMfact(double delta)
    {
        Tag tag = CurrentTag;
        if (tag.LayoutName == MasterStackLayout.RightLayoutName)
            delta = -delta;
        double current = tag.LayoutParams.TryGetValue("mfact", out double v) ? v : 0.55;
        tag.LayoutParams["mfact"] = Math.Clamp(current + delta, 0.05, 0.95);
        Arrange();
    }

    /// <summary>Nudges the active tag's nmaster (master-area window count) by <paramref name="delta"/>, floored at 0.</summary>
    public void AdjustNmaster(double delta)
    {
        Tag tag = CurrentTag;
        double current = tag.LayoutParams.TryGetValue("nmaster", out double v) ? v : 1;
        tag.LayoutParams["nmaster"] = Math.Max(0, current + delta);
        Arrange();
    }

    /// <summary>Switches the active tag to a different registered layout by name (dwm's setlayout);
    /// its existing per-tag params (nmaster/mfact/gap) carry over unchanged. An unknown name is
    /// logged and ignored (see Arrange()) rather than throwing.</summary>
    public void SetLayout(string layoutName)
    {
        CurrentTag.LayoutName = layoutName;
        Arrange();
    }

    /// <summary>Nudges the active tag's gap by <paramref name="delta"/>, floored at 0. A resulting
    /// non-zero value becomes the new toggle-gap "remembered" value.</summary>
    public void AdjustGap(double delta)
    {
        Tag tag = CurrentTag;
        double current = tag.LayoutParams.TryGetValue("gap", out double v) ? v : 0;
        double updated = Math.Max(0, current + delta);
        tag.LayoutParams["gap"] = updated;
        if (updated > 0)
            tag.RememberedGap = updated;
        Arrange();
    }

    /// <summary>dwm's togglegaps: zero the active tag's gap, or restore whatever it was before it was last zeroed.</summary>
    public void ToggleGap()
    {
        Tag tag = CurrentTag;
        double current = tag.LayoutParams.TryGetValue("gap", out double v) ? v : 0;
        tag.LayoutParams["gap"] = current > 0 ? 0 : (tag.RememberedGap ?? 0);
        Arrange();
    }

    /// <summary>Politely asks the focused window to close (WM_CLOSE), same as clicking its close button.</summary>
    public void CloseFocusedWindow()
    {
        if (!FocusedHandle.IsNull)
            PInvoke.PostMessage(FocusedHandle, PInvoke.WM_CLOSE, 0, 0);
    }

    /// <summary>Forcibly terminates the process owning the focused window (TerminateProcess) --
    /// for a hung or non-cooperating window that ignores kill-window's WM_CLOSE (some shell
    /// flyouts/system dialogs never process it at all). Destructive: unlike WM_CLOSE, the target
    /// gets no chance to prompt or save, so it's a separate command/hotkey rather than folded into
    /// kill-window itself.</summary>
    public void ForceCloseFocusedWindow()
    {
        if (FocusedHandle.IsNull)
            return;

        PInvoke.GetWindowThreadProcessId(FocusedHandle, out uint pid);
        if (pid == 0)
            return;

        HANDLE process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_TERMINATE, false, pid);
        if (process.IsNull)
            return;
        try
        {
            PInvoke.TerminateProcess(process, 1);
        }
        finally
        {
            PInvoke.CloseHandle(process);
        }
    }

    private List<ManagedWindow> TiledWindowsOnCurrentMonitor() => TiledWindowsOn(CurrentMonitor, CurrentMonitorIndex);

    private List<ManagedWindow> TiledWindowsOn(Monitor monitor, int monitorIndex) =>
        _windows.FindAll(w => IsTiled(w, monitor, monitorIndex));

    private bool IsTiled(ManagedWindow w, Monitor monitor, int monitorIndex) =>
        IsVisibleOn(w, monitor, monitorIndex) && !w.IsMinimized && !w.IsFloating
            && !(_dragDetached && w.Handle == _dragHandle)
            && !WindowInspector.IsCloaked(w.Handle) && WindowInspector.IsWindowVisible(w.Handle);

    private List<ManagedWindow> VisibleWindowsOnCurrentMonitor() =>
        _windows.FindAll(w => IsVisibleOn(w, CurrentMonitor, CurrentMonitorIndex) && !w.IsMinimized
            && !WindowInspector.IsCloaked(w.Handle) && WindowInspector.IsWindowVisible(w.Handle));

    /// <summary>How long after a focus target vanishes we keep refusing to let selmon follow a
    /// foreground change (see <see cref="SuppressMonitorFollow"/>). Long enough to cover the whole
    /// burst of events one close produces, short enough that it's over before a human can close a
    /// window and deliberately click on another monitor.</summary>
    private const int MonitorFollowSuppressionMs = 600;

    /// <summary>Stops the next burst of foreground changes from dragging selmon to another
    /// monitor. Closing/hiding the focused window -- or viewing a tag that has nothing on it --
    /// makes Windows hand foreground to some other window, routinely the last-used one on
    /// *another* monitor, and we answer by focusing this monitor's stack or the desktop; neither
    /// is the user asking to switch monitors, and dwm never moves selmon just because the last
    /// window on it went away. A deadline rather than dwm's "skip exactly one event": one close
    /// can produce several foreground changes (our own desktop focus, the shell's pick, the app's
    /// teardown), and consuming the guard on the first of them let a later one yank selmon to the
    /// other monitor anyway -- exactly the jump it exists to prevent. Explicit monitor switches
    /// (focus-monitor, a bar click, move-window-to-monitor, dropping a window across monitors)
    /// set CurrentMonitorIndex directly and are never affected.</summary>
    private void SuppressMonitorFollow() =>
        _monitorFollowSuppressedUntil = Environment.TickCount64 + MonitorFollowSuppressionMs;

    private bool MonitorFollowSuppressed => Environment.TickCount64 < _monitorFollowSuppressedUntil;

    /// <summary>dwm's focus(NULL): the focused window was just hidden, so pick its replacement
    /// ourselves -- hiding a foreign foreground window doesn't reliably make Windows focus
    /// anything else, which left FocusedHandle stuck on an invisible window. Prefers the tag's
    /// last-focused window (dwm's per-tag "sel") over top-of-stack. With nothing left, focus goes
    /// to the desktop so keystrokes stop reaching the hidden window.</summary>
    private void FocusSomethingOnCurrentMonitor()
    {
        List<ManagedWindow> visible = VisibleWindowsOnCurrentMonitor();
        HWND remembered = CurrentTag.LastFocusedHandle;
        ManagedWindow? target = visible.Find(w => w.Handle == remembered) ?? (visible.Count > 0 ? visible[0] : null);
        // Record the choice up front rather than waiting on its foreground event, which may be
        // late or never come; the event then just confirms it.
        if (target is not null)
        {
            FocusedHandle = target.Handle;
            FocusedTitle = target.Title;
            WindowInspector.ForceSetForegroundWindow(target.Handle);
            Changed?.Invoke();
            return;
        }

        // Nothing focusable left here. This is where Windows is most likely to go looking on
        // another monitor, so hold selmon put until the dust settles.
        SuppressMonitorFollow();
        FocusedHandle = HWND.Null;
        FocusedTitle = "";
        HWND desktop = PInvoke.GetShellWindow();
        if (!desktop.IsNull)
            WindowInspector.ForceSetForegroundWindow(desktop);
        Changed?.Invoke();
    }

    /// <summary>True if this window is currently supposed to be visible on this specific monitor:
    /// on its active tag, pinned (bug.n's "pin" -- visible/tiled on every tag regardless of its
    /// own TagIndex, but not across monitors), or every tag is while
    /// <see cref="Monitor.IsViewingAllTags"/> (dwm's view(~0)). Pinned windows never cross
    /// monitors -- MonitorIndex must already match.</summary>
    internal static bool IsVisibleOn(ManagedWindow w, Monitor monitor, int monitorIndex) =>
        w.MonitorIndex == monitorIndex && (monitor.IsViewingAllTags || w.TagIndex == monitor.ActiveTagIndex || w.IsPinned);

    /// <summary>Pins/unpins the focused window so it stays visible across every tag switch on its
    /// own monitor, tiled alongside whatever tag is currently active there (bug.n's "pin").</summary>
    public void TogglePinned()
    {
        ManagedWindow? window = Find(FocusedHandle);
        if (window is null)
            return;
        window.IsPinned = !window.IsPinned;

        Monitor monitor = _monitors[window.MonitorIndex];
        // Unpinning while away from the window's own tag: it was only visible by virtue of being
        // pinned, so it needs to actually disappear now, not just stop being tiled -- unless
        // we're viewing all tags, in which case everything stays visible regardless.
        bool hidden = !window.IsPinned && !monitor.IsViewingAllTags && window.TagIndex != monitor.ActiveTagIndex;
        if (hidden)
        {
            HideForTag(window.Handle);
        }

        Arrange();

        if (hidden)
            FocusSomethingOnCurrentMonitor();
    }

    /// <summary>Views the tag <paramref name="delta"/> positions away (wrapping), e.g. dwm's/bug.n's shiftview.</summary>
    public void ShiftView(int delta) => ActivateTag(((CurrentMonitor.ActiveTagIndex + delta) % TagCount + TagCount) % TagCount);

    /// <summary>Switches back to whichever tag was active before the current one on this monitor
    /// (dwm's/bug.n's "view previous"). A no-op the very first time, before any tag switch has happened.</summary>
    public void ToggleLastTag() => ActivateTag(CurrentMonitor.PreviousTagIndex);

    /// <summary>dwm's view(~0): shows every tag's windows on the current monitor together instead
    /// of just the active tag's. Switching to any specific tag (ActivateTag) exits this again.</summary>
    public void ViewAllTags()
    {
        Monitor monitor = CurrentMonitor;
        int monitorIndex = CurrentMonitorIndex;
        if (monitor.IsViewingAllTags)
            return;
        monitor.IsViewingAllTags = true;

        foreach (ManagedWindow w in _windows)
        {
            if (w.MonitorIndex == monitorIndex && w.TagIndex != monitor.ActiveTagIndex && !w.IsPinned && !w.IsHiddenByApp)
            {
                _hiddenByWtile.Remove(w.Handle);
                ShowManagedWindow(w.Handle);
            }
        }

        Arrange();
        Changed?.Invoke();
    }

    /// <summary>Switches the current monitor's visible tag: hides windows that shouldn't be
    /// visible anymore, shows ones that should, arranges the new set. Also exits view-all-tags
    /// mode on this monitor if it was active. Other monitors are untouched.</summary>
    public void ActivateTag(int tagIndex)
    {
        if (tagIndex < 0 || tagIndex >= TagCount)
            return;
        Monitor monitor = CurrentMonitor;
        int monitorIndex = CurrentMonitorIndex;
        if (tagIndex == monitor.ActiveTagIndex && !monitor.IsViewingAllTags)
            return;

        bool wasViewingAll = monitor.IsViewingAllTags;
        monitor.IsViewingAllTags = false;
        int previous = monitor.ActiveTagIndex;
        monitor.PreviousTagIndex = previous;
        monitor.ActiveTagIndex = tagIndex;

        ManagedWindow? previouslyFocused = Find(FocusedHandle);

        foreach (ManagedWindow w in _windows)
        {
            if (w.MonitorIndex != monitorIndex || w.IsHiddenByApp)
                continue;

            bool wasVisible = wasViewingAll || w.TagIndex == previous || w.IsPinned;
            bool shouldBeVisible = w.TagIndex == tagIndex || w.IsPinned;

            if (wasVisible && !shouldBeVisible)
            {
                HideForTag(w.Handle);
            }
            else if (!wasVisible && shouldBeVisible)
            {
                _hiddenByWtile.Remove(w.Handle);
                ShowManagedWindow(w.Handle);
            }
        }

        Arrange();

        // dwm's view(): landing on a tag focuses something there rather than leaving Windows to
        // pick whatever it wants once the old focus target gets hidden -- unless the
        // previously-focused window is still visible here (e.g. it's pinned), in which case it
        // keeps focus untouched.
        bool previousStillVisible = previouslyFocused is not null && IsVisibleOn(previouslyFocused, monitor, monitorIndex);
        if (!previousStillVisible)
            FocusSomethingOnCurrentMonitor();

        Changed?.Invoke();
    }

    /// <summary>Sets which monitor hotkey commands target, without touching Win32 focus -- used
    /// by a bar tag-click on a non-current monitor (dwm-style: clicking a tag on another
    /// monitor's bar selects that monitor first, then switches its tag).</summary>
    public void SelectMonitor(int monitorIndex)
    {
        if (monitorIndex >= 0 && monitorIndex < _monitors.Count)
            CurrentMonitorIndex = monitorIndex;
    }

    /// <summary>dwm's focusmon: switches which monitor hotkey commands target, wrapping around,
    /// and moves real Win32 focus to whatever's tiled there (if anything).</summary>
    public void FocusMonitor(int delta)
    {
        if (_monitors.Count < 2)
            return;
        CurrentMonitorIndex = ((CurrentMonitorIndex + delta) % _monitors.Count + _monitors.Count) % _monitors.Count;

        List<ManagedWindow> tiled = TiledWindowsOnCurrentMonitor();
        if (tiled.Count > 0)
            WindowInspector.ForceSetForegroundWindow(tiled[0].Handle);

        Changed?.Invoke();
    }

    /// <summary>dwm's tagmon: moves the focused window to the monitor <paramref name="delta"/>
    /// away, dropping it onto that monitor's currently active tag (unpinning it first, same as
    /// move-window-to-tag).</summary>
    public void MoveWindowToMonitor(int delta)
    {
        if (_monitors.Count < 2)
            return;
        ManagedWindow? window = Find(FocusedHandle);
        if (window is null)
            return;

        int targetIndex = ((window.MonitorIndex + delta) % _monitors.Count + _monitors.Count) % _monitors.Count;
        if (targetIndex == window.MonitorIndex)
            return;

        Monitor target = _monitors[targetIndex];
        window.IsPinned = false;
        window.MonitorIndex = targetIndex;
        window.TagIndex = target.ActiveTagIndex;
        _hiddenByWtile.Remove(window.Handle);
        ShowManagedWindow(window.Handle);

        CurrentMonitorIndex = targetIndex;
        Arrange();
    }

    private void TryAdd(HWND hwnd, bool arrange)
    {
        if (Find(hwnd) is not null)
            return; // idempotent: a single user action can fire several hook events for one window

        WindowSnapshot snapshot = WindowInspector.Describe(hwnd);
        // Unconditional (not just !snapshot.IsVisible): a visible-but-still-stripped titlebar
        // survivor from a crashed session needs its style recovered too, not just an OS-hidden one.
        TryRecoverHidden(hwnd, ref snapshot);

        if (!WindowFilter.IsManageable(snapshot))
        {
            // Only titled windows -- most filtered-out windows are untitled shell/helper surfaces
            // and would otherwise drown this out. Diagnoses "app X doesn't tile" reports: shows
            // exactly which check rejected it instead of guessing.
            if (!string.IsNullOrWhiteSpace(snapshot.Title))
            {
                Console.WriteLine($"[filter] Skipped '{snapshot.Title}' (class={snapshot.ClassName}) -- "
                    + $"visible={snapshot.IsVisible} topLevel={snapshot.IsTopLevel} hasOwner={snapshot.HasOwner} "
                    + $"toolWindow={snapshot.IsToolWindow} appWindow={snapshot.IsAppWindow} cloaked={snapshot.IsCloaked}");
            }
            return;
        }

        // Resolved once here and shared by the blacklist and tag rules below -- the only
        // per-window syscall on this path, and only paid when some rule actually reads it.
        string processName = _rulesNeedProcessName && WindowInspector.TryGetProcessName(hwnd, out string name) ? name : "";

        if (_blacklist.Count > 0 && WindowBlacklist.IsBlacklisted(_blacklist, processName, snapshot.ClassName, snapshot.Title))
        {
            Console.WriteLine($"[blacklist] Skipped '{snapshot.Title}' (process='{processName}', class='{snapshot.ClassName}')");
            return;
        }

        CompiledTagRule? tagRule = null;
        if (_tagRules.Count > 0 && WindowTagRules.TryResolve(_tagRules, processName, snapshot.ClassName, snapshot.Title, out CompiledTagRule matched))
        {
            tagRule = matched;
            Console.WriteLine($"[tag-rule] '{snapshot.Title}' (process='{processName}', class='{snapshot.ClassName}') -> "
                + (matched.MonitorIndex is int m ? $"monitor {m + 1} " : "") + $"tag {matched.TagIndex + 1}");
        }

        // A rule's monitor is clamped rather than rejected (same as a saved monitor index in
        // ApplySavedState): the config can't know the monitor count, and "monitor 2" on a
        // laptop that's currently undocked should mean the one screen there is, not nothing.
        int monitorIndex = tagRule?.MonitorIndex is int ruleMonitor
            ? Math.Clamp(ruleMonitor, 0, _monitors.Count - 1)
            : ResolveMonitorIndex(hwnd);
        Monitor monitor = _monitors[monitorIndex];

        var window = new ManagedWindow(hwnd)
        {
            Title = snapshot.Title,
            ClassName = snapshot.ClassName,
            MonitorIndex = monitorIndex,
            TagIndex = tagRule?.TagIndex ?? monitor.ActiveTagIndex,
            OriginalStyle = WindowInspector.GetStyle(hwnd),
            IsMinimized = PInvoke.IsIconic(hwnd),
        };
        Console.WriteLine($"[manage] '{window.Title}' (class='{window.ClassName}')");
        if (NewIsMaster)
        {
            _windows.Insert(0, window); // dwm-style: a new window becomes master
        }
        else
        {
            // dwm's attachaside: leave the current master (if any) where it is and attach the
            // new window right after it instead, so it doesn't jump to master on open.
            int masterIndex = _windows.FindIndex(w => w.MonitorIndex == window.MonitorIndex && w.TagIndex == window.TagIndex && !w.IsFloating);
            _windows.Insert(masterIndex < 0 ? 0 : masterIndex + 1, window);
        }
        if (HideTitlebars && !IsTitlebarHideExempt(window.ClassName))
            WindowInspector.SetTitlebarHidden(hwnd, window.OriginalStyle, hidden: true);

        if (tagRule is not null && !IsVisibleOn(window, monitor, monitorIndex))
        {
            // The rule put it on a tag other than the one being viewed on its monitor (a
            // rule-chosen monitor needs no extra handling: a window is only ever positioned by
            // Arrange, which lays it out on whatever monitor MonitorIndex says). Follow
            // only on a live show event (arrange: true) -- never during Seed() at startup, where
            // every pre-existing mapped window would otherwise flip the view in turn (and any
            // remembered active tag gets applied right after anyway). ActivateTag does the rest:
            // hides the old tag's windows, arranges, and focuses the top of the stack, which is
            // this window since it was just inserted at index 0.
            if (tagRule.Follow && arrange)
            {
                SelectMonitor(monitorIndex);
                ActivateTag(tagRule.TagIndex);
                return;
            }

            // Otherwise it waits on its tag, same show/hide bookkeeping as MoveWindowToTag.
            HideForTag(hwnd);
        }

        if (arrange)
        {
            Arrange();

            // dwm's manage() ends with focus(c): a brand-new window becomes master and should
            // take real keyboard focus, not just Wtile's FocusedHandle bookkeeping. Leaving this
            // to the app's own self-activation (the usual way a freshly created window becomes
            // foreground) races against the Arrange() call just above repositioning/resizing it --
            // observed live with WezTerm (and intermittently elsewhere): the window reads as
            // foreground and gets Wtile's focus border, but keeps routing keystrokes to whatever
            // previously had focus, until something else (e.g. a tag switch) happens to call
            // ForceSetForegroundWindow and it sticks. Doing the same AttachThreadInput+SetFocus
            // dance here, after arranging rather than racing it, closes that window. Skipped when
            // the window just got hidden for its own tag above -- nothing to focus yet.
            if (IsVisibleOn(window, monitor, monitorIndex))
                WindowInspector.ForceSetForegroundWindow(hwnd);
        }
    }

    /// <summary>A window Wtile itself hid for a tag switch (SW_HIDE), or stripped of its titlebar
    /// (hideTitlebars), stays that way forever if Wtile never gets the chance to undo it -- killed
    /// via Task Manager, crashed, or the PC lost power. Nothing else in Windows will ever call
    /// ShowWindow/restore GWL_STYLE on it, and WindowFilter.IsManageable rejects invisible windows
    /// outright, so a fresh Wtile instance would otherwise either never see a hidden one again
    /// (still running, as far as Windows is concerned, but permanently untiled and unreachable --
    /// no tag, no taskbar button, gone) or, for a visible-but-stripped one, silently adopt its
    /// already-borderless style as the new "original," losing the real one for good. Recognized
    /// here, during Seed() only, by matching against the previous session's state.json the same
    /// way ApplySavedState does (process name + window class): only ever touches a window that
    /// Wtile's own saved state says it was actively managing, never some unrelated window that
    /// happens to share a class -- e.g. an app's own background helper window it deliberately
    /// keeps hidden must not get force-shown just because state.json remembers a same-class window
    /// from a previous run.</summary>
    private void TryRecoverHidden(HWND hwnd, ref WindowSnapshot snapshot)
    {
        if (_recoverySignatures is not { Count: > 0 })
            return;

        // Check manageability as if it were visible before touching anything -- a window that
        // wouldn't qualify anyway (wrong class, owned, cloaked, ...) is left exactly as it is.
        WindowSnapshot asVisible = snapshot with { IsVisible = true };
        if (!WindowFilter.IsManageable(asVisible))
            return;

        if (!WindowInspector.TryGetProcessName(hwnd, out string processName) || processName.Length == 0)
            return;

        string className = snapshot.ClassName;
        int index = _recoverySignatures.FindIndex(s => s.ProcessName == processName && s.ClassName == className);
        if (index < 0)
            return;
        (_, _, int originalStyle, bool? wasHiddenByWtile) = _recoverySignatures[index];
        _recoverySignatures.RemoveAt(index);

        // Always restore the true original style, whether or not this window was also OS-hidden --
        // a visible hideTitlebars survivor needs this just as much as a hidden one.
        WindowInspector.SetTitlebarHidden(hwnd, originalStyle, hidden: false);

        if (!snapshot.IsVisible && wasHiddenByWtile != false) // an app that hid itself stays hidden
        {
            Console.WriteLine($"[recover] Un-hiding '{snapshot.Title}' (process='{processName}', class='{snapshot.ClassName}') -- "
                + "left OS-hidden by a previous run that didn't exit cleanly.");
            ShowManagedWindow(hwnd);
            snapshot = asVisible;
        }
    }

    private int ResolveMonitorIndex(HWND hwnd)
    {
        HMONITOR handle = WindowInspector.GetMonitorForWindow(hwnd);
        int index = _monitors.FindIndex(m => m.Handle == handle);
        return index >= 0 ? index : CurrentMonitorIndex;
    }

    private bool Remove(HWND hwnd)
    {
        int index = _windows.FindIndex(w => w.Handle == hwnd);
        if (index < 0)
            return false;
        _windows.RemoveAt(index);
        return true;
    }

    private ManagedWindow? Find(HWND hwnd) => _windows.Find(w => w.Handle == hwnd);

    /// <summary>Re-tiles every monitor against its own current geometry and active tag. Called
    /// after any state change (window add/remove/move, tag switch, config reload, manual
    /// refresh) -- always picks up the current screen size per monitor, so a resolution change
    /// is corrected the next time anything triggers an arrange (e.g. the "reload" command).</summary>
    public void Arrange()
    {
        for (int i = 0; i < _monitors.Count; i++)
            ArrangeMonitor(i);
        Changed?.Invoke();
    }

    private void ArrangeMonitor(int monitorIndex)
    {
        Monitor monitor = _monitors[monitorIndex];
        List<ManagedWindow> tiled = TiledWindowsOn(monitor, monitorIndex);
        if (tiled.Count == 0)
            return;

        Tag activeTag = monitor.Tags[monitor.ActiveTagIndex];
        if (!_layouts.TryGet(activeTag.LayoutName, out ILayout layout))
        {
            Console.WriteLine($"[layout] Unknown layout '{activeTag.LayoutName}' for tag {monitor.ActiveTagIndex + 1} on monitor {monitorIndex + 1}; skipping arrange.");
            return;
        }

        LayoutRect workArea = IsTaskbarHidden
            ? WindowInspector.GetMonitorBounds(monitor.Handle)
            : WindowInspector.GetMonitorWorkArea(monitor.Handle);

        // A monitor whose handle no longer resolves reports an empty rect -- which is what every
        // HMONITOR does after the display configuration changed under us (waking from sleep is
        // the common one: the old monitor objects are torn down and GetMonitorInfo starts failing
        // on the handles enumerated at startup). Tiling into that rect would pack every window on
        // this monitor into a 0x0 box at the virtual-desktop origin -- the top-left corner -- and
        // every later arrange would put them right back there. Leave them exactly where they are
        // instead; RefreshMonitors re-binds the handle and re-arranges once the display is back.
        if (workArea.IsEmpty)
        {
            if (!monitor.ReportedNoGeometry)
            {
                monitor.ReportedNoGeometry = true;
                Console.WriteLine($"[arrange] Monitor {monitorIndex + 1} reports no usable geometry (display asleep or reconfigured); press reload once the display is back to recover.");
            }
            return;
        }
        monitor.ReportedNoGeometry = false;

        workArea = workArea with
        {
            Y = workArea.Y + monitor.ReservedTopInset,
            Height = workArea.Height - monitor.ReservedTopInset - monitor.ReservedBottomInset,
        };
        if (workArea.IsEmpty)
            return; // bar insets swallowed the entire work area; nothing sane to lay out
        IReadOnlyList<LayoutRect> rects = layout.Arrange(new LayoutContext(workArea, tiled.Count, activeTag.LayoutParams));

        bool anyFailed = false;
        for (int i = 0; i < tiled.Count; i++)
        {
            ManagedWindow window = tiled[i];
            HWND handle = window.Handle;
            LayoutRect r = rects[i];

            // Some apps ignore SetWindowPos while maximized; clear that state first.
            if (PInvoke.IsZoomed(handle))
                PInvoke.ShowWindow(handle, SHOW_WINDOW_CMD.SW_RESTORE);

            // Compensate for the invisible resize border (see GetInvisibleBorderInsets) so the
            // window's *visible* bounds match the layout rect exactly, not its outer window rect.
            (int insetLeft, int insetTop, int insetRight, int insetBottom) = WindowInspector.GetInvisibleBorderInsets(handle);
            bool moved = PInvoke.SetWindowPos(
                handle, HWND.Null,
                r.X - insetLeft, r.Y - insetTop, r.Width + insetLeft + insetRight, r.Height + insetTop + insetBottom,
                SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER);

            if (!moved)
            {
                // Most commonly an elevated window: Wtile (running non-elevated) isn't allowed to
                // reposition a higher-integrity-level window (UIPI). Left tiled, it would
                // permanently occupy a slot in the layout it can never actually be moved into --
                // an invisible gap warping every other window's rect around it forever. Float it
                // instead: TiledWindowsOn excludes floating windows, so it stops being counted
                // (its own on-screen rect is simply left wherever it already was).
                Console.WriteLine($"[arrange] Failed to reposition '{window.Title}' (class='{window.ClassName}') -- "
                    + "likely running elevated; run Wtile as Administrator to tile elevated windows too. Floating it instead.");
                window.IsFloating = true;
                anyFailed = true;
            }
        }

        // Previously used BeginDeferWindowPos/DeferWindowPos/EndDeferWindowPos to move every
        // tiled window as one atomic, flicker-free batch -- but a single DeferWindowPos failure
        // (see above) invalidates the whole batch handle for the rest of the loop with
        // undocumented partial-failure semantics, silently leaving every window after the failure
        // un-arranged. Plain per-window SetWindowPos isolates one window's failure from the rest,
        // and DWM's own compositing already avoids visible tearing between separate calls on
        // modern Windows, so the batching bought little here for what it cost in fragility.
        if (anyFailed)
            ArrangeMonitor(monitorIndex); // recompute without the now-floating window(s) taking a slot
    }
}
