using System.Runtime.CompilerServices;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers;
using Keen.Game2.Client.UI.HUD.Toolbar;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit;
using Keen.Game2.Simulation.GameSystems.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Input;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using SE2Core;
using SE2Joystick.Joy;

namespace SE2Joystick.Game;

/// <summary>
/// Routes one frame of stick input into the game. Everything here runs on the game's input thread,
/// right after the game dispatched its own keyboard/mouse actions (postfix on
/// GameInputProcessorComponent.ProcessInput), so it calls the same handler methods a key press would.
/// </summary>
internal static class JoyGame
{
    // Input handlers between Activate and Deactivate. The one whose movement context is live is in control.
    private static readonly List<CockpitInputHandlerComponent> Cockpits = new();
    private static readonly List<CharacterMovementInputHandlerComponent> Characters = new();
    private static readonly object ToolbarLock = new();
    private static readonly List<WeakReference<ToolbarScreenViewModel>> Toolbars = new();

    // Cockpit state (input thread).
    private static CockpitInputHandlerComponent? _cockpit;     // controlled now and allowed to fly
    private static Vector3 _cockpitMove, _cockpitTargetTurn;   // what the UpdateControlData prefix adds
    private static Vector3 _appliedMove, _appliedTargetTurn;   // what was last pushed through UpdateControlData
    private static bool _loggedTargetMode;
    private static Vector3 _angularTurn;                       // angular (default) gyro mode: rate on top of the game's
    private static bool _angularWritten;
    private static Vector3 _lastWrittenTav, _lastGameTav;
    private static bool _boostHeld;
    private static string _lastState = "";

    // Character state.
    private static CharacterMovementInputHandlerComponent? _character;
    private static Vector3 _charMove, _charTurn, _appliedCharMove, _appliedCharTurn;
    private static bool _charBoostHeld;

    // Keys: what the keyboard/mouse devices should also hold. Replaced as a whole (read on the device thread).
    private static VirtualKeys _virtualKeys = new();
    private static readonly ConditionalWeakTable<object, HashSet<InputId>> LastVirtual = new();
    private static readonly Dictionary<string, InputId?> KeyNames = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object Lock = new();
    private static bool _started;
    private static bool _notedProcessor;
    private static long _lastFrameTicks;
    private static long _lastFrameMs;
    private static int _errors;

    // ----------------------------------------------------------------------------- tracking

    public static void Track(InputHandlerBaseComponent handler, bool live)
    {
        lock (Lock)
            TrackLocked(handler, live);
    }

    private static void TrackLocked(InputHandlerBaseComponent handler, bool live)
    {
        switch (handler)
        {
            case CockpitInputHandlerComponent c:
                if (live) { if (!Cockpits.Contains(c)) Cockpits.Add(c); }
                else
                {
                    if (c == _cockpit)
                        ReleaseCockpit("left the cockpit");
                    Cockpits.Remove(c);
                }
                break;
            case CharacterMovementInputHandlerComponent ch:
                if (live) { if (!Characters.Contains(ch)) Characters.Add(ch); }
                else
                {
                    if (ch == _character)
                        ReleaseCharacter();
                    Characters.Remove(ch);
                }
                break;
        }
    }

    public static void TrackToolbar(ToolbarScreenViewModel vm)
    {
        lock (ToolbarLock)
        {
            Toolbars.RemoveAll(w => !w.TryGetTarget(out _));
            Toolbars.Add(new WeakReference<ToolbarScreenViewModel>(vm));
        }
    }

    // ----------------------------------------------------------------------------- the frame

    public static void Frame(GameInputProcessorComponent processor)
    {
        lock (Lock)
        {
            try
            {
                FrameLocked(processor);
            }
            catch (Exception ex)
            {
                // Never let an error leave a ship thrusting or a key held: drop everything we hold.
                Error("input frame", ex);
                try { ReleaseCockpit("error"); } catch { }
                try { ReleaseCharacter(); } catch { }
                Volatile.Write(ref _virtualKeys, new VirtualKeys());
            }
        }
    }

