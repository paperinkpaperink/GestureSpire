using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;

namespace GestureSpire.Runtime;

/// <summary>
/// Restricts which objects can hold the focus selection during combat:
///   * idle (no card / potion waiting for a target): creature hitboxes (enemies, self, pets) and orbs cannot be
///     focused; only hand cards, potions, the end-turn button and similar UI stay selectable.
///   * targeting (a card or potion has been confirmed and is waiting for a target): only the game's valid target
///     whitelist can be focused, and focus neighbours are wired inside that whitelist only.
/// Only active while the gesture runtime is armed in controller focus mode; otherwise the game's defaults apply.
/// </summary>
internal static class CombatFocusScope
{
    public static bool Active;

    private static readonly List<Control> Whitelist = new(8);
    private static readonly List<(Control Control, Control.FocusModeEnum Original)> TopBarSaved = new(24);
    private static bool _topBarSuppressed;
    private static bool _targeting;
    private static double _focusOutSince = -1;
    private static double _lastLogAt = double.NegativeInfinity;
    private static string _lastLog = "";

    public static bool IsTargeting => _targeting;
    public static int WhitelistCount => Whitelist.Count;

    private static bool TryGetTargetManager(out NTargetManager? manager)
    {
        try
        {
            manager = NTargetManager.Instance;
            return manager != null && GodotObject.IsInstanceValid(manager);
        }
        catch
        {
            manager = null;
            return false;
        }
    }

