using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EC.Helper;

internal readonly record struct Comparable(Thing Thing, BodySlot? Slot, int PartIndex, bool Replaced);

internal static class Comparables
{
    internal static bool IsComparable(Thing thing)
    {
        return thing is { isEquipped: false, isDestroyed: false } &&
               (thing.IsEquipmentOrRanged || thing.IsThrownWeapon);
    }

    internal static Chara ResolveOwner(InvOwner? invOwner)
    {
        if (AsCompanion(invOwner) is { } chara) {
            return chara;
        }

        for (var i = LayerInventory.listInv.Count - 1; i >= 0; --i) {
            var layer = LayerInventory.listInv[i];
            if (layer == null || layer.invs.Count == 0 || layer.invs[0].tabs.Count == 0) {
                continue;
            }

            if (AsCompanion(layer.Inv) is { } open) {
                return open;
            }
        }

        return EClass.pc;
    }

    private static Chara? AsCompanion(InvOwner? invOwner)
    {
        if (invOwner is not { HasTransaction: false, Chara: { IsPC: false, IsPCFactionOrMinion: true } chara }) {
            return null;
        }

        return invOwner.Container?.GetRootCard() == chara ? chara : null;
    }

    private static List<Comparable> ListCarried(Chara owner, Thing item)
    {
        var current = owner.IsPC ? EClass.player.currentHotItem?.Thing : owner.ranged;
        List<Comparable> comparables = [];
        if (owner.IsPC) {
            foreach (var slot in owner.body.slots) {
                if (slot.thing?.trait is TraitToolBelt) {
                    AddCarried(comparables, slot.thing.things, item, current);
                }
            }

            if (current is not null && IsCarried(current, item) && (comparables.Count == 0 || comparables[0].Thing != current)) {
                comparables.Insert(0, new(current, null, 0, false));
            }
        } else {
            AddCarried(comparables, owner.things, item, current);
        }

        return comparables;
    }

    private static void AddCarried(List<Comparable> comparables, List<Thing> things, Thing item, Thing? current)
    {
        foreach (var thing in things) {
            if (!IsCarried(thing, item)) {
                continue;
            }

            if (thing == current) {
                comparables.Insert(0, new(thing, null, 0, false));
            } else {
                comparables.Add(new(thing, null, 0, false));
            }
        }
    }

    private static bool IsCarried(Thing thing, Thing item)
    {
        return thing != item && !thing.isDestroyed && thing.category.slot == 0 &&
               (item.IsThrownWeapon ? thing.IsThrownWeapon : thing.IsRangedWeapon);
    }

    extension(Transform target)
    {
        internal ButtonGridDrag? GetComparableButton()
        {
            if (!target.TryGetComponent(out ButtonGridDrag button) || button is ButtonHotItem) {
                return null;
            }

            if (button.card is not Thing thing || !IsComparable(thing)) {
                return null;
            }

            if (button.invOwner is InvOwnerEquip or InvOwnerHotbar || !EcConfig.Enabled.Value) {
                return null;
            }

            if (LayerDragGrid.Instance != null) {
                return null;
            }

            if (button.GetComponentInParent<LayerInventory>() == null &&
                button.GetComponentInParent<WidgetSearch>() == null) {
                return null;
            }

            return button;
        }
    }

    extension(Chara owner)
    {
        internal List<Comparable> ListComparables(Thing item, bool secondSlot)
        {
            var elementId = item.category.slot;
            if (elementId == 0) {
                return item.IsRangedWeapon || item.IsThrownWeapon ? ListCarried(owner, item) : [];
            }

            var body = owner.body;
            BodySlot? target;
            bool replaces;
            if (owner.IsPC) {
                target = body.GetSlot(item, false, secondSlot);
                if (target is null && secondSlot) {
                    target = body.GetSlot(item);
                }

                replaces = target?.thing is not { blessedState: <= BlessedState.Cursed };
            } else {
                target = body.GetSlot(item);
                replaces = target?.thing is not null && owner.ShouldEquip(item);
            }

            if (target?.thing is null && EcConfig.HideWhenEmptySlot.Value) {
                return [];
            }

            var count = body.slots.Count(slot => slot.elementId == elementId);

            List<Comparable> comparables = [];
            var part = 0;
            foreach (var slot in body.slots.Where(slot => slot.elementId == elementId)) {
                ++part;
                if (slot.thing is null) {
                    continue;
                }

                var comparable = new Comparable(slot.thing, slot, count > 1 ? part : 0, replaces && slot == target);
                if (slot == target) {
                    comparables.Insert(0, comparable);
                } else {
                    comparables.Add(comparable);
                }
            }

            return comparables;
        }
    }
}