    private static void FrameLocked(GameInputProcessorComponent processor)
    {
        if (!_started)
        {
            _started = true;
            JoyConfig.Load();
            JoyCalibration.Load();
            JoyDevices.Start();
            Log.Write("Joystick input running (first input frame).");
        }

        // Which handler is the player controlling, and is its input reachable (no menu/terminal capturing it)?
        CockpitInputHandlerComponent? cockpit = null;
        CharacterMovementInputHandlerComponent? character = null;
        bool blocked = false;
        bool otherProcessor = false;
        foreach (var c in Cockpits)
            if (Controls(c, processor, out bool b, ref otherProcessor)) { cockpit = c; blocked = b; break; }
        if (cockpit == null)
            foreach (var ch in Characters)
                if (Controls(ch, processor, out bool b, ref otherProcessor)) { character = ch; blocked = b; break; }

        // The player's handler is fed by a different input processor (another session): that one acts.
        if (cockpit == null && character == null && otherProcessor)
            return;
        // Several processors may run in one frame; act once per frame.
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (cockpit == null && character == null && now - _lastFrameTicks < System.Diagnostics.Stopwatch.Frequency / 500)
            return;
        _lastFrameTicks = now;

        Interlocked.Exchange(ref _lastFrameMs, Environment.TickCount64);

        bool cockpitOk = cockpit != null && !blocked && Hooks.Cockpit.On && CockpitEnabled(cockpit);
        bool footOk = character != null && !blocked && Hooks.Character.On;

        JoyFrame frame;
        try { frame = JoyMapper.Build(cockpitOk, footOk); }
        catch (Exception ex) { Error("mapping", ex); frame = JoyFrame.Empty; }

        string state = cockpit != null ? (blocked ? "cockpit (input captured by a screen)" : cockpitOk ? "cockpit" : "cockpit (disabled)")
            : character != null ? (blocked ? "on foot (input captured by a screen)" : "on foot") : "not controlling anything";
        if (state != _lastState)
        {
            _lastState = state;
            Log.Write($"Player: {state}.");
        }

        // ---- cockpit
        try
        {
            if (_cockpit != null && _cockpit != (cockpitOk ? cockpit : null))
                ReleaseCockpit(cockpit == null ? "no cockpit" : "cockpit not flyable now");
            if (cockpitOk && Hooks.Cockpit.On)
                ApplyCockpit(cockpit!, frame);
        }
        catch (Exception ex) { Error("cockpit", ex); }

        // ---- character
        try
        {
            if (_character != null && _character != (footOk ? character : null))
                ReleaseCharacter();
            if (footOk)
                ApplyCharacter(character!, frame);
        }
        catch (Exception ex) { Error("character", ex); }

        // ---- toolbar
        if (frame.Pressed.Count > 0 && Hooks.Toolbar.On)
        {
            try
            {
                foreach (var action in frame.Pressed)
                    ToolbarAction(action);
            }
            catch (Exception ex) { Error("toolbar", ex); }
        }

        // ---- keys
        if (Hooks.Keys.On)
        {
            try { PublishKeys(frame.HeldKeys); }
            catch (Exception ex) { Error("keys", ex); }
        }
    }

    /// <summary>True when the player controls this handler (its movement context is live) and it is fed
    /// by this processor. <paramref name="blocked"/>: a context above it captures all input (terminal,
    /// menus, chat). <paramref name="otherProcessor"/> is set when it is live but fed by another processor.</summary>
    private static bool Controls(InputHandlerBaseComponent h, GameInputProcessorComponent processor, out bool blocked, ref bool otherProcessor)
    {
        blocked = false;
        var ctx = MovementContext(h);
        if (ctx == null || !ctx.IsActive)
            return false;
        // The handler's injected IInputProcessor service is normally this very component. If it is some
        // other kind of object, don't filter on it (and say so once).
        var own = Hooks.HandlerProcessor!.GetValue(h);
        if (own is GameInputProcessorComponent ownProcessor && !ReferenceEquals(ownProcessor, processor))
        {
            otherProcessor = true;
            return false;
        }
        if (own is not GameInputProcessorComponent && !_notedProcessor)
        {
            _notedProcessor = true;
            Log.Write($"Note: input handler's processor is {own?.GetType().FullName ?? "null"}, not GameInputProcessorComponent; not filtering by processor.");
        }
        var stack = processor.ActiveContexts;
        for (int i = Math.Max(0, ctx.LayerIndex + 1); i < stack.Count; i++)
        {
            var above = stack[i];
            if (above != null && above.CapturesAll)
            {
                blocked = true;
                break;
            }
        }
        return true;
    }

    private static InputContext? MovementContext(InputHandlerBaseComponent h)
    {
        var contexts = Hooks.HandlerContexts!.GetValue(h) as Dictionary<StringId, InputContext>;
        return contexts != null && contexts.TryGetValue(InputKinds.Movement, out var ctx) ? ctx : null;
    }

