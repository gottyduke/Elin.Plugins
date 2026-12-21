using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Emmersive.Helper;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Emmersive.API.Plugins;

public partial class SceneDirector
{
    private const int MaxWrapperDepth = 4;

    private static readonly string[] _knownWrappers = [
        "items",
        "reactions",
        "characters",
        "scenes",
        "scene",
        "lines",
        "data",
        "result",
        "output",
    ];

    internal static SceneReaction[]? TryParseReactions(string content)
    {
        content = StripMarkdownFence(content);

        if (content.IsEmptyOrNull) {
            return null;
        }

        JToken root;
        try {
            root = JToken.Parse(content);
        } catch {
            return null;
            // noexcept
        }

        var array = FindReactionArray(root);
        if (array is null) {
            return IsEmptyScene(root) ? [] : null;
        }

        var reactions = new List<SceneReaction>(array.Count);
        foreach (var item in array) {
            if (TryReadReaction(item, out var reaction)) {
                reactions.Add(reaction);
            }
        }

        return reactions.Count > 0 ? [..reactions] : null;
    }

    private static JArray? FindReactionArray(JToken? token, int depth = 0)
    {
        if (token is null || depth > MaxWrapperDepth) {
            return null;
        }

        switch (token) {
            case JArray array: {
                if (array.Any(IsReactionLike)) {
                    EmMod.Debug<SceneReaction>(depth == 0 ? "json_array mode" : "json_wrapped mode");
                    return array;
                }

                return array
                    .Select(item => FindReactionArray(item, depth + 1))
                    .FirstOrDefault(hit => hit is not null);
            }
            case JObject obj: {
                if (IsReactionLike(obj)) {
                    EmMod.Debug<SceneReaction>("json_single_item mode");
                    return [with(obj)];
                }

                foreach (var wrapper in _knownWrappers) {
                    if (FindReactionArray(obj[wrapper], depth + 1) is { } known) {
                        return known;
                    }
                }

                return obj
                    .Properties()
                    .Select(property => FindReactionArray(property.Value, depth + 1))
                    .FirstOrDefault(hit => hit is not null);
            }
            default:
                return null;
        }
    }

    private static bool IsEmptyScene(JToken root)
    {
        return root switch {
            JArray { Count: 0 } => true,
            JObject obj => obj.Properties().Any(p => p.Value is JArray { Count: 0 }) &&
                           !obj.Properties().Any(p => p.Value is JArray { Count: > 0 }),
            _ => false,
        };
    }

    private static bool IsReactionLike(JToken? token)
    {
        return token is JObject obj && obj["uid"] is not null && obj["text"] is not null;
    }

    private static bool TryReadReaction(JToken? token, [NotNullWhen(true)] out SceneReaction? reaction)
    {
        reaction = null;

        if (token is not JObject obj) {
            return false;
        }

        if (!TryReadNumber(obj["uid"], out var uid)) {
            return false;
        }

        var text = obj["text"]?.Type is JTokenType.String
            ? obj["text"]!.Value<string>()?.Trim()
            : null;
        if (text.IsEmptyOrNull) {
            return false;
        }

        reaction = new() {
            uid = (int)uid,
            text = text!,
            duration = TryReadNumber(obj["duration"], out var duration) ? Mathf.Clamp(duration, 0f, 3f) : 0f,
            delay = TryReadNumber(obj["delay"], out var delay) ? Mathf.Clamp(delay, 0f, 10f) : 0f,
            emote = TryReadEmote(obj["emote"]),
        };

        return true;
    }

    private static CharacterEmote? TryReadEmote(JToken? token)
    {
        if (token?.Type is not JTokenType.String) {
            return null;
        }

        var name = token.Value<string>()?.Trim();
        if (name.IsEmptyOrNull) {
            return null;
        }

        return Enum.TryParse<CharacterEmote>(name, true, out var emote) &&
               Enum.IsDefined(typeof(CharacterEmote), emote) &&
               !char.IsDigit(name![0])
            ? emote
            : null;
    }

    internal static bool TryReadNumber(JToken? token, out float value)
    {
        value = 0f;

        switch (token?.Type) {
            case JTokenType.Integer or JTokenType.Float:
                value = token!.Value<float>();
                return true;
            case JTokenType.String:
                return float.TryParse(
                    token!.Value<string>(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out value);
            default:
                return false;
        }
    }

    internal static string StripMarkdownFence(string content)
    {
        content = content.Trim();

        const string pattern = @"^```(?:json)?\s*([\s\S]*?)\s*```$";
        var match = Regex.Match(content, pattern, RegexOptions.IgnoreCase);

        content = match.Success
            ? match.Groups[1].Value.Trim()
            : content;

        content = content.Replace("```", "");
        return content;
    }
}