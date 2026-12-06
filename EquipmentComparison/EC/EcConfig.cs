using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace EC;

internal static class EcConfig
{
    internal static ConfigEntry<bool> Enabled = null!;
    internal static ConfigEntry<KeyCode> ToggleKey = null!;
    internal static ConfigEntry<KeyCode> ModifierKey = null!;
    internal static ConfigEntry<KeyCode> CycleKey = null!;
    internal static ConfigEntry<bool> CycleWithMouseWheel = null!;
    internal static ConfigEntry<int> MaxVisible = null!;
    internal static ConfigEntry<float> MinScale = null!;
    internal static ConfigEntry<bool> HideWhenEmptySlot = null!;
    internal static ConfigEntry<bool> CompareInExamine = null!;

    internal static void LoadConfig(ConfigFile config)
    {
        Enabled = config.Bind(
            ModInfo.Name,
            "Enabled",
            true,
            "Whether comparison tooltips are shown. Saved when toggled with the toggle key; " +
            "是否显示对比，用开关键切换时会写回这里"
        );

        ToggleKey = config.Bind(
            ModInfo.Name,
            "Toggle Key",
            KeyCode.C,
            "Key that turns the comparison on and off; " +
            "开关对比的按键"
        );

        ModifierKey = config.Bind(
            ModInfo.Name,
            "Modifier Key",
            KeyCode.LeftShift,
            "Key held together with the toggle key. None toggles with the toggle key alone; " +
            "和开关键一起按的修饰键，None为只按开关键"
        );

        CycleKey = config.Bind(
            ModInfo.Name,
            "Cycle Key",
            KeyCode.Y,
            "Key that shows the next equipped item when not all of them fit on screen. None leaves only the mouse wheel; " +
            "放不下全部对比时切换到下一件的按键，None为只用滚轮"
        );

        CycleWithMouseWheel = config.Bind(
            ModInfo.Name,
            "Cycle With Mouse Wheel",
            true,
            "Scroll the mouse wheel over the hovered item to show the next equipped item; " +
            "在悬停的物品上滚动滚轮切换到下一件"
        );

        MaxVisible = config.Bind(
            ModInfo.Name,
            "Max Visible Comparisons",
            4,
            new ConfigDescription(
                "Maximum number of comparison tooltips shown at the same time, the rest are reached by cycling; " +
                "同时显示的对比说明的上限，其余的用轮换查看",
                new AcceptableValueRange<int>(1, 6)
            )
        );

        MinScale = config.Bind(
            ModInfo.Name,
            "Min Scale",
            0.7f,
            new ConfigDescription(
                "Smallest scale comparison tooltips may shrink to on small screens; " +
                "屏幕放不下时对比说明最多缩小到的比例",
                new AcceptableValueRange<float>(0.5f, 1f)
            )
        );

        HideWhenEmptySlot = config.Bind(
            ModInfo.Name,
            "Hide When Empty Slot",
            false,
            "Show nothing when equipping the hovered item would fill an empty slot instead of replacing anything; " +
            "装备悬停的物品只会填入空槽、不会替换任何东西时，不显示对比"
        );

        CompareInExamine = config.Bind(
            ModInfo.Name,
            "Compare In Examine",
            true,
            "Also compare in the examine window opened with the examine key; " +
            "用检视键打开的详细说明窗口里也显示对比"
        );

        try {
            if (AccessTools.Property(typeof(ConfigFile), "OrphanedEntries")?.GetValue(config) is
                    Dictionary<ConfigDefinition, string> orphans &&
                orphans.Remove(new(ModInfo.Name, "Max Comparable Tooltips"))) {
                config.Save();
            }
        } catch {
            // noexcept
        }
    }
}