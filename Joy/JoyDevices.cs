using SE2Core;
using System.Runtime.InteropServices;
using SharpDX.DirectInput;

namespace SE2Joystick.Joy;

/// <summary>One device's state at one moment. Immutable once published.</summary>
internal sealed class DeviceSnapshot
{
    public required string Role;          // config role name, e.g. "Right"
    public required string Name;          // device name as Windows reports it
    public required bool Connected;
    /// <summary>Raw DirectInput values (0..65535) by axis name: X, Y, Z, RX, RY, RZ, Slider1, Slider2.</summary>
    public required int[] Axes;
    /// <summary>Button held, index 1..128 (index 0 unused) so numbers match Windows' "Game Controllers" panel.</summary>
    public required bool[] Buttons;
    /// <summary>Rising edges seen since the poller started, per button (1-based). Lets the game tick catch
    /// taps shorter than one game frame.</summary>
    public required int[] Presses;
    /// <summary>POV hats, hundredths of a degree clockwise from up, -1 = centred.</summary>
    public required int[] Povs;
}

/// <summary>
/// Finds the configured joysticks with DirectInput (the same library the game ships) and polls them on
/// a background thread at ~200 Hz. The game side reads <see cref="Latest"/>; nothing here touches the game.
/// Devices are matched by role (see <see cref="JoyConfig.Devices"/>) and re-found every couple of seconds
/// when one is missing, so unplugging and replugging a stick works.
/// </summary>
internal static class JoyDevices
{
    public const int MaxButtons = 128;
    public static readonly string[] AxisNames = { "X", "Y", "Z", "RX", "RY", "RZ", "Slider1", "Slider2" };

    private static readonly object Lock = new();
    private static Thread? _thread;
    private static volatile bool _stop;
    private static volatile bool _rescan = true;
    private static IReadOnlyDictionary<string, DeviceSnapshot> _latest = new Dictionary<string, DeviceSnapshot>();

    /// <summary>Latest snapshot per role (role names compared case-insensitively). Safe from any thread.</summary>
    public static IReadOnlyDictionary<string, DeviceSnapshot> Latest => Volatile.Read(ref _latest);

    /// <summary>True when the game window has keyboard focus. Updated by the poller.</summary>
    public static volatile bool GameHasFocus;

