using GestureSpire.Runtime;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;

namespace GestureSpire;

[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public const string ModId = "GestureSpire";

    private static Harmony? _harmony;

    public static void Initialize()
    {
        Log.Info("[GestureSpire] initializer called");
        try
        {
            _harmony = new Harmony("steven.GestureSpire");
            _harmony.PatchAll(typeof(ModEntry).Assembly);
            Log.Info("[GestureSpire] harmony patches applied");
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] failed to initialize: {ex}");
        }

        // Some mods (e.g. mod launch managers) load other mods after the game's NGame._Ready has already run;
        // our _Ready postfix would then never fire. Attach immediately when the game root already exists.
        NGameReadyPatch.EnsureAttached();
    }
}

/// <summary>Attaches the gesture runtime node to the game's root node once it exists.</summary>
[HarmonyPatch(typeof(NGame), "_Ready")]
internal static class NGameReadyPatch
{
    private static void Postfix(NGame __instance)
    {
        Attach(__instance);
    }

    /// <summary>Attaches the runtime node if the game root exists and is already inside the tree (covers mods being
    /// loaded after NGame._Ready, e.g. deferred loading by a mod launch manager). Safe to call repeatedly.</summary>
    public static void EnsureAttached()
    {
        try
        {
            var game = NGame.Instance;
            if (game == null || !GodotObject.IsInstanceValid(game) || !game.IsInsideTree())
            {
                return;
            }
            Attach(game);
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] failed to attach runtime node: {ex}");
        }
    }

    private static void Attach(NGame game)
    {
        try
        {
            if (game == null || !GodotObject.IsInstanceValid(game) || !game.IsInsideTree())
            {
                return;
            }
            if (game.GetNodeOrNull<GestureRuntimeNode>("GestureSpire") != null)
            {
                return;
            }
            var node = new GestureRuntimeNode { Name = "GestureSpire" };
            game.AddChild(node);
            Log.Info("[GestureSpire] runtime node attached to NGame");
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] failed to attach runtime node: {ex}");
        }
    }
}
