using System;
using EC.Helper;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace EC.Components;

internal sealed class AuxCard
{
    private const string HeaderId = "HeaderCard";

    internal readonly UIImage? Background;
    internal readonly UITooltip Tooltip;
    private LayoutElement? _headerElement;
    private HorizontalLayoutGroup? _headerGroup;
    private float _headerMin;
    private int _headerPadding;
    private string _name = "";
    private string _note = "";
    private Color _noteColor;
    private float _noteHeight;
    private float _noteLeft;
    private Color _topicColor;

    internal AuxCard(UITooltip source, string name)
    {
        Tooltip = Object.Instantiate(source, source.transform.parent);
        Tooltip.name = name;
        Tooltip.followType = UITooltip.FollowType.None;
        Tooltip.data = null;
        Tooltip.cg.blocksRaycasts = false;
        Tooltip.cg.interactable = false;
        Tooltip.DestroyChildren(true);
        Tooltip.Rect().pivot = new(0f, 1f);

        foreach (var image in Tooltip.GetComponentsInChildren<UIImage>(true)) {
            if (image.imageType == ImageType.BG_Tooltip) {
                image.raycastTarget = false;
                Background = image;
                break;
            }
        }
    }

    internal UIItem? Header { get; private set; }
    internal ContentKey Key { get; private set; }
    internal bool Rotating { get; private set; }
    internal float WrittenAt { get; private set; }

    internal RectTransform Rect => Tooltip.Rect();

    internal void Write(ContentKey key)
    {
        var skin = SkinManager.tempSkin;
        Key = default;
        Rotating = false;
        Header = null;
        Tooltip.data = null;
        try {
            Tooltip.SetData(new() {
                id = AuxTooltip.BaseId,
                enable = true,
                onShowTooltip = t => {
                    key.Thing.WriteNote(t.note, null, key.Mode);
                    ReadHeader(t.note);
                },
            });
        } finally {
            Tooltip.data = null;
            SkinManager.tempSkin = skin;
        }

        if (Header is { } header) {
            var headerRect = header.Rect();
            var noteRect = header.text2.rectTransform;
            _noteLeft = headerRect.InverseTransformPoint(noteRect.TransformPoint(noteRect.rect.min)).x -
                        headerRect.rect.xMin;
        }

        if (Background != null) {
            var color = Background.color;
            Background.color = new(color.r * 0.94f, color.g * 0.92f, color.b * 0.88f, color.a);
        }

        Key = key;
        WrittenAt = Time.unscaledTime;
    }

    internal void SetLabel(string tag, bool replaced, string? position, string? hint)
    {
        Rotating = position is not null;
        if (Header is not { } header) {
            return;
        }

        var title = Labels.Format("ec_title", Labels.Tint(Labels.Format("ec_prefix", tag), _noteColor), _name);
        var details = replaced ? Labels.Tint("ec_replaced".lang(), _topicColor) : null;
        details = Labels.Join(Labels.Join(details, position), hint);
        var note = details is null ? _note : details + Environment.NewLine + _note;
        if (header.text1.text == title && header.text2.text == note) {
            return;
        }

        header.text1.text = title;
        header.text2.text = note;
        var group = _headerGroup!;
        group.padding.bottom = _headerPadding +
                               Mathf.CeilToInt(Mathf.Max(0f, header.text2.preferredHeight - _noteHeight));
        _headerElement!.minWidth = Mathf.Max(_headerMin,
            Mathf.Ceil(_noteLeft + header.text2.preferredWidth + group.padding.right));
        var width = Rect.rect.width;
        header.RebuildLayout(true);
        LayoutRebuilder.ForceRebuildLayoutImmediate(Rect);
        if (!Mathf.Approximately(width, Rect.rect.width)) {
            Rect.RebuildLayout(true);
        }

        header.text1.Rebuild(CanvasUpdate.PreRender);
        header.text2.Rebuild(CanvasUpdate.PreRender);
    }

    private void ReadHeader(UINote note)
    {
        foreach (Transform child in note.layout.transform) {
            if (!child.name.StartsWith(HeaderId, StringComparison.Ordinal) ||
                child.GetComponent<UIItem>() is not { text1: not null, text2: not null, image2: not null } item ||
                !child.TryGetComponent(out HorizontalLayoutGroup group) ||
                !child.TryGetComponent(out LayoutElement element)) {
                continue;
            }

            var text = item.text2;
            var fontColor = text.fontColor;
            _noteColor = text.color;
            text.fontColor = FontColor.Header;
            text.ApplySkin();
            _topicColor = text.color;
            text.fontColor = fontColor;
            text.ApplySkin();

            Header = item;
            _headerGroup = group;
            _headerElement = element;
            _headerPadding = group.padding.bottom;
            _headerMin = element.minWidth;
            _name = item.text1.text;
            _note = text.text;
            _noteHeight = text.preferredHeight;
            return;
        }
    }
}