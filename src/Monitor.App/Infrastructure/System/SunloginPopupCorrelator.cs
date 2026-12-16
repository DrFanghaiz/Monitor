namespace Monitor.App.Infrastructure.System;

internal enum SunloginPopupStatus { None, Confirmed, Conflict }
internal readonly record struct SunloginPopupResult(SunloginPopupStatus Status, string? DeviceName, long? EventTicks);

internal sealed class SunloginPopupCorrelator(long frequency)
{
    private readonly record struct Popup(long FirstTicks, long LastTicks, string Name);
    private readonly List<Popup> _popups = new();
    private long _previousCutoff = long.MinValue;
    private long _watermark;
    private bool _active, _conflict;
    private SunloginPopupResult _latched, _pending;

    public void RecordPopup(string deviceName, long timestampTicks)
    {
        deviceName = deviceName.Trim();
        if (deviceName.Length == 0) return;
        _popups.RemoveAll(e => e.LastTicks < timestampTicks - 120 * frequency);
        if (_popups.Count > 0)
        {
            var previous = _popups[^1];
            if (previous.LastTicks > _previousCutoff && timestampTicks >= previous.LastTicks
                && timestampTicks - previous.FirstTicks < 5 * frequency
                && string.Equals(previous.Name, deviceName, StringComparison.OrdinalIgnoreCase))
            {
                _popups[^1] = previous with { LastTicks = timestampTicks };
                return;
            }
        }
        _popups.Add(new(timestampTicks, timestampTicks, deviceName));
    }

    public void BeginSession(long sessionStartTicks)
    {
        _watermark = Math.Max(sessionStartTicks - 15 * frequency, _previousCutoff);
        _active = true;
        _conflict = false;
        _latched = _pending = default;
    }

    public SunloginPopupResult Evaluate(long nowTicks)
    {
        if (!_active) return default;
        if (_conflict) return new(SunloginPopupStatus.Conflict, null, null);

        string? name = _pending.DeviceName;
        long latest = _pending.EventTicks ?? _watermark;

        foreach (var popup in _popups)
        {
            long ticks = popup.LastTicks <= nowTicks ? popup.LastTicks : popup.FirstTicks;
            if (ticks <= _watermark || ticks > nowTicks) continue;
            latest = Math.Max(latest, ticks);
            if (name != null && !string.Equals(name, popup.Name, StringComparison.OrdinalIgnoreCase))
            {
                _conflict = true;
                return new(SunloginPopupStatus.Conflict, null, null);
            }
            name ??= popup.Name;
        }

        if (name == null || string.Equals(name, _latched.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            _watermark = latest;
            if (_latched.DeviceName != null) _latched = _latched with { EventTicks = latest };
            return _latched;
        }
        if (_latched.DeviceName != null)
            return _pending = new(SunloginPopupStatus.Confirmed, name, latest);

        CommitHandoff(name, latest);
        return _latched;
    }

    public void CommitHandoff(string deviceName, long eventTicks)
    {
        _latched = new(SunloginPopupStatus.Confirmed, deviceName, eventTicks);
        _watermark = eventTicks;
        _pending = default;
    }

    public void EndSession(long cutoffTicks)
    {
        _previousCutoff = Math.Max(_previousCutoff, cutoffTicks);
        _active = false;
    }

    public long CloseWatermark => _watermark;

    public string? ReadClosedDevice(long from, long to)
    {
        var names = _popups.Where(p => (p.FirstTicks > from && p.FirstTicks <= to)
                || (p.LastTicks > from && p.LastTicks <= to))
            .Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return names.Length == 1 ? names[0] : null;
    }

    public void ClearPopups() => _popups.Clear();
}
