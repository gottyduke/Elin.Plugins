using System.Collections.Generic;
using System.Text.RegularExpressions;
using DG.Tweening;
using Emmersive.API.ThirdParty;
using Emmersive.Contexts.Memory;
using Emmersive.Helper;
using UnityEngine;

namespace Emmersive.API.Plugins;

public partial class SceneDirector
{
    private static readonly Regex _richTextTag = new("<[^>]+>", RegexOptions.Compiled);

    private (TCText? Bubble, int Frame, int Count) _batch;

    internal RecentLineGuard RecentLines { get; } = new();

    public void DoPopText(int uid, string content, float duration = 0f, float delay = 0f, bool isPlayer = false)
    {
        DoPopText(uid, content, duration, delay, isPlayer, isPlayer);
    }

    internal void DoPopText(int uid, string content, float duration, float delay, bool isPlayer, bool typed)
    {
        if (!FindSameMapChara(uid, out var chara)) {
            return;
        }

        if (!isPlayer) {
            content = chara.ApplyTone(content);
        }

        content = content.Trim();

        if (content.Length >= 2 && content.StartsWith('~') && content.EndsWith('~')) {
            content = $"*{content[1..^1]}*";
        }

        // gpt prefers this quote
        content = content.Replace('’', '\'');

        if (duration <= 0f) {
            duration = BubbleDuration(content, 0f);
        }

        var segments = new List<(string Text, bool Gesture)>();
        foreach (Match match in Regex.Matches(content, @"(\*[^*]+\*)|([^\*]+)")) {
            var text = match.Value.Trim();
            if (!text.IsEmptyOrNull) {
                segments.Add((text, text.StartsWith("*") && text.EndsWith("*")));
            }
        }

        CoroutineHelper.Deferred(() => {
            var popped = 0;
            foreach (var (text, gesture) in segments) {
                if (PopText(text, gesture)) {
                    popped++;
                }
            }

            if (popped > 0) {
                SettleBubbles(chara.HostRenderer, popped);
            }
        }, delay);

        EmMod.Debug<SceneDirector>($"{chara.Name}: (delay:{delay} duration:{duration}): {content}");

        return;

        bool PopText(string text, bool gesture)
        {
            if (chara is not { isDestroyed: false, ExistsOnMap: true }) {
                return false;
            }

            var profile = chara.Profile;
            var feed = profile.UsePopFeed && WidgetFeed.Instance != null ? WidgetFeed.Instance : null;
            if (!pc.CanSee(chara) || (!typed && feed is null && !chara.HostRenderer.isSynced)) {
                return false;
            }

            Color color;
            if (gesture) {
                color = Msg.colors.Ono;
            } else {
                color = Msg.colors.Talk;
                text = text.Replace("&", "");
            }

            var memory = EmConfig.Memory.Enabled.Value;
            var clean = CleanLine(text, gesture);
            if (!typed &&
                (RecentLines.IsRepeat(chara.uid, clean, gesture, Time.unscaledTime) ||
                 (memory && MemoryManager.Instance.HasRecentTalk(chara, text)))) {
                EmMod.Debug<SceneDirector>($"dropped repeated line from {chara.NameSimple}: {text}");
                return false;
            }

            var line = new SceneLineArgs {
                Chara = chara,
                Text = clean,
                IsGesture = gesture,
                IsPlayer = isPlayer,
                Duration = duration,
            };

            EmEvent.RaiseSceneLine(line);
            PublishSceneLine(line);

            if (line.Suppress || line.Text.IsWhiteSpaceOrNull) {
                profile.ResetTalkCooldown();
                return false;
            }

            if (line.Text != clean) {
                text = gesture ? $"*{line.Text}*" : line.Text;
            }

            RecentLines.Add(chara.uid, line.Text, Time.unscaledTime);
            if (memory) {
                MemoryManager.Instance.RecordTalk(chara, text);
                if (!typed) {
                    MemoryManager.Instance.MarkSaid(chara, text);
                }
            }

            Msg.SetColor(color);

            var logText = gesture ? text : text.Bracket();
            if (EmConfig.Scene.PrefixSpeakerName.Value) {
                logText = $"{chara.NameSimple}: {logText}";
            }

            if (chara.ShouldShowMsg) {
                Msg.Say(logText);
            }

            Msg.SetColor();

            var popText = text.Wrap();
            if (popText.Length > 0 && popText[0] is '@' or '^' or '|') {
                popText = "​" + popText;
            }

            profile.ResetTalkCooldown();

            if (feed is not null) {
                feed.SayRaw(chara, popText);
                return false;
            }

            if (popText.Length == 0 || !chara.HostRenderer.isSynced) {
                return false;
            }

            chara.HostRenderer.Say(popText, duration: line.Duration);
            return true;
        }
    }

    internal void SettleBubbles(CardRenderer renderer, int popped)
    {
        if (!renderer.isSynced || renderer.GetTC<TCText>() is not { } bubble) {
            return;
        }

        var frame = Time.frameCount;
        var count = _batch.Bubble == bubble && _batch.Frame == frame
            ? _batch.Count + popped
            : popped;
        _batch = (bubble, frame, count);

        var pop = bubble.pop;
        if (pop is { insert: true, ignoreDestPos: false }) {
            var items = pop.items;
            count = Mathf.Min(count, items.Count);

            if (bubble.lastEmo is { } emote && items.IndexOf(emote) is var at && at >= 0 && at < count - 1) {
                items.RemoveAt(at);
                items.Insert(count - 1, emote);
                pop.UpdateDestPos();
            }

            for (var i = 0; i < count; i++) {
                var rect = items[i].Rect();
                DOTween.Kill(rect);
                rect.anchoredPosition = items[i].destPos;
            }
        }

        var anchor = renderer.position;
        anchor.y += renderer.data.offset.y + renderer.data.size.y + renderer.owner.Pref.heightFix;
        bubble.OnDraw(ref anchor);
    }

    [ElinPostLoad]
    private static void ClearRecentLines(GameIOContext context)
    {
        Instance.RecentLines.Clear();
    }

    internal static string CleanLine(string text, bool gesture)
    {
        if (gesture) {
            text = text.Trim('*');
        }

        return _richTextTag.Replace(text, "").Trim();
    }

    private static void PublishSceneLine(SceneLineArgs line)
    {
        var data = new Dictionary<string, object> {
            ["uid"] = line.Chara.uid,
            ["name"] = line.Chara.NameSimple,
            ["text"] = line.Text,
            ["gesture"] = line.IsGesture,
            ["player"] = line.IsPlayer,
            ["duration"] = line.Duration,
        };

        BaseModManager.PublishEvent<IDictionary<string, object>>(EmEvent.SceneLine, data);

        if (data.TryGetValue("text", out var rewritten) && rewritten is string text) {
            line.Text = text;
        }
    }
}