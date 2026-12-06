namespace EC.Components;

internal readonly record struct ContentKey(
    Thing Thing,
    int State,
    Chara Owner,
    int Equipment,
    string Language,
    int Turn,
    IInspect.NoteMode Mode,
    SkinRootStatic Skin)
{
    internal static ContentKey GetContentKey(Thing thing, Chara owner, IInspect.NoteMode mode)
    {
        var equipment = owner.body.slots.Count;
        foreach (var slot in owner.body.slots) {
            equipment = equipment * 31 + (slot.thing is { } equipped ? equipped.uid * 17 + GetStateHash(equipped) : 0);
        }

        var skin = SkinManager.CurrentSkin;
        return new(thing, GetStateHash(thing), owner, equipment, Lang.langCode, EClass.player.stats.turns, mode,
            skin.colors.skinTooltip != null ? skin.colors.skinTooltip : skin);
    }

    private static int GetStateHash(Thing thing)
    {
        var hash = thing.encLV;
        hash = hash * 31 + (int)thing.blessedState;
        hash = hash * 31 + thing.c_IDTState;
        hash = hash * 31 + thing.Num;
        foreach (var element in thing.elements.dict.Values) {
            hash = hash * 31 + element.id * 1009 + element.Value;
        }

        return hash;
    }
}