using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.UI;

namespace EC.Helper;

internal static class Labels
{
    private const float OwnerWidth = 90f;

    private static readonly Regex _markup = new("<[^>]*>");
    private static readonly Regex _placeholder = new("#[12]");

    internal static string Format(string key, string first, string? second = null)
    {
        return _placeholder.Replace(Lang.Get(key), match => match.Value == "#1" ? first : second ?? "");
    }

    internal static string? Join(string? head, string? tail)
    {
        return head is null ? tail : tail is null ? head : Format("ec_join", head, tail);
    }

    internal static string Tint(string text, Color color)
    {
        return text.TagColor(new(Mathf.Clamp01(color.r), Mathf.Clamp01(color.g), Mathf.Clamp01(color.b)));
    }

    internal static string Tag(Comparable entry)
    {
        if (entry.Slot is not { } slot) {
            return "ec_carried".lang();
        }

        return Format("ec_equipped", entry.PartIndex > 0
            ? Format("ec_part_index", slot.name, entry.PartIndex.ToString())
            : slot.name);
    }

    internal static string? CycleHint()
    {
        var key = EcConfig.CycleKey.Value;
        var wheel = EcConfig.CycleWithMouseWheel.Value;
        return (key != KeyCode.None, wheel) switch {
            (true, true) => Format("ec_cycle_both", key.ToString()),
            (true, false) => Format("ec_cycle_key", key.ToString()),
            (false, true) => "ec_cycle_wheel".lang(),
            _ => null,
        };
    }

    internal static string FitWidth(Text text, string name)
    {
        name = _markup.Replace(name, "");
        var settings = text.GetGenerationSettings(Vector2.zero);
        var generator = text.cachedTextGeneratorForLayout;
        if (name.Length == 0 || Width(name) <= OwnerWidth) {
            return name;
        }

        int low = 1, high = name.Length - 1;
        while (low < high) {
            var mid = (low + high + 1) / 2;
            if (Width(Cut(mid)) <= OwnerWidth) {
                low = mid;
            } else {
                high = mid - 1;
            }
        }

        return Cut(low);

        float Width(string value) => generator.GetPreferredWidth(value, settings) / text.pixelsPerUnit;

        string Cut(int length)
        {
            if (length < name.Length && char.IsHighSurrogate(name[length - 1])) {
                ++length;
            }

            return Format("ec_truncated", name[..length].TrimEnd());
        }
    }
}