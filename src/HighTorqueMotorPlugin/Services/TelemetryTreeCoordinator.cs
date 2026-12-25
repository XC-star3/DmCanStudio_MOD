using System.Collections.Concurrent;
using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Services;

public sealed record TelemetryNodeScheduleSnapshot(
    byte MotorId,
    string TopNodeName,
    bool IsExpanded,
    double FrequencyHz,
    bool HasPlottedLeaves,
    bool IsAutoPaused,
    string? LastError,
    DateTimeOffset? LastUpdatedAt);

/// <summary>
/// On-demand scheduler for HighTorque telemetry tree (tel.*) top-level structs.
/// Matches ht_motor_debug_pro win_main._coordinator_loop:
///   - Only polls a top-level tel node when it is expanded OR has a plotted leaf.
///   - Supports per-node update frequency (1..50 Hz).
///   - Auto-pauses a node after consecutive failures without tearing down the rest of the tree.
///   - Persists UI expand/frequency/plot state in the business layer across view re-mounts.
/// </summary>
public sealed class TelemetryTreeCoordinator : IAsyncDisposable
{
    public const double DefaultFrequencyHz = 5.0;
    public const int MaxConsecutiveFailures = 3;
    public static readonly double[] FrequencyOptions = [1, 2, 5, 10, 20, 50];

    private readonly object _lock = new();
    private readonly HashSet<(byte MotorId, string TopNode)> _expanded = [];
    private readonly Dictionary<(byte MotorId, string TopNode), double> _freqHz = [];
    private readonly Dictionary<(byte MotorId, string TopNode), DateTimeOffset> _lastPoll = [];
    private readonly Dictionary<(byte MotorId, string TopNode), DateTimeOffset> _lastUpdated = [];
    private readonly Dictionary<(byte MotorId, string TopNode), int> _failureCount = [];
    private readonly Dictionary<(byte MotorId, string TopNode), string> _lastError = [];
    private readonly HashSet<(byte MotorId, string TopNode)> _autoPaused = [];
    private readonly HashSet<(byte MotorId, string FullPath)> _plottedPaths = [];

    private readonly Func<byte, string, CancellationToken, Task<MotorTreeNode?>> _refreshSubtree;
    private readonly Action<byte, string, double, DateTimeOffset> _recordPlotValue;
    private readonly Action _onStateChanged;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _enabled = true;

