using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace GestureSpire.Runtime;

/// <summary>
/// Switches the game between its normal mouse mode and its built-in controller focus navigation
/// (the mode used by gamepads / keyboard-only play). While in controller mode the game keeps the
/// selection on interactive objects and moves it with the ui_left/right/up/down actions.
/// </summary>
internal static class ControllerMode
{
    private static readonly MethodInfo? CheckForControllerInput =
        AccessTools.Method(typeof(NControllerManager), "CheckForControllerInput");
    private static readonly MethodInfo? ControlModeChanged =
        AccessTools.Method(typeof(NControllerManager), "ControlModeChanged");
    private static readonly MethodInfo? InputTypeSetter =
        AccessTools.PropertySetter(typeof(NControllerManager), nameof(NControllerManager.InputType));

    public static NControllerManager? Manager => NControllerManager.Instance;

    public static InputType CurrentType => Manager?.InputType ?? InputType.MouseAndKeyboard;

    public static bool IsActive => Manager?.IsUsingDirectionalNavigation ?? false;

    /// <summary>Puts the game into controller focus-navigation mode. Returns true when it is active afterwards.</summary>
    public static bool Enter(out string error)
    {
        error = string.Empty;
        var manager = Manager;
        if (manager == null)
        {
            error = "controller manager unavailable";
            return false;
        }
        if (manager.IsUsingDirectionalNavigation)
        {
            return true;
        }
        try
        {
            // Preferred path: let the game run its own "controller detected" routine with a synthetic
            // controller action (not dispatched into the tree, so it triggers no game action itself).
            if (CheckForControllerInput != null)
            {
                var evt = new InputEventAction { Action = Controller.faceButtonSouth, Pressed = true };
                CheckForControllerInput.Invoke(manager, new object[] { evt });
                if (manager.IsUsingDirectionalNavigation)
                {
                    return true;
                }
            }

            // Fallback: perform the same state change directly.
            if (InputTypeSetter == null)
            {
                error = "InputType setter not found";
                return false;
            }
            InputTypeSetter.Invoke(manager, new object[] { InputType.Controller });
            NGame.Instance?.SetMouseBehaviorRecursive(Control.MouseBehaviorRecursiveEnum.Disabled);
            ActiveScreenContext.Instance.FocusOnDefaultControl();
            manager.EmitSignal(NControllerManager.SignalName.ControllerDetected);
            ControlModeChanged?.Invoke(manager, null);
            return manager.IsUsingDirectionalNavigation;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            Log.Error($"[GestureSpire] entering controller mode failed: {ex}");
            return false;
        }
    }

    /// <summary>Returns the game to its normal mouse &amp; keyboard mode.</summary>
    public static void Leave()
    {
        var manager = Manager;
        if (manager == null)
        {
            return;
        }
        try
        {
            if (manager.InputType != InputType.MouseAndKeyboard)
            {
                manager.ForceMouseMode();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] leaving controller mode failed: {ex.Message}");
        }
    }
}
