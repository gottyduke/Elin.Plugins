using System;
using System.Collections.Generic;
using System.Linq;
using EC.Helper;
using UnityEngine;

namespace EC.Components;

internal class AuxTooltip : MonoBehaviour
{
    internal const string BaseId = "note";
    private const int PoolLimit = 12;
    private const float ContentLifetime = 5f;
    private const float MarginLg = 10f;
    private const float GapLg = 6f;

    private static AuxTooltip? _instance;

    private readonly List<AuxCard> _pool = [];
    private Game? _game;
    private Session? _session;
    private Action<int>? _wheel;

    private void Awake()
    {
        _instance = this;
        _wheel = OnWheel;
    }

    private void LateUpdate()
    {
        try {
            SyncGame();
            if (_session is not { } session) {
                return;
            }

            if (!session.IsAlive) {
                EndSession();
                return;
            }

            var key = EcConfig.CycleKey.Value;
            if (session.CanCycle && key != KeyCode.None && !EInput.isInputFieldActive && Input.GetKeyDown(key)) {
                Cycle(session, 1);
            }

            if (session.Owner.IsPC && EInput.isShiftDown != session.Shift) {
                Refresh(session, session.Entries);
            }

            if (session.Info != null && session.CanCycle && EcConfig.CycleWithMouseWheel.Value && EInput.wheel != 0) {
                Cycle(session, EInput.wheel < 0 ? 1 : -1);
            }

            SyncAlpha(session);
        } catch (Exception ex) {
            Fail(ex);
        }
    }

    private void OnEnable()
    {
        Canvas.willRenderCanvases += OnWillRenderCanvases;
    }

    private void OnDisable()
    {
        Canvas.willRenderCanvases -= OnWillRenderCanvases;
    }

    private void OnDestroy()
    {
        if (_instance == this) {
            _instance = null;
        }
    }

    internal static void OnShowTooltip(TooltipManager manager, TooltipData data, Transform target)
    {
        try {
            if (_instance != null && _instance._session is { Info: not null, IsAlive: true }) {
                return;
            }

            var button = data.id == BaseId && target != null ? target.GetComparableButton() : null;
            var baseTooltip = button is null ? null : NoteTooltip(manager);
            if (button is null || baseTooltip == null || baseTooltip.data != data || !baseTooltip.gameObject.activeSelf) {
                if (_instance != null) {
                    _instance.EndSession();
                }

                return;
            }

            Instance(manager).Begin(new((Thing)button.card, Comparables.ResolveOwner(button.invOwner)) {
                Base = baseTooltip,
                Data = data,
                Button = button,
            });
        } catch (Exception ex) {
            Fail(ex);
        }
    }

    internal static void OnExamine(LayerInfo layer, Thing thing)
    {
        try {
            if (!EcConfig.Enabled.Value || !EcConfig.CompareInExamine.Value || thing.parent is null ||
                !Comparables.IsComparable(thing) || TooltipManager.Instance == null) {
                return;
            }

            var pointed = InputModuleEX.GetComponentOf<ButtonGrid>();
            var invOwner = pointed != null && pointed.card == thing ? pointed.invOwner : null;
            Instance(TooltipManager.Instance).Begin(new(thing, Comparables.ResolveOwner(invOwner)) { Info = layer });
        } catch (Exception ex) {
            Fail(ex);
        }
    }

    private static UITooltip? NoteTooltip(TooltipManager manager)
    {
        return manager.tooltips.LastOrDefault(static tooltip => tooltip.name == BaseId);
    }

    private static AuxTooltip Instance(TooltipManager manager)
    {
        if (_instance == null) {
            _instance = manager.gameObject.AddComponent<AuxTooltip>();
        }

        return _instance;
    }

    private static void Fail(Exception ex)
    {
        EcMod.Error(ex);
        try {
            if (_instance != null) {
                _instance.EndSession();
            }
        } catch {
            // noexcept
        }
    }

    private void OnWillRenderCanvases()
    {
        if (_session is not { Placement.Count: > 0 } session) {
            return;
        }

        try {
            if (session.IsAlive && !LayoutUnchanged(session)) {
                Present(session);
            }
        } catch (Exception ex) {
            Fail(ex);
        }
    }

    private void OnWheel(int delta)
    {
        if (delta == 0 || !EcConfig.CycleWithMouseWheel.Value || _session is not { CanCycle: true } session) {
            return;
        }

        try {
            Cycle(session, delta < 0 ? 1 : -1);
        } catch (Exception ex) {
            Fail(ex);
        }
    }

    private void SyncGame()
    {
        var game = EClass.core != null ? EClass.core.game : null;
        if (_game == game) {
            return;
        }

        _game = game;
        EndSession();
        foreach (var card in _pool) {
            if (card.Tooltip != null) {
                Destroy(card.Tooltip.gameObject);
            }
        }

        _pool.Clear();
    }

