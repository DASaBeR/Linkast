// SPDX-License-Identifier: GPL-3.0-or-later
namespace Linkast.Core.Camera;

/// <summary>A rectangle in normalized coordinates (0 to 1) of some reference frame.</summary>
public readonly record struct NormalizedRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    /// <summary>Keeps the rectangle inside 0..1 with a minimum size, preserving size where possible.</summary>
    /// <summary>All of the picture, or all of the canvas.</summary>
    public static NormalizedRect Full { get; } = new(0, 0, 1, 1);

    public NormalizedRect Clamped(double minSize = 0.02)
    {
        var w = Math.Clamp(double.IsFinite(Width) ? Width : 0.25, minSize, 1);
        var h = Math.Clamp(double.IsFinite(Height) ? Height : 0.25, minSize, 1);
        var x = Math.Clamp(double.IsFinite(X) ? X : 0, 0, 1 - w);
        var y = Math.Clamp(double.IsFinite(Y) ? Y : 0, 0, 1 - h);
        return new NormalizedRect(x, y, w, h);
    }
}

/// <summary>A rectangle in whole pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>Pure geometry shared by the preview, the editor and the stream, so all three agree.</summary>
public static class LayerGeometry
{
    /// <summary>
    /// Where a scene of <paramref name="sceneWidth"/> × <paramref name="sceneHeight"/> goes on a stream of
    /// <paramref name="streamWidth"/> × <paramref name="streamHeight"/>: the largest box of the scene's shape,
    /// centred, with bars beside it (a vertical scene on a landscape stream) or above and below it. Null
    /// when the scene has the stream's shape (within 1 %) and fills it.
    /// </summary>
    public static NormalizedRect? ContentBox(int streamWidth, int streamHeight, int sceneWidth, int sceneHeight)
    {
        if (streamWidth <= 0 || streamHeight <= 0 || sceneWidth <= 0 || sceneHeight <= 0)
        {
            return null;
        }

        var stream = (double)streamWidth / streamHeight;
        var scene = (double)sceneWidth / sceneHeight;
        if (Math.Abs(scene / stream - 1) < 0.01)
        {
            return null;
        }

        if (scene < stream)
        {
            var w = scene / stream;
            return new NormalizedRect((1 - w) / 2, 0, w, 1);
        }

        var h = stream / scene;
        return new NormalizedRect(0, (1 - h) / 2, 1, h);
    }

    /// <summary>A rectangle of a scene's canvas placed in <paramref name="box"/> of the stream's canvas.</summary>
    public static NormalizedRect IntoBox(NormalizedRect placement, NormalizedRect box) =>
        new(box.X + (placement.X * box.Width), box.Y + (placement.Y * box.Height), placement.Width * box.Width, placement.Height * box.Height);

    /// <summary>
    /// The part of a layer drawn at <paramref name="placement"/> (showing <paramref name="crop"/> of its
    /// picture) that lies inside <paramref name="clip"/>, with the matching part of the picture; null when
    /// none of it does. Keeps a boxed scene's layers out of the bars.
    /// </summary>
    public static (NormalizedRect Placement, NormalizedRect Crop)? ClipTo(NormalizedRect placement, NormalizedRect crop, NormalizedRect clip)
    {
        var left = Math.Max(placement.X, clip.X);
        var top = Math.Max(placement.Y, clip.Y);
        var right = Math.Min(placement.Right, clip.Right);
        var bottom = Math.Min(placement.Bottom, clip.Bottom);
        if (right <= left || bottom <= top || placement.Width <= 0 || placement.Height <= 0)
        {
            return null;
        }

        if (left == placement.X && top == placement.Y && right == placement.Right && bottom == placement.Bottom)
        {
            return (placement, crop);
        }

        var u0 = (left - placement.X) / placement.Width;
        var v0 = (top - placement.Y) / placement.Height;
        var u1 = (right - placement.X) / placement.Width;
        var v1 = (bottom - placement.Y) / placement.Height;
        return (
            new NormalizedRect(left, top, right - left, bottom - top),
            new NormalizedRect(crop.X + (u0 * crop.Width), crop.Y + (v0 * crop.Height), (u1 - u0) * crop.Width, (v1 - v0) * crop.Height));
    }

