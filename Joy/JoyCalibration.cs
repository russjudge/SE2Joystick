using System.Runtime.InteropServices;
using System.Text.Json;
using SE2Core;

namespace SE2Joystick.Joy;

/// <summary>
/// Per-axis calibration (raw min / centre / max), saved in joystick-calibration.json beside joystick.json.
/// Needed because real sticks rarely rest at the electrical centre: the Sol-R's twist rests far off it.
///
/// Calibrating: press the calibrate key (default Numpad -, rebindable as "calibrate" in keys.json) or a
/// stick button bound to "Calibrate". A beep: move every stick, twist, lever and mini-stick to all its
/// limits, let them all go back to rest, press again. Two beeps: saved. While calibrating the sticks
/// don't fly anything. Axes that didn't move keep their previous calibration.
/// </summary>
internal static class JoyCalibration
{
    /// <summary>Calibrate key (keys.json id and default). Not Numpad /: SE2MiningScout uses that for return-home.</summary>
    public const string KeyId = "calibrate", KeyDefault = "Keyboard::NumpadSubtract";

    public readonly record struct AxisCal(int Min, int Center, int Max);

    public const string FileName = "joystick-calibration.json";
    public static string FilePath => Path.Combine(JoyConfig.Folder, FileName);

    private static readonly object Lock = new();
    private static Dictionary<string, AxisCal> _cal = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, (int Min, int Max)>? _session; // non-null while calibrating
    private static volatile bool _toggleRequested;

    public static bool Active { get { lock (Lock) return _session != null; } }

    public static string Key(string role, int axis) => $"{role}.{JoyDevices.AxisNames[axis]}";

    public static bool TryGet(string role, int axis, out AxisCal cal)
    {
        var map = Volatile.Read(ref _cal);
        return map.TryGetValue(Key(role, axis), out cal);
    }

    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var map = new Dictionary<string, AxisCal>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object)
                    continue;
                int Get(string n, int d) => p.Value.TryGetProperty(n, out var v) && v.TryGetInt32(out int i) ? i : d;
                var c = new AxisCal(Get("Min", 0), Get("Center", 32767), Get("Max", 65535));
                if (c.Min < c.Center && c.Center < c.Max)
                    map[p.Name] = c;
                else
                    Log.Write($"{FileName}: {p.Name} ignored (needs Min < Center < Max).");
            }
            Volatile.Write(ref _cal, map);
            Log.Write($"{FileName} loaded: {string.Join(", ", map.Select(kv => $"{kv.Key} {kv.Value.Min}/{kv.Value.Center}/{kv.Value.Max}"))}");
        }
        catch (Exception ex)
        {
            Log.Write($"{FileName} could not be read: {ex.Message}");
        }
    }

    /// <summary>Start or finish calibrating (any thread). Acted on by the poller.</summary>
    public static void RequestToggle() => _toggleRequested = true;

    /// <summary>Poller thread, every poll: handles toggles and tracks extremes while calibrating.</summary>
    public static void Poll(IReadOnlyDictionary<string, DeviceSnapshot> devices)
    {
        if (_toggleRequested)
        {
            _toggleRequested = false;
            lock (Lock)
            {
                if (_session == null)
                    Start(devices);
                else
                    Finish(devices);
            }
        }
        lock (Lock)
        {
            if (_session == null)
                return;
            foreach (var dev in devices.Values)
                for (int a = 0; a < dev.Axes.Length; a++)
                {
                    string k = Key(dev.Role, a);
                    int v = dev.Axes[a];
                    _session[k] = _session.TryGetValue(k, out var mm) ? (Math.Min(mm.Min, v), Math.Max(mm.Max, v)) : (v, v);
                }
        }
    }

    private static void Start(IReadOnlyDictionary<string, DeviceSnapshot> devices)
    {
        _session = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        Log.Write("Calibration started: move every stick, twist, lever and mini-stick to all its limits, let everything go back to rest, then press the calibrate key again.");
        Beep(0x40); // MB_ICONASTERISK
    }

    private static void Finish(IReadOnlyDictionary<string, DeviceSnapshot> devices)
    {
        var session = _session!;
        _session = null;
        var map = new Dictionary<string, AxisCal>(Volatile.Read(ref _cal), StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        foreach (var dev in devices.Values)
            for (int a = 0; a < dev.Axes.Length; a++)
            {
                string k = Key(dev.Role, a);
                if (!session.TryGetValue(k, out var mm) || mm.Max - mm.Min < 8000)
                    continue; // not moved: keep what we had
                int center = Math.Clamp(dev.Axes[a], mm.Min + 1, mm.Max - 1);
                map[k] = new AxisCal(mm.Min, center, mm.Max);
                changed.Add($"{k} {mm.Min}/{center}/{mm.Max}");
            }
        Volatile.Write(ref _cal, map);
        Save(map);
        Log.Write(changed.Count == 0
            ? "Calibration finished: no axis moved far enough, nothing changed."
            : $"Calibration saved: {string.Join(", ", changed)}");
        Beep(0x0);
        Thread.Sleep(250);
        Beep(0x0);
    }

    private static void Save(Dictionary<string, AxisCal> map)
    {
        try
        {
            var lines = map.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"  \"{kv.Key}\": {{ \"Min\": {kv.Value.Min}, \"Center\": {kv.Value.Center}, \"Max\": {kv.Value.Max} }}");
            File.WriteAllText(FilePath,
                "// Written by SE2Joystick's calibration (the calibrate key in game, default Numpad -). Raw DirectInput values 0..65535.\n"
                + "// Safe to edit or delete; delete an entry to fall back to 0 / 32767 / 65535.\n{\n"
                + string.Join(",\n", lines) + "\n}\n");
        }
        catch (Exception ex)
        {
            Log.Write($"Saving {FileName} failed: {ex.Message}");
        }
    }

    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);

    private static void Beep(uint type)
    {
        try { MessageBeep(type); } catch { }
    }
}