    private void Begin(Session session)
    {
        SyncGame();
        List<Comparable>? previous = null;
        if (_session is { } last) {
            HookWheel(last, false);
            if (last.Info == session.Info && last.Button == session.Button && last.Item == session.Item &&
                last.Owner == session.Owner) {
                previous = last.Entries;
                session.Offset = last.Offset;
            }
        }

        _session = session;
        Refresh(session, previous);
    }

    private void Refresh(Session session, List<Comparable>? previous)
    {
        session.Shift = EInput.isShiftDown;
        session.Entries = session.Owner.ListComparables(session.Item, session.Shift);
        var count = session.Entries.Count;
        if (previous is null || !previous.SequenceEqual(session.Entries)) {
            session.Offset = 0;
        }

        if (count > 0) {
            session.Offset %= count;
            Present(session);
            return;
        }

        session.Placement = default;
        session.Cards.Clear();
        HookWheel(session, false);
        HideCards(session);
    }

    private void Cycle(Session session, int step)
    {
        var count = session.Entries.Count;
        session.Offset = ((session.Offset + step) % count + count) % count;
        Present(session);
    }

    private void EndSession()
    {
        if (_session is { } session) {
            HookWheel(session, false);
        }

        _session = null;
        foreach (var card in _pool) {
            if (card.Tooltip != null) {
                card.Tooltip.SetActive(false);
            }
        }
    }

    private void Present(Session session)
    {
        _pool.RemoveAll(static c => c.Tooltip == null);
        session.Cards.Clear();

        var first = CardAt(session, 0);
        var guess = session.Rotating || session.Entries.Count > EcConfig.MaxVisible.Value || first.Rotating;
        var canvasScale = transform.lossyScale.x;
        var layout = Layout(session, first, canvasScale);
        var placement = Place(session, layout, canvasScale, guess);
        session.Rotating = placement.Count < session.Entries.Count;
        if (session.Rotating != guess) {
            placement = Place(session, layout, canvasScale, session.Rotating);
        }

        session.Placement = placement;
        if (session.Info is { } info) {
            var window = info.windows[0];
            window.Rect().position += (Vector3)placement.Shift;
            session.Anchor = window.WorldBounds();
        } else {
            session.Anchor = layout.Base;
        }

        for (var i = 0; i < placement.Count; ++i) {
            var rect = session.Cards[i].Rect;
            var origin = placement.Origins[i];
            rect.localScale = new(placement.Scale, placement.Scale, 1f);
            rect.position = new(origin.x, origin.y, rect.position.z);
            if (session.Base is { } baseTooltip && rect.GetSiblingIndex() > baseTooltip.transform.GetSiblingIndex()) {
                rect.SetSiblingIndex(baseTooltip.transform.GetSiblingIndex());
            }
        }

        HideCards(session);
        HookWheel(session, session.CanCycle && EcConfig.CycleWithMouseWheel.Value);
        SyncAlpha(session);
    }

    private static CardLayout Layout(Session session, AuxCard first, float canvasScale)
    {
        var margin = MarginLg * canvasScale;
        var gap = GapLg * canvasScale;
        var area = Rect.MinMaxRect(margin, margin, Screen.width - margin, Screen.height - margin);
        if (session.Info is { } info) {
            var window = info.windows[0];
            var bounds = window.WorldBounds();
            return new(area, margin, gap, bounds) {
                Examine = true,
                Keep = session.Placement.Count > 0,
                Inset = window.imageBG != null && window.imageBG.isActiveAndEnabled
                    ? bounds.yMax - window.imageBG.VisibleTop()
                    : 0f,
                CardInset = first.Background != null
                    ? (first.Rect.WorldRect().yMax - first.Background.VisibleTop()) / first.Rect.localScale.y
                    : 0f,
            };
        }

        if (session.Button != null) {
            session.WindowBounds = session.Button.HostBounds();
            session.HoverBounds = session.Button.Rect().WorldRect();
        }

        return new(area, margin, gap, session.Base!.Rect().WorldRect()) {
            Window = session.WindowBounds,
            Hover = session.HoverBounds,
        };
    }

    private Placement Place(Session session, CardLayout layout, float canvasScale, bool rotating)
    {
        var sizes = session.Sizes;
        sizes.Clear();
        var limit = Math.Min(EcConfig.MaxVisible.Value, session.Entries.Count);
        Placement? best = null;
        for (var index = 0; index < limit; ++index) {
            var card = CardAt(session, index);
            SetLabel(session, card, index, rotating);
            sizes.Add(card.Rect.rect.size * canvasScale);
            if (layout.TryPlace(sizes) is not { } placement) {
                break;
            }

            best = placement;
        }

        var minScale = EcConfig.MinScale.Value;
        return best ?? layout.TryPlaceScaled(sizes, minScale) ?? layout.GetFallback(sizes, minScale);
    }

    private AuxCard CardAt(Session session, int index)
    {
        if (index >= session.Cards.Count) {
            var entries = session.Entries;
            session.Cards.Add(Acquire(session, entries[(session.Offset + index) % entries.Count].Thing));
        }

        return session.Cards[index];
    }

