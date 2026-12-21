using System;
using System.Collections.Generic;
using System.Linq;
using Emmersive.Helper;
using Emmersive.LangMod;
using UnityEngine.UI;
using YKF;

namespace Emmersive.Components;

internal class TabWhitelist : TabEmmersiveBase
{
    private UIButton? _whitelistMode;

    public override void OnLayout()
    {
        var header = Horizontal();
        header.Layout.childForceExpandWidth = true;

        header.Header("em_ui_chara_map");

        var isWhitelist = EmConfig.Context.WhitelistMode.Value;

        _whitelistMode = header.Toggle(
                GetModeText(),
                isWhitelist,
                value => {
                    EmConfig.Context.WhitelistMode.Value = value;
                    _whitelistMode?.mainText.text = GetModeText();
                    LayerEmmersivePanel.Instance?.Reopen();
                })
            .WithMinWidth(240);

        var mapCharas = GetMapCharas(EmConfig.Context.NearbyImportantOnly.Value).Where(c => !c.IsPC).ToArray();

        if (isWhitelist && !mapCharas.Any(c => c.Profile.OnWhitelist)) {
            this.MakeCard().Text("em_ui_whitelist_empty".lang(), FontColor.Bad);
        }

        BuildList(
            isWhitelist ? "em_ui_active_whitelist" : "em_ui_active_blacklist",
            mapCharas,
            isWhitelist ? "em_wl" : "em_bl",
            c => isWhitelist ? c.Profile.OnWhitelist : c.Profile.OnBlacklist);

        return;

        void BuildList(string listName, IEnumerable<Chara> charas, string flagKey, Func<Chara, bool> getInitial)
        {
            var generator = this.MakeCard();

            generator.TextFlavor(listName);

            var filter = generator.PlainTextInput("");
            UIHelper.SetPlaceholder(filter.field, "em_ui_filter_name".lang());

            var grid = generator.Grid()
                .WithConstraintCount(2);
            grid.Fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            grid.Layout.cellSize = FitCell(2);

            List<(Chara Chara, UIButton Toggle)> toggles = [];
            foreach (var chara in charas) {
                var initial = getInitial(chara);
                toggles.Add((chara, grid.Toggle(chara.Name, initial, value => chara.SetBool(flagKey, value))));
            }

            filter.field.onValueChanged.AddListener(text => {
                var keyword = text.Trim();
                foreach (var (chara, toggle) in toggles) {
                    toggle.SetActive(chara.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0);
                }

                grid.RebuildLayoutTo<ScrollRect>();
            });
        }

        string GetModeText()
        {
            var isOn = EmConfig.Context.WhitelistMode.Value;
            return "em_ui_whitelist".Loc((isOn ? "on" : "off").lang());
        }
    }
}