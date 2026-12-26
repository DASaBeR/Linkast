// SPDX-License-Identifier: GPL-3.0-or-later
using Linkast.Platform.Windows.Audio;

namespace Linkast.App.Tests;

/// <summary>Which programs make up desktop audio when some have a fader of their own.</summary>
public class DesktopRestTests
{
    private const uint Self = 10;

    // explorer (1) started Linkast (10), Spotify (20 with child 21), Chrome (30, audio in 31) and Steam (40),
    // which started a game (41).
    private static readonly ProcessEntry[] Processes =
    [
        new(1, 0, "explorer.exe"), new(Self, 1, "Linkast.exe"), new(11, Self, "msedgewebview2.exe"),
        new(20, 1, "Spotify.exe"), new(21, 20, "Spotify.exe"),
        new(30, 1, "chrome.exe"), new(31, 30, "chrome.exe"),
        new(40, 1, "steam.exe"), new(41, 40, "game.exe"),
    ];

    private static uint[] Pick(uint[] playing, params string[] without) =>
        [.. DesktopRest.Pick(Processes, playing.ToHashSet(), without, Self).Order()];

    [Fact]
    public void Leaves_out_the_program_with_its_own_fader_and_everything_it_started() =>
        Assert.Equal([31u], Pick([21, 31], "spotify.exe"));

    [Fact]
    public void Leaves_out_Linkast_and_its_web_overlays() =>
        Assert.Equal([31u], Pick([10, 11, 31], "Spotify.exe"));

    [Fact]
    public void Takes_a_program_and_its_child_once() =>
        Assert.Equal([30u], Pick([30, 31], "Spotify.exe"));

    [Fact]
    public void Leaves_out_a_launcher_whose_game_has_its_own_fader() =>
        Assert.Equal([31u], Pick([1, 31, 40, 41], "game.exe"));

    [Fact]
    public void Takes_the_game_when_only_music_has_a_fader() =>
        Assert.Equal([40u], Pick([21, 40, 41], "Spotify.exe"));

    [Fact]
    public void Ignores_programs_that_have_ended() =>
        Assert.Empty(Pick([99], "Spotify.exe"));
}
