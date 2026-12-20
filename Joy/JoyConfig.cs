using SE2Core;
using System.Text.Json;

namespace SE2Joystick.Joy;

/// <summary>One axis binding: a physical axis drives one flight action.</summary>
internal sealed class AxisBinding
{
    public string Device = "";
    public string Axis = "";          // X, Y, Z, RX, RY, RZ, Slider1, Slider2
    public string Action = "";        // Forward, StrafeRight, Up, Pitch, Yaw, Roll
    public bool Invert;
    public float Deadzone = 0.05f;    // fraction of travel ignored around centre (or at the low end for a throttle)
    public float Curve = 1f;          // response exponent: 1 = linear, 2 = gentle near centre
    public float Scale = 1f;          // multiplies the result (0.5 = half rate at full deflection)
    public bool Throttle;             // true: the full travel maps 0..1 (lever/slider), not -1..1 around centre
    public bool OutsideCockpit;       // also drives the character when not seated (if supported)
    public int AxisIndex = -1;        // resolved from Axis
}

/// <summary>One button binding: a physical button (or hat direction) triggers one action.</summary>
internal sealed class ButtonBinding
{
    public string Device = "";
    public string Button = "";        // "24" (as numbered in Windows' Game Controllers panel) or "POV1Up/Right/Down/Left"
    public string Action = "";
    public bool OutsideCockpit;
    public int ButtonNumber = -1;     // resolved: 1..128, or -1 for a hat direction
    public int PovIndex = -1;         // resolved: 0..3 for a hat direction
    public int PovDirection = -1;     // resolved: 0 up, 1 right, 2 down, 3 left
}

/// <summary>
/// The player's joystick setup: which device is which, and what every axis and button does.
/// Lives in joystick.json next to the plugin DLL, is written with defaults on first run, and is
/// re-read within a second whenever the file is saved (no restart needed).
/// </summary>
internal sealed class JoyConfig
{
    public Dictionary<string, string> Devices = new(StringComparer.OrdinalIgnoreCase);
    public bool ActiveOutsideCockpit;
    public bool RequireGameFocus = true;
    public bool LogInput = true;
    public List<AxisBinding> Axes = new();
    public List<ButtonBinding> Buttons = new();
    public List<string> Problems = new();

    public const string FileName = "joystick.json";

    /// <summary>Axis actions (analog). Positive = forward / right / up / nose up / yaw right / roll right.</summary>
    public static readonly string[] AxisActions = { "Forward", "StrafeRight", "Up", "Pitch", "Yaw", "Roll" };

    /// <summary>Button actions other than Key:... and Toolbar1..10.</summary>
    public static readonly string[] ButtonActions =
    {
        "ToolbarNextPage", "ToolbarPrevPage", "Boost", "Calibrate",
        "Forward", "Backward", "StrafeLeft", "StrafeRight", "Up", "Down",
        "PitchUp", "PitchDown", "YawLeft", "YawRight", "RollLeft", "RollRight",
    };

    private static JoyConfig _current = new();
    public static JoyConfig Current => Volatile.Read(ref _current);

    /// <summary>%APPDATA%\SpaceEngineers2\Joystick - beside the log, and kept when the plugin is updated or moved.</summary>
    public static string Folder
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Joystick");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
    public static string FilePath => Path.Combine(Folder, FileName);

    private static DateTime _loadedStamp;
    private static long _loadedLength = -1;

