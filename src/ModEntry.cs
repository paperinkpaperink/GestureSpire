using GestureSpire.Runtime;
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
    }
}

/// <summary>Attaches the gesture runtime node to the game's root node once it is ready.</summary>
[HarmonyPatch(typeof(NGame), "_Ready")]
internal static class NGameReadyPatch
{
    private static void Postfix(NGame __instance)
    {
        try
        {
            if (__instance.GetNodeOrNull<GestureRuntimeNode>("GestureSpire") != null)
            {
                return;
            }
            var node = new GestureRuntimeNode { Name = "GestureSpire" };
            __instance.AddChild(node);
            Log.Info("[GestureSpire] runtime node attached to NGame");
        }
        catch (Exception ex)
        {
            Log.Error($"[GestureSpire] failed to attach runtime node: {ex}");
        }
    }
}
