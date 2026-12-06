using EC.Components;
using HarmonyLib;
using UnityEngine;

namespace EC.Patches;

[HarmonyPatch]
internal static class EntryPatches
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(TooltipManager), nameof(TooltipManager.ShowTooltip))]
    internal static void OnShowTooltip(TooltipManager __instance, TooltipData data, Transform target)
    {
        AuxTooltip.OnShowTooltip(__instance, data, target);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LayerInfo), nameof(LayerInfo.SetThing))]
    internal static void OnSetThing(LayerInfo __instance, Thing t)
    {
        AuxTooltip.OnExamine(__instance, t);
    }
}