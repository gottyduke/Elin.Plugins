using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Emmersive.API.Services;
using Emmersive.LangMod;
using UnityEngine;

namespace Emmersive;

internal static class EmNotices
{
    private const string PromptBaselineChunk = "prompt_baselines";
    private const float ServiceHintInterval = 60f;

    private static float _lastServiceHint = float.NegativeInfinity;

    internal static void HintNoService()
    {
        if (Time.unscaledTime - _lastServiceHint < ServiceHintInterval) {
            return;
        }

        _lastServiceHint = Time.unscaledTime;

        var key = ApiPoolSelector.Instance.Providers.Count == 0 ? "em_ui_first_run" : "em_ui_all_cooling";
        EmMod.Popup<EmMod>(key.lang(), 10f);
    }

    [ElinPostLoad]
    private static void OnGameLoaded(GameIOContext context)
    {
        if (ApiPoolSelector.Instance.Providers.Count == 0) {
            HintNoService();
        }

        try {
            RemindOutdatedPrompts();
        } catch (Exception ex) {
            EmMod.Warn<EmMod>($"failed to check custom prompts: {ex.Message}");
            // noexcept
        }
    }

    private static void RemindOutdatedPrompts()
    {
        var root = new DirectoryInfo(ResourceFetch.CustomFolder + "Emmersive");
        if (!root.Exists) {
            return;
        }

        if (!ResourceFetch.Context.Load<Dictionary<string, string>>(PromptBaselineChunk, out var baselines)) {
            baselines = [];
        }

        var dirty = false;
        List<string> outdated = [];

        foreach (var custom in root.EnumerateFiles("*.txt", SearchOption.AllDirectories)) {
            var key = "Emmersive/" + custom.FullName[(root.FullName.Length + 1)..].Replace('\\', '/');
            var builtin = PackageIterator.GetFile(key, ModInfo.Guid);
            if (builtin is not { Exists: true }) {
                continue;
            }

            var builtinText = File.ReadAllText(builtin.FullName);
            if (builtinText == File.ReadAllText(custom.FullName)) {
                continue;
            }

            using var md5 = MD5.Create();
            var hash = Convert.ToBase64String(md5.ComputeHash(Encoding.UTF8.GetBytes(builtinText)));
            var baselineKey = $"{Lang.langCode}/{key}";
            var known = baselines.TryGetValue(baselineKey, out var baseline);
            if (known && baseline == hash) {
                continue;
            }

            baselines[baselineKey] = hash;
            dirty = true;

            if (known || builtin.LastWriteTime > custom.LastWriteTime) {
                outdated.Add(custom.Name);
            }
        }

        if (dirty) {
            ResourceFetch.Context.Save(PromptBaselineChunk, baselines);
        }

        if (outdated.Count > 0) {
            EmMod.Popup<EmMod>("em_ui_prompts_outdated".Loc(string.Join(", ", outdated)), 15f);
        }
    }
}