    public static void Start()
    {
        lock (Lock)
        {
            if (_thread != null)
                return;
            _stop = false;
            _thread = new Thread(Run) { IsBackground = true, Name = "SE2Joystick poller", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    public static void Stop()
    {
        _stop = true;
        lock (Lock)
            _thread = null;
    }

    /// <summary>Ask the poller to re-match devices (config changed).</summary>
    public static void Rescan() => _rescan = true;

    // ------------------------------------------------------------------------------------------

    private sealed class Open
    {
        public required string Role;
        public required string Name;
        public required Joystick Stick;
        public readonly bool[] Held = new bool[MaxButtons + 1];
        public readonly int[] Presses = new int[MaxButtons + 1];
        public int Polls;
    }

    private static void Run()
    {
        int calibrateKey = 0;
        try { calibrateKey = PluginKeys.GetVirtualKey(JoyCalibration.KeyId, JoyCalibration.KeyDefault); }
        catch (Exception ex) { Log.Write($"Calibrate key unavailable: {ex.Message}"); }
        Log.Write($"Calibrate key: {PluginKeys.Label(JoyCalibration.KeyId, JoyCalibration.KeyDefault)} (rebind as \"calibrate\" in keys.json).");

        // A failure outside one stick (DirectInput itself) restarts the poller after a pause instead of
        // leaving the sticks dead until the game restarts.
        while (!_stop)
        {
            RunOnce(calibrateKey);
            if (!_stop)
                Thread.Sleep(5000);
        }
        lock (Lock)
            _thread = null;
    }

    private static void RunOnce(int calibrateKey)
    {
        DirectInput? di = null;
        var open = new Dictionary<string, Open>(StringComparer.OrdinalIgnoreCase);
        var state = new JoystickState();
        DateTime nextScan = DateTime.MinValue;
        int myPid = Environment.ProcessId;
        bool keyWasDown = false;
        _rescan = true;

        try
        {
            di = new DirectInput();
            while (!_stop)
            {
                var cfg = JoyConfig.Current;
                GameHasFocus = ForegroundIsProcess(myPid);

                if (calibrateKey != 0)
                {
                    bool keyDown = GameHasFocus && (GetAsyncKeyState(calibrateKey) & 0x8000) != 0;
                    if (keyDown && !keyWasDown)
                        JoyCalibration.RequestToggle();
                    keyWasDown = keyDown;
                }

                bool missing = cfg.Devices.Keys.Any(r => !open.ContainsKey(r));
                if (_rescan || (missing && DateTime.UtcNow >= nextScan))
                {
                    _rescan = false;
                    nextScan = DateTime.UtcNow.AddSeconds(3);
                    Match(di, cfg, open);
                }

                var snap = new Dictionary<string, DeviceSnapshot>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in open.Values.ToList())
                {
                    try
                    {
                        o.Stick.Poll();
                        o.Stick.GetCurrentState(ref state);
                    }
                    catch (Exception ex)
                    {
                        Log.Write($"Joystick '{o.Name}' ({o.Role}) lost: {ex.Message}. Will look for it again.");
                        try { o.Stick.Unacquire(); } catch { }
                        try { o.Stick.Dispose(); } catch { }
                        open.Remove(o.Role);
                        continue;
                    }

                    var axes = new[] { state.X, state.Y, state.Z, state.RotationX, state.RotationY, state.RotationZ,
                                       state.Sliders.Length > 0 ? state.Sliders[0] : 32767,
                                       state.Sliders.Length > 1 ? state.Sliders[1] : 32767 };
                    var buttons = new bool[MaxButtons + 1];
                    int n = Math.Min(state.Buttons.Length, MaxButtons);
                    for (int i = 0; i < n; i++)
                    {
                        bool down = state.Buttons[i];
                        buttons[i + 1] = down;
                        if (down && !o.Held[i + 1])
                            o.Presses[i + 1]++;
                        o.Held[i + 1] = down;
                    }
                    // The first reads after Acquire return defaults (all axes centred); publish once real data flows.
                    if (++o.Polls < 4)
                        continue;
                    snap[o.Role] = new DeviceSnapshot
                    {
                        Role = o.Role,
                        Name = o.Name,
                        Connected = true,
                        Axes = axes,
                        Buttons = buttons,
                        Presses = (int[])o.Presses.Clone(),
                        Povs = (int[])state.PointOfViewControllers.Clone(),
                    };
                }
                Volatile.Write(ref _latest, snap);
                JoyCalibration.Poll(snap);
                Thread.Sleep(5);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Joystick poller failed, restarting in 5 s: {ex}");
        }
        finally
        {
            foreach (var o in open.Values)
            {
                try { o.Stick.Unacquire(); } catch { }
                try { o.Stick.Dispose(); } catch { }
            }
            try { di?.Dispose(); } catch { }
            Volatile.Write(ref _latest, new Dictionary<string, DeviceSnapshot>());
        }
    }

    /// <summary>Lists game controllers and opens one per configured role that isn't open yet.</summary>
    private static void Match(DirectInput di, JoyConfig cfg, Dictionary<string, Open> open)
    {
        IList<DeviceInstance> list;
        try
        {
            list = di.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly);
        }
        catch (Exception ex)
        {
            Log.Write($"Listing game controllers failed: {ex.Message}");
            return;
        }

        string listing = string.Join(" | ", list.Select((d, i) => $"#{i + 1} '{d.InstanceName.Trim()}' {d.InstanceGuid}"));
        if (listing != _lastListing)
        {
            _lastListing = listing;
            Log.Write($"Game controllers: {(list.Count == 0 ? "none" : listing)}");
        }

        // Close devices whose role now points elsewhere (config edited).
        foreach (var o in open.Values.ToList())
        {
            if (!cfg.Devices.TryGetValue(o.Role, out var want) || !list.Any(d => d.InstanceGuid == o.Stick.Information.InstanceGuid && Matches(d, list, want)))
            {
                Log.Write($"Releasing '{o.Name}' ({o.Role}).");
                try { o.Stick.Unacquire(); } catch { }
                try { o.Stick.Dispose(); } catch { }
                open.Remove(o.Role);
            }
        }

        foreach (var (role, want) in cfg.Devices)
        {
            if (open.ContainsKey(role))
                continue;
            var taken = open.Values.Select(o => o.Stick.Information.InstanceGuid).ToHashSet();
            var dev = list.FirstOrDefault(d => !taken.Contains(d.InstanceGuid) && Matches(d, list, want));
            if (dev == null)
            {
                if (_reportedMissing.Add(role))
                    Log.Write($"No game controller matches {role} = \"{want}\" (yet).");
                continue;
            }
            try
            {
                var stick = new Joystick(di, dev.InstanceGuid);
                // Background + non-exclusive: read the stick without taking it from the game or other apps.
                // No window handle needed for that mode, so SetCooperativeLevel is left at its default.
                stick.Acquire();
                var caps = stick.Capabilities;
                open[role] = new Open { Role = role, Name = dev.InstanceName.Trim(), Stick = stick };
                _reportedMissing.Remove(role);
                Log.Write($"{role} = '{dev.InstanceName.Trim()}' ({caps.AxeCount} axes, {caps.ButtonCount} buttons, {caps.PovCount} hat) {dev.InstanceGuid}");
            }
            catch (Exception ex)
            {
                Log.Write($"Opening '{dev.InstanceName}' for {role} failed: {ex.Message}");
            }
        }
    }

    private static string? _lastListing;
    private static readonly HashSet<string> _reportedMissing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"#2" = second listed controller; a GUID = that instance; anything else = part of the name.</summary>
    private static bool Matches(DeviceInstance d, IList<DeviceInstance> all, string want)
    {
        want = want.Trim();
        if (want.Length == 0)
            return false;
        if (want[0] == '#' && int.TryParse(want.AsSpan(1), out int index))
            return index >= 1 && index <= all.Count && all[index - 1].InstanceGuid == d.InstanceGuid;
        if (Guid.TryParse(want, out var g))
            return d.InstanceGuid == g || d.ProductGuid == g;
        return d.InstanceName.Contains(want, StringComparison.OrdinalIgnoreCase)
            || d.ProductName.Contains(want, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static bool ForegroundIsProcess(int pid)
    {
        try
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero)
                return false;
            GetWindowThreadProcessId(h, out uint owner);
            return owner == (uint)pid;
        }
        catch { return true; }
    }
}
