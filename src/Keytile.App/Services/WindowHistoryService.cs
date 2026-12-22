using Keytile.App.Models;

namespace Keytile.App.Services;

public readonly record struct WindowStateSnapshot(
    PixelRect VisibleBounds,
    bool WasMaximized,
    nint MonitorHandle);

/// <summary>
/// Thread-safe bounded per-HWND Undo history stack + directional split cycle tracker (v1.2).
/// </summary>
public sealed class WindowHistoryService
{
    public const int MaxDepthPerHwnd = 10;
    public const int MaxTrackedHwnds = 64;
    public static readonly TimeSpan CycleRepeatWindow = TimeSpan.FromSeconds(2.5);

    private readonly object _sync = new();
    private readonly Dictionary<nint, LinkedList<WindowStateSnapshot>> _undoStacks = [];
    private readonly LinkedList<nint> _lruHwnds = [];
    private readonly Dictionary<nint, (SplitPresetId Triggered, SplitPresetId Applied, DateTimeOffset AtUtc)> _cycleStates = [];

    private static readonly Dictionary<SplitPresetId, SplitPresetId[]> CycleChains = new()
    {
        [SplitPresetId.HalfLeft] = [SplitPresetId.HalfLeft, SplitPresetId.ThirdLeft, SplitPresetId.TwoThirdsLeft],
        [SplitPresetId.HalfRight] = [SplitPresetId.HalfRight, SplitPresetId.ThirdRight, SplitPresetId.TwoThirdsRight],
        [SplitPresetId.ThirdLeft] = [SplitPresetId.ThirdLeft, SplitPresetId.TwoThirdsLeft, SplitPresetId.HalfLeft],
        [SplitPresetId.ThirdRight] = [SplitPresetId.ThirdRight, SplitPresetId.TwoThirdsRight, SplitPresetId.HalfRight],
        [SplitPresetId.HalfTop] = [SplitPresetId.HalfTop, SplitPresetId.QuarterTopLeft, SplitPresetId.QuarterTopRight],
        [SplitPresetId.HalfBottom] = [SplitPresetId.HalfBottom, SplitPresetId.QuarterBottomLeft, SplitPresetId.QuarterBottomRight]
    };

    public void RecordSnapshot(nint hwnd, WindowStateSnapshot snapshot)
    {
        if (hwnd == 0 || snapshot.VisibleBounds.IsEmpty)
            return;

        lock (_sync)
        {
            if (!_undoStacks.TryGetValue(hwnd, out var stack))
            {
                if (_undoStacks.Count >= MaxTrackedHwnds && _lruHwnds.First is not null)
                {
                    nint oldest = _lruHwnds.First.Value;
                    _lruHwnds.RemoveFirst();
                    _undoStacks.Remove(oldest);
                    _cycleStates.Remove(oldest);
                }

                stack = new LinkedList<WindowStateSnapshot>();
                _undoStacks[hwnd] = stack;
                _lruHwnds.AddLast(hwnd);
            }
            else
            {
                _lruHwnds.Remove(hwnd);
                _lruHwnds.AddLast(hwnd);
            }

            // Skip recording duplicate consecutive identical snapshot
            if (stack.Last is not null &&
                stack.Last.Value.WasMaximized == snapshot.WasMaximized &&
                stack.Last.Value.VisibleBounds.EqualsWithinTolerance(snapshot.VisibleBounds, 1))
            {
                return;
            }

            stack.AddLast(snapshot);
            while (stack.Count > MaxDepthPerHwnd)
                stack.RemoveFirst();
        }
    }

    public bool TryPopUndo(nint hwnd, out WindowStateSnapshot snapshot)
    {
        lock (_sync)
        {
            if (_undoStacks.TryGetValue(hwnd, out var stack) && stack.Last is not null)
            {
                snapshot = stack.Last.Value;
                stack.RemoveLast();
                _cycleStates.Remove(hwnd);
                return true;
            }
        }

        snapshot = default;
        return false;
    }

    public SplitPresetId ResolveCyclePreset(
        nint hwnd,
        SplitPresetId triggeredPreset,
        bool enableCycle,
        DateTimeOffset utcNow)
    {
        lock (_sync)
        {
            if (!enableCycle || !CycleChains.TryGetValue(triggeredPreset, out var chain))
            {
                _cycleStates[hwnd] = (triggeredPreset, triggeredPreset, utcNow);
                return triggeredPreset;
            }

            if (_cycleStates.TryGetValue(hwnd, out var prev) &&
                prev.Triggered == triggeredPreset &&
                (utcNow - prev.AtUtc) <= CycleRepeatWindow)
            {
                int idx = Array.IndexOf(chain, prev.Applied);
                var next = chain[(idx + 1) % chain.Length];
                _cycleStates[hwnd] = (triggeredPreset, next, utcNow);
                return next;
            }

            _cycleStates[hwnd] = (triggeredPreset, triggeredPreset, utcNow);
            return triggeredPreset;
        }
    }

    public void ResetCycle(nint hwnd)
    {
        lock (_sync)
        {
            _cycleStates.Remove(hwnd);
        }
    }
}