    /// <summary>True while the game is waiting for a target (a confirmed card or potion is being aimed).</summary>
    public static bool IsInSelectionNow()
    {
        if (!TryGetTargetManager(out var tm))
        {
            return false;
        }
        try
        {
            return tm!.IsInSelection;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True while a card is currently being played / confirmed (including no-target and multi-target
    /// cards that wait for the confirm input without any focus being needed).</summary>
    public static bool IsCardInPlayNow()
    {
        try
        {
            var room = NCombatRoom.Instance;
            var hand = room?.Ui?.Hand;
            return hand != null && GodotObject.IsInstanceValid(hand) && hand.InCardPlay;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- top bar (relics, portrait, boss/floor icons, ...)

    private static NTopBar? TryGetTopBar()
    {
        try
        {
            var topBar = NRun.Instance?.GlobalUi?.TopBar;
            return topBar != null && GodotObject.IsInstanceValid(topBar) ? topBar : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>While gesture control is active in combat, the top bar must not be focusable except for the potions
    /// (relics, character portrait, HP, gold, boss / floor icons, map / deck / pause buttons are unrelated targets).</summary>
    private static void ApplyTopBarScope()
    {
        var topBar = TryGetTopBar();
        if (topBar == null)
        {
            return;
        }
        var potions = topBar.PotionContainer;
        bool changed = false;
        var stack = new Stack<Node>();
        stack.Push(topBar);
        int visited = 0;
        while (stack.Count > 0 && visited < 2000)
        {
            var node = stack.Pop();
            visited++;
            int count = node.GetChildCount();
            for (int i = 0; i < count; i++)
            {
                stack.Push(node.GetChild(i));
            }
            if (node is not Control c || !c.IsInsideTree())
            {
                continue;
            }
            if (potions != null && GodotObject.IsInstanceValid(potions) && (c == potions || potions.IsAncestorOf(c)))
            {
                continue;
            }
            if (c.FocusMode != Control.FocusModeEnum.None)
            {
                RememberTopBarMode(c, c.FocusMode);
                c.FocusMode = Control.FocusModeEnum.None;
                changed = true;
            }
        }
        _topBarSuppressed = true;
        if (changed)
        {
            LogOnce("top bar focus disabled (relics / portrait / boss / floor / ...)");
        }
    }

    private static void RememberTopBarMode(Control c, Control.FocusModeEnum mode)
    {
        for (int i = 0; i < TopBarSaved.Count; i++)
        {
            if (TopBarSaved[i].Control == c)
            {
                return;
            }
        }
        TopBarSaved.Add((c, mode));
    }

    private static void RestoreTopBar()
    {
        if (!_topBarSuppressed && TopBarSaved.Count == 0)
        {
            return;
        }
        foreach (var (control, mode) in TopBarSaved)
        {
            if (control != null && GodotObject.IsInstanceValid(control) && control.IsInsideTree())
            {
                control.FocusMode = mode;
            }
        }
        TopBarSaved.Clear();
        _topBarSuppressed = false;
    }

    /// <summary>Focus targets that are relevant while no card / potion is waiting for a target: hand cards,
    /// potions, the end-turn button and our own on-screen switch buttons. Everything else (creature hitboxes,
    /// orbs, top bar relics / portrait / boss / floor ...) is rejected and focus is returned to the hand.</summary>
    private static bool IsIdleAllowedFocus(NCombatRoom room, Control owner)
    {
        if (owner is HudPillButton)
        {
            return true;
        }
        var ui = room.Ui;
        if (ui != null && GodotObject.IsInstanceValid(ui))
        {
            var hand = ui.Hand;
            if (hand != null && GodotObject.IsInstanceValid(hand) && (owner == hand || hand.IsAncestorOf(owner)))
            {
                return true;
            }
            var endTurn = ui.EndTurnButton;
            if (endTurn != null && GodotObject.IsInstanceValid(endTurn) && (owner == endTurn || endTurn.IsAncestorOf(owner)))
            {
                return true;
            }
        }
        var topBar = TryGetTopBar();
        if (topBar != null)
        {
            var potions = topBar.PotionContainer;
            if (potions != null && GodotObject.IsInstanceValid(potions) && (owner == potions || potions.IsAncestorOf(owner)))
            {
                return true;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- Harmony hooks

    public static void OnRestrict(NCombatRoom? room, IEnumerable<Control>? whitelist)
    {
        if (!Active || room == null || !GodotObject.IsInstanceValid(room))
        {
            return;
        }
        try
        {
            var list = new List<Control>(4);
            if (whitelist != null)
            {
                foreach (var c in whitelist)
                {
                    if (c != null && GodotObject.IsInstanceValid(c))
                    {
                        list.Add(c);
                    }
                }
            }
            bool inSelection = TryGetTargetManager(out var tm) && tm!.IsInSelection;
            if (inSelection && list.Count > 0)
            {
                Whitelist.Clear();
                Whitelist.AddRange(list);
                _targeting = true;
                _focusOutSince = -1;
                ApplyTargetingScope(room);
                LogOnce($"targeting scope: {list.Count} valid target(s)");
                GestureRuntimeNode.NotifyValidTargets(list.Count);
            }
            else
            {
                if (_targeting)
                {
                    LogOnce("targeting scope cleared");
                }
                _targeting = false;
                Whitelist.Clear();
                ApplyIdleScope(room);
                GestureRuntimeNode.NotifyValidTargets(0);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] focus scope (restrict) failed: {ex.Message}");
        }
    }

    public static void OnEnableNavigation(NCombatRoom? room)
    {
        if (!Active || room == null || !GodotObject.IsInstanceValid(room))
        {
            return;
        }
        try
        {
            bool inSelection = TryGetTargetManager(out var tm) && tm!.IsInSelection;
            if (inSelection && _targeting && Whitelist.Count > 0)
            {
                ApplyTargetingScope(room);
            }
            else
            {
                if (!inSelection)
                {
                    _targeting = false;
                    Whitelist.Clear();
                }
                ApplyIdleScope(room);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] focus scope (enable) failed: {ex.Message}");
        }
    }

    public static void OnUpdateCreatureNavigation(NCombatRoom? room)
    {
        if (!Active || room == null || !GodotObject.IsInstanceValid(room))
        {
            return;
        }
        try
        {
            bool inSelection = TryGetTargetManager(out var tm) && tm!.IsInSelection;
            if (inSelection && _targeting && Whitelist.Count > 0)
            {
                ApplyTargetingScope(room);
            }
            else
            {
                ApplyIdleScope(room);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] focus scope (navigation) failed: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- scope application

    public static void ResetTargeting()
    {
        _targeting = false;
        Whitelist.Clear();
        _focusOutSince = -1;
    }

    private static void ApplyIdleScope(NCombatRoom room)
    {
        bool anyChanged = false;
        foreach (var creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature))
            {
                continue;
            }
            var hitbox = creature.Hitbox;
            if (hitbox != null && GodotObject.IsInstanceValid(hitbox) && hitbox.FocusMode != Control.FocusModeEnum.None)
            {
                hitbox.FocusMode = Control.FocusModeEnum.None;
                anyChanged = true;
            }
            try
            {
                creature.OrbManager?.SetFocusBehaviorRecursive(Control.FocusBehaviorRecursiveEnum.Disabled);
            }
            catch
            {
                // Orbs are optional.
            }
        }
        if (anyChanged)
        {
            LogOnce("idle scope: creature hitboxes made non-focusable");
        }
    }

    private static void ApplyTargetingScope(NCombatRoom room)
    {
        var allowed = Whitelist;
        for (int i = allowed.Count - 1; i >= 0; i--)
        {
            if (allowed[i] == null || !GodotObject.IsInstanceValid(allowed[i]))
            {
                allowed.RemoveAt(i);
            }
        }
        if (allowed.Count == 0)
        {
            _targeting = false;
            ApplyIdleScope(room);
            return;
        }
        allowed.Sort((a, b) => a.GlobalPosition.X.CompareTo(b.GlobalPosition.X));
        var allowedSet = new HashSet<Control>(allowed);
        foreach (var creature in room.CreatureNodes)
        {
            if (creature == null || !GodotObject.IsInstanceValid(creature))
            {
                continue;
            }
            var hitbox = creature.Hitbox;
            if (hitbox == null || !GodotObject.IsInstanceValid(hitbox))
            {
                continue;
            }
            bool ok = allowedSet.Contains(hitbox);
            var mode = ok ? Control.FocusModeEnum.All : Control.FocusModeEnum.None;
            if (hitbox.FocusMode != mode)
            {
                hitbox.FocusMode = mode;
            }
            try
            {
                creature.OrbManager?.SetFocusBehaviorRecursive(ok
                    ? Control.FocusBehaviorRecursiveEnum.Inherited
                    : Control.FocusBehaviorRecursiveEnum.Disabled);
            }
            catch
            {
                // Orbs are optional.
            }
        }
        // Focus neighbours inside the whitelist only: left/right cycle among valid targets, up/down stay put.
        for (int i = 0; i < allowed.Count; i++)
        {
            var c = allowed[i];
            var left = allowed[(i - 1 + allowed.Count) % allowed.Count].GetPath();
            var right = allowed[(i + 1) % allowed.Count].GetPath();
            var self = c.GetPath();
            c.FocusNeighborLeft = left;
            c.FocusNeighborRight = right;
            c.FocusNeighborTop = self;
            c.FocusNeighborBottom = self;
        }
    }

    // ---------------------------------------------------------------- per-frame guard

    public static void Enforce(double now, Viewport vp)
    {
        if (!Active)
        {
            return;
        }
        NCombatRoom? room = null;
        try
        {
            room = NCombatRoom.Instance;
        }
        catch
        {
            room = null;
        }
        if (room == null || !GodotObject.IsInstanceValid(room) || !room.IsInsideTree())
        {
            if (_targeting)
            {
                ResetTargeting();
            }
            RestoreTopBar();
            return;
        }

        // Only while the combat room itself is the active screen context (not overlays / pause / other rooms).
        IScreenContext? current;
        try
        {
            current = ActiveScreenContext.Instance.GetCurrentScreen();
        }
        catch
        {
            return;
        }
        bool currentIsCombat = current is Node node && (node == room || room.IsAncestorOf(node));
        if (!currentIsCombat)
        {
            RestoreTopBar();
            if (_targeting)
            {
                ResetTargeting();
            }
            return;
        }

        bool inSelection = TryGetTargetManager(out var tm) && tm!.IsInSelection;
        if (!inSelection && _targeting)
        {
            ResetTargeting();
        }

        // The top bar (relics, portrait, boss / floor icons, gold, map / deck / pause) is never a target in combat.
        ApplyTopBarScope();

        if (_targeting && Whitelist.Count > 0)
        {
            ApplyTargetingScope(room);
            var focus = vp.GuiGetFocusOwner();
            if (focus != null && IsUsable(focus) && Whitelist.Contains(focus))
            {
                _focusOutSince = -1;
                return;
            }
            if (_focusOutSince < 0)
            {
                _focusOutSince = now;
                return;
            }
            if (now - _focusOutSince >= 0.10)
            {
                _focusOutSince = now;
                var first = Whitelist[0];
                if (IsUsable(first))
                {
                    first.TryGrabFocus();
                    LogOnce("focus pulled back into the valid targets");
                }
            }
            return;
        }

        // Idle (or a no-target / multi-target card being confirmed): only hand cards, potions, the end-turn
        // button and our own switch buttons may hold the focus.
        ApplyIdleScope(room);
        var owner = vp.GuiGetFocusOwner();
        if (owner != null && IsUsable(owner) && !IsIdleAllowedFocus(room, owner))
        {
            try
            {
                ActiveScreenContext.Instance.FocusOnDefaultControl();
            }
            catch
            {
                // Ignore; the fallback below releases the focus.
            }
            var after = vp.GuiGetFocusOwner();
            if (after != null && (!IsUsable(after) || !IsIdleAllowedFocus(room, after)))
            {
                vp.GuiReleaseFocus();
            }
            LogOnce("focus returned to the hand (idle combat)");
        }
    }

    public static bool IsCreatureHitbox(NCombatRoom room, Control control)
    {
        foreach (var creature in room.CreatureNodes)
        {
            if (creature != null && GodotObject.IsInstanceValid(creature) && creature.Hitbox == control)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsUsable(Control? c)
    {
        return c != null && GodotObject.IsInstanceValid(c) && c.IsInsideTree() && c.IsVisibleInTree() && !c.IsQueuedForDeletion();
    }

    /// <summary>Called when gesture control is disarmed: hands combat navigation back to the game defaults.</summary>
    public static void Restore()
    {
        ResetTargeting();
        RestoreTopBar();
        try
        {
            var room = NCombatRoom.Instance;
            if (room != null && GodotObject.IsInstanceValid(room) && room.IsInsideTree())
            {
                room.EnableControllerNavigation();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] focus scope restore failed: {ex.Message}");
        }
    }

    private static void LogOnce(string message)
    {
        double now = GestureService.Now();
        if (message == _lastLog && now - _lastLogAt < 1.0)
        {
            return;
        }
        _lastLog = message;
        _lastLogAt = now;
        Log.Info($"[GestureSpire] focus: {message}");
    }
}

[HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.RestrictControllerNavigation), new[] { typeof(IEnumerable<Control>) })]
internal static class CombatRestrictNavigationPatch
{
    private static void Postfix(NCombatRoom __instance, IEnumerable<Control> whitelist)
    {
        CombatFocusScope.OnRestrict(__instance, whitelist);
    }
}

[HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.EnableControllerNavigation))]
internal static class CombatEnableNavigationPatch
{
    private static void Postfix(NCombatRoom __instance)
    {
        CombatFocusScope.OnEnableNavigation(__instance);
    }
}

[HarmonyPatch(typeof(NCombatRoom), nameof(NCombatRoom.UpdateCreatureNavigation))]
internal static class CombatUpdateCreatureNavigationPatch
{
    private static void Postfix(NCombatRoom __instance)
    {
        CombatFocusScope.OnUpdateCreatureNavigation(__instance);
    }
}

/// <summary>A controller-played card that needs no target choice (Defend, self-only, all-enemies, ...) waits for a
/// second confirm in the game's controller flow; notify the runtime so it can confirm automatically.</summary>
[HarmonyPatch(typeof(NControllerCardPlay), "MultiCreatureTargeting")]
internal static class ControllerCardNoTargetPatch
{
    private static void Postfix()
    {
        if (CombatFocusScope.Active)
        {
            GestureRuntimeNode.NotifyNoTargetCard();
        }
    }
}
