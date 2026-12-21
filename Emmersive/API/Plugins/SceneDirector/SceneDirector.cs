using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.RegularExpressions;
using Emmersive.Components;
using Emmersive.Contexts.Memory;
using UnityEngine;

// ReSharper disable InconsistentNaming

namespace Emmersive.API.Plugins;

public partial class SceneDirector : EClass
{
    private const float BaseBubbleSeconds = 3.5f;

    private static readonly Regex _latinWord = new(@"[A-Za-z0-9'\-]+", RegexOptions.Compiled);

    public static SceneDirector Instance => field ??= new();

    public static bool FindSameMapChara(int uid, [NotNullWhen(true)] out Chara? chara)
    {
        chara = game.cards.Find(uid) ?? _map.charas.Find(c => c.uid == uid);
        return chara is { isDestroyed: false, ExistsOnMap: true };
    }

    public float Execute(string content, IReadOnlyCollection<string>? shownLines = null)
    {
        var reactions = TryParseReactions(content);
        if (reactions is null) {
            throw new FormatException($"scene failed to parse scripts\n{content}");
        }

        var parsed = reactions.Length;

        if (shownLines is { Count: > 0 }) {
            reactions = [
                ..reactions.Where(r => !shownLines.Any(line => MemoryManager.IsContentSimilar(r.text, line))),
            ];
        }

        var max = EmConfig.Scene.MaxReactions.Value;
        if (reactions.Length > max) {
            reactions = reactions[..max];
        }

        var schedule = Schedule(
            reactions,
            player.uidChara,
            EmConfig.Scene.MinimalReactionDelay.Value,
            uid => FindSameMapChara(uid, out _));

        if (parsed == 0) {
            EmMod.Debug<SceneDirector>("scene has no reactions");
        } else if (schedule.Count == 0) {
            EmMod.Warn<SceneDirector>($"no reachable target in scene\n{content}");
        }

        var sceneEnd = 0f;
        foreach (var (reaction, delay) in schedule) {
            var mult = BubbleDuration(reaction.text, reaction.duration);
            sceneEnd = Mathf.Max(sceneEnd, delay + mult * BaseBubbleSeconds);

            DoPopText(reaction.uid, reaction.text, mult, delay);

            if (reaction.emote is { } emote) {
                DoEmote(reaction.uid, emote, delay);
            }
        }

        EmScheduler.SetScenePlayDelay(sceneEnd);

        return sceneEnd;
    }

    internal static float BubbleDuration(string text, float modelDuration)
    {
        var units = Helper.StringHelper.Cjk.Char.Matches(text).Count + _latinWord.Matches(text).Count;
        var mult = Mathf.Clamp(0.6f + units / 12f, 1f, 3f);

        return Mathf.Max(mult, Mathf.Clamp(modelDuration, 0f, 3f));
    }

    internal static List<(SceneReaction Reaction, float Delay)> Schedule(
        IEnumerable<SceneReaction> reactions,
        int playerUid,
        float minimalGap,
        Func<int, bool> canPlay)
    {
        var schedule = new List<(SceneReaction, float)>();
        var delayReduced = 0f;
        var lastDelay = 0f;

        foreach (var reaction in reactions) {
            if (reaction.uid == playerUid) {
                delayReduced += BubbleDuration(reaction.text, reaction.duration) * BaseBubbleSeconds;
                continue;
            }

            if (!canPlay(reaction.uid)) {
                continue;
            }

            var delay = Mathf.Max(reaction.delay - delayReduced, 0f);
            if (schedule.Count > 0) {
                delay = Mathf.Max(delay, lastDelay + minimalGap);
            }

            lastDelay = delay;
            schedule.Add((reaction, delay));
        }

        return schedule;
    }
}