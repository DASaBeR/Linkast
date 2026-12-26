// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Linkast.Core;
using Linkast.Core.Audio;
using Microsoft.Extensions.Logging;

namespace Linkast.Platform.Windows.Audio;

/// <summary>
/// Desktop audio without the programs that have a fader of their own. Windows can leave out one program, and
/// that one is Linkast; so when others must be left out too, every other program that plays sound is captured
/// by itself and added up. Without this, an app with its own fader stayed in the desktop's sound as well:
/// turning its fader down did nothing, and turning it up made it play twice.
/// </summary>
internal sealed partial class DesktopRest : IDisposable
{
    /// <summary>How soon a program that starts playing is heard.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private sealed record Part(AudioTap Tap, JitterBuffer Buffer);

    private readonly AudioCaptureHub _hub;
    private readonly ILogger? _logger;
    private readonly Timer _timer;
    private readonly Lock _refreshGate = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, Part> _parts = [];
    private readonly HashSet<uint> _failed = [];
    private volatile IReadOnlyList<string> _without;
    private volatile bool _disposed;

    public DesktopRest(AudioCaptureHub hub, IReadOnlyList<string> without, ILogger? logger = null)
    {
        _hub = hub;
        _without = without;
        _logger = logger;
        _timer = new Timer(_ => Refresh(), null, TimeSpan.Zero, RefreshInterval);
    }

    /// <summary>The program files left out (for example "Spotify.exe").</summary>
    public IReadOnlyList<string> Without
    {
        get => _without;
        set
        {
            _without = value;
            if (!_disposed)
            {
                _timer.Change(TimeSpan.Zero, RefreshInterval);
            }
        }
    }

    /// <summary>The processes captured now. Tests.</summary>
    internal IReadOnlyCollection<uint> Processes
    {
        get
        {
            lock (_gate)
            {
                return [.. _parts.Keys];
            }
        }
    }

    public TimeSpan Buffered
    {
        get
        {
            lock (_gate)
            {
                var most = TimeSpan.Zero;
                foreach (var part in _parts.Values)
                {
                    most = part.Buffer.Buffered > most ? part.Buffer.Buffered : most;
                }

                return most;
            }
        }
    }

    /// <summary>Adds up the next slice of every program. False when none had sound.</summary>
    public bool TryRead(Span<float> slice)
    {
        slice.Clear();
        Span<float> one = stackalloc float[slice.Length];
        var any = false;
        lock (_gate)
        {
            foreach (var part in _parts.Values)
            {
                if (!part.Buffer.TryRead(one))
                {
                    continue;
                }

                any = true;
                for (var i = 0; i < slice.Length; i++)
                {
                    slice[i] += one[i];
                }
            }
        }

        return any;
    }

    public void Discard(int frames)
    {
        lock (_gate)
        {
            foreach (var part in _parts.Values)
            {
                part.Buffer.Discard(frames);
            }
        }
    }

    private void Refresh()
    {
        if (!_refreshGate.TryEnter())
        {
            return; // the last look is still opening a capture
        }

        try
        {
            if (_disposed)
            {
                return;
            }

            var processes = ProgramProcesses.Snapshot();
            HashSet<uint> current;
            lock (_gate)
            {
                current = [.. _parts.Keys];
            }

            // A program keeps its capture while it runs: many close their sound session between two sounds.
            var playing = AudioDeviceCatalog.ProcessesWithSound();
            playing.UnionWith(current);
            var wanted = Pick(processes, playing, _without, (uint)Environment.ProcessId);
            _failed.RemoveWhere(id => !wanted.Contains(id));

            foreach (var gone in current.Where(id => !wanted.Contains(id)))
            {
                Part? part;
                lock (_gate)
                {
                    _parts.Remove(gone, out part);
                }

                part?.Tap.Dispose();
            }

            foreach (var id in wanted.Where(id => !current.Contains(id) && !_failed.Contains(id)))
            {
                try
                {
                    var buffer = new JitterBuffer();
                    var tap = _hub.SubscribeProcess(id, include: true, (data, silent) => Write(buffer, data, silent));
                    lock (_gate)
                    {
                        _parts[id] = new Part(tap, buffer);
                    }
                }
                catch (StreamFailureException ex)
                {
                    _failed.Add(id);
                    if (_logger is not null)
                    {
                        LogProgramFailed(_logger, processes.FirstOrDefault(p => p.ProcessId == id).ExeName ?? "?", ex.Error.Detail ?? ex.Message);
                    }
                }
            }

            if (_disposed)
            {
                Clear(); // disposed while a capture was opening
            }
        }
        finally
        {
            _refreshGate.Exit();
        }
    }

    private void Write(JitterBuffer buffer, ReadOnlySpan<byte> data, bool silent)
    {
        var samples = MemoryMarshal.Cast<byte, float>(data); // the hub always delivers 48 kHz stereo float
        lock (_gate)
        {
            for (var i = 0; i + 1 < samples.Length; i += 2)
            {
                buffer.Write(silent ? 0 : samples[i], silent ? 0 : samples[i + 1]);
            }
        }
    }

    /// <summary>
    /// The processes to capture, each with its child processes, so that together they are everything in
    /// <paramref name="playing"/> except the programs in <paramref name="without"/> and Linkast, and nothing twice.
    /// A program that started a left-out one (a game launcher) can't be captured without it, so it is left out too.
    /// </summary>
    internal static IReadOnlySet<uint> Pick(
        IReadOnlyCollection<ProcessEntry> processes, IReadOnlySet<uint> playing, IReadOnlyCollection<string> without, uint self)
    {
        var parents = new Dictionary<uint, uint>();
        foreach (var p in processes)
        {
            parents[p.ProcessId] = p.ParentId;
        }

        IEnumerable<uint> Ancestors(uint id)
        {
            for (var depth = 0; depth < 32 && parents.TryGetValue(id, out var parent) && parent != 0 && parent != id; depth++)
            {
                yield return parent;
                id = parent;
            }
        }

        var excluded = processes
            .Where(p => p.ProcessId == self || without.Contains(p.ExeName, StringComparer.OrdinalIgnoreCase))
            .Select(p => p.ProcessId)
            .ToHashSet();
        var aboveExcluded = excluded.SelectMany(Ancestors).ToHashSet();

        var candidates = playing
            .Where(id => id != 0 && parents.ContainsKey(id) && !excluded.Contains(id) && !aboveExcluded.Contains(id) && !Ancestors(id).Any(excluded.Contains))
            .ToHashSet();
        return candidates.Where(id => !Ancestors(id).Any(candidates.Contains)).ToHashSet();
    }

    private void Clear()
    {
        List<Part> parts;
        lock (_gate)
        {
            parts = [.. _parts.Values];
            _parts.Clear();
        }

        foreach (var part in parts)
        {
            part.Tap.Dispose();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Clear();
    }

    [LoggerMessage(LogLevel.Warning, "Desktop audio: {Program} could not be captured, so its sound is missing: {Reason}")]
    private static partial void LogProgramFailed(ILogger logger, string program, string reason);
}