    private static void SetLabel(Session session, AuxCard card, int index, bool rotating)
    {
        var count = session.Entries.Count;
        var position = (session.Offset + index) % count;
        var entry = session.Entries[position];
        var tag = Labels.Tag(entry);
        if (!session.Owner.IsPC && card.Header is { } header) {
            session.OwnerName ??= Labels.FitWidth(header.text1, session.Owner.NameSimple);
            tag = Labels.Format("ec_join", session.OwnerName, tag);
        }

        card.SetLabel(tag, entry.Replaced,
            rotating ? Labels.Format("ec_position", (position + 1).ToString(), count.ToString()) : null,
            rotating && index == 0 ? Labels.CycleHint() : null);
    }

    private AuxCard Acquire(Session session, Thing thing)
    {
        var key = ContentKey.GetContentKey(thing, session.Owner, session.Mode);
        AuxCard? card = null;
        AuxCard? oldest = null;
        foreach (var pooled in _pool) {
            if (session.Cards.Contains(pooled)) {
                continue;
            }

            if (pooled.Key.Thing == thing && pooled.Key.Mode == key.Mode) {
                card = pooled;
                break;
            }

            if (oldest is null || pooled.WrittenAt < oldest.WrittenAt) {
                oldest = pooled;
            }
        }

        if (card is null && (_pool.Count < PoolLimit || oldest is null)) {
            card = new(NoteTooltip(TooltipManager.Instance)!, $"ec_note_{_pool.Count}");
            _pool.Add(card);
        }

        card ??= oldest!;
        card.Tooltip.SetActive(true);
        var age = Time.unscaledTime - card.WrittenAt;
        if (card.Key != key || (age > ContentLifetime && card.WrittenAt < session.Started)) {
            card.Write(key);
        }

        return card;
    }

    private void HideCards(Session session)
    {
        foreach (var card in _pool) {
            var index = session.Cards.IndexOf(card);
            if (card.Tooltip != null && (index < 0 || index >= session.Placement.Count)) {
                card.Tooltip.SetActive(false);
            }
        }
    }

    private static void SyncAlpha(Session session)
    {
        var alpha = session.Base != null ? session.Base.cg.alpha : 1f;
        for (var i = 0; i < session.Placement.Count; ++i) {
            var tooltip = session.Cards[i].Tooltip;
            if (tooltip != null) {
                tooltip.cg.alpha = alpha;
            }
        }
    }

    private bool LayoutUnchanged(Session session)
    {
        var anchor = session.Info is { } info ? info.windows[0].WorldBounds() : session.Base!.Rect().WorldRect();
        if (Differs(anchor.size, session.Anchor.size) ||
            (session.Info is null && Differs(anchor.position, session.Anchor.position))) {
            return false;
        }

        var canvasScale = transform.lossyScale.x;
        for (var i = 0; i < session.Placement.Count; ++i) {
            var tooltip = session.Cards[i].Tooltip;
            if (tooltip == null || !tooltip.gameObject.activeSelf ||
                Differs(tooltip.Rect().rect.size * canvasScale, session.Sizes[i])) {
                return false;
            }
        }

        return true;
    }

    private static bool Differs(Vector2 a, Vector2 b)
    {
        return Mathf.Abs(a.x - b.x) > CardLayout.Epsilon || Mathf.Abs(a.y - b.y) > CardLayout.Epsilon;
    }

    private void HookWheel(Session session, bool hook)
    {
        var button = session.Button;
        if (button == null) {
            return;
        }

        if (hook) {
            button.onInputWheel ??= _wheel;
        } else if (button.onInputWheel == _wheel) {
            button.onInputWheel = null;
        }
    }

    private sealed class Session(Thing item, Chara owner)
    {
        internal readonly List<AuxCard> Cards = [];
        internal readonly Thing Item = item;
        internal readonly Chara Owner = owner;
        internal readonly List<Vector2> Sizes = [];
        internal readonly float Started = Time.unscaledTime;
        internal Rect Anchor;
        internal List<Comparable> Entries = [];
        internal Rect HoverBounds;
        internal int Offset;
        internal string? OwnerName;
        internal Placement Placement;
        internal bool Rotating;
        internal bool Shift;
        internal Rect WindowBounds;

        internal UITooltip? Base { get; init; }
        internal ButtonGridDrag? Button { get; init; }
        internal TooltipData? Data { get; init; }
        internal LayerInfo? Info { get; init; }

        internal IInspect.NoteMode Mode => Info is null ? IInspect.NoteMode.Default : IInspect.NoteMode.Info;

        internal bool CanCycle => Placement.Count > 0 && Placement.Count < Entries.Count;

        internal bool IsAlive => EcConfig.Enabled.Value &&
                                 Comparables.IsComparable(Item) &&
                                 (Info is null
                                     ? Base != null && Base.gameObject.activeSelf && Base.data == Data
                                     : Info != null && Info.gameObject.activeInHierarchy &&
                                       EcConfig.CompareInExamine.Value);
    }
}