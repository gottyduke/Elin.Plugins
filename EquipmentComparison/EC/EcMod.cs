using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace EC;

internal static class ModInfo
{
    internal const string Guid = "dk.elinplugins.equipmentcomparison";
    internal const string Name = "Equipment Comparison";
    internal const string Version = "2.0.0";
}

[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
internal class EcMod : BaseUnityPlugin
{
    internal static EcMod Instance { get; private set; } = null!;

    private void Awake()
    {
        Instance = this;

        EcConfig.LoadConfig(Config);

        Harmony.CreateAndPatchAll(Assembly.GetExecutingAssembly(), ModInfo.Guid);
    }

    private void Update()
    {
        if (EInput.isInputFieldActive) {
            return;
        }

        var modifier = EcConfig.ModifierKey.Value;
        if (modifier != KeyCode.None && !Input.GetKey(modifier)) {
            return;
        }

        var toggle = EcConfig.ToggleKey.Value;
        if (toggle == KeyCode.None || !Input.GetKeyDown(toggle)) {
            return;
        }

        EcConfig.Enabled.Value = !EcConfig.Enabled.Value;

        if (EClass.core != null && EClass.core.ui != null) {
            EClass.ui.Say(EcConfig.Enabled.Value ? "ec_toggle_on" : "ec_toggle_off");
        }
    }

    internal static void Error(object payload)
    {
        Instance.Logger.LogError(payload);
    }
}