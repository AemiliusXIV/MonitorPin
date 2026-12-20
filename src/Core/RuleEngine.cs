using MonitorPin.Diagnostics;
using MonitorPin.Interop;
using MonitorPin.Monitors;
using MonitorPin.Rules;

namespace MonitorPin.Core;

/// <summary>
/// Ties window events to rules. On an eligible window it finds a matching rule
/// and applies it, then re-applies on a short schedule to beat apps that set
/// their own geometry a moment after showing. Each window is placed once; after
/// that it's the user's to move.
/// </summary>
public sealed class RuleEngine
{
    // Re-apply offsets after the initial placement. Empirical; tune per app.
    private static readonly int[] ReapplyDelaysMs = { 150, 500, 1200 };

    // "Try harder" schedule for apps that keep repositioning themselves.
    private static readonly int[] AggressiveDelaysMs = { 150, 400, 800, 1500, 2500, 4000, 6000 };

    // Another look at a window that didn't qualify when it appeared: plenty of apps
    // set their title late, or show a splash screen first.
    private static readonly int[] RetryDelaysMs = { 300, 1000, 2500, 5000 };

    // When to check that a placed app is drawing in the right spot. Runs well past
    // the placement passes: at sign-in an app can take many seconds to start drawing.
    private static readonly int[] SurfaceCheckDelaysMs = Enumerable.Range(1, 30).Select(s => s * 1000).ToArray();

    private readonly RuleStore _store;
    private readonly MonitorCatalog _catalog;

    // Windows we've dealt with. The process id is there because handles get reused.
    private readonly Dictionary<IntPtr, (uint Pid, Rule Rule)> _placed = new();
    private readonly Dictionary<IntPtr, uint> _retried = new();

    // One queue per window. A busy app can hold up a move for a second or more, and
    // that must not freeze the tray and the hotkeys.
    private readonly Dictionary<IntPtr, Task> _moves = new();

    private SynchronizationContext? _ui;
    private readonly List<System.Threading.Timer> _pending = new();

    public RuleEngine(RuleStore store, MonitorCatalog catalog)
    {
        _store = store;
        _catalog = catalog;
    }

    /// <summary>Give the engine the UI context so re-apply timers marshal back to it.</summary>
    public void CaptureUiContext(SynchronizationContext ui) => _ui = ui;

    public void OnWindowEvent(IntPtr hwnd, uint eventType)
    {
        if (!_store.Config.Enabled) return;

        if (IsPlaced(hwnd))
        {
            // Catches one that went wrong after the timed checks had finished.
            CheckSurface(hwnd);
            return;
        }

        uint pid = WindowController.GetProcessId(hwnd);
        if (TryPlace(hwnd, $"event 0x{eventType:X}")) return;
        if (!MayQualifyLater(hwnd) || (_retried.TryGetValue(hwnd, out uint seen) && seen == pid)) return;

        _retried[hwnd] = pid;
        RunLater(RetryDelaysMs, () =>
        {
            if (_store.Config.Enabled && !IsPlaced(hwnd) && WindowController.IsEligibleTopLevel(hwnd))
                TryPlace(hwnd, "retry");
        });
    }

    private bool TryPlace(IntPtr hwnd, string why)
    {
        var rule = MatchRule(hwnd);
        if (rule == null || !Fits(hwnd, rule) || IsExtraWindow(hwnd, rule)) return false;

        Log.Line($"[{why}] match {Log.Win(WindowController.GetProcessName(hwnd), WindowController.GetTitle(hwnd))} -> rule '{rule.Process}'");
        Place(hwnd, rule, TargetFor(hwnd, rule, opening: true), rule.ForceForeground);
        return true;
    }

    private void Place(IntPtr hwnd, Rule rule, MonitorMatch target, bool bringToFront)
    {
        _placed[hwnd] = (WindowController.GetProcessId(hwnd), rule);
        Prune();

        QueueApply(hwnd, rule, target, bringToFront, isReapply: false);
        RunLater(rule.Aggressive ? AggressiveDelaysMs : ReapplyDelaysMs, () =>
        {
            if (NativeMethods.IsWindow(hwnd) && MatchRule(hwnd) == rule)
                QueueApply(hwnd, rule, target, bringToFront: false, isReapply: true);
        });
        WatchSurface(hwnd);
    }

    /// <summary>
    /// Apply rules to every currently-open window: "Apply now", and the sweep at
    /// startup. Neither brings anything forward; that is about how an app opens, and
    /// several such rules would fight each other for the focus.
    /// </summary>
    public int ApplyToAllOpenWindows(bool startup)
    {
        int matched = 0;
        string tag = startup ? "sweep" : "apply-now";
        NativeMethods.EnumWindows((h, _) =>
        {
            if (!WindowController.IsEligibleTopLevel(h)) return true;
            var rule = MatchRule(h);
            if (rule == null || !Fits(h, rule) || (startup && IsExtraWindow(h, rule))) return true;

            Log.Line($"[{tag}] {Log.Win(WindowController.GetProcessName(h), WindowController.GetTitle(h))} -> rule '{rule.Process}'");
            Place(h, rule, TargetFor(h, rule, opening: false), bringToFront: false);
            matched++;
            return true;
        }, IntPtr.Zero);
        Log.Line($"[{tag}] matched {matched} window(s)");
        return matched;
    }