    /// <summary>Loads the file (writing the default first if there is none). Keeps the old config if the new one can't be parsed.</summary>
    public static void Load()
    {
        string path = FilePath;
        try
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, DefaultText);
                Log.Write($"Wrote default {FileName} to {path}");
            }
            var info = new FileInfo(path);
            _loadedStamp = info.LastWriteTimeUtc;
            _loadedLength = info.Length;
            var cfg = Parse(File.ReadAllText(path));
            Volatile.Write(ref _current, cfg);
            Log.Write($"{FileName} loaded: {cfg.Axes.Count} axes, {cfg.Buttons.Count} buttons, devices {string.Join(", ", cfg.Devices.Select(d => $"{d.Key}=\"{d.Value}\""))}"
                + $", outside cockpit {(cfg.ActiveOutsideCockpit ? "ON" : "off")}, needs focus {(cfg.RequireGameFocus ? "yes" : "no")}.");
            foreach (var p in cfg.Problems)
                Log.Write($"  {FileName}: {p}");
        }
        catch (Exception ex)
        {
            Log.Write($"{FileName} could not be read, keeping the previous settings: {ex.Message}");
        }
    }

    /// <summary>Re-reads the file if it changed on disk. Cheap; call about once a second.</summary>
    public static bool ReloadIfChanged()
    {
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists)
                return false;
            if (info.LastWriteTimeUtc == _loadedStamp && info.Length == _loadedLength)
                return false;
            Thread.Sleep(100); // let the editor finish writing
            Load();
            return true;
        }
        catch { return false; }
    }

    public static JoyConfig Parse(string text)
    {
        var cfg = new JoyConfig();
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;

        if (TryProp(root, "Devices", out var devs) && devs.ValueKind == JsonValueKind.Object)
            foreach (var d in devs.EnumerateObject())
                if (d.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.Value.GetString()))
                    cfg.Devices[d.Name] = d.Value.GetString()!;

        cfg.ActiveOutsideCockpit = Bool(root, "ActiveOutsideCockpit", false);
        cfg.RequireGameFocus = Bool(root, "RequireGameFocus", true);
        cfg.LogInput = Bool(root, "LogInput", true);

        if (TryProp(root, "Axes", out var axes) && axes.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var a in axes.EnumerateArray())
            {
                i++;
                var b = new AxisBinding
                {
                    Device = Str(a, "Device"),
                    Axis = Str(a, "Axis"),
                    Action = Str(a, "Action"),
                    Invert = Bool(a, "Invert", false),
                    Deadzone = Math.Clamp(Num(a, "Deadzone", 0.05f), 0f, 0.95f),
                    Curve = Math.Clamp(Num(a, "Curve", 1f), 0.2f, 5f),
                    Scale = Num(a, "Scale", 1f),
                    Throttle = Bool(a, "Throttle", false),
                    OutsideCockpit = Bool(a, "OutsideCockpit", false),
                };
                b.AxisIndex = Array.FindIndex(JoyDevices.AxisNames, n => n.Equals(b.Axis, StringComparison.OrdinalIgnoreCase));
                string? why = b.AxisIndex < 0 ? $"unknown Axis \"{b.Axis}\" (use {string.Join(", ", JoyDevices.AxisNames)})"
                    : !AxisActions.Contains(b.Action, StringComparer.OrdinalIgnoreCase) ? $"unknown axis Action \"{b.Action}\" (use {string.Join(", ", AxisActions)})"
                    : !cfg.Devices.ContainsKey(b.Device) ? $"Device \"{b.Device}\" is not listed under Devices"
                    : null;
                if (why != null)
                    cfg.Problems.Add($"Axes[{i}] ignored: {why}");
                else
                    cfg.Axes.Add(b);
            }
        }

        if (TryProp(root, "Buttons", out var buttons) && buttons.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var e in buttons.EnumerateArray())
            {
                i++;
                var b = new ButtonBinding
                {
                    Device = Str(e, "Device"),
                    Button = TryProp(e, "Button", out var bv) ? (bv.ValueKind == JsonValueKind.Number ? bv.GetRawText() : bv.GetString() ?? "") : "",
                    Action = Str(e, "Action"),
                    OutsideCockpit = Bool(e, "OutsideCockpit", false),
                };
                string? why = ResolveButton(b) ?? CheckButtonAction(b.Action)
                    ?? (!cfg.Devices.ContainsKey(b.Device) ? $"Device \"{b.Device}\" is not listed under Devices" : null);
                if (why != null)
                    cfg.Problems.Add($"Buttons[{i}] ignored: {why}");
                else
                    cfg.Buttons.Add(b);
            }
        }
        return cfg;
    }

    private static string? ResolveButton(ButtonBinding b)
    {
        string s = b.Button.Trim();
        if (int.TryParse(s, out int n))
        {
            if (n < 1 || n > JoyDevices.MaxButtons)
                return $"Button {n} is out of range 1..{JoyDevices.MaxButtons}";
            b.ButtonNumber = n;
            return null;
        }
        // POV hat direction: POV1Up, POV1Right, POV2Down ...
        if (s.StartsWith("POV", StringComparison.OrdinalIgnoreCase) && s.Length > 4 && char.IsDigit(s[3]))
        {
            int pov = s[3] - '1';
            string dir = s[4..];
            int d = dir.ToLowerInvariant() switch { "up" => 0, "right" => 1, "down" => 2, "left" => 3, _ => -1 };
            if (pov is >= 0 and < 4 && d >= 0)
            {
                b.PovIndex = pov;
                b.PovDirection = d;
                return null;
            }
        }
        return $"Button \"{b.Button}\" is not a number or POV1Up/POV1Right/POV1Down/POV1Left";
    }

    private static string? CheckButtonAction(string action)
    {
        if (ButtonActions.Contains(action, StringComparer.OrdinalIgnoreCase))
            return null;
        if (ToolbarSlot(action) > 0)
            return null;
        if (action.StartsWith("Key:", StringComparison.OrdinalIgnoreCase) && action.Length > 4)
            return null; // key names are checked by the game side, which knows them
        return $"unknown button Action \"{action}\" (use Toolbar1..Toolbar10, Key:Keyboard::X, or {string.Join(", ", ButtonActions)})";
    }

    /// <summary>"Toolbar3" -> 3; anything else -> 0.</summary>
    public static int ToolbarSlot(string action)
    {
        if (action.StartsWith("Toolbar", StringComparison.OrdinalIgnoreCase) && int.TryParse(action.AsSpan(7), out int n) && n is >= 1 and <= 10)
            return n;
        return 0;
    }

    private static bool TryProp(JsonElement e, string name, out JsonElement value)
    {
        value = default;
        if (e.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var p in e.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        return false;
    }

    private static string Str(JsonElement e, string name) =>
        TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static bool Bool(JsonElement e, string name, bool fallback) =>
        TryProp(e, name, out var v) ? v.ValueKind == JsonValueKind.True || (v.ValueKind != JsonValueKind.False && fallback) : fallback;

    private static float Num(JsonElement e, string name, float fallback) =>
        TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : fallback;

    // -----------------------------------------------------------------------------------------------

    public const string DefaultText = """
// SE2Joystick settings. Saved changes apply in game within a second, no restart needed.
// Lines starting with // are comments. After saving, check the plugin log: it lists anything it couldn't use.
// This folder (%APPDATA%\SpaceEngineers2\Joystick\) also holds the log and joystick-calibration.json.
{
  // Which controller plays which role. A role name is yours to choose; bindings below refer to it.
  // Value: part of the controller's name as Windows shows it ("Sol-R [R]"), or "#2" for the second
  // game controller Windows lists, or the instance GUID printed in the log.
  "Devices": {
    "Right": "Sol-R [R]",
    "Left":  "Sol-R [L]"
  },

  // false: the sticks do nothing unless you are seated in a cockpit (ships and rovers).
  // true:  they also fly/walk your character and their buttons work on foot.
  // A single binding can opt in on its own with "OutsideCockpit": true.
  "ActiveOutsideCockpit": false,

  // Ignore the sticks while another window has focus.
  "RequireGameFocus": true,

  // Log every button press and large axis movement (with its number) to the plugin log - handy for
  // finding which number a control has. Set false once your setup is done.
  "LogInput": true,

  // Axis actions (+ direction): Forward (+forward), StrafeRight (+right), Up (+up),
  //                             Pitch (+nose up), Yaw (+right), Roll (+right).
  // Axis names: X, Y, Z, RX, RY, RZ, Slider1, Slider2. On the Sol-R: X/Y = stick, RZ = twist,
  //   Z = throttle lever, RX/RY = mini-stick (the thumbwheel is buttons 37/38).
  //   DirectInput convention: X grows to the right, Y grows when you PULL the stick back.
  // Options: Invert, Deadzone (0..0.95, default 0.05), Curve (1 = linear, 2 = soft centre),
  //          Scale (default 1), Throttle (true = whole travel is 0..1, for a lever), OutsideCockpit.
  // Several bindings may drive the same action; they add up.
  // Sticks that don't rest at the centre (the Sol-R twist) need calibrating once: press Numpad - in
  // game, move everything to its limits, let go, press Numpad - again. Until then such an axis is ignored.
  "Axes": [
    { "Device": "Right", "Axis": "Y",  "Action": "Pitch",       "Deadzone": 0.04, "Curve": 1.5 },
    { "Device": "Right", "Axis": "X",  "Action": "Roll",        "Deadzone": 0.04, "Curve": 1.5 },
    { "Device": "Right", "Axis": "RZ", "Action": "Yaw",         "Deadzone": 0.20, "Curve": 1.5 },
    { "Device": "Left",  "Axis": "Y",  "Action": "Forward",     "Deadzone": 0.06, "Invert": true },
    { "Device": "Left",  "Axis": "X",  "Action": "StrafeRight", "Deadzone": 0.06 },
    { "Device": "Left",  "Axis": "RY", "Action": "Up",          "Deadzone": 0.10, "Invert": true }

    // Examples - move inside the list above (mind the commas) to use them:
    // { "Device": "Left",  "Axis": "Z",  "Action": "Forward", "Throttle": true, "Invert": true },  // lever = forward thrust
    // { "Device": "Left",  "Axis": "RZ", "Action": "Up",      "Deadzone": 0.20 },                   // left twist = up/down
  ],

  // Button numbers are the ones Windows' Game Controllers panel (joy.cpl) shows, 1..128.
  // A hat direction is "POV1Up", "POV1Right", "POV1Down" or "POV1Left".
  // Actions:
  //   Toolbar1 .. Toolbar10      use that slot of the current toolbar page (10 = the "0" slot)
  //   ToolbarNextPage, ToolbarPrevPage
  //   Boost                      hold to boost; double-tap latches it, like the keyboard key
  //   Forward, Backward, StrafeLeft, StrafeRight, Up, Down,
  //   PitchUp, PitchDown, YawLeft, YawRight, RollLeft, RollRight   full deflection while held
  //   Calibrate                  same as the calibrate key (Numpad -)
  //   Key:Keyboard::<key>        hold a keyboard key, so ANY game function bound to a key works.
  //                              Combos with +: "Key:Keyboard::Control+Keyboard::D1". Mouse buttons
  //                              work too: "Key:Mouse::Left" (fire), "Key:Mouse::Right".
  //                              Key names: D0-D9, A-Z, F1-F12, Space, Control, Shift, Alt, Tab,
  //                              Enter, Back, Insert, Delete, Home, End, PageUp, PageDown, Up, Down,
  //                              Left, Right, Numpad0-Numpad9, ...
  // Buttons 21 (left) and 23 (right) read as held all the time on the Sol-R (a mode switch?) - avoid them.
  "Buttons": [
    { "Device": "Right", "Button": 24, "Action": "Key:Mouse::Left" },   // trigger = left mouse button: use / fire the selected slot
    { "Device": "Left",  "Button": 24, "Action": "Key:Mouse::Right" },  // trigger = right mouse button
    { "Device": "Right", "Button": 26, "Action": "Toolbar1" },
    { "Device": "Right", "Button": 27, "Action": "Toolbar2" },
    { "Device": "Right", "Button": 35, "Action": "Toolbar3" },
    { "Device": "Right", "Button": 36, "Action": "Toolbar4" },
    { "Device": "Right", "Button": 39, "Action": "Toolbar5" },
    { "Device": "Left",  "Button": 26, "Action": "Toolbar6" },
    { "Device": "Left",  "Button": 27, "Action": "Toolbar7" },
    { "Device": "Left",  "Button": 35, "Action": "Toolbar8" },
    { "Device": "Left",  "Button": 36, "Action": "Toolbar9" },

    { "Device": "Right", "Button": 31, "Action": "ToolbarPrevPage" },
    { "Device": "Right", "Button": 33, "Action": "ToolbarNextPage" },

    { "Device": "Right", "Button": 28, "Action": "Boost" },
    { "Device": "Left",  "Button": 28, "Action": "Boost" }
  ]
}
""";
}
