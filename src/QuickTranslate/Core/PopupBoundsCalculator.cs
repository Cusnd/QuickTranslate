using System;
using System.Drawing;

namespace QuickTranslate.Core;

internal static class PopupBoundsCalculator
{
    internal static (Rectangle Bounds, bool OpensUpward) PlaceCanvas(Point anchor, Rectangle work,
        Size maximum, int cursorOffsetPx)
    {
        int width = Math.Clamp(maximum.Width, 1, work.Width);
        int desired = Math.Clamp(maximum.Height, 1, work.Height);
        int below = Math.Clamp(anchor.Y + cursorOffsetPx, work.Top, work.Bottom);
        int above = Math.Clamp(anchor.Y - cursorOffsetPx, work.Top, work.Bottom);
        int downRoom = work.Bottom - below, upRoom = above - work.Top;
        bool up = downRoom < desired && (upRoom >= desired || upRoom > downRoom);
        int height = Math.Clamp(desired, 1, Math.Max(1, up ? upRoom : downRoom));
        int y = Math.Clamp(up ? above - height : below, work.Top, work.Bottom - height);
        int x = Math.Clamp(anchor.X + cursorOffsetPx, work.Left, work.Right - width);
        return (new Rectangle(x, y, width, height), up);
    }

    internal static (Rectangle CanvasBounds, Rectangle BodyBounds, bool OpensUpward) PlaceCardCanvas(
        Point anchor, Rectangle work, Size maximumBody, int cursorOffsetPx,
        int gutterLeft, int gutterTop, int gutterRight, int gutterBottom)
    {
        var (body, up) = PlaceCanvas(anchor, work, maximumBody, cursorOffsetPx);
        // Only the shadow may run out of space at a work-area edge.
        var canvas = Rectangle.FromLTRB(
            Math.Max(work.Left, body.Left - gutterLeft),
            Math.Max(work.Top, body.Top - gutterTop),
            Math.Min(work.Right, body.Right + gutterRight),
            Math.Min(work.Bottom, body.Bottom + gutterBottom));
        return (canvas, body, up);
    }

    // All coordinates, including negative virtual desktop origins, are physical pixels.
    public static Rectangle Place(Point cursor, Rectangle work, Size window, double dpiScale)
    {
        int gap = (int)Math.Round(12 * dpiScale);
        int w = Math.Clamp(window.Width, 1, work.Width);
        int h = Math.Clamp(window.Height, 1, work.Height);
        return new(Math.Clamp(cursor.X + gap, work.Left, work.Right - w),
                   Math.Clamp(cursor.Y + gap, work.Top, work.Bottom - h), w, h);
    }
}