    private bool IsPlaced(IntPtr hwnd)
        => _placed.TryGetValue(hwnd, out var p) && p.Pid == WindowController.GetProcessId(hwnd);

    /// <summary>For "only the first window" rules: is the app's first one still open?</summary>
    private bool IsExtraWindow(IntPtr hwnd, Rule rule)
    {
        if (rule.ApplyTo != ApplyScope.FirstWindow) return false;
        uint pid = WindowController.GetProcessId(hwnd);
        return _placed.Any(p => p.Key != hwnd && p.Value.Pid == pid && p.Value.Rule == rule
            && NativeMethods.IsWindowVisible(p.Key) && WindowController.GetProcessId(p.Key) == pid);
    }

    /// <summary>
    /// Leave secondary windows alone. A rule for a browser shouldn't maximize the
    /// little sign-in pop-up it opens, and a fixed-size window can't be maximized
    /// at all, so forcing it would just look broken.
    /// </summary>
    private static bool Fits(IntPtr hwnd, Rule rule)
        => !WindowController.IsOwnedPopup(hwnd)
           && (rule.State != TargetState.Maximized || WindowController.CanMaximize(hwnd));

    private bool MayQualifyLater(IntPtr hwnd)
    {
        if (WindowController.IsOwnedPopup(hwnd)) return false;
        string proc = WindowController.GetProcessName(hwnd);
        return _store.Config.Rules.Any(r => r.Enabled
            && proc.Equals(r.NormalizedProcess(), StringComparison.OrdinalIgnoreCase));
    }

    private Rule? MatchRule(IntPtr hwnd)
    {
        string proc = WindowController.GetProcessName(hwnd);
        if (string.IsNullOrEmpty(proc)) return null;
        string title = WindowController.GetTitle(hwnd);

        foreach (var rule in _store.Config.Rules)
        {
            if (!rule.Enabled) continue;
            if (!proc.Equals(rule.NormalizedProcess(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(rule.TitleContains) &&
                title.IndexOf(rule.TitleContains, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            return rule;
        }
        return null;
    }

    /// <summary>
    /// Pin "where my mouse is" down to one screen up front, or the re-apply passes
    /// would drag the window along as the mouse moves. A window that was already open
    /// stays on the screen it's on.
    /// </summary>
    private MonitorMatch TargetFor(IntPtr hwnd, Rule rule, bool opening)
    {
        if (rule.Monitor.Mode != MonitorMatchMode.Cursor) return rule.Monitor;
        var entry = opening ? _catalog.FromCursor() : _catalog.FromWindow(hwnd);
        return entry == null ? rule.Monitor : new MonitorMatch { HardwareKey = entry.HardwareKey };
    }

    private void QueueApply(IntPtr hwnd, Rule rule, MonitorMatch target, bool bringToFront, bool isReapply)
    {
        var mon = _catalog.Resolve(target);
        if (mon == null)
        {
            _catalog.Refresh();
            mon = _catalog.Resolve(target);
            if (mon == null)
            {
                if (!isReapply) Log.Line($"[apply] rule '{rule.Process}': target monitor not found, skipped");
                return;
            }
        }

        var state = rule.State;
        var size = rule.Size;
        var previous = _moves.TryGetValue(hwnd, out var running) ? running : Task.CompletedTask;
        _moves[hwnd] = previous.ContinueWith(_ =>
        {
            bool changed = WindowController.Apply(hwnd, mon, state, size, bringToFront);
            if (changed)
                Log.Line($"[apply] rule '{rule.Process}' -> {mon.Label} [{state}] fg={bringToFront}");
            else if (!isReapply)
                Log.Line($"[apply] rule '{rule.Process}': already correct, left as-is");
        }, TaskScheduler.Default);
    }

    private static void CheckSurface(IntPtr hwnd)
    {
        if (WindowController.RealignSurface(hwnd))
            Log.Line($"[surface] {WindowController.GetProcessName(hwnd)} was drawing out of place, realigned");
    }

    /// <summary>Keep an eye on a window we just moved, see <see cref="WindowController.RealignSurface"/>.</summary>
    public void WatchSurface(IntPtr hwnd) => RunLater(SurfaceCheckDelaysMs, () => CheckSurface(hwnd));

    private void RunLater(int[] delaysMs, Action action)
    {
        foreach (int delay in delaysMs)
        {
            System.Threading.Timer? t = null;
            t = new System.Threading.Timer(_ =>
            {
                void Run()
                {
                    action();
                    lock (_pending) { _pending.Remove(t!); }
                    t!.Dispose();
                }
                if (_ui != null) _ui.Post(_ => Run(), null);
                else Run();
            }, null, delay, System.Threading.Timeout.Infinite);
            lock (_pending) { _pending.Add(t); }
        }
    }

    private void Prune()
    {
        if (_placed.Count + _retried.Count < 128) return;
        foreach (var h in _placed.Keys.Where(h => !NativeMethods.IsWindow(h)).ToList()) _placed.Remove(h);
        foreach (var h in _retried.Keys.Where(h => !NativeMethods.IsWindow(h)).ToList()) _retried.Remove(h);
        foreach (var h in _moves.Where(m => m.Value.IsCompleted).Select(m => m.Key).ToList()) _moves.Remove(h);
    }
}
