// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;

namespace Linkast.Core;

public enum RecordingQuality
{
    SameAsStream,
    Custom,
}

/// <summary>The kind of file a recording is.</summary>
public enum RecordingFormat
{
    /// <summary>Matroska: opens in most players, but not in every video editor.</summary>
    Mkv,

    /// <summary>
    /// MP4: opens in every video editor. Written in pieces that are joined when the recording ends, so a file
    /// cut short (power loss, a crash) still plays up to its last seconds, unlike an ordinary MP4.
    /// </summary>
    Mp4,
}

/// <summary>Where and how a session is recorded to a local file.</summary>
/// <param name="Folder">An existing or creatable absolute folder. Files are named by start time.</param>
public sealed record RecordingSpec(string Folder)
{
    public RecordingFormat Format { get; init; }

    /// <summary>
    /// Null: the file is written by the stream's own encoder (same picture, same bitrate, no extra cost).
    /// Set: the recording is encoded separately at this size and bitrate (same frame rate as the stream).
    /// </summary>
    public EncoderSettings? Encoder { get; init; }
}

/// <summary>A second, vertical canvas recorded next to the stream.</summary>
public sealed record VerticalRecordingSpec(string Folder, EncoderSettings Encoder, Camera.CanvasLayout Layout)
{
    public RecordingFormat Format { get; init; }
}

public static class RecordingFiles
{
    public static string ExtensionOf(RecordingFormat format) => format == RecordingFormat.Mp4 ? ".mp4" : ".mkv";

    /// <summary>
    /// A new, unused file name in <paramref name="folder"/>, for example "Linkast 2026-10-25 21-04-09.mp4",
    /// or "Linkast 2026-10-25 21-04-09 vertical.mp4" when <paramref name="suffix"/> is given.
    /// </summary>
    public static string NewPath(string folder, DateTime localNow, string? suffix = null, RecordingFormat format = RecordingFormat.Mkv)
    {
        var extension = ExtensionOf(format);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var timestamp = localNow.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        var stem = string.IsNullOrWhiteSpace(suffix)
            ? $"Linkast {timestamp}"
            : $"Linkast {timestamp} {suffix.Trim()}";
        var path = Path.Combine(folder, stem + extension);
        for (var n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{stem} ({n.ToString(CultureInfo.InvariantCulture)}){extension}");
        }

        return path;
    }

    /// <summary>The user's Videos folder, Linkast subfolder.</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Linkast");
}
