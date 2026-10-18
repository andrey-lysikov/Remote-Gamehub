//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using RemoteGameHub.App;
using RemoteGameHub.Library;
using RemoteGameHub.Native;

namespace RemoteGameHub.Session;

// Starts the program marked on the page once the machine has been idle for its minutes. Stopped by
// hand or closed by itself, it is left alone until this server restarts or the switch is set again.
internal sealed class ProgramAutostart : IDisposable
{
    // The idle minutes the page offers.
    internal static readonly int[] Delays = [1, 3, 5, 7, 9, 15];

    private const int CheckMs = 5000;

    private readonly GameLibrary _games;
    private readonly Func<bool> _busy;
    private readonly Func<long, bool> _start;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();

    // Programs given up on in this run of the server.
    private readonly HashSet<long> _left = new();

    private long _idleSince = Environment.TickCount64;
    private int _checking;
    private bool _disposed;

    // busy: anything holding the machine. start: false when the program could not be started.
    internal ProgramAutostart(GameLibrary games, Func<bool> busy, Func<long, bool> start)
    {
        _games = games;
        _busy = busy;
        _start = start;
        _timer = new System.Threading.Timer(_ => Check(), null, CheckMs, CheckMs);
    }

    // Whether the idle minutes have run out, counting from the later of the machine's last use
    // and the last keyboard or mouse input. All in Environment.TickCount64 milliseconds.
    internal static bool Due(long now, long idleSince, long lastInput, int minutes) =>
        now - Math.Max(idleSince, lastInput) >= minutes * 60_000L;

    // Something just stopped holding the machine: the minutes count from now.
    internal void Touch()
    {
        lock (_gate) _idleSince = Environment.TickCount64;
    }

    internal void StoppedByHand(long gameId, string title) =>
        LeaveAlone(gameId, $"\"{title}\" was stopped by hand");

    internal void ClosedByItself(long gameId, string title) =>
        LeaveAlone(gameId, $"\"{title}\" closed by itself");

    // The switch was set on the page: whatever happened to the program before is forgotten.
    internal void SwitchedOn(long gameId)
    {
        lock (_gate)
        {
            _left.Remove(gameId);
            _idleSince = Environment.TickCount64;
        }
    }

    private void LeaveAlone(long gameId, string what)
    {
        if (_games.AutostartProgram()?.GameId != gameId) return;

        lock (_gate)
        {
            if (!_left.Add(gameId)) return;
        }

        Log.Info($"{what}; it is not started automatically again until this server restarts " +
                 "or its autostart is switched on again on the page");
    }

    private void Check()
    {
        if (Interlocked.Exchange(ref _checking, 1) != 0) return;

        try
        {
            lock (_gate)
            {
                if (_disposed) return;
            }

            var now = Environment.TickCount64;
            if (_busy())
            {
                lock (_gate) _idleSince = now;
                return;
            }

            if (_games.AutostartProgram() is not { } chosen) return;

            lock (_gate)
            {
                if (_left.Contains(chosen.GameId) || !Due(now, _idleSince, LastInput(), chosen.Minutes)) return;
            }

            var title = _games.Target(chosen.GameId)?.Title ?? $"program {chosen.GameId}";
            Log.Event($"nothing has used this machine for {chosen.Minutes} min; starting \"{title}\" automatically");

            if (!_start(chosen.GameId))
                LeaveAlone(chosen.GameId, $"\"{title}\" could not be started automatically or closed at once");

            Touch();
        }
        catch (Exception error)
        {
            Log.Warn($"the autostart check failed: {error.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    // When this session last had keyboard or mouse input, in Environment.TickCount64 terms.
    private static long LastInput()
    {
        var info = new User32.LastInputInfo { Size = (uint)Marshal.SizeOf<User32.LastInputInfo>() };
        if (!User32.GetLastInputInfo(ref info)) return 0;

        var ago = unchecked((uint)Environment.TickCount - info.Time);
        return Environment.TickCount64 - ago;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer.Dispose();
    }
}
