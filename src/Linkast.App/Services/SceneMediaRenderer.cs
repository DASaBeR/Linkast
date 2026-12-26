// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Linkast.Core.Camera;

namespace Linkast.App.Services;

/// <summary>
/// Turns a scene's background into what the preview shows and the file the stream reads: the Linkast
/// card is drawn (and, for the stream, saved as a picture), a picture is used as it is, and a video is
/// played by FFmpeg itself. UI thread only (the card is drawn with WPF).
/// </summary>
public static class SceneMediaRenderer
{
    /// <summary>Where drawn cards are saved for the stream.</summary>
    public static string CardFolder => Path.Combine(App.DataDirectory, "scenes");

    /// <summary>A picture of the background for the preview, or null for none (and for a video, which the preview plays itself).</summary>
    public static ImageSource? Preview(SceneMedia? media, double canvasWidth, double canvasHeight)
    {
        switch (media?.Kind)
        {
            case SceneMediaKind.Card:
                // A small drawing is plenty for the preview.
                var (w, h) = canvasWidth >= canvasHeight
                    ? (480, (int)Math.Round(480 * canvasHeight / canvasWidth))
                    : ((int)Math.Round(480 * canvasWidth / canvasHeight), 480);
                return OverlayRenderer.RenderAwayCard(Math.Max(w, 2), Math.Max(h, 2), media.Title, media.Subtitle);
            case SceneMediaKind.Picture:
                return OverlayRenderer.LoadImage(media.Path);
            default:
                return null;
        }
    }

    private static readonly Dictionary<string, (string Title, string? Subtitle)> DrawnCards = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, ImageSource?> Stills = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The first picture of a video, shown in the preview until the video plays there, and instead of it when
    /// Windows can't play the file (MKV and WebM often): FFmpeg, which plays it in the stream, always can.
    /// Null until it is ready; <paramref name="ready"/> is then called.
    /// </summary>
    public static ImageSource? VideoStill(string? ffmpegPath, string video, Action ready)
    {
        if (ffmpegPath is null || Stills.TryGetValue(video, out var still))
        {
            return ffmpegPath is null ? null : Stills[video];
        }

        Stills[video] = null; // asked for once
        _ = LoadAsync();
        return null;

        async Task LoadAsync()
        {
            if (await Linkast.Engine.FFmpeg.MediaProbe.FirstPictureAsync(ffmpegPath, video) is not { Length: > 0 } png)
            {
                return;
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(png);
            image.EndInit();
            image.Freeze();
            Stills[video] = image;
            ready();
        }
    }

    /// <summary>The video the preview plays on a loop, or null.</summary>
    public static string? PreviewVideo(SceneMedia? media) =>
        media is { Kind: SceneMediaKind.Video, Path: { Length: > 0 } path } && File.Exists(path) ? path : null;

    /// <summary>
    /// The file the stream shows for <paramref name="scene"/>'s background, or null when it has none (or
    /// its picture or video is missing). A card is drawn at the stream's size and saved under its scene.
    /// </summary>
    public static (string Path, bool IsVideo)? StreamFile(SceneLayout scene, int canvasWidth, int canvasHeight)
    {
        ArgumentNullException.ThrowIfNull(scene);
        switch (scene.Media)
        {
            case { Kind: SceneMediaKind.Video, Path: { Length: > 0 } video } when File.Exists(video):
                return (video, true);
            case { Kind: SceneMediaKind.Picture, Path: { Length: > 0 } picture } when File.Exists(picture):
                return (picture, false);
            case { Kind: SceneMediaKind.Card } card:
                // Drawn once per text and size: this is asked for often, and a running stream may be reading
                // the file, so a finished one is never written over with the same picture.
                var file = Path.Combine(CardFolder, string.Create(CultureInfo.InvariantCulture, $"{scene.Id:N}-{canvasWidth}x{canvasHeight}.png"));
                if (DrawnCards.TryGetValue(file, out var drawn) && drawn == (card.Title, card.Subtitle) && File.Exists(file))
                {
                    return (file, false);
                }

                Directory.CreateDirectory(CardFolder);
                var bitmap = OverlayRenderer.RenderAwayCard(canvasWidth, canvasHeight, card.Title, card.Subtitle);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var partial = file + ".part";
                using (var stream = File.Create(partial))
                {
                    encoder.Save(stream);
                }

                File.Move(partial, file, overwrite: true);
                DrawnCards[file] = (card.Title, card.Subtitle);

                return (file, false);
            default:
                return null;
        }
    }
}
