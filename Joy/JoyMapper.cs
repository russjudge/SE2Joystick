using SE2Core;
using Keen.VRage.Library.Mathematics;

namespace SE2Joystick.Joy;

/// <summary>What the sticks ask for this frame, in plain numbers. Built by <see cref="JoyMapper"/>.</summary>
internal sealed class JoyFrame
{
    /// <summary>X = right, Y = up, Z = forward. Each -1..1.</summary>
    public Vector3 Move;
    /// <summary>X = pitch (nose up), Y = yaw (right), Z = roll (right). Each -1..1.</summary>
    public Vector3 Turn;
    /// <summary>Any Boost button held.</summary>
    public bool Boost;
    /// <summary>One-shot actions pressed since the last frame, in order ("Toolbar3", "ToolbarNextPage").</summary>
    public readonly List<string> Pressed = new();
    /// <summary>Game inputs to hold down this frame ("Keyboard::Z", "Mouse::Left").</summary>
    public readonly HashSet<string> HeldKeys = new(StringComparer.OrdinalIgnoreCase);

    public static readonly JoyFrame Empty = new();
}

/// <summary>
/// Turns the latest stick snapshots into a <see cref="JoyFrame"/> using the bindings in joystick.json.
/// Game-free: the Game\ side decides where the frame goes (cockpit, character, toolbar, keys).
/// Called once per game input frame on the game's input thread.
/// </summary>
internal static class JoyMapper
{
    // Press counters already acted on, per (role, button). Edges are computed once per button per
    // frame, so two bindings on one button both fire.
    private static readonly Dictionary<(string Role, int Button), int> SeenPresses = new();
    private static readonly Dictionary<(string Role, int Button), int> FramePresses = new();
    // Hat directions held last frame / this frame, per (role, pov, dir).
    private static readonly HashSet<(string Role, int Pov, int Dir)> HatHeld = new();
    private static readonly Dictionary<(string Role, int Pov, int Dir), (bool Held, bool Pressed)> FrameHats = new();
    // Off-centre guard: centred axes without calibration whose rest position is far from the centre.
    private static readonly Dictionary<(string Role, int Axis), float> RestValue = new();
    private static readonly HashSet<(string Role, int Axis)> WarnedOffCentre = new();
    // Input logging state.
    private static readonly Dictionary<(string Role, int Axis), float> LoggedAxis = new();
    private static readonly Dictionary<(string Role, int Pov), int> LoggedPov = new();
    private static readonly Dictionary<(string Role, int Button), bool> LoggedButton = new();
    private static long _logWindowStart;
    private static int _logLinesInWindow;
    private static bool _wasCalibrating;

