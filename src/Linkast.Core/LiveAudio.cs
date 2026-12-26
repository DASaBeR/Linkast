// SPDX-License-Identifier: GPL-3.0-or-later
namespace Linkast.Core;

/// <summary>
/// Names of the mixer channels that can be changed while live. A channel name becomes part of an FFmpeg
/// filter name, so it is lower-case letters, digits and '_' only.
/// </summary>
public static class AudioChannels
{
    /// <summary>Desktop (system) audio.</summary>
    public const string System = "sys";

    public const string Microphone = "mic";

    /// <summary>The captured game or app on its own.</summary>
    public const string Game = "game";

    /// <summary>The channel of one captured game or app, from its program name (for example "game_dota2").</summary>
    public static string ForGame(string program) => "game_" + Clean(program);

    /// <summary>The channel of an app's own sound, from its program file (for example "Spotify.exe" gives "app_spotify").</summary>
    public static string ForApp(string programFile) =>
        "app_" + Clean(programFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? programFile[..^4] : programFile);

    /// <summary>The channel of a web overlay, from its layer ID (for example "overlay-2" gives "web_overlay_2").</summary>
    public static string ForOverlay(string layerId) => "web_" + Clean(layerId);

    /// <summary>The channel of a scene's video, from the scene's ID.</summary>
    public static string ForSceneMedia(Guid sceneId) => "scene_" + sceneId.ToString("N")[..12];

    private static string Clean(string id) =>
        new([.. id.ToLowerInvariant().Select(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? c : '_').Take(32)]);
}

/// <summary>
/// Changes the audio of a running stream without restarting it (mute, volume, noise removal). Changes
/// also carry over to automatic reconnects of the same stream.
/// </summary>
public interface ILiveAudioControl
{
    /// <summary>Sets the linear gain of a channel (0 = muted, 1 = unchanged). False when nothing is live or the channel isn't in the stream.</summary>
    Task<bool> SetGainAsync(string channel, double gain, CancellationToken cancellationToken = default);

    /// <summary>Switches microphone noise removal. False when nothing is live or there is no microphone.</summary>
    Task<bool> SetNoiseSuppressionAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets how much noise is removed from the microphone. An engine without levels only switches it on or off.
    /// </summary>
    Task<bool> SetNoiseRemovalAsync(Audio.NoiseRemoval level, CancellationToken cancellationToken = default) =>
        SetNoiseSuppressionAsync(level != Audio.NoiseRemoval.Off, cancellationToken);

    /// <summary>
    /// Boosts the microphone by <paramref name="db"/> (0 to 30) before noise removal, like a preamp. False
    /// when the engine can't (then the boost applies from the next stream).
    /// </summary>
    Task<bool> SetMicrophoneBoostAsync(double db, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// Leaves programs ("Spotify.exe") out of desktop audio because they have channels of their own. False when
    /// the engine or the chosen output device can't.
    /// </summary>
    Task<bool> SetDesktopWithoutAsync(IReadOnlyList<string> programs, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
