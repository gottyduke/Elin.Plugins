using System.Reflection;
using BepInEx;
using Exm.Helper;
using HarmonyLib;
using ReflexCLI;
using UnityEngine;
#if DEBUG
using Exm.Components;
using UnityEngine;
#endif

namespace Exm;

public static class ModInfo
{
    public const string Guid = "dk.elinplugins.expandedmoongate";
    public const string Name = "Expanded Moongate Server";
    public const string Version = "1.2.1";

    public static string BuildVersion => field ??= ExmMod.Assembly.GetName().Version.ToString();
}

[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
internal partial class ExmMod : BaseUnityPlugin
{
    internal static readonly Assembly Assembly = Assembly.GetExecutingAssembly();

    internal static ExmMod Instance { get; private set; } = null!;

    private void Awake()
    {
        Instance = this;

        if (!GameVersion.IsBelow(0, 23, 365)) {
            ReportIncompatibleGame();
            return;
        }

        ExmConfig.Bind();

        CommandRegistry.assemblies.Add(Assembly);

        Harmony.CreateAndPatchAll(Assembly, ModInfo.Guid);

        ExmExceptionHandler.SetupExceptionHook();
    }

    private void Start()
    {
        ExmConfig.InvalidateConfigs();
        ExmConfig.EnableReloadWatcher();
    }

    private void ReportIncompatibleGame()
    {
        // bye
        CoroutineHelper.Deferred(() => Dialog.YesNo("exm_ui_gtfo_and_eat_the_pancake",
            () => {
                Application.OpenURL("https://steamcommunity.com/sharedfiles/filedetails/?id=3693889371");
                CoroutineHelper.Deferred(Application.Quit);
            },
            langYes: "exm_ui_gtfo_yes"));
    }

    #if DEBUG
    private void FixedUpdate()
    {
        if (ELayer.ui.TopLayer is not (null or LayerTitle)) {
            return;
        }

        if (Input.GetKeyDown(KeyCode.O)) {
            LayerExpandedMoongate.OpenPanelSesame();
        }
    }
    #endif
}