    // ----------------------------------------------------------------------------- cockpit

    private static bool CockpitEnabled(CockpitInputHandlerComponent h) =>
        Hooks.CockpitControllable!.GetValue(h) is CockpitControllableComponent c && c.IsEnabled;

    private static void ApplyCockpit(CockpitInputHandlerComponent h, JoyFrame frame)
    {
        bool targetMode = Hooks.CockpitTargetGyro!.GetValue(h) is true;
        if (_cockpit != h || targetMode != _loggedTargetMode)
        {
            if (_cockpit != h)
            {
                _cockpit = h;
                _appliedMove = _appliedTargetTurn = Vector3.Zero;
                _angularWritten = false;
            }
            _loggedTargetMode = targetMode;
            Log.Write($"Flying with the joysticks ({(targetMode ? "target-based gyro" : "angular gyro")}).");
        }

        _cockpitMove = frame.Move;
        _cockpitTargetTurn = targetMode ? frame.Turn : Vector3.Zero;
        _angularTurn = targetMode ? Vector3.Zero : frame.Turn;

        if (!Near(_cockpitMove, _appliedMove) || !Near(_cockpitTargetTurn, _appliedTargetTurn))
        {
            _appliedMove = _cockpitMove;
            _appliedTargetTurn = _cockpitTargetTurn;
            Hooks.CockpitUpdateControlData!.Invoke(h, null); // the prefix adds the stick
        }

        if (!targetMode)
            ApplyAngular(h);

        if (Hooks.Boost.On && frame.Boost != _boostHeld)
        {
            _boostHeld = frame.Boost;
            Hooks.CockpitHandleBoost!.Invoke(h, new object[] { _boostHeld, _boostHeld ? ControlActivation.Start : ControlActivation.End });
        }
    }

    /// <summary>For the UpdateControlData prefix: what to add for this handler right now.</summary>
    public static bool CockpitContribution(CockpitInputHandlerComponent h, out Vector3 move, out Vector3 targetTurn)
    {
        lock (Lock)
        {
            move = _cockpitMove;
            targetTurn = _cockpitTargetTurn;
            return h == _cockpit && (move != Vector3.Zero || targetTurn != Vector3.Zero);
        }
    }

    /// <summary>
    /// Angular (default) gyro mode. The game turns the mouse into a "virtual stick" and writes the grid's
    /// AngularControlData.TargetAngularVelocity (rad/s, grid frame) every tick. A joystick is a real stick:
    /// its deflection IS the rate, so it is added on top of the game's value here - from the input frame
    /// and again after the game's own per-tick job (which would otherwise overwrite it).
    /// </summary>
    public static void ApplyAngular(CockpitInputHandlerComponent h)
    {
        lock (Lock)
            ApplyAngularLocked(h);
    }

    private static void ApplyAngularLocked(CockpitInputHandlerComponent h)
    {
        if (h != _cockpit)
            return;
        Vector3 joy = _angularTurn;
        bool active = joy != Vector3.Zero;
        if (!active && !_angularWritten)
            return;

        if (Hooks.CockpitBlock!.GetValue(h) is not CubeBlockComponent block)
            return;
        var gridData = block.Grid.Data;
        var data = gridData.Get<AngularControlData>();
        Vector3 current = data.TargetAngularVelocity;
        // If nobody wrote since we did, the game's own value is the one we built on last time.
        Vector3 gameTav = _angularWritten && current == _lastWrittenTav ? _lastGameTav : current;

        if (!active)
        {
            data.TargetAngularVelocity = gameTav;
            gridData.Set(data);
            _angularWritten = false;
            return;
        }

        float limit = Hooks.CockpitVelocityLimits!.GetValue(h) is IVelocityLimitProvider v ? v.AngularVelocityLimit : 0f;
        if (limit <= 0f)
            return;
        Quaternion orientation = block.Data.GetRelativeTransform().Orientation;
        Vector3 gameLocal = Quaternion.Inverse(orientation) * gameTav / limit;
        // Cockpit-local rotation vector: +X pitches the nose up, +Y yaws left, +Z rolls left.
        Vector3 joyLocal = new Vector3(joy.X, -joy.Y, -joy.Z);
        Vector3 sum = new Vector3(
            Math.Clamp(gameLocal.X + joyLocal.X, -1f, 1f),
            Math.Clamp(gameLocal.Y + joyLocal.Y, -1f, 1f),
            Math.Clamp(gameLocal.Z + joyLocal.Z, -1f, 1f));
        float lengthSquared = sum.LengthSquared();
        if (lengthSquared > 1f)
            sum /= MathF.Sqrt(lengthSquared); // the game's own cap: total rate never exceeds the limit
        Vector3 tav = orientation * (sum * limit);

        data.TargetAngularVelocity = tav;
        gridData.Set(data);
        _angularWritten = true;
        _lastWrittenTav = tav;
        _lastGameTav = gameTav;
    }