    public TelemetryTreeCoordinator(
        Func<byte, string, CancellationToken, Task<MotorTreeNode?>> refreshSubtree,
        Action<byte, string, double, DateTimeOffset> recordPlotValue,
        Action onStateChanged)
    {
        _refreshSubtree = refreshSubtree;
        _recordPlotValue = recordPlotValue;
        _onStateChanged = onStateChanged;
    }

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            _onStateChanged();
        }
    }

    public bool HasActiveSubscriptions
    {
        get
        {
            lock (_lock)
            {
                return GetActiveTargetsLocked().Count > 0;
            }
        }
    }

    public int ActiveNodeCount
    {
        get
        {
            lock (_lock)
            {
                return GetActiveTargetsLocked().Count;
            }
        }
    }

    public void Start()
    {
        if (_cts is not null) return;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cts = cts;
        _loopTask = Task.Run(() => RunLoopAsync(token));
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var task = Interlocked.Exchange(ref _loopTask, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (task is not null)
            {
                try { await task.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    public void SetExpanded(byte motorId, string topNodeName, bool expanded)
    {
        if (string.IsNullOrWhiteSpace(topNodeName)) return;
        var key = (motorId, topNodeName);
        var changed = false;
        lock (_lock)
        {
            if (expanded)
            {
                changed = _expanded.Add(key);
                _autoPaused.Remove(key);
                _failureCount.Remove(key);
                _lastError.Remove(key);
                _lastPoll.Remove(key); // poll immediately on expand
            }
            else
            {
                changed = _expanded.Remove(key);
            }
        }
        if (changed) _onStateChanged();
    }

    public bool ToggleExpanded(byte motorId, string topNodeName)
    {
        bool nowExpanded;
        lock (_lock)
        {
            var key = (motorId, topNodeName);
            if (_expanded.Contains(key))
            {
                _expanded.Remove(key);
                nowExpanded = false;
            }
            else
            {
                _expanded.Add(key);
                _autoPaused.Remove(key);
                _failureCount.Remove(key);
                _lastError.Remove(key);
                _lastPoll.Remove(key);
                nowExpanded = true;
            }
        }
        _onStateChanged();
        return nowExpanded;
    }

    public bool IsExpanded(byte motorId, string topNodeName)
    {
        lock (_lock) return _expanded.Contains((motorId, topNodeName));
    }

    public void SetNodeFrequency(byte motorId, string topNodeName, double hz)
    {
        var clamped = Math.Clamp(hz, 0.5, 50.0);
        var key = (motorId, topNodeName);
        lock (_lock)
        {
            _freqHz[key] = clamped;
            _autoPaused.Remove(key);
            _failureCount.Remove(key);
            _lastError.Remove(key);
        }
        _onStateChanged();
    }

    public double GetNodeFrequency(byte motorId, string topNodeName)
    {
        lock (_lock)
        {
            return _freqHz.TryGetValue((motorId, topNodeName), out var hz) ? hz : DefaultFrequencyHz;
        }
    }

    public bool TogglePlotPath(byte motorId, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        bool added;
        lock (_lock)
        {
            var key = (motorId, fullPath);
            if (_plottedPaths.Contains(key))
            {
                _plottedPaths.Remove(key);
                added = false;
            }
            else
            {
                _plottedPaths.Add(key);
                added = true;
                if (TryExtractTopNode(fullPath, out var top))
                {
                    var topKey = (motorId, top);
                    _autoPaused.Remove(topKey);
                    _failureCount.Remove(topKey);
                    _lastError.Remove(topKey);
                    _lastPoll.Remove(topKey);
                }
            }
        }
        _onStateChanged();
        return added;
    }

    public void SetPlotPath(byte motorId, string fullPath, bool plotted)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_lock)
        {
            var key = (motorId, fullPath);
            if (plotted)
            {
                _plottedPaths.Add(key);
                if (TryExtractTopNode(fullPath, out var top))
                {
                    var topKey = (motorId, top);
                    _autoPaused.Remove(topKey);
                    _failureCount.Remove(topKey);
                    _lastError.Remove(topKey);
                }
            }
            else
            {
                _plottedPaths.Remove(key);
            }
        }
        _onStateChanged();
    }

    public bool IsPathPlotted(byte motorId, string fullPath)
    {
        lock (_lock) return _plottedPaths.Contains((motorId, fullPath));
    }

    public IReadOnlyList<(byte MotorId, string FullPath)> GetPlottedPaths()
    {
        lock (_lock) return _plottedPaths.OrderBy(x => x.MotorId).ThenBy(x => x.FullPath, StringComparer.Ordinal).ToList();
    }

    public void ResumeNode(byte motorId, string topNodeName)
    {
        var key = (motorId, topNodeName);
        lock (_lock)
        {
            _autoPaused.Remove(key);
            _failureCount.Remove(key);
            _lastError.Remove(key);
            _lastPoll.Remove(key);
        }
        _onStateChanged();
    }

    public void ClearMotor(byte motorId)
    {
        lock (_lock)
        {
            _expanded.RemoveWhere(k => k.MotorId == motorId);
            _autoPaused.RemoveWhere(k => k.MotorId == motorId);
            _plottedPaths.RemoveWhere(k => k.MotorId == motorId);
            foreach (var k in _freqHz.Keys.Where(k => k.MotorId == motorId).ToList()) _freqHz.Remove(k);
            foreach (var k in _lastPoll.Keys.Where(k => k.MotorId == motorId).ToList()) _lastPoll.Remove(k);
            foreach (var k in _lastUpdated.Keys.Where(k => k.MotorId == motorId).ToList()) _lastUpdated.Remove(k);
            foreach (var k in _failureCount.Keys.Where(k => k.MotorId == motorId).ToList()) _failureCount.Remove(k);
            foreach (var k in _lastError.Keys.Where(k => k.MotorId == motorId).ToList()) _lastError.Remove(k);
        }
        _onStateChanged();
    }

    public TelemetryNodeScheduleSnapshot GetNodeSnapshot(byte motorId, string topNodeName)
    {
        var key = (motorId, topNodeName);
        lock (_lock)
        {
            var hasPlot = _plottedPaths.Any(p => p.MotorId == motorId && TryExtractTopNode(p.FullPath, out var top) && top == topNodeName);
            var hz = _freqHz.TryGetValue(key, out var v) ? v : DefaultFrequencyHz;
            _lastError.TryGetValue(key, out var err);
            _lastUpdated.TryGetValue(key, out var updated);
            return new TelemetryNodeScheduleSnapshot(
                motorId,
                topNodeName,
                _expanded.Contains(key),
                hz,
                hasPlot,
                _autoPaused.Contains(key),
                err,
                updated == default ? null : updated);
        }
    }

    public IReadOnlyList<(byte MotorId, string TopNode)> GetExpandedNodes()
    {
        lock (_lock) return _expanded.OrderBy(x => x.MotorId).ThenBy(x => x.TopNode, StringComparer.Ordinal).ToList();
    }

    public Dictionary<string, double> ExportFrequencies()
    {
        lock (_lock)
        {
            return _freqHz.ToDictionary(kv => $"{kv.Key.MotorId}:{kv.Key.TopNode}", kv => kv.Value, StringComparer.Ordinal);
        }
    }

    public void RestoreState(
        IEnumerable<(byte MotorId, string TopNode)>? expanded,
        IEnumerable<(byte MotorId, string FullPath)>? plotted,
        IDictionary<string, double>? frequencies)
    {
        lock (_lock)
        {
            _expanded.Clear();
            _plottedPaths.Clear();
            _freqHz.Clear();
            _autoPaused.Clear();
            _failureCount.Clear();
            _lastError.Clear();
            _lastPoll.Clear();

            if (expanded is not null)
            {
                foreach (var item in expanded)
                    if (!string.IsNullOrWhiteSpace(item.TopNode)) _expanded.Add(item);
            }
            if (plotted is not null)
            {
                foreach (var item in plotted)
                    if (!string.IsNullOrWhiteSpace(item.FullPath)) _plottedPaths.Add(item);
            }
            if (frequencies is not null)
            {
                foreach (var kv in frequencies)
                {
                    var sep = kv.Key.IndexOf(':');
                    if (sep > 0 && byte.TryParse(kv.Key[..sep], out var mid))
                    {
                        var top = kv.Key[(sep + 1)..];
                        if (!string.IsNullOrWhiteSpace(top))
                            _freqHz[(mid, top)] = Math.Clamp(kv.Value, 0.5, 50.0);
                    }
                }
            }
        }
    }

    public static bool TryExtractTopNode(string fullPath, out string topNode)
    {
        topNode = string.Empty;
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        // Expected format: "tel.<topNode>" or "tel.<topNode>.<child>..."
        var parts = fullPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        if (!parts[0].Equals("tel", StringComparison.OrdinalIgnoreCase)) return false;
        topNode = parts[1];
        return true;
    }

    /// <summary>
    /// Runs one scheduling tick immediately (also callable directly by unit tests).
    /// </summary>
    public async Task<int> RunDueTickAsync(CancellationToken ct)
    {
        if (!_enabled) return 0;

        var now = DateTimeOffset.UtcNow;
        List<(byte MotorId, string TopNode)> due;
        lock (_lock)
        {
            due = [];
            foreach (var target in GetActiveTargetsLocked())
            {
                var hz = _freqHz.TryGetValue(target, out var v) ? v : DefaultFrequencyHz;
                var periodMs = 1000.0 / Math.Clamp(hz, 0.5, 50.0);
                if (!_lastPoll.TryGetValue(target, out var last) || (now - last).TotalMilliseconds >= periodMs)
                {
                    due.Add(target);
                }
            }
        }

        var refreshed = 0;
        foreach (var target in due)
        {
            ct.ThrowIfCancellationRequested();
            var stamp = DateTimeOffset.UtcNow;
            lock (_lock) _lastPoll[target] = stamp;

            try
            {
                var updatedNode = await _refreshSubtree(target.MotorId, target.TopNode, ct).ConfigureAwait(false);
                if (updatedNode is null)
                    continue;

                refreshed++;
                List<string> plottedForTarget;
                lock (_lock)
                {
                    _failureCount.Remove(target);
                    _lastError.Remove(target);
                    _lastUpdated[target] = stamp;
                    plottedForTarget = _plottedPaths
                        .Where(p => p.MotorId == target.MotorId && TryExtractTopNode(p.FullPath, out var top) && top == target.TopNode)
                        .Select(p => p.FullPath)
                        .ToList();
                }

                foreach (var path in plottedForTarget)
                {
                    var leaf = updatedNode.FindByPath(path);
                    if (leaf is not null && TryGetNumericValue(leaf.Value, out var num))
                    {
                        _recordPlotValue(target.MotorId, path, num, stamp);
                    }
                }
                _onStateChanged();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var pausedNow = false;
                lock (_lock)
                {
                    var count = _failureCount.TryGetValue(target, out var c) ? c + 1 : 1;
                    _failureCount[target] = count;
                    _lastError[target] = ex.Message;
                    if (count >= MaxConsecutiveFailures)
                    {
                        _autoPaused.Add(target);
                        pausedNow = true;
                    }
                }
                if (pausedNow) _onStateChanged();
            }
        }

        return refreshed;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunDueTickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Individual node errors are tracked per-node in RunDueTickAsync
            }

            var sleepMs = ComputeNextSleepMs();
            try { await Task.Delay(sleepMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private int ComputeNextSleepMs()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            var active = GetActiveTargetsLocked();
            if (!_enabled || active.Count == 0)
                return 100;

            var minWait = 100.0;
            foreach (var target in active)
            {
                var hz = _freqHz.TryGetValue(target, out var v) ? v : DefaultFrequencyHz;
                var periodMs = 1000.0 / Math.Clamp(hz, 0.5, 50.0);
                if (!_lastPoll.TryGetValue(target, out var last))
                    return 10;
                var remaining = periodMs - (now - last).TotalMilliseconds;
                if (remaining < minWait) minWait = remaining;
            }
            return (int)Math.Clamp(minWait, 10.0, 100.0);
        }
    }

    private List<(byte MotorId, string TopNode)> GetActiveTargetsLocked()
    {
        var set = new HashSet<(byte MotorId, string TopNode)>();
        foreach (var k in _expanded)
        {
            if (!_autoPaused.Contains(k)) set.Add(k);
        }
        foreach (var p in _plottedPaths)
        {
            if (TryExtractTopNode(p.FullPath, out var top))
            {
                var k = (p.MotorId, top);
                if (!_autoPaused.Contains(k)) set.Add(k);
            }
        }
        return set.OrderBy(x => x.MotorId).ThenBy(x => x.TopNode, StringComparer.Ordinal).ToList();
    }

    public static bool TryGetNumericValue(object? value, out double numeric)
    {
        switch (value)
        {
            case bool b: numeric = b ? 1.0 : 0.0; return true;
            case sbyte v: numeric = v; return true;
            case byte v: numeric = v; return true;
            case short v: numeric = v; return true;
            case ushort v: numeric = v; return true;
            case int v: numeric = v; return true;
            case uint v: numeric = v; return true;
            case long v: numeric = v; return true;
            case ulong v: numeric = v; return true;
            case float v when float.IsFinite(v): numeric = v; return true;
            case double v when double.IsFinite(v): numeric = v; return true;
            default: numeric = 0; return false;
        }
    }
}