    /// <param name="inCockpit">The player is seated and may fly.</param>
    /// <param name="onFoot">The player controls their character (only used when bindings allow it).</param>
    public static JoyFrame Build(bool inCockpit, bool onFoot)
    {
        var cfg = JoyConfig.Current;
        var devices = JoyDevices.Latest;
        var frame = new JoyFrame();
        bool focusOk = !cfg.RequireGameFocus || JoyDevices.GameHasFocus;
        bool calibrating = JoyCalibration.Active;
        if (calibrating != _wasCalibrating)
        {
            _wasCalibrating = calibrating;
            if (!calibrating)
                WarnedOffCentre.Clear(); // re-check axes against the new calibration
        }

        if (cfg.LogInput)
            LogInput(devices);
        foreach (var dev in devices.Values)
            NoteRest(dev);

        FramePresses.Clear();
        FrameHats.Clear();

        // While calibrating, sticks fly nothing (edges are still consumed below).
        bool Allowed(bool outside) => !calibrating && focusOk && (inCockpit || (onFoot && (cfg.ActiveOutsideCockpit || outside)));

        // ---- axes
        float fwd = 0, right = 0, up = 0, pitch = 0, yaw = 0, roll = 0;
        foreach (var a in cfg.Axes)
        {
            if (!Allowed(a.OutsideCockpit) || !devices.TryGetValue(a.Device, out var dev) || a.AxisIndex < 0 || a.AxisIndex >= dev.Axes.Length)
                continue;
            if (!a.Throttle && OffCentre(dev.Role, a.AxisIndex, a))
                continue;
            float v = Shape(dev.Axes[a.AxisIndex], a, dev.Role);
            switch (a.Action.ToLowerInvariant())
            {
                case "forward": fwd += v; break;
                case "straferight": right += v; break;
                case "up": up += v; break;
                case "pitch": pitch += v; break;
                case "yaw": yaw += v; break;
                case "roll": roll += v; break;
            }
        }

        // ---- buttons (edges are always consumed, so a press made while it couldn't act never fires later)
        foreach (var b in cfg.Buttons)
        {
            devices.TryGetValue(b.Device, out var dev);
            bool held;
            int newPresses;
            if (b.ButtonNumber > 0)
            {
                held = dev != null && dev.Buttons[b.ButtonNumber];
                newPresses = NewPresses(b.Device, dev, b.ButtonNumber);
            }
            else
            {
                (held, bool pressed) = Hat(b.Device, dev, b.PovIndex, b.PovDirection);
                newPresses = pressed ? 1 : 0;
            }

            string action = b.Action;
            if (action.Equals("Calibrate", StringComparison.OrdinalIgnoreCase))
            {
                if (newPresses > 0 && focusOk)
                    JoyCalibration.RequestToggle();
                continue;
            }
            if (!Allowed(b.OutsideCockpit))
                continue;

            if (action.StartsWith("Key:", StringComparison.OrdinalIgnoreCase))
            {
                if (held || newPresses > 0) // a tap shorter than a frame still registers for one frame
                    foreach (var k in action[4..].Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        frame.HeldKeys.Add(k);
                continue;
            }
            if (JoyConfig.ToolbarSlot(action) > 0 || action.Equals("ToolbarNextPage", StringComparison.OrdinalIgnoreCase)
                || action.Equals("ToolbarPrevPage", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < newPresses; i++)
                    frame.Pressed.Add(action);
                continue;
            }
            if (!held && newPresses == 0)
                continue;
            switch (action.ToLowerInvariant())
            {
                case "boost": frame.Boost = true; break;
                case "forward": fwd += 1; break;
                case "backward": fwd -= 1; break;
                case "straferight": right += 1; break;
                case "strafeleft": right -= 1; break;
                case "up": up += 1; break;
                case "down": up -= 1; break;
                case "pitchup": pitch += 1; break;
                case "pitchdown": pitch -= 1; break;
                case "yawright": yaw += 1; break;
                case "yawleft": yaw -= 1; break;
                case "rollright": roll += 1; break;
                case "rollleft": roll -= 1; break;
            }
        }

        frame.Move = new Vector3(Math.Clamp(right, -1f, 1f), Math.Clamp(up, -1f, 1f), Math.Clamp(fwd, -1f, 1f));
        frame.Turn = new Vector3(Math.Clamp(pitch, -1f, 1f), Math.Clamp(yaw, -1f, 1f), Math.Clamp(roll, -1f, 1f));
        return frame;
    }

    /// <summary>Presses of one button since last frame; computed once per frame and shared by all its bindings.</summary>
    private static int NewPresses(string role, DeviceSnapshot? dev, int button)
    {
        var key = (role.ToLowerInvariant(), button);
        if (FramePresses.TryGetValue(key, out int n))
            return n;
        n = 0;
        if (dev != null)
        {
            int count = dev.Presses[button];
            if (SeenPresses.TryGetValue(key, out int seen))
                n = count >= seen ? count - seen : count; // count went down: the stick was re-opened, counting from 0
            SeenPresses[key] = count;
        }
        FramePresses[key] = n;
        return n;
    }

    private static (bool Held, bool Pressed) Hat(string role, DeviceSnapshot? dev, int pov, int dir)
    {
        var key = (role.ToLowerInvariant(), pov, dir);
        if (FrameHats.TryGetValue(key, out var r))
            return r;
        bool held = dev != null && pov < dev.Povs.Length && HatDirectionHeld(dev.Povs[pov], dir);
        bool pressed = held && !HatHeld.Contains(key);
        if (held) HatHeld.Add(key); else HatHeld.Remove(key);
        r = (held, pressed);
        FrameHats[key] = r;
        return r;
    }

    /// <summary>Raw 0..65535 to the binding's response, through the axis calibration if there is one.</summary>
    public static float Shape(int raw, AxisBinding a, string role)
    {
        int min = 0, center = 32767, max = 65535;
        if (JoyCalibration.TryGet(role, a.AxisIndex, out var cal))
            (min, center, max) = (cal.Min, cal.Center, cal.Max);

        float v;
        if (a.Throttle)
        {
            v = Math.Clamp((raw - min) / (float)Math.Max(1, max - min), 0f, 1f);
            if (a.Invert) v = 1f - v;
            v = v <= a.Deadzone ? 0f : (v - a.Deadzone) / (1f - a.Deadzone);
        }
        else
        {
            v = Centred(raw, min, center, max);
            if (a.Invert) v = -v;
            float m = Math.Abs(v);
            v = m <= a.Deadzone ? 0f : Math.Sign(v) * (m - a.Deadzone) / (1f - a.Deadzone);
        }
        if (a.Curve != 1f && v != 0f)
            v = Math.Sign(v) * MathF.Pow(Math.Abs(v), a.Curve);
        return v * a.Scale;
    }

    private static float Centred(int raw, int min, int center, int max) =>
        raw >= center
            ? Math.Clamp((raw - center) / (float)Math.Max(1, max - center), 0f, 1f)
            : -Math.Clamp((center - raw) / (float)Math.Max(1, center - min), 0f, 1f);

    /// <summary>Remembers where each axis sits when first seen (its rest position, normally).</summary>
    private static void NoteRest(DeviceSnapshot dev)
    {
        for (int a = 0; a < dev.Axes.Length; a++)
        {
            var key = (dev.Role.ToLowerInvariant(), a);
            if (!RestValue.ContainsKey(key))
                RestValue[key] = (dev.Axes[a] - 32767.5f) / 32767.5f;
        }
    }

    /// <summary>
    /// A centred axis with no calibration that rested far from the centre when first seen would fly the
    /// ship on its own (the Sol-R twist rests well off-centre). Ignore it until it is calibrated.
    /// </summary>
    private static bool OffCentre(string role, int axis, AxisBinding a)
    {
        if (JoyCalibration.TryGet(role, axis, out _))
            return false;
        var key = (role.ToLowerInvariant(), axis);
        if (!RestValue.TryGetValue(key, out float rest) || Math.Abs(rest) <= 0.25f)
            return false;
        if (WarnedOffCentre.Add(key))
            Log.Write($"{role} axis {JoyDevices.AxisNames[axis]} ({a.Action}) rests at {rest:+0.00;-0.00}, far from its centre, so it is ignored until calibrated: "
                + $"press {PluginKeys.Label(JoyCalibration.KeyId, JoyCalibration.KeyDefault)} in game, move every axis to its limits, let go, press it again.");
        return true;
    }

    /// <summary>POV in hundredths of a degree (-1 / 65535 = centred). Diagonals count for both neighbours.</summary>
    private static bool HatDirectionHeld(int pov, int dir)
    {
        if (pov < 0 || pov > 36000)
            return false;
        float deg = pov / 100f;
        float target = dir * 90f;
        float diff = Math.Abs(((deg - target) % 360f + 540f) % 360f - 180f);
        return diff < 67.5f;
    }

    // ------------------------------------------------------------------------------------- logging

    private static void LogInput(IReadOnlyDictionary<string, DeviceSnapshot> devices)
    {
        long now = Environment.TickCount64;
        if (now - _logWindowStart > 1000)
        {
            _logWindowStart = now;
            _logLinesInWindow = 0;
        }
        foreach (var dev in devices.Values)
        {
            string role = dev.Role;
            for (int b = 1; b < dev.Buttons.Length; b++)
            {
                var key = (role, b);
                LoggedButton.TryGetValue(key, out bool was);
                if (dev.Buttons[b] != was)
                {
                    LoggedButton[key] = dev.Buttons[b];
                    if (dev.Buttons[b])
                        Note($"{role} stick: button {b} pressed{Bound(role, b.ToString())}");
                }
            }
            for (int p = 0; p < dev.Povs.Length && p < 4; p++)
            {
                int pov = dev.Povs[p];
                if (pov < 0 || pov > 36000) pov = -1;
                var key = (role, p);
                if (!LoggedPov.TryGetValue(key, out int was) || was != pov)
                {
                    LoggedPov[key] = pov;
                    if (pov >= 0)
                        Note($"{role} stick: hat POV{p + 1} at {pov / 100} deg");
                }
            }
            for (int a = 0; a < dev.Axes.Length; a++)
            {
                float v = (dev.Axes[a] - 32767.5f) / 32767.5f;
                var key = (role, a);
                if (!LoggedAxis.TryGetValue(key, out float was))
                {
                    LoggedAxis[key] = v; // first sight: remember the rest position quietly
                    continue;
                }
                if (Math.Abs(v - was) >= 0.25f)
                {
                    LoggedAxis[key] = v;
                    Note($"{role} stick: axis {JoyDevices.AxisNames[a]} = {v:+0.00;-0.00} (raw {dev.Axes[a]}){Bound(role, JoyDevices.AxisNames[a])}");
                }
            }
        }
    }

    private static string Bound(string role, string what)
    {
        var cfg = JoyConfig.Current;
        var actions = cfg.Buttons.Where(b => b.Device.Equals(role, StringComparison.OrdinalIgnoreCase) && b.Button.Equals(what, StringComparison.OrdinalIgnoreCase)).Select(b => b.Action)
            .Concat(cfg.Axes.Where(x => x.Device.Equals(role, StringComparison.OrdinalIgnoreCase) && x.Axis.Equals(what, StringComparison.OrdinalIgnoreCase)).Select(x => x.Action))
            .ToList();
        return actions.Count == 0 ? " (unbound)" : $" -> {string.Join(", ", actions)}";
    }

    private static void Note(string line)
    {
        if (_logLinesInWindow++ < 20)
            Log.Write(line);
    }
}