    private static void ReleaseCockpit(string why)
    {
        var h = _cockpit;
        if (h == null)
            return;
        _cockpitMove = _cockpitTargetTurn = _angularTurn = Vector3.Zero;
        try
        {
            if (_appliedMove != Vector3.Zero || _appliedTargetTurn != Vector3.Zero)
                Hooks.CockpitUpdateControlData?.Invoke(h, null);
            if (_angularWritten)
                ApplyAngular(h);
            if (_boostHeld && Hooks.Boost.On)
                Hooks.CockpitHandleBoost?.Invoke(h, new object[] { false, ControlActivation.End });
        }
        catch (Exception ex) { Error("cockpit release", ex); }
        _appliedMove = _appliedTargetTurn = Vector3.Zero;
        _angularWritten = false;
        _boostHeld = false;
        _cockpit = null;
        Log.Write($"Joysticks released the cockpit ({why}).");
    }

    // ----------------------------------------------------------------------------- character

    private static void ApplyCharacter(CharacterMovementInputHandlerComponent h, JoyFrame frame)
    {
        if (_character != h)
        {
            _character = h;
            _appliedCharMove = _appliedCharTurn = Vector3.Zero;
        }
        _charMove = frame.Move;
        _charTurn = frame.Turn;
        // Look rotation is a per-call rate in the character controller, so keep pushing while turning.
        if (!Near(_charMove, _appliedCharMove) || !Near(_charTurn, _appliedCharTurn) || _charTurn != Vector3.Zero)
        {
            _appliedCharMove = _charMove;
            _appliedCharTurn = _charTurn;
            Hooks.CharacterUpdateMovement!.Invoke(h, null);
        }
        if (frame.Boost != _charBoostHeld)
        {
            _charBoostHeld = frame.Boost;
            Hooks.CharacterHandleBoostMode!.Invoke(h, new object[] { _charBoostHeld, _charBoostHeld ? ControlActivation.Start : ControlActivation.End });
        }
    }

    public static bool CharacterContribution(CharacterMovementInputHandlerComponent h, out Vector3 move, out Vector3 turn, out float rollCoefficient)
    {
        bool mine;
        lock (Lock)
        {
            move = _charMove;
            turn = _charTurn;
            mine = h == _character;
        }
        rollCoefficient = Hooks.CharacterDefinition?.GetValue(h) is CharacterMovementInputHandlerDefinition d ? d.KeyboardRollControlInputValueCoefficient : 1f;
        return mine && (move != Vector3.Zero || turn != Vector3.Zero);
    }

    private static void ReleaseCharacter()
    {
        var h = _character;
        if (h == null)
            return;
        _charMove = _charTurn = Vector3.Zero;
        try
        {
            if (_appliedCharMove != Vector3.Zero || _appliedCharTurn != Vector3.Zero)
                Hooks.CharacterUpdateMovement?.Invoke(h, null);
            if (_charBoostHeld)
                Hooks.CharacterHandleBoostMode?.Invoke(h, new object[] { false, ControlActivation.End });
        }
        catch (Exception ex) { Error("character release", ex); }
        _appliedCharMove = _appliedCharTurn = Vector3.Zero;
        _charBoostHeld = false;
        _character = null;
    }

    // ----------------------------------------------------------------------------- toolbar

    private static void ToolbarAction(string action)
    {
        var vm = ActiveToolbar();
        if (vm == null)
        {
            Log.Write($"{action}: no toolbar is taking input right now.");
            return;
        }
        int slot = JoyConfig.ToolbarSlot(action);
        if (slot > 0)
            vm.SelectTile(slot - 1, explicitSelection: true);
        else if (action.Equals("ToolbarNextPage", StringComparison.OrdinalIgnoreCase))
            Hooks.ToolbarNext!.Invoke(vm, null);
        else if (action.Equals("ToolbarPrevPage", StringComparison.OrdinalIgnoreCase))
            Hooks.ToolbarPrevious!.Invoke(vm, null);
        if (JoyConfig.Current.LogInput)
            Log.Write($"Toolbar: {action}");
    }