    /// <summary>
    /// The default placement: bottom-right corner, 28 % of the canvas width, with a margin,
    /// at the layer's aspect ratio.
    /// </summary>
    public static NormalizedRect DefaultPlacement(double layerAspect, int canvasWidth, int canvasHeight)
    {
        const double widthFraction = 0.28, margin = 0.025;
        var w = widthFraction;
        var h = w * canvasWidth / layerAspect / canvasHeight;
        if (h > 0.6)
        {
            h = 0.6;
            w = h * canvasHeight * layerAspect / canvasWidth;
        }

        var marginY = margin * canvasWidth / canvasHeight;
        return new NormalizedRect(1 - w - margin, 1 - h - marginY, w, h).Clamped();
    }

    /// <summary>Adjusts the placement height so the rectangle has <paramref name="layerAspect"/> on this canvas.</summary>
    public static NormalizedRect FitAspect(NormalizedRect placement, double layerAspect, int canvasWidth, int canvasHeight)
    {
        var h = placement.Width * canvasWidth / layerAspect / canvasHeight;
        return new NormalizedRect(placement.X, placement.Y, placement.Width, h).Clamped();
    }

    /// <summary>
    /// The largest rectangle of <paramref name="layerAspect"/> that fits inside <paramref name="area"/>,
    /// centred in it. Used so a layout's slot always has the camera's own shape (a circle stays round).
    /// Returns the area unchanged when it already has that aspect (within 1 %).
    /// </summary>
    public static NormalizedRect FitInside(NormalizedRect area, double layerAspect, int canvasWidth, int canvasHeight)
    {
        var a = area.Clamped();
        var w = a.Width * canvasWidth;
        var h = a.Height * canvasHeight;
        if (layerAspect <= 0 || w <= 0 || h <= 0 || Math.Abs((w / h) - layerAspect) / layerAspect < 0.01)
        {
            return a;
        }

        var (fw, fh) = w / h > layerAspect ? (h * layerAspect, h) : (w, w / layerAspect);
        return new NormalizedRect(
            a.X + ((w - fw) / 2 / canvasWidth),
            a.Y + ((h - fh) / 2 / canvasHeight),
            fw / canvasWidth,
            fh / canvasHeight).Clamped();
    }

    /// <summary>Converts a normalized placement to even pixel coordinates (encoders prefer even sizes).</summary>
    public static PixelRect ToPixels(NormalizedRect placement, int canvasWidth, int canvasHeight)
    {
        var p = placement.Clamped();
        var w = Even(Math.Max(2, (int)Math.Round(p.Width * canvasWidth)));
        var h = Even(Math.Max(2, (int)Math.Round(p.Height * canvasHeight)));
        var x = Math.Clamp((int)Math.Round(p.X * canvasWidth), 0, Math.Max(0, canvasWidth - w));
        var y = Math.Clamp((int)Math.Round(p.Y * canvasHeight), 0, Math.Max(0, canvasHeight - h));
        return new PixelRect(x, y, w, h);
    }

    /// <summary>
    /// The source region to sample for a layer of <paramref name="layerAspect"/>: the largest crop of that
    /// aspect, shrunk by <paramref name="zoom"/>, centred on (centerX, centerY) and kept inside the source.
    /// </summary>
    public static (double X, double Y, double Width, double Height) SourceCrop(
        int sourceWidth, int sourceHeight, double layerAspect, double zoom, double centerX, double centerY)
    {
        double cw, ch;
        if ((double)sourceWidth / sourceHeight > layerAspect)
        {
            ch = sourceHeight;
            cw = ch * layerAspect;
        }
        else
        {
            cw = sourceWidth;
            ch = cw / layerAspect;
        }

        zoom = Math.Clamp(zoom, 1, 4);
        cw /= zoom;
        ch /= zoom;
        var x = Math.Clamp((centerX * sourceWidth) - (cw / 2), 0, sourceWidth - cw);
        var y = Math.Clamp((centerY * sourceHeight) - (ch / 2), 0, sourceHeight - ch);
        return (x, y, cw, ch);
    }

    private static int Even(int v) => v - (v & 1);
}
