using System.Collections.Generic;
using UnityEngine;

namespace EC.Components;

internal enum Region
{
    Opposite,
    Outer,
    Above,
    Below,
    Row,
    Split,
    Fallback,
}

internal readonly record struct Placement(Vector2[] Origins, float Scale, Region Region, Vector2 Shift = default)
{
    internal int Count => Origins?.Length ?? 0;
}

internal readonly record struct CardLayout(Rect Area, float Margin, float Gap, Rect Base)
{
    internal const float Epsilon = 0.5f;
    private const float SnapScale = 0.98f;
    private const float FloorScale = 0.5f;

    private static readonly Region[] _hoverRegions = [Region.Opposite, Region.Outer, Region.Above, Region.Below];
    private static readonly Region[] _examineRegions = [Region.Row];

    internal Rect Window { get; init; }
    internal Rect Hover { get; init; }
    internal bool Examine { get; init; }
    internal bool Keep { get; init; }
    internal float Inset { get; init; }
    internal float CardInset { get; init; }

    private Region[] Regions => Examine ? _examineRegions : _hoverRegions;

    private bool BaseLeft => Base.center.x < Window.center.x;

    private (float From, float To, bool Rightward) Opposite => BaseLeft
        ? (Window.xMax + Gap, Area.xMax, true)
        : (Area.xMin, Window.xMin - Gap, false);

    private (float From, float To, bool Rightward) Outer => BaseLeft
        ? (Area.xMin, Base.xMin - Gap, false)
        : (Base.xMax + Gap, Area.xMax, true);

    internal Placement? TryPlace(List<Vector2> sizes)
    {
        var count = sizes.Count;
        foreach (var region in Regions) {
            if (PlaceInRegion(region, sizes, count, 1f) is { } placement) {
                return placement;
            }
        }

        if (Examine) {
            return null;
        }

        for (var split = count - 1; split >= 1; --split) {
            if (GetSide(sizes, 0, split, 1f, Opposite) is { } first &&
                GetSide(sizes, split, count - split, 1f, Outer) is { } rest) {
                return new([..first, ..rest], 1f, Region.Split);
            }
        }

        return null;
    }

    internal Placement? TryPlaceScaled(List<Vector2> sizes, float minScale)
    {
        Placement? best = null;
        foreach (var region in Regions) {
            if (PlaceInRegion(region, sizes, 1, minScale) is not { } low) {
                continue;
            }

            var high = 1f;
            for (var i = 0; i < 12; ++i) {
                var mid = (low.Scale + high) / 2f;
                if (PlaceInRegion(region, sizes, 1, mid) is { } fit) {
                    low = fit;
                } else {
                    high = mid;
                }
            }

            if (best is null || low.Scale > ((Placement)best).Scale) {
                best = low;
            }
        }

        if (best is { Scale: >= SnapScale } near) {
            var canvas = Rect.MinMaxRect(Area.xMin - Margin, Area.yMin - Margin, Area.xMax + Margin, Area.yMax + Margin);
            if ((this with { Area = canvas }).PlaceInRegion(near.Region, sizes, 1, 1f) is { } full) {
                return full;
            }
        }

        return best;
    }

    internal Placement GetFallback(List<Vector2> sizes, float minScale)
    {
        var scale = Mathf.Max(FloorScale, Mathf.Min(minScale, Area.height / sizes[0].y, Area.width / sizes[0].x));
        var size = sizes[0] * scale;
        var aligned = GetTop(size.y) ?? Area.yMax;

        if (Examine) {
            var drop = Inset - CardInset * scale;
            var lift = Mathf.Max(0f, -drop);
            var top = (GetTop(Mathf.Max(drop + size.y, Base.height) + lift, lift) ?? Area.yMax) - lift;
            var cardTop = Mathf.Min(Area.yMax, Mathf.Max(top - drop, Area.yMin + size.y));
            return new([new(Area.xMax - size.x, cardTop)], scale, Region.Fallback,
                new(Area.xMin - Base.xMin, top - Base.yMax));
        }

        var oppositeX = BaseLeft ? Area.xMax - size.x : Area.xMin;
        var outerX = BaseLeft ? Area.xMin : Area.xMax - size.x;
        var bottom = Mathf.Min(Area.yMax, Area.yMin + size.y);
        Vector2 best = new(oppositeX, aligned);
        var bestBase = float.MaxValue;
        var bestHover = float.MaxValue;
        float[] lefts = [oppositeX, outerX];
        float[] tops = [aligned, Area.yMax, bottom];
        foreach (var x in lefts) {
            foreach (var top in tops) {
                var rect = GetCardRect(new(x, top), size);
                var onBase = GetCovered(rect, Base);
                var onHover = GetCovered(rect, Hover);
                if (onBase < bestBase - Epsilon ||
                    (Mathf.Abs(onBase - bestBase) <= Epsilon && onHover < bestHover - Epsilon)) {
                    best = new(x, top);
                    bestBase = onBase;
                    bestHover = onHover;
                }
            }
        }

        return new([best], scale, Region.Fallback);
    }

    private Placement? PlaceInRegion(Region region, List<Vector2> sizes, int count, float scale)
    {
        if (region == Region.Row) {
            return GetRow(sizes, count, scale);
        }

        var origins = region switch {
            Region.Opposite => GetSide(sizes, 0, count, scale, Opposite),
            Region.Outer => GetSide(sizes, 0, count, scale, Outer),
            Region.Above => GetBand(sizes, count, scale, true),
            _ => GetBand(sizes, count, scale, false),
        };
        return origins is null ? null : new(origins, scale, region);
    }

    private Placement? GetRow(List<Vector2> sizes, int count, float scale)
    {
        var drop = Inset - CardInset * scale;
        var lift = Mathf.Max(0f, -drop);
        float width = Base.width, height = Base.height;
        for (var i = 0; i < count; ++i) {
            width += Gap + sizes[i].x * scale;
            height = Mathf.Max(height, drop + sizes[i].y * scale);
        }

        if (width > Area.width + Epsilon || GetTop(height + lift, lift) is not { } groupTop) {
            return null;
        }

        var top = groupTop - lift;
        var left = Keep && Base.xMin >= Area.xMin - Epsilon && Base.xMin + width <= Area.xMax + Epsilon
            ? Base.xMin
            : Mathf.Clamp(Area.center.x - width / 2f, Area.xMin, Area.xMax - width);
        var origins = GetLine(sizes, count, scale, left + Base.width + Gap, top - drop);
        return new(origins, scale, Region.Row, new(left - Base.xMin, top - Base.yMax));
    }

    private Vector2[]? GetSide(List<Vector2> sizes,
                               int start,
                               int count,
                               float scale,
                               (float From, float To, bool Rightward) region)
    {
        var span = region.To - region.From;
        float rowWidth = 0f, rowHeight = 0f, columnWidth = 0f, columnHeight = 0f;
        for (var i = start; i < start + count; ++i) {
            var size = sizes[i] * scale;
            rowWidth += size.x;
            rowHeight = Mathf.Max(rowHeight, size.y);
            columnWidth = Mathf.Max(columnWidth, size.x);
            columnHeight += size.y;
        }

        rowWidth += Gap * (count - 1);
        columnHeight += Gap * (count - 1);

        if (rowWidth <= span + Epsilon && GetTop(rowHeight) is { } rowTop) {
            var origins = new Vector2[count];
            var x = region.Rightward ? region.From : region.To;
            for (var i = 0; i < count; ++i) {
                var width = sizes[start + i].x * scale;
                origins[i] = new(region.Rightward ? x : x - width, rowTop);
                x += region.Rightward ? width + Gap : -(width + Gap);
            }

            if (CanFit(origins, sizes, start, scale)) {
                return origins;
            }
        }

        if (count > 1 && columnWidth <= span + Epsilon && GetTop(columnHeight) is { } columnTop) {
            var origins = new Vector2[count];
            var y = columnTop;
            for (var i = 0; i < count; ++i) {
                var size = sizes[start + i] * scale;
                origins[i] = new(region.Rightward ? region.From : region.To - size.x, y);
                y -= size.y + Gap;
            }

            if (CanFit(origins, sizes, start, scale)) {
                return origins;
            }
        }

        return null;
    }

    private Vector2[]? GetBand(List<Vector2> sizes, int count, float scale, bool above)
    {
        float width = 0f, height = 0f;
        for (var i = 0; i < count; ++i) {
            width += sizes[i].x * scale;
            height = Mathf.Max(height, sizes[i].y * scale);
        }

        width += Gap * (count - 1);
        if (width > Area.width + Epsilon) {
            return null;
        }

        var left = Mathf.Clamp(Window.center.x - width / 2f, Area.xMin, Area.xMax - width);
        var origins = GetLine(sizes, count, scale, left, above ? Window.yMax + Gap + height : Window.yMin - Gap);
        for (var i = 0; i < count; ++i) {
            if (IsOverlap(GetCardRect(origins[i], sizes[i] * scale), Base)) {
                origins = GetLine(sizes, count, scale, left, above ? Base.yMax + Gap + height : Base.yMin - Gap);
                break;
            }
        }

        return CanFit(origins, sizes, 0, scale) ? origins : null;
    }

    private Vector2[] GetLine(List<Vector2> sizes, int count, float scale, float left, float top)
    {
        var origins = new Vector2[count];
        for (var i = 0; i < count; ++i) {
            origins[i] = new(left, top);
            left += sizes[i].x * scale + Gap;
        }

        return origins;
    }

    private float? GetTop(float height, float lift = 0f)
    {
        if (height > Area.height + Epsilon) {
            return null;
        }

        var top = Mathf.Min(Base.yMax + lift, Area.yMax);
        return top - height < Area.yMin ? Area.yMin + height : top;
    }

    private bool CanFit(Vector2[] origins, List<Vector2> sizes, int start, float scale)
    {
        for (var i = 0; i < origins.Length; ++i) {
            var rect = GetCardRect(origins[i], sizes[start + i] * scale);
            if (rect.xMin < Area.xMin - Epsilon || rect.xMax > Area.xMax + Epsilon ||
                rect.yMin < Area.yMin - Epsilon || rect.yMax > Area.yMax + Epsilon) {
                return false;
            }

            if (IsOverlap(rect, Base) || IsOverlap(rect, Window)) {
                return false;
            }
        }

        return true;
    }

    private static Rect GetCardRect(Vector2 origin, Vector2 size)
    {
        return new(origin.x, origin.y - size.y, size.x, size.y);
    }

    private static float GetCovered(Rect a, Rect b)
    {
        var width = Mathf.Min(a.xMax, b.xMax) - Mathf.Max(a.xMin, b.xMin);
        var height = Mathf.Min(a.yMax, b.yMax) - Mathf.Max(a.yMin, b.yMin);
        return width > 0f && height > 0f ? width * height : 0f;
    }

    private static bool IsOverlap(Rect a, Rect b)
    {
        return a.xMin < b.xMax - Epsilon && b.xMin < a.xMax - Epsilon &&
               a.yMin < b.yMax - Epsilon && b.yMin < a.yMax - Epsilon;
    }
}