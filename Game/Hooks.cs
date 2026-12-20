using System.Reflection;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers;
using Keen.Game2.Client.UI.HUD.Toolbar;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Input;
using SE2Core;

namespace SE2Joystick.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core checks everything exists
/// before patching and switches off only the feature whose part is missing, with a log line.
///
///   Joystick input   - per input frame (postfix on the game's own input job) read the sticks and route
///                      them; track which input handler (cockpit / character) the player controls.
///   Cockpit flight   - add stick thrust to the cockpit's movement inputs, stick rotation to the
///                      gyro target (ships and rovers: they share the cockpit's controls).
///   Cockpit boost    - Boost button = the cockpit's own boost key handler (hold, double-tap latch).
///   Toolbar buttons  - slot N / next page / previous page on the toolbar the number keys would reach.
///   Character        - optional (joystick.json): fly/walk the character when not seated.
///   Key bindings     - "Key:Keyboard::X" / "Key:Mouse::Left": hold a key or mouse button, for any function.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Input = null!, Cockpit = null!, TargetRoll = null!, Boost = null!, Toolbar = null!, Character = null!, Keys = null!;

    // Input handler base
    internal static FieldInfo? HandlerContexts, HandlerProcessor;
    // Cockpit
    internal static FieldInfo? CockpitBlock, CockpitControllable, CockpitVelocityLimits, CockpitTargetGyro;
    internal static MethodBase? CockpitUpdateControlData, CockpitHandleBoost;
    // Toolbar
    internal static FieldInfo? ToolbarDisposed;
    internal static MethodBase? ToolbarNext, ToolbarPrevious;
    // Character
    internal static MethodBase? CharacterUpdateMovement, CharacterHandleBoostMode;
    internal static FieldInfo? CharacterDefinition;
    // Keys
    internal static FieldInfo? DeviceActiveInputs, DeviceChangedInputs;

    public static void Declare()
    {
        Input = Feature.Define("Joystick input", f =>
        {
            f.Postfix(typeof(GameInputProcessorComponent), "ProcessInput", typeof(Hooks), nameof(ProcessInputPostfix));
            f.Postfix(typeof(InputHandlerBaseComponent), "Activate", typeof(Hooks), nameof(HandlerActivated));
            f.Postfix(typeof(InputHandlerBaseComponent), "Deactivate", typeof(Hooks), nameof(HandlerDeactivated));
            HandlerContexts = f.NeedField(typeof(InputHandlerBaseComponent), "_inputContexts");
            HandlerProcessor = f.NeedField(typeof(InputHandlerBaseComponent), "_inputProcessor");
        });

        Cockpit = Feature.Define("Cockpit flight", f =>
        {
            var t = typeof(CockpitInputHandlerComponent);
            f.Prefix(t, "UpdateControlData", typeof(Hooks), nameof(CockpitControlPrefix));
            f.Postfix(t, "UpdateControlData", typeof(Hooks), nameof(CockpitControlPostfix));
            f.Postfix(t, "UpdateRotationData", typeof(Hooks), nameof(CockpitRotationPostfix));
            CockpitUpdateControlData = f.NeedMethod(t, "UpdateControlData");
            CockpitBlock = f.NeedField(t, "_observedBlock");
            CockpitControllable = f.NeedField(t, "_observedCockpit");
            CockpitVelocityLimits = f.NeedField(t, "_velocityLimits");
            CockpitTargetGyro = f.NeedField(t, "_targetBasedGyro");
        }, Input);

        // Target-based gyro (the default for stock cockpits and seats): the game reads roll in its own
        // per-tick reticle job, not in UpdateControlData, so the stick's roll is added around that job too.
        TargetRoll = Feature.Define("Cockpit roll (target gyro)", f =>
        {
            var t = typeof(CockpitInputHandlerComponent);
            f.Prefix(t, "ComputeReticlePositioning", typeof(Hooks), nameof(ReticleRollPrefix));
            f.Postfix(t, "ComputeReticlePositioning", typeof(Hooks), nameof(ReticleRollPostfix));
        }, Cockpit);

        Boost = Feature.Define("Cockpit boost", f =>
        {
            CockpitHandleBoost = f.NeedMethod(typeof(CockpitInputHandlerComponent), "HandleBoost");
        }, Cockpit);

        Toolbar = Feature.Define("Toolbar buttons", f =>
        {
            var t = typeof(ToolbarScreenViewModel);
            f.Postfix(t, ".ctor", typeof(Hooks), nameof(ToolbarCreated), allOverloads: true);
            ToolbarDisposed = f.NeedField(t, "_disposed");
            ToolbarNext = f.NeedMethod(t, "SelectNextToolbar");
            ToolbarPrevious = f.NeedMethod(t, "SelectPreviousToolbar");
        }, Input);

        Character = Feature.Define("Character (outside cockpit)", f =>
        {
            var t = typeof(CharacterMovementInputHandlerComponent);
            f.Prefix(t, "UpdateMovement", typeof(Hooks), nameof(CharacterMovePrefix));
            f.Postfix(t, "UpdateMovement", typeof(Hooks), nameof(CharacterMovePostfix));
            CharacterUpdateMovement = f.NeedMethod(t, "UpdateMovement");
            CharacterHandleBoostMode = f.NeedMethod(t, "HandleBoostMode");
            CharacterDefinition = f.NeedField(t, "_definition");
        }, Input);

        Keys = Feature.Define("Key bindings", f =>
        {
            f.Postfix("Keen.VRage.Platform.Windows.Input.KeyboardDevice", "Update", typeof(Hooks), nameof(DeviceUpdated),
                args: new[] { typeof(SharpDX.DirectInput.KeyboardState) });
            f.Postfix("Keen.VRage.Platform.Windows.Input.MouseDevice", "Update", typeof(Hooks), nameof(DeviceUpdated),
                args: new[] { typeof(SharpDX.DirectInput.MouseState) });
            DeviceActiveInputs = f.NeedField("Keen.VRage.Platform.Windows.Input.WindowsDeviceInstance", "_activeInputs");
            DeviceChangedInputs = f.NeedField("Keen.VRage.Platform.Windows.Input.WindowsDeviceInstance", "_changedInputs");
        }, Input);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick() { }

    // ------------------------------------------------------------------------------- input frame

    private static void ProcessInputPostfix(GameInputProcessorComponent __instance) => JoyGame.Frame(__instance);

    private static void HandlerActivated(InputHandlerBaseComponent __instance) => JoyGame.Track(__instance, live: true);

    private static void HandlerDeactivated(InputHandlerBaseComponent __instance) => JoyGame.Track(__instance, live: false);

    // ------------------------------------------------------------------------------- cockpit

    internal struct CockpitSaved
    {
        public bool Valid;
        public MovementInputs Inputs;
        public float LookUp, LookDown, LookLeft, LookRight;
    }

    /// <summary>Adds the stick to the keyboard's values just for this call; the postfix puts the keyboard's back.</summary>
    private static void CockpitControlPrefix(CockpitInputHandlerComponent __instance, ref MovementInputs ____movementInputs,
        ref float ____lookUp, ref float ____lookDown, ref float ____lookLeft, ref float ____lookRight, out CockpitSaved __state)
    {
        __state = default;
        if (!JoyGame.CockpitContribution(__instance, out var move, out var targetTurn))
            return;
        __state = new CockpitSaved
        {
            Valid = true, Inputs = ____movementInputs,
            LookUp = ____lookUp, LookDown = ____lookDown, LookLeft = ____lookLeft, LookRight = ____lookRight,
        };
        var m = ____movementInputs;
        AddAxis(ref m.Forward, ref m.Backward, move.Z);
        AddAxis(ref m.Right, ref m.Left, move.X);
        AddAxis(ref m.Up, ref m.Down, move.Y);
        AddAxis(ref m.RollRight, ref m.RollLeft, targetTurn.Z);
        ____movementInputs = m;
        AddAxis(ref ____lookUp, ref ____lookDown, targetTurn.X);
        AddAxis(ref ____lookRight, ref ____lookLeft, targetTurn.Y);
    }

    private static void CockpitControlPostfix(ref MovementInputs ____movementInputs,
        ref float ____lookUp, ref float ____lookDown, ref float ____lookLeft, ref float ____lookRight, CockpitSaved __state)
    {
        if (!__state.Valid)
            return;
        var m = ____movementInputs;
        var s = __state.Inputs;
        m.Forward = s.Forward; m.Backward = s.Backward;
        m.Right = s.Right; m.Left = s.Left;
        m.Up = s.Up; m.Down = s.Down;
        m.RollRight = s.RollRight; m.RollLeft = s.RollLeft;
        ____movementInputs = m; // Pitch/Yaw stay as the game just computed them
        ____lookUp = __state.LookUp; ____lookDown = __state.LookDown;
        ____lookLeft = __state.LookLeft; ____lookRight = __state.LookRight;
    }

    internal struct RollSaved
    {
        public bool Valid;
        public float RollRight, RollLeft;
    }

    /// <summary>Target-gyro roll: add the stick's roll just while the game's reticle job reads it.</summary>
    private static void ReticleRollPrefix(CockpitInputHandlerComponent __instance, ref MovementInputs ____movementInputs, out RollSaved __state)
    {
        __state = default;
        if (!JoyGame.CockpitContribution(__instance, out _, out var targetTurn) || targetTurn.Z == 0f)
            return;
        var m = ____movementInputs;
        __state = new RollSaved { Valid = true, RollRight = m.RollRight, RollLeft = m.RollLeft };
        AddAxis(ref m.RollRight, ref m.RollLeft, targetTurn.Z);
        ____movementInputs = m;
    }

    private static void ReticleRollPostfix(ref MovementInputs ____movementInputs, RollSaved __state)
    {
        if (!__state.Valid)
            return;
        var m = ____movementInputs;
        m.RollRight = __state.RollRight;
        m.RollLeft = __state.RollLeft;
        ____movementInputs = m;
    }

    /// <summary>The game's per-tick gyro job just wrote its own target; lay the stick's rate on top.</summary>
    private static void CockpitRotationPostfix(CockpitInputHandlerComponent __instance) => JoyGame.ApplyAngular(__instance);

    internal static void AddAxis(ref float positive, ref float negative, float value)
    {
        if (value > 0f)
            positive = Math.Min(1f, positive + value);
        else if (value < 0f)
            negative = Math.Min(1f, negative - value);
    }

    // ------------------------------------------------------------------------------- toolbar

    private static void ToolbarCreated(ToolbarScreenViewModel __instance) => JoyGame.TrackToolbar(__instance);

    // ------------------------------------------------------------------------------- character

    internal struct CharacterSaved
    {
        public bool Valid;
        public MovementInputs Inputs;
        public float LookUp, LookDown, LookLeft, LookRight;
    }

    private static void CharacterMovePrefix(CharacterMovementInputHandlerComponent __instance, ref MovementInputs ____basicMovementInputs,
        ref float ____lookUp, ref float ____lookDown, ref float ____lookLeft, ref float ____lookRight, out CharacterSaved __state)
    {
        __state = default;
        if (!JoyGame.CharacterContribution(__instance, out var move, out var turn, out float rollCoefficient))
            return;
        __state = new CharacterSaved
        {
            Valid = true, Inputs = ____basicMovementInputs,
            LookUp = ____lookUp, LookDown = ____lookDown, LookLeft = ____lookLeft, LookRight = ____lookRight,
        };
        var m = ____basicMovementInputs;
        AddAxis(ref m.Forward, ref m.Backward, move.Z);
        AddAxis(ref m.Right, ref m.Left, move.X);
        AddAxis(ref m.Up, ref m.Down, move.Y);
        AddAxis(ref m.RollRight, ref m.RollLeft, turn.Z * rollCoefficient);
        ____basicMovementInputs = m;
        AddAxis(ref ____lookUp, ref ____lookDown, turn.X);
        AddAxis(ref ____lookRight, ref ____lookLeft, turn.Y);
    }

    private static void CharacterMovePostfix(ref MovementInputs ____basicMovementInputs,
        ref float ____lookUp, ref float ____lookDown, ref float ____lookLeft, ref float ____lookRight, CharacterSaved __state)
    {
        if (!__state.Valid)
            return;
        var m = ____basicMovementInputs;
        var s = __state.Inputs;
        m.Forward = s.Forward; m.Backward = s.Backward;
        m.Right = s.Right; m.Left = s.Left;
        m.Up = s.Up; m.Down = s.Down;
        m.RollRight = s.RollRight; m.RollLeft = s.RollLeft;
        ____basicMovementInputs = m;
        ____lookUp = __state.LookUp; ____lookDown = __state.LookDown;
        ____lookLeft = __state.LookLeft; ____lookRight = __state.LookRight;
    }

    // ------------------------------------------------------------------------------- keys

    /// <summary>Keyboard and mouse device, after they read the real hardware: hold the bound keys too.</summary>
    private static void DeviceUpdated(object __instance) => JoyGame.InjectKeys(__instance);
}
