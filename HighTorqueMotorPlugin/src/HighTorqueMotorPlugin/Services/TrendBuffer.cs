using DmCanStudio.Contracts;
using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Services;

public enum TrendGroup
{
    Motion,
    Position,
    Velocity,
    Torque,
    ThermalBus,
    Current,
    TelemetryTree,
    All
}

public sealed record TrendSeriesInfo(string Id, string Name, string Unit, bool IsTreeSignal);

/// <summary>
/// Thread-safe bounded ring buffer emitting PanelChart snapshots with incremental streaming hints.
/// Stores canonical physical values (Turns/rps for position/velocity) and converts on read when
/// displaying, so unit changes never mix units within the same curve.
/// Also supports arbitrary numeric tel.* tree leaves.
/// </summary>
public sealed class TrendBuffer
{
    public const int DefaultCapacity = 4000;

    private readonly object _lock = new();
    private readonly int _capacity;
    private readonly Dictionary<string, SeriesData> _series = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _origin = DateTimeOffset.UtcNow;
    private long _epoch = 1;
    private HighTorqueUnit _lastChartUnit = HighTorqueUnit.Turns;

    public TrendBuffer(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(64, capacity);
    }

    public long Epoch
    {
        get { lock (_lock) return _epoch; }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _series.Clear();
            _epoch++;
        }
    }

    public void NotifyUnitChanged()
    {
        lock (_lock) _epoch++;
    }

    public void Record(byte motorId, DecodedHighTorqueFrame frame, DateTimeOffset now)
    {
        var t = (now - _origin).TotalSeconds;
        lock (_lock)
        {
            if (frame.PositionTurns.HasValue)
            {
                Append($"m{motorId}.pos", $"M{motorId} Pos", "rev", isAngleUnit: true, isVelUnit: false, isTree: false,
                    t, frame.PositionTurns.Value);
            }
            if (frame.VelocityRps.HasValue)
            {
                Append($"m{motorId}.vel", $"M{motorId} Vel", "rps", isAngleUnit: false, isVelUnit: true, isTree: false,
                    t, frame.VelocityRps.Value);
            }
            if (frame.TorqueNm.HasValue)
            {
                Append($"m{motorId}.tqe", $"M{motorId} Torque", "Nm", false, false, false, t, frame.TorqueNm.Value);
            }
            if (frame.TempMosC.HasValue)
            {
                Append($"m{motorId}.tmos", $"M{motorId} Tmos", "°C", false, false, false, t, frame.TempMosC.Value);
            }
            if (frame.TempMotorC.HasValue)
            {
                Append($"m{motorId}.tmot", $"M{motorId} Tmot", "°C", false, false, false, t, frame.TempMotorC.Value);
            }
            if (frame.VbusV.HasValue)
            {
                Append($"m{motorId}.vbus", $"M{motorId} Vbus", "V", false, false, false, t, frame.VbusV.Value);
            }
            if (frame.CurrentD.HasValue)
            {
                Append($"m{motorId}.id", $"M{motorId} Id", "A", false, false, false, t, frame.CurrentD.Value);
            }
            if (frame.CurrentQ.HasValue)
            {
                Append($"m{motorId}.iq", $"M{motorId} Iq", "A", false, false, false, t, frame.CurrentQ.Value);
            }
        }
    }

    // Backward-compatible overload for callers passing unit (stored canonically in Turns).
    public void Record(byte motorId, DecodedHighTorqueFrame frame, DateTimeOffset now, HighTorqueUnit _)
        => Record(motorId, frame, now);

    public static string FormatTreeSeriesId(byte motorId, string fullPath) => $"m{motorId}.tree.{fullPath}";

    public void RecordTreeValue(byte motorId, string fullPath, double value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        var t = (now - _origin).TotalSeconds;
        var id = FormatTreeSeriesId(motorId, fullPath);
        var shortName = fullPath.StartsWith("tel.", StringComparison.OrdinalIgnoreCase)
            ? $"M{motorId} {fullPath[4..]}"
            : $"M{motorId} {fullPath}";
        lock (_lock)
        {
            Append(id, shortName, string.Empty, false, false, isTree: true, t, value);
        }
    }

    public IReadOnlyList<TrendSeriesInfo> ListSeries(HighTorqueUnit unit)
    {
        lock (_lock)
        {
            return _series.Values
                .OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(s => new TrendSeriesInfo(s.Id, s.Name, ResolveUnitLabel(s, unit), s.IsTree))
                .ToList();
        }
    }

    private void Append(string id, string name, string unit, bool isAngleUnit, bool isVelUnit, bool isTree, double seconds, double value)
    {
        if (!_series.TryGetValue(id, out var data))
        {
            data = new SeriesData(id, name, unit, isAngleUnit, isVelUnit, isTree, _capacity);
            _series[id] = data;
        }
        data.Add(new PanelPoint(seconds, double.IsFinite(value) ? value : null));
    }

    public PanelChart BuildChart(
        byte? selectedMotorId,
        TrendGroup group,
        double windowSeconds,
        bool isPaused,
        HighTorqueUnit unit = HighTorqueUnit.Turns,
        IReadOnlySet<string>? visibleSeriesIds = null)
    {
        lock (_lock)
        {
            if (unit != _lastChartUnit)
            {
                _lastChartUnit = unit;
                _epoch++;
            }

            var matched = new List<PanelSeries>();
            foreach (var s in _series.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
            {
                if (selectedMotorId.HasValue && !s.Id.StartsWith($"m{selectedMotorId.Value}.", StringComparison.Ordinal))
                    continue;
                if (!MatchesGroup(s, group))
                    continue;

                var pts = s.Snapshot(unit);
                if (pts.Count == 0)
                    continue;

                matched.Add(new PanelSeries(s.Id, s.Name, ResolveUnitLabel(s, unit), pts)
                {
                    Stream = new PanelSeriesStream(s.FirstIndex, _capacity)
                });
            }

            return new PanelChart(_epoch, matched)
            {
                VisibleSeriesIds = visibleSeriesIds,
                DefaultWindowSeconds = Math.Clamp(windowSeconds, 1.0, 120.0),
                IsPaused = isPaused,
                TimeUnit = PanelTimeUnit.Seconds,
                Options = new PanelPlotOptions
                {
                    XTitle = new PanelText("Time", "时间"),
                    ShowCursor = true,
                    ShowReadout = true,
                    XDecimals = 2,
                    YDecimals = 3
                }
            };
        }
    }

    private static string ResolveUnitLabel(SeriesData s, HighTorqueUnit unit)
    {
        if (s.IsAngleUnit) return HighTorqueConverter.PositionUnitLabel(unit);
        if (s.IsVelUnit) return HighTorqueConverter.VelocityUnitLabel(unit);
        return s.Unit;
    }

    private static bool MatchesGroup(SeriesData s, TrendGroup group)
    {
        if (group == TrendGroup.All) return true;
        if (group == TrendGroup.TelemetryTree) return s.IsTree;
        if (s.IsTree) return false;

        var dot = s.Id.IndexOf('.');
        var suffix = dot >= 0 ? s.Id[(dot + 1)..] : s.Id;
        return group switch
        {
            TrendGroup.Motion => suffix is "pos" or "vel" or "tqe",
            TrendGroup.Position => suffix == "pos",
            TrendGroup.Velocity => suffix == "vel",
            TrendGroup.Torque => suffix == "tqe",
            TrendGroup.ThermalBus => suffix is "tmos" or "tmot" or "vbus",
            TrendGroup.Current => suffix is "id" or "iq",
            _ => true
        };
    }

    private sealed class SeriesData
    {
        private readonly Queue<PanelPoint> _points;
        private readonly int _capacity;

        public SeriesData(string id, string name, string unit, bool isAngleUnit, bool isVelUnit, bool isTree, int capacity)
        {
            Id = id;
            Name = name;
            Unit = unit;
            IsAngleUnit = isAngleUnit;
            IsVelUnit = isVelUnit;
            IsTree = isTree;
            _capacity = capacity;
            _points = new Queue<PanelPoint>(Math.Min(capacity, 256));
        }

        public string Id { get; }
        public string Name { get; }
        public string Unit { get; }
        public bool IsAngleUnit { get; }
        public bool IsVelUnit { get; }
        public bool IsTree { get; }
        public long FirstIndex { get; private set; }

        public void Add(PanelPoint point)
        {
            if (_points.Count >= _capacity)
            {
                _points.Dequeue();
                FirstIndex++;
            }
            _points.Enqueue(point);
        }

        public IReadOnlyList<PanelPoint> Snapshot(HighTorqueUnit unit)
        {
            if ((!IsAngleUnit && !IsVelUnit) || unit == HighTorqueUnit.Turns)
                return _points.ToArray();

            var scale = unit == HighTorqueUnit.Radians ? (double)HighTorqueConverter.TwoPi : 360.0;
            var arr = new PanelPoint[_points.Count];
            var idx = 0;
            foreach (var pt in _points)
            {
                arr[idx++] = pt.Value.HasValue
                    ? new PanelPoint(pt.Seconds, pt.Value.Value * scale)
                    : pt;
            }
            return arr;
        }
    }
}
