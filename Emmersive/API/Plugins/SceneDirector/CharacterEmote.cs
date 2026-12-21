// ReSharper disable InconsistentNaming

namespace Emmersive.API.Plugins;

public partial class SceneDirector
{
    public enum CharacterEmote
    {
        Angry = Emo.angry,
        Sad = Emo.sad,
        Hungry = Emo.hungry,
        Love = Emo.love,
        Happy = Emo.happy,
        Idea = Emo.idea,
    }

    public void DoEmote(int uid, CharacterEmote emote, float delay = 0f)
    {
        if (!FindSameMapChara(uid, out var chara)) {
            return;
        }

        CoroutineHelper.Deferred(() => {
            if (chara is not { isDestroyed: false, ExistsOnMap: true }) {
                return;
            }

            var renderer = chara.renderer;
            var before = renderer.GetTC<TCText>()?.lastEmo;
            chara.ShowEmo((Emo)emote, skipSame: false);

            if (renderer.GetTC<TCText>() is { lastEmo: { } shown } && shown != before) {
                SettleBubbles(renderer, 1);
            }
        }, delay);

        EmMod.Debug<SceneDirector>($"{chara.Name} emotes (delay: {delay}): {emote}");
    }
}