    /// <summary>The toolbar the number keys would reach: newest live one whose input context is active.</summary>
    private static ToolbarScreenViewModel? ActiveToolbar()
    {
        ToolbarScreenViewModel? fallback = null;
        lock (ToolbarLock)
        {
            for (int i = Toolbars.Count - 1; i >= 0; i--)
            {
                if (!Toolbars[i].TryGetTarget(out var vm) || Hooks.ToolbarDisposed!.GetValue(vm) is true)
                {
                    Toolbars.RemoveAt(i);
                    continue;
                }
                if (!vm.Visible)
                    continue;
                if (vm.InputContext?.IsActive == true)
                    return vm;
                fallback ??= vm;
            }
        }
        return fallback;
    }

    // ----------------------------------------------------------------------------- keys

    private static void PublishKeys(HashSet<string> names)
    {
        var current = Volatile.Read(ref _virtualKeys);
        if (names.Count == 0 && current.Keyboard.Count == 0 && current.Mouse.Count == 0)
            return;
        var next = new VirtualKeys();
        foreach (var name in names)
            if (ResolveKey(name, out bool mouse) is InputId id)
                (mouse ? next.Mouse : next.Keyboard).Add(id);
        if (!next.Keyboard.SetEquals(current.Keyboard) || !next.Mouse.SetEquals(current.Mouse))
            Volatile.Write(ref _virtualKeys, next);
    }

    private static InputId? ResolveKey(string name, out bool mouse)
    {
        mouse = name.StartsWith("Mouse::", StringComparison.OrdinalIgnoreCase);
        if (KeyNames.TryGetValue(name, out var cached))
            return cached;
        InputId? id = mouse ? MouseInputs.TryGetInputFromName(name)
            : name.StartsWith("Keyboard::", StringComparison.OrdinalIgnoreCase) ? KeyboardInputs.TryGetInputFromName(name)
            : KeyboardInputs.TryGetInputFromName("Keyboard::" + name);
        if (id is InputId v && v.Type != InputType.Digital)
            id = null;
        KeyNames[name] = id;
        if (id == null)
            Log.Write($"Key \"{name}\" is not a keyboard key or mouse button the game knows (e.g. Keyboard::Z, Keyboard::D1, Mouse::Left).");
        return id;
    }

    /// <summary>
    /// Postfix on the keyboard/mouse device's per-frame state update. Adds the held virtual keys to the
    /// device's active set and keeps its "changed" set right, so the game sees an ordinary press/release.
    /// The device diffs against what was active before (which includes what we added), so
    /// "was it down last frame" = changed XOR really-down-now.
    /// </summary>
    public static void InjectKeys(object device)
    {
        var keys = Volatile.Read(ref _virtualKeys);
        // Input frames stopped (world unloaded, feature off): hold nothing.
        if (Environment.TickCount64 - Interlocked.Read(ref _lastFrameMs) > 500)
            keys = NoKeys;
        bool isMouse = device.GetType().Name.Contains("Mouse", StringComparison.Ordinal);
        var want = isMouse ? keys.Mouse : keys.Keyboard;
        var last = LastVirtual.GetOrCreateValue(device);
        if (want.Count == 0 && last.Count == 0)
            return;
        if (Hooks.DeviceActiveInputs!.GetValue(device) is not HashSet<InputId> active
            || Hooks.DeviceChangedInputs!.GetValue(device) is not HashSet<InputId> changed)
            return;

        foreach (var k in want.Union(last).ToList())
        {
            bool reallyDown = active.Contains(k);
            bool wasDown = changed.Contains(k) != reallyDown;
            bool down = reallyDown || want.Contains(k);
            if (down)
                active.Add(k);
            if (wasDown != down)
                changed.Add(k);
            else
                changed.Remove(k);
        }
        last.Clear();
        last.UnionWith(want);
    }

    private static readonly VirtualKeys NoKeys = new();

    private sealed class VirtualKeys
    {
        public readonly HashSet<InputId> Keyboard = new();
        public readonly HashSet<InputId> Mouse = new();
    }

    // ----------------------------------------------------------------------------- helpers

    private static bool Near(Vector3 a, Vector3 b) => (a - b).LengthSquared() < 1e-6f;

    private static void Error(string where, Exception ex)
    {
        _errors++;
        if (_errors <= 10 || _errors % 600 == 0)
            Log.Write($"Error in {where} (#{_errors}): {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
    }
}
