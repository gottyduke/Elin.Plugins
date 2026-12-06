using UnityEngine;
using UnityEngine.Sprites;
using UnityEngine.UI;

namespace EC.Helper;

internal static class UiRects
{
    private static readonly Vector3[] Corners = new Vector3[4];

    private static Rect Union(Rect a, Rect b)
    {
        return Rect.MinMaxRect(Mathf.Min(a.xMin, b.xMin), Mathf.Min(a.yMin, b.yMin),
            Mathf.Max(a.xMax, b.xMax), Mathf.Max(a.yMax, b.yMax));
    }

    extension(RectTransform rect)
    {
        internal Rect WorldRect()
        {
            rect.GetWorldCorners(Corners);
            return Rect.MinMaxRect(Corners[0].x, Corners[0].y, Corners[2].x, Corners[2].y);
        }
    }

    extension(Image image)
    {
        internal float VisibleTop()
        {
            var top = image.rectTransform.WorldRect().yMax;
            if (image.sprite == null || image.type != Image.Type.Sliced) {
                return top;
            }

            return top - DataUtility.GetPadding(image.sprite).w / image.pixelsPerUnit * image.rectTransform.lossyScale.y;
        }
    }

    extension(Window window)
    {
        internal Rect WorldBounds()
        {
            var frame = window.Rect().WorldRect();
            return window.imageBG != null && window.imageBG.isActiveAndEnabled
                ? Union(frame, window.imageBG.rectTransform.WorldRect())
                : frame;
        }
    }

    extension(Component button)
    {
        internal Rect HostBounds()
        {
            var window = button.GetComponentInParent<Window>();
            if (window != null) {
                return window.WorldBounds();
            }

            var widget = button.GetComponentInParent<Widget>();
            if (widget == null) {
                return button.Rect().WorldRect();
            }

            var rect = widget.Rect().WorldRect();
            var scroll = button.GetComponentInParent<ScrollRect>();
            return scroll != null && scroll.transform.IsChildOf(widget.transform)
                ? Union(rect, scroll.Rect().WorldRect())
                : rect;
        }
    }
}