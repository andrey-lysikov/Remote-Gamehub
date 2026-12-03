//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Net;
using RemoteGameHub.Media;
using RemoteGameHub.App;
using RemoteGameHub.Library;
using RemoteGameHub.Native;
using RemoteGameHub.Protocol;

namespace RemoteGameHub.Session;

// What a client asked for at /launch or /resume, before the RTSP negotiation fills in the rest.
// The mode fields are zero/false when an older client sends none of them. ClientName is the paired
// device's name, known from its certificate at /launch; RTSP that follows has only the address.
// ClientId is Moonlight's persistent installation uniqueid, diagnostic only: it is not a credential.
internal sealed record LaunchRequest(int AppId, byte[] RiKey, uint RiKeyId, int AudioChannels = 2,
                                     int Width = 0, int Height = 0, int Fps = 0,
                                     bool HdrRequested = false, string? ClientName = null,
                                     string? ClientId = null, string? PairedClientId = null);

// One client, streaming. /launch carries the encryption key but not the resolution or the codec,
// which arrive in the RTSP ANNOUNCE, so the session is only built when the negotiation completes.
internal sealed class SessionManager : IDisposable
{
    private readonly AppConfig _config;
    // The screen streamed, as last found. Not readonly: a server started under remote desktop knew
    // only the remote display, which the console handover replaces with the real one.
    private DisplayOutput _output;
    private readonly EncoderCapabilities _encoder;
    private readonly GameLibrary _games;
    private readonly GamepadHub _gamepads;
    private readonly TrayIcon _tray;
    private readonly SessionWatch _sessionWatch;
    private readonly ScaleStore _scales;
    private readonly MouseKeys _mouseKeys;
    private readonly ConnectionJournal _journal;
    private readonly object _gate = new();

    private LaunchRequest? _pending;

    // Where the launch that is waiting to be negotiated came from. The RTSP port has no client
    // certificate to go on, so this is the whole of what says an ANNOUNCE there was expected.
    private IPAddress? _pendingFor;

    private StreamSession? _session;
    private GameWatcher? _watcher;

    // The one program without a stream, and whether the launch waiting to be negotiated is its notice.
    private HostProgram? _program;
    private bool _pendingNotice;
    // The last program's output, kept after it ends: why it stopped is usually in there.
    private HostProgram? _lastProgram;

    // The machine's sound moved onto a device that can carry what the client asked for, held here
    // rather than in the session: it is applied before the game starts, which is before there is one.
    private AudioAdaptation? _audio;

    // The screen moved to the client's size and range before StartApplication, since a game reads
    // HDR support once at startup. Handed to the StreamSession; disposed here only if none comes.
    private DisplayAdaptation? _display;

    private readonly ProgramAutostart _autostart;

    internal SessionManager(AppConfig config, DisplayOutput output, EncoderCapabilities encoder,
                            GameLibrary games, GamepadHub gamepads, TrayIcon tray,
                            SessionWatch sessionWatch, ScaleStore scales, MouseKeys mouseKeys,
                            ConnectionJournal journal)
    {
        _config = config;
        _output = output;
        _encoder = encoder;
        _games = games;
        _gamepads = gamepads;
        _tray = tray;
        _sessionWatch = sessionWatch;
        _scales = scales;
        _mouseKeys = mouseKeys;
        _journal = journal;

        _autostart = new ProgramAutostart(games, Busy, StartByItself);
        AdoptProgram();
    }

    // Whether anything holds the machine, which the autostart waits out: an application, a stream,
    // remote desktop, or nobody signed in for a program to run as.
    private bool Busy()
    {
        lock (_gate)
        {
            if (_session is not null || _pending is not null ||
                _watcher is { IsRunning: true } || _program is { IsRunning: true })
            {
                return true;
            }
        }

        return _sessionWatch.IsRemote || (PlatformGuard.IsSystem && UserContext.ConsoleUserName() is null);
    }

    // The autostart's way in. False only when the program failed; a machine taken meanwhile is not.
    private bool StartByItself(long gameId)
    {
        var target = _games.Target(gameId);
        if (target is not { NoStream: true }) return false;
        if (Busy()) return true;

        if (!RunProgram(gameId, target, out _)) return false;

        // A launch that came in while it started has the machine: the program gives way, as always.
        bool overtaken;
        lock (_gate) overtaken = _session is not null || _pending is not null || _watcher is { IsRunning: true };
        if (overtaken) StopProgram();

        return true;
    }

    // The autostart switch was set on the page for this program.
    internal void AutostartSwitchedOn(long gameId) => _autostart.SwitchedOn(gameId);

    // A program a previous worker started is still this server's to show and to stop.
    private void AdoptProgram()
    {
        var record = _games.RunningProgram();
        if (record is null) return;

        var target = _games.Target(record.GameId);
        var program = target is { NoStream: true }
            ? HostProgram.Adopt(record, _games.ClientIdFor(record.GameId), target.Title, ProgramFinished)
            : null;

        if (program is null || !program.IsRunning)
        {
            program?.Dispose();
            _games.RecordRunningProgram(null);
            return;
        }

        lock (_gate) _program = _lastProgram = program;
    }

    // Whether a program started here runs now, so there is output to show beside the screen.
    internal bool ProgramOutputAvailable
    {
        get
        {
            lock (_gate) return _program is { IsRunning: true, CapturesOutput: true };
        }
    }

    // The last program's title, what it wrote, and whether it still runs; null before any started.
    // The title of the program without a stream running now, for the status line; null when none.
    internal string? RunningProgram
    {
        get
        {
            lock (_gate) return _program is { IsRunning: true } program ? program.Title : null;
        }
    }

    internal (string Title, string Text, bool Running)? ProgramOutput
    {
        get
        {
            HostProgram? program;
            lock (_gate) program = _lastProgram;

            return program is null ? null : (program.Title, program.Output.ToString(), program.IsRunning);
        }
    }

    // The program's row when a client's number names one without a stream, else null.
    private (long GameId, LaunchTarget Target)? ProgramFor(int appId)
    {
        if (appId == AppParameters.Protocol.DesktopAppId) return null;

        var gameId = _games.GameIdForClient(appId);
        var target = gameId > 0 ? _games.Target(gameId) : null;
        return target is { NoStream: true } ? (gameId, target) : null;
    }

    // Started from the page: nothing is streamed. Refused while a game or a stream holds the machine.
    internal bool StartProgram(long gameId, out string refusal)
    {
        var target = _games.Target(gameId);
        if (target is not { NoStream: true })
        {
            refusal = Text.T("this entry is not a program without a stream.");
            return false;
        }

        lock (_gate)
        {
            if (_session is not null || _pending is not null)
            {
                refusal = Text.T("a client is streaming from this machine; stop it first.");
                return false;
            }

            if (_watcher is { IsRunning: true })
            {
                refusal = Text.T("a game is running; stop it first.");
                return false;
            }
        }

        return RunProgram(gameId, target, out refusal);
    }

    // Starts the program unless it already runs; any other program is stopped first.
    private bool RunProgram(long gameId, LaunchTarget target, out string refusal)
    {
        refusal = string.Empty;

        HostProgram? previous;
        lock (_gate)
        {
            if (_program is { IsRunning: true } same && same.GameId == gameId) return true;
            previous = _program;
            _program = null;
        }

        previous?.Stop();
        previous?.Dispose();

        var program = HostProgram.Start(gameId, _games.ClientIdFor(gameId), target, ProgramFinished);
        if (program is not null) lock (_gate) _lastProgram = program;
        if (program is null || !program.IsRunning)
        {
            program?.Dispose();
            refusal = Text.T("\"{0}\" could not be started or closed at once; the log says why.", target.Title);
            return false;
        }

        lock (_gate) _program = program;
        _games.RecordRunningProgram(new RunningProgramRecord(gameId, program.ProcessId, program.StartedAt));
        return true;
    }

    // byHand: a person asked for it, which the autostart takes as "leave it alone".
    private void StopProgram(bool byHand = false)
    {
        HostProgram? program;
        lock (_gate)
        {
            program = _program;
            _program = null;
        }

        if (program is null) return;

        if (byHand && program.IsRunning) _autostart.StoppedByHand(program.GameId, program.Title);

        program.Stop();
        program.Dispose();
        _autostart.Touch();
    }

    // The program ended, on its own or stopped: it is no longer the machine's current application.
    private void ProgramFinished(long gameId)
    {
        HostProgram? gone = null;
        bool nothingRuns;
        lock (_gate)
        {
            if (_program?.GameId == gameId)
            {
                gone = _program;
                _program = null;
            }

            nothingRuns = _program is null;
        }

        // Not when another program has just replaced this one: its record must stay.
        if (nothingRuns) _games.RecordRunningProgram(null);

        if (gone is null) return;

        Log.Info($"\"{gone.Title}\" is no longer running");
        _autostart.ClosedByItself(gone.GameId, gone.Title);
        _autostart.Touch();
    }

    // The application identifier /serverinfo reports, which is how a client chooses between Start
    // and Resume: the running game first, then the session, then zero.
    internal int CurrentAppId
    {
        get
        {
            lock (_gate)
            {
                if (_program is { IsRunning: true }) return _program.AppId;
                if (_watcher is { IsRunning: true }) return _watcher.AppId;
                return _session?.AppId ?? 0;
            }
        }
    }

    // Whether an ANNOUNCE from this address was asked for: a launch or resume just now, or the
    // client streaming. Anything else found the port and is counted.
    internal bool Expects(IPAddress? address)
    {
        if (address is null) return false;

        var asked = Peer.Plain(address);

        lock (_gate)
        {
            if (_pending is not null && _pendingFor is not null &&
                Peer.Plain(_pendingFor).Equals(asked))
            {
                return true;
            }

            return _session is not null &&
                   Peer.Plain(_session.Negotiation.ClientAddress).Equals(asked);
        }
    }

    // Drops the pending launch together with its address, which would otherwise let the next
    // connection through unasked. Called under _gate.
    private void Forget()
    {
        _pending = null;
        _pendingFor = null;
        _pendingNotice = false;
    }

    // What is happening right now, in the words the status page uses. Under the same lock as the
    // rest, so it cannot describe a session that ended while it was being written out.
    internal (bool Streaming, string Client, string? ClientName, string? ClientId, string Detail) Status
    {
        get
        {
            lock (_gate)
            {
                if (_session is null) return (false, string.Empty, null, null, string.Empty);

                // The same few words the tray and the log carry. What is being sent, with nothing
                // explained: the log is where the reasons are.
                return (true, _session.Negotiation.ClientAddress.ToString(), _session.ClientName,
                        _session.ClientId, _session.Detail());
            }
        }
    }

    // Records a launch and, when it names a game rather than the desktop, starts it. Returns
    // false with a reason a client can be told.
    internal bool Launch(LaunchRequest request, IPAddress? from, out string refusal)
    {
        refusal = string.Empty;

        if (ProgramFor(request.AppId) is { } program)
            return LaunchProgram(request, from, program.GameId, program.Target, out refusal);

        if (!_encoder.CanStream)
        {
            refusal = _encoder.Refusal ?? "no encoder is available.";
            return false;
        }

        lock (_gate)
        {
            if (_session is not null)
            {
                refusal = Text.T("another client is already streaming from this machine.");
                return false;
            }

            _pending = request;
            _pendingFor = from;
        }

        // One application at a time: a game or the desktop takes the machine from the program.
        StopProgram();

        // Before anything arranged for the picture: until this there is none, and the mode set
        // below would go to the remote display rather than to the screen that ends up streamed.
        var taken = _sessionWatch.IsRemote && _sessionWatch.ReclaimConsole() ? WaitForScreen() : null;

        // Before the game, not after: a game reads the default playback device when it starts, and
        // one started on the old device would keep it for as long as it runs.
        MoveTheSound(request.AudioChannels);
        AdaptTheScreen(request, taken ?? CurrentScreen());

        if (request.AppId != AppParameters.Protocol.DesktopAppId && !StartApplication(request.AppId))
        {
            lock (_gate) Forget();
            refusal = Text.T("that application could not be started.");
            return false;
        }

        Log.Info($"launch accepted for application {request.AppId}; " +
                 "waiting for the client to negotiate the stream");
        return true;
    }

    // A program without a stream: started here, then only a short notice is streamed. The screen,
    // the sound and a remote desktop session are left as they are.
    private bool LaunchProgram(LaunchRequest request, IPAddress? from, long gameId, LaunchTarget target,
                               out string refusal)
    {
        lock (_gate)
        {
            if (_session is not null)
            {
                refusal = Text.T("another client is already streaming from this machine.");
                return false;
            }

            if (_watcher is { IsRunning: true })
            {
                refusal = Text.T("a game is running; quit it first.");
                return false;
            }
        }

        if (!RunProgram(gameId, target, out refusal)) return false;

        // No encoder, no notice: the refusal is the message, and the program runs regardless.
        if (!_encoder.CanStream)
        {
            refusal = Text.T("\"{0}\" is running on the host.", target.Title);
            return false;
        }

        if (AwaitNotice(request, from)) return true;

        refusal = Text.T("\"{0}\" closed as soon as it started; the log says why.", target.Title);
        return false;
    }

    // The notice's session: the program's title and cover, streamed from no screen at all.
    private void StartNotice(LaunchRequest request, StreamNegotiation negotiation)
    {
        HostProgram? program;
        lock (_gate) program = _program;

        var title = program?.Title ?? "Program";
        var poster = program is null ? null : _games.BoxArtPath(program.GameId);

        try
        {
            var session = new StreamSession(_config, _output, _encoder, _gamepads, _tray, _scales, _mouseKeys,
                request, negotiation, Ended, title, poster, notice: Text.T("{0} is running on the host", title));

            lock (_gate)
            {
                _session = session;
                Forget();
            }

            session.Start();
        }
        catch (Exception error)
        {
            Log.Error("the notice could not be streamed", error);
            lock (_gate)
            {
                _session?.Dispose();
                _session = null;
                Forget();
            }
            _tray.SetState("waiting for a client");
        }
    }

    // Holds the launch or resume for the negotiation that follows, marked as a notice.
    private bool AwaitNotice(LaunchRequest request, IPAddress? from)
    {
        lock (_gate)
        {
            if (_program is not { IsRunning: true } program) return false;

            _pending = request with { AppId = program.AppId };
            _pendingFor = from;
            _pendingNotice = true;
        }

        Log.Info("the program runs; a short notice is streamed to the client in its place");
        return true;
    }

    // Builds the session from the negotiated configuration. Called on the RTSP connection's
    // thread when an ANNOUNCE is accepted.
    internal void Negotiated(StreamNegotiation negotiation)
    {
        LaunchRequest? request;
        bool notice;
        lock (_gate)
        {
            if (_session is not null)
            {
                // A second ANNOUNCE for a session already running. Nothing to do: the client is
                // re-sending its configuration, and the stream it describes is the one running.
                return;
            }

            request = _pending;
            notice = _pendingNotice;
            if (request is null)
            {
                Log.Warn("a stream was negotiated without a launch; it is ignored");
                return;
            }
        }

        if (notice)
        {
            StartNotice(request, negotiation);
            return;
        }

        // What the client is shown while the game loads: its own picture and its name. Gathered
        // here because this is where the library and the watcher live.
        var gameId = request.AppId == AppParameters.Protocol.DesktopAppId
            ? 0
            : _games.GameIdForClient(request.AppId);
        var target = gameId > 0 ? _games.Target(gameId) : null;
        var poster = gameId > 0 ? _games.BoxArtPath(gameId) : null;

        var output = ResolveOutput();
        if (output is null)
        {
            lock (_gate) Forget();
            _tray.SetState("waiting for a client");
            return;
        }

        // Taken over rather than reused: ResolveOutput() re-picks the screen, and a virtual display
        // appearing since the launch would make the two disagree on which one this belongs to.
        DisplayAdaptation? preAdapted;
        lock (_gate)
        {
            preAdapted = _display;
            _display = null;
        }

        if (preAdapted is not null && !preAdapted.IsFor(output))
        {
            preAdapted.Dispose();
            preAdapted = null;
        }

        try
        {
            var session = new StreamSession(_config, output, _encoder, _gamepads, _tray, _scales, _mouseKeys,
                request, negotiation, Ended, target?.Title, poster, GameIsUp, WindowWaiting,
                gameQuality: target?.Quality ?? StreamQuality.High,
                splash: target?.Splash ?? SplashMode.Auto, preAdapted: preAdapted);

            lock (_gate)
            {
                _session = session;
                Forget();
            }

            session.Start();
            _journal.Note(Text.T("stream to {0} started: {1}", negotiation.ClientAddress, session.Detail()));
        }
        catch (Exception error)
        {
            preAdapted?.Dispose();
            Log.Error("the stream could not be started", error);
            lock (_gate)
            {
                _session?.Dispose();
                _session = null;
                Forget();
            }
            _tray.SetState("waiting for a client");
        }
    }

    // The screen as it is now, remembered for next time; the last one known when none is found.
    // One look, not a wait: this is the ordinary launch, with the console already here.
    private DisplayOutput CurrentScreen()
    {
        var screen = DisplayInventory.Select(DisplayInventory.Enumerate(), _config.Output,
                                             _config.VirtualDisplay, out _);
        if (screen is not null) _output = screen;
        return _output;
    }

    // Waits for the card to light an output after the console was taken back, and answers with it.
    // Here at the launch, which a client allows the time to start a game, not at the strict ANNOUNCE.
    private DisplayOutput? WaitForScreen()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(SessionWatch.ScreenMs);

        while (true)
        {
            var screen = DisplayInventory.Select(DisplayInventory.Enumerate(), _config.Output,
                                                 _config.VirtualDisplay, out var reason);
            if (screen is not null)
            {
                Log.Info($"the console is back and its screen is up: {screen.Label} " +
                         $"\"{screen.DeviceName}\" ({reason})");
                _output = screen;
                return screen;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Log.Warn("no screen appeared in the " +
                         $"{SessionWatch.ScreenMs / 1000} s after the console was taken " +
                         $"back ({reason}). The stream is likely to be refused for want of one.");
                return null;
            }

            Thread.Sleep(SessionWatch.PollMs);
        }
    }

    // Checked again rather than trusted: an index valid at startup can throw
    // DXGI_ERROR_NOT_FOUND later, so this retries a few times before refusing the stream.
    private DisplayOutput? ResolveOutput()
    {
        // The handful of quick tries over ~2s OpenCaptureAfterModeChange gives a mode change. A
        // console handover is waited for at the launch instead: this runs on the RTSP thread.
        const int attempts = 10;
        string reason = string.Empty;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var inventory = DisplayInventory.Enumerate();
            var output = DisplayInventory.Select(inventory, _config.Output, _config.VirtualDisplay,
                out reason);

            if (output is not null)
            {
                if (attempt > 1)
                    Log.Info($"the screen was found on try {attempt}: {reason}");

                if (output.AdapterIndex != _output.AdapterIndex ||
                    output.OutputIndex != _output.OutputIndex)
                {
                    Log.Info($"the screen to capture is now {output.Label} \"{output.DeviceName}\", " +
                             $"not {_output.Label} as it was before ({reason})");
                }

                _output = output;
                return output;
            }

            if (attempt < attempts) Thread.Sleep(StreamSession.RecreateDelayMs);
        }

        Log.Warn($"the stream is refused: the screen this server captures is gone ({reason})" +
                 (_sessionWatch.IsRemote
                     ? ". This session is still on remote desktop, which has no screen to capture; " +
                       "the console was not taken back."
                     : "."));
        return null;
    }

    // Reattaches a client to the game already running. Nothing is started; it only accepts the key
    // the returning client brings, so its RTSP negotiation has something to belong to.
    internal bool Resume(LaunchRequest request, IPAddress? from, out string refusal)
    {
        refusal = string.Empty;

        bool programRuns;
        lock (_gate)
        {
            if (_session is not null)
            {
                refusal = Text.T("another client is already streaming from this machine.");
                return false;
            }

            programRuns = _program is { IsRunning: true };
        }

        // Resuming a program is being told again that it runs.
        if (programRuns)
        {
            if (_encoder.CanStream && AwaitNotice(request, from)) return true;

            refusal = Text.T("the program is running on the host; there is no stream to resume.");
            return false;
        }

        lock (_gate)
        {
            if (_watcher is not { IsRunning: true })
            {
                refusal = Text.T("there is nothing running to resume.");
                return false;
            }

            if (_session is not null)
            {
                refusal = Text.T("another client is already streaming from this machine.");
                return false;
            }

            // The identifier is the running game's, not whatever the client asked for: it is
            // resuming what is there.
            request = request with { AppId = _watcher.AppId };
            _pending = request;
            _pendingFor = from;
        }

        // As at a launch: a client returning to a running game needs a screen as much as one
        // starting it, and the session may have gone to remote desktop while the game ran.
        var taken = _sessionWatch.IsRemote && _sessionWatch.ReclaimConsole() ? WaitForScreen() : null;

        MoveTheSound(request.AudioChannels);
        AdaptTheScreen(request, taken ?? CurrentScreen());

        Log.Info("resume accepted; waiting for the client to negotiate the stream");
        return true;
    }

    // Ends the session and closes the game, which is what a cancel means. A stream that merely
    // dropped goes through EndStream instead and leaves the game running for Resume.
    internal void Cancel() => Stop(closeTheGame: true);

    // Shutting the server down. The stream is taken down and the game is left alone: this
    // machine is going away, which is no reason for someone's game to.
    internal void Shutdown()
    {
        _autostart.Dispose();
        Stop(closeTheGame: false);
    }

    // The machine is going to sleep, off, or signed out: the stream ends here and the client is
    // told. The game stays running and claimed, ready to resume after a wake.
    internal void MachineLeaving(string why)
    {
        lock (_gate)
        {
            // Nothing streaming and nothing waiting to be negotiated: there is nobody to tell.
            if (_session is null && _pending is null) return;
        }

        Log.Event($"the stream is ending: {why}");

        // In place, unlike Ended: this arrives on the thread Windows is waiting on, and whatever
        // is not finished before it returns is not finished at all.
        EndStream();
    }

    private void Stop(bool closeTheGame)
    {
        EndStream();

        // A cancel ends the program too; a shutdown leaves it running for the next worker.
        if (closeTheGame)
        {
            StopProgram(byHand: true);
        }
        else
        {
            lock (_gate)
            {
                _program?.Dispose();
                _program = null;
            }
        }

        GameWatcher? watcher;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
        }

        if (watcher is null) return;

        if (closeTheGame) watcher.StopGame();
        watcher.Dispose();
    }

    // Takes down the stream and nothing else. A game that is running stays claimed, so a client
    // whose connection dropped finds Resume waiting for it rather than having to start again.
    private void EndStream()
    {
        StreamSession? session;
        AudioAdaptation? audio;
        DisplayAdaptation? display;
        lock (_gate)
        {
            session = _session;
            audio = _audio;
            display = _display;
            _session = null;
            _audio = null;
            _display = null;
            Forget();
        }

        if (session is not null)
        {
            Log.Event("the stream ended");
            if (!session.IsNotice) _journal.Note(Text.T("stream to {0} ended", session.Negotiation.ClientAddress));

            // Before the sound goes back: a capture still running follows it to the old device
            // and warns about that device's channels, for a stream that is already over.
            session.Dispose();
        }

        audio?.Dispose();

        // Null here whenever Negotiated() ran: it took this over into the session, which puts the
        // screen back on its own. Left set only when a launch was abandoned before that happened.
        display?.Dispose();

        if (session is not null) _tray.SetState("waiting for a client");
        _autostart.Touch();
    }

    // Called by the session when it stops from the inside. The teardown goes to another thread:
    // this arrives on a thread the teardown waits for, which in place would wait for itself.
    private void Ended(string reason)
    {
        lock (_gate)
        {
            if (_session is null) return;
        }

        Log.Event($"the stream is ending: {reason}");

        // The stream only. A client whose network dropped has not finished with the game.
        Task.Run(EndStream);
    }

    // Puts the machine's sound where the client's channel count can come from, and remembers what
    // to undo. Any move still standing from an abandoned launch is undone first.
    private void MoveTheSound(int channels)
    {
        AudioAdaptation? previous;
        lock (_gate)
        {
            previous = _audio;
            _audio = null;
        }

        previous?.Dispose();

        var adaptation = AudioAdaptation.Apply(channels);
        lock (_gate) _audio = adaptation;
    }

    // Puts the screen where the client's mode and HDR ask, before StartApplication. Passed in
    // rather than taken from the field: after the console is handed back, that one has gone.
    private void AdaptTheScreen(LaunchRequest request, DisplayOutput screen)
    {
        DisplayAdaptation? previous;
        lock (_gate)
        {
            previous = _display;
            _display = null;
        }

        previous?.Dispose();

        if (request.Width <= 0 || request.Height <= 0 || request.Fps <= 0) return;

        var desktop = request.AppId == AppParameters.Protocol.DesktopAppId;
        // Never for the desktop: in HDR Windows draws its windows dim and grey. See DescribeHdr.
        var wantHdr = !desktop && request.HdrRequested && _encoder.AnyHdr;

        var adaptation = DisplayAdaptation.Apply(screen, request.Width, request.Height, request.Fps,
            wantHdr, _encoder.AnyHdr, scaleForClient: desktop, _scales, isGame: !desktop);

        lock (_gate) _display = adaptation;
    }

    // Starts the application and begins watching for it. The command may be a steam:// URL, a
    // shell path or an executable, so it goes to the shell; the watcher is what says it started.
    private bool StartApplication(int appId)
    {
        // Already up: a fresh /launch after nothing worse than a dropped connection must not run
        // the command again or restart the watcher, or the card comes back for a game on screen.
        lock (_gate)
        {
            if (_watcher is { IsRunning: true } running && running.AppId == appId) return true;
        }

        var gameId = _games.GameIdForClient(appId);
        var target = gameId > 0 ? _games.Target(gameId) : null;

        if (target is null)
        {
            Log.Warn($"application {appId} is not in the library; nothing was started");
            return false;
        }

        // From the store's starting folder, else the install folder: games looking for data beside
        // the working directory would otherwise fail in this server's folder.
        var workingDirectory = new[] { target.WorkingDirectory, target.InstallPath }
            .FirstOrDefault(folder => !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder));

        try
        {
            // As the person signed in whenever this server is SYSTEM: a game run as SYSTEM finds no
            // saves, no launcher session, no settings, and several refuse to start at all.
            if (PlatformGuard.IsSystem)
            {
                if (!SessionLauncher.StartAsConsoleUser(target.FullCommand, workingDirectory))
                    return false;
            }
            else
            {
                // A packaged game is addressed by a shell: path, which nothing but Explorer resolves.
                // A quoted path with arguments after it (a launcher told which game) is split.
                var (file, arguments) = SessionLauncher.SplitCommand(target.FullCommand);
                var start = target.FullCommand.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                    ? new ProcessStartInfo("explorer.exe", target.FullCommand) { UseShellExecute = true }
                    : new ProcessStartInfo(file, arguments) { UseShellExecute = true };

                if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;

                Process.Start(start);
            }

            Log.Event($"asked the shell to start \"{target.Title}\": {HostProgram.CommandForLog(target.FullCommand)}");
        }
        catch (Exception error)
        {
            Log.Warn($"\"{HostProgram.CommandForLog(target.FullCommand)}\" could not be started: {error.Message}");
            return false;
        }

        lock (_gate)
        {
            _watcher?.Dispose();
            _watcher = GameWatcher.Start(appId, target.Title, target.InstallPath, GameFinished);
        }

        return true;
    }

    // Whether the game is on screen yet. Deliberately the stricter of the watcher's two questions,
    // IsOnScreen: the card covers the wait for something to look at, not for a process.
    private bool GameIsUp()
    {
        lock (_gate) return _watcher?.IsOnScreen ?? true;
    }

    // Whether a launcher or another ordinary window waits in front of the game for the player.
    private bool WindowWaiting()
    {
        lock (_gate) return _watcher?.WindowWaiting ?? false;
    }

    // The game has closed, so the stream ends rather than handing the player the host's desktop.
    // Only the stream this game was launched for: the identifier is checked against both.
    private void GameFinished(int appId)
    {
        bool ours;

        lock (_gate)
        {
            if (_watcher?.AppId != appId) return;
            ours = _session?.AppId == appId;
        }

        Log.Info("this machine is no longer running a game");
        _autostart.Touch();

        // Not on the watcher's own thread: EndStream disposes the session, and the session's
        // teardown waits on threads this one has no business blocking.
        if (ours) Task.Run(() =>
        {
            Log.Event("the stream is ending: the game was closed");
            EndStream();
        });
    }

    public void Dispose() => Shutdown();
}

// The running stream: capture, encode, and the three channels going out. One thread drives the
// picture; the control channel and the two receive paths have their own.
internal sealed class StreamSession : IDisposable
{
    // How long a single AcquireNextFrame may block. The desktop produces nothing while
    // it is idle, and a capture loop that waits forever cannot notice a stop request.
    private const int AcquireTimeoutMs = 100;

    // Desktop Duplication is lost on a mode change, a resolution change, a full-screen
    // transition and a session switch. It is not an error; the duplication is re-created.
    internal const int RecreateDelayMs = 200;

    // How long the desktop may be unavailable (a UAC prompt, the lock screen) before the stream
    // ends. Generous: a client can answer the prompt, and walking to the machine takes a while.
    private const int UnavailablePatienceMs = 10 * 60 * 1000;

    // RTP's clock for video, and the unit the timestamps are counted in. Ninety kilohertz is the
    // protocol's, not a choice.
    private const int RtpClockHz = 90000;

    // How long the starting card may stand in for the machine; past this the game is stuck behind
    // something the player can only deal with by seeing it.
    private static readonly TimeSpan CardPatience = TimeSpan.FromSeconds(45);

    // How many times the duplication may be lost and reopened with no frame between. One is a mode
    // change; fifty is ten seconds of a screen that is not coming back.
    private const int MaxLostInARow = 50;

    // The shortest gap between two key frames. A client asking for one per lost frame is asking the
    // same thing many times, and answering each broke the stream rather than mending it.
    private static readonly TimeSpan BetweenKeyFrames = TimeSpan.FromMilliseconds(250);

    // The gap while the client is reporting loss. A key frame is the largest thing on the wire, so
    // on a link already dropping packets it feeds the very congestion it is asked for: rationed hard.
    private static readonly TimeSpan BetweenKeyFramesUnderLoss = TimeSpan.FromMilliseconds(1500);

    // How long after a loss report the harder rationing stays on. A little past the report period,
    // so a run of lossy frames keeps it on rather than flapping between the two gaps.
    private static readonly TimeSpan LossFreshFor = TimeSpan.FromSeconds(2);

    // Client-vs-screen size pairs already warned about, so the same mismatch is not written into
    // the log at the top of every stream. Process-wide: a stream is a new instance each time.
    private static readonly HashSet<(int, int, int, int)> SizeMismatchWarned = new();

    // Screens already warned about for a dim HDR peak, by device name, for the same reason.
    private static readonly HashSet<string> DimHdrWarned = new(StringComparer.OrdinalIgnoreCase);

    // How long an unchanged picture may go unsent. Well inside the seven seconds a client waits
    // before deciding the host has stopped, and long enough that an idle desktop costs nothing.
    private static readonly TimeSpan StillFrameEvery = TimeSpan.FromMilliseconds(500);

    // How long the picture must have been still before frames are held back at all. A desktop in
    // use changes in bursts with gaps between them, and those gaps are not idleness.
    private static readonly TimeSpan StillAfter = TimeSpan.FromSeconds(2);

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // What to say when Windows withholds the screen. Different advice per identity: for SYSTEM it
    // is a moment to sit through (the client answers the prompt), for anyone else a bug to fix.
    private static string SecureDesktopNotice() => PlatformGuard.IsSystem
        ? "The desktop is being handed over — a prompt for administrator rights, the lock screen,\n" +
          "or the console moving between sessions. The picture holds still for the moment it\n" +
          "takes; the capture follows onto that desktop and the stream carries on."
        : "There is nothing to capture at the moment: a program asked for administrator rights and\n" +
          "Windows is drawing the prompt on the secure desktop, or the machine is locked, or\n" +
          "someone connected over remote desktop and took the console session away.\n" +
          "The picture holds still until that screen is gone, and the client cannot answer the\n" +
          "prompt: only a server running as LocalSystem can see or type into it.\n" +
          "What to do: install the service, which runs this server as SYSTEM —\n" +
          $"    \"{Environment.ProcessPath}\" install-service";

    // How long one step of the capture loop may take before the log says which step it was. Well
    // past a slow frame: at sixty a second nothing here should take a tenth.
    private static readonly TimeSpan SlowStep = TimeSpan.FromMilliseconds(500);

    private readonly AppConfig _config;
    private readonly DisplayOutput _output;
    private readonly EncoderCapabilities _capabilities;
    private readonly GamepadHub _gamepads;
    private readonly TrayIcon _tray;
    private readonly StreamNegotiation _negotiation;

    // The numbers this session was built from, for the status page to describe.
    internal StreamNegotiation Negotiation => _negotiation;

    // The paired device's name and Moonlight installation id from its launch; null when unknown.
    internal string? ClientName { get; }
    internal string? ClientId { get; }
    internal string? PairedClientId { get; }

    // What is actually being sent rather than what was asked for. Set once the capture and the
    // encoder are open.
    internal int SentWidth { get; private set; }
    internal int SentHeight { get; private set; }
    internal bool SentHdr { get; private set; }

    // The screen's own refresh rate while this stream lasts, or zero when the driver does not
    // say. It is not the frame rate: the two differ whenever the screen has no mode to match.
    internal double SentRefreshHz { get; private set; }

    // What became of the client's high dynamic range request, in the words the page uses. Both
    // sides are in it: whether the client asked, and what this machine could do about it.
    internal string HdrState { get; private set; } = "standard range";

    // Both sides of the high dynamic range question in one phrase: whether the client asked for
    // it, and what this machine could do about it.
    private string DescribeHdr(bool sending)
    {
        if (sending) return "high dynamic range, as the client asked";
        if (!_negotiation.HdrRequested) return "standard range, which is what the client asked for";
        if (AppId == AppParameters.Protocol.DesktopAppId)
            return "standard range for the desktop, although the client asked for HDR — Windows " +
                   "draws its windows dim and grey in HDR; games started from the client get it";

        var why =
            _negotiation.Codec == VideoCodec.Hevc
                ? (!_capabilities.Hdr ? "this card cannot encode ten-bit HEVC"
                                      : "the desktop came back in eight bits")
            : _negotiation.Codec == VideoCodec.Av1
                ? (!_capabilities.Av1Hdr ? "this card cannot encode ten-bit AV1"
                                         : "the desktop came back in eight bits")
            : "the client negotiated H.264";

        return $"standard range although the client asked for HDR — {why}";
    }

    // The stream in one line for the log and the tray, the client's address last because it is
    // the part that can be dropped.
    internal string Describe() => $"{Detail()} → {_negotiation.ClientAddress}";

    // What is being sent, in the fewest words that still say it: size, rate, codec, range, bitrate.
    internal string Detail()
    {
        var megabits = _negotiation.BitrateKbps / 1000.0;
        var rate = megabits >= 10
            ? $"{megabits:0} Mb/s"
            : $"{megabits.ToString("0.#", CultureInfo.InvariantCulture)} Mb/s";

        var width = SentWidth > 0 ? SentWidth : _negotiation.Width;
        var height = SentHeight > 0 ? SentHeight : _negotiation.Height;

        var screen = SentRefreshHz > 0 ? $" ({ScreenHz} Hz)" : string.Empty;

        var audio = _negotiation.AudioChannels switch
        {
            8 => "7.1 Surround",
            6 => "5.1 Surround",
            _ => "Stereo",
        };

        var codec = $"{VideoEncoders.Name(_negotiation.Codec)}" +
                   $"{(_negotiation.Yuv444 ? " 4:4:4" : string.Empty)}";

        // Its own segment, as the host line does, rather than tacked onto the codec name: HDR is a
        // property of the picture, not of the codec sending it.
        return $"{width}×{height} {_negotiation.Fps}fps{screen} · {codec}" +
               $"{(SentHdr ? " · HDR" : string.Empty)} · {rate} · {audio}";
    }

    // The screen's refresh rate as it is written. A rate that is not the frame rate is the whole
    // explanation of a picture that stutters at a rate the client and the encoder both agreed to.
    internal string ScreenHz => SentRefreshHz.ToString("0.##", CultureInfo.InvariantCulture);

    // The colour shader and the encoder behind it, for one capture: through the shader always, as
    // the YUV the client asked for, but for 4:4:4, which the card converts from BGRA itself.
    private (ColourConverter? Converter, IVideoEncoder Encoder) OpenEncoding(
        DesktopDuplicator duplicator, bool tenBit, bool yuv444)
    {
        YuvColour? colour = tenBit ? _negotiation.Colour with { Space = YuvColour.Rec2020 }
                          : yuv444 ? (YuvColour?)null
                          : _negotiation.Colour;

        ColourConverter? converter = null;
        try
        {
            if (colour is { } wanted)
            {
                converter = ColourConverter.Open(duplicator.Device, duplicator.Context,
                    duplicator.Width, duplicator.Height, tenBit, wanted,
                    tenBit ? DisplayAdaptation.SdrWhiteNits(_output.DeviceName) : null);
            }

            var encoder = VideoEncoders.Open(duplicator.Device, _capabilities, _negotiation.Codec,
                duplicator.Width, duplicator.Height, _negotiation.BitrateKbps, SendFps(duplicator),
                tenBit, yuv444, _quality, colour);

            return (converter, encoder);
        }
        catch
        {
            converter?.Dispose();
            throw;
        }
    }

    // Whether the client has been told its frame rate is more than the screen gives. Once a stream.
    private bool _fpsCapSaid;

    // The frame rate really sent: never above the screen's, which composes no more. Encoding 170
    // a second from 120 Hz spread the bitrate over fifty repeats of an unchanged frame.
    private int SendFps(DesktopDuplicator duplicator)
    {
        var wanted = Math.Max(1, _negotiation.Fps);
        var screen = (int)Math.Round(duplicator.RefreshRate);
        if (screen <= 0 || screen >= wanted) return wanted;

        if (!_fpsCapSaid)
        {
            _fpsCapSaid = true;
            Log.Warn($"The client asked for {wanted} fps and this screen refreshes at {screen} Hz, so the\n" +
                     $"stream carries {screen} frames a second: the picture cannot change faster than\n" +
                     $"the screen. Set the client to {screen} fps, or give this machine a faster screen.");
        }

        return screen;
    }
    private readonly Action<string> _ended;
    // What this stream encodes at: the game's own level, one lower when the client is remote.
    private readonly StreamQuality _quality;

    private readonly string? _gameTitle;
    private readonly string? _posterPath;
    private readonly Func<bool> _gameIsUp;
    private readonly Func<bool> _windowWaiting;
    private readonly SplashMode _splash;

    private readonly VideoStream _video;
    private readonly AudioStream? _audio;
    private readonly ControlStream _control;
    private readonly ClientInput _input;

    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _keyFrameWanted = true;

    // How many key frames the client has asked for since the report last looked. Counted apart
    // from whether any were sent, which is the whole point of counting it.
    private int _keyFramesAsked;

    // Packets the client says it did not receive, since the report last looked.
    private int _packetsLost;
    private readonly FecReportAggregator _fec = new();

    // Counters are drained only after a frame was sent; an idle capture must not erase reports.

    // When the client last reported loss, as stopwatch ticks. Read on the capture thread to decide
    // how hard to ration key frames; written on the control thread, so through Volatile.
    private long _lastLossTicks;

    // Whether this stream switched MouseKeys on, and so has to put it back.
    private bool _mouseKeysOn;

    private volatile bool _cardDismissed;

    // Already applied at /launch, from the same mode/hdrMode the negotiation below repeats — null
    // when the client sent neither, in which case CaptureAndEncode adapts the screen itself.
    private readonly DisplayAdaptation? _preAdapted;
    private readonly ScaleStore _scales;
    private readonly MouseKeys _mouseKeys;

    internal int AppId { get; }

    internal bool IsNotice => _notice is not null;

    // Set for a program without a stream: a card saying so, then a clean end. No capture, no sound.
    private readonly string? _notice;

    // How long the notice is shown, and how long a client may take to start receiving it.
    private static readonly TimeSpan NoticeFor = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan NoticePatience = TimeSpan.FromSeconds(10);

    internal StreamSession(AppConfig config, DisplayOutput output, EncoderCapabilities capabilities,
                           GamepadHub gamepads, TrayIcon tray, ScaleStore scales, MouseKeys mouseKeys,
                           LaunchRequest request,
                           StreamNegotiation negotiation, Action<string> ended,
                           string? gameTitle = null, string? posterPath = null,
                           Func<bool>? gameIsUp = null, Func<bool>? windowWaiting = null,
                           StreamQuality gameQuality = StreamQuality.High,
                           SplashMode splash = SplashMode.Auto,
                           DisplayAdaptation? preAdapted = null,
                           string? notice = null)
    {
        _config = config;
        _output = output;
        ClientName = request.ClientName;
        ClientId = request.ClientId;
        PairedClientId = request.PairedClientId;
        _preAdapted = preAdapted;
        _notice = notice;
        _scales = scales;
        _mouseKeys = mouseKeys;
        _capabilities = capabilities;
        _gamepads = gamepads;
        _tray = tray;
        _negotiation = negotiation;
        _ended = ended;
        _gameTitle = gameTitle;
        _splash = splash;

        // A client from outside this network is on a link nobody measured, so it is given one level
        // less than the game asks for. Low is the floor: there is nothing below it to drop to.
        var remote = !WebConsole.IsPrivate(negotiation.ClientAddress);
        _quality = remote && gameQuality > StreamQuality.Low ? gameQuality - 1 : gameQuality;

        if (remote)
        {
            Log.Info($"the client is not on this network, so the quality goes from " +
                     $"{gameQuality.ToString().ToLowerInvariant()} to {_quality.ToString().ToLowerInvariant()}");
        }
        _posterPath = posterPath;
        _gameIsUp = gameIsUp ?? (() => true);
        _windowWaiting = windowWaiting ?? (() => false);
        AppId = request.AppId;

        _video = new VideoStream(config.VideoPort, config.BindAddress, negotiation);
        _control = new ControlStream(config.ControlPort, config.BindAddress, request.RiKey);
        _input = new ClientInput(output.Bounds, gamepads);

        _audio = notice is null
            ? new AudioStream(config.AudioPort, config.BindAddress,
                              negotiation, request.RiKey, request.RiKeyId)
            : null;

        if (notice is null) _control.InputReceived += payload => _input.Handle(payload);

        // A deliberate press means the player wants to see the machine, whatever is loading.
        _input.Pressed += () => _cardDismissed = true;

        _input.MotionWanted += (controller, motionType) =>
            _control.SendMotionEventState(controller, motionType, ClientInput.MotionReportHz);
        _control.IdrRequested += () =>
        {
            _keyFrameWanted = true;
            Interlocked.Increment(ref _keyFramesAsked);
        };

        _control.Terminated += reason => _ended(reason);

        _control.LossReported += (lost, overMs, lastGoodFrame) =>
        {
            if (lost <= 0) return;

            // Occasionally, because the client reports every fifty milliseconds and a lossy
            // minute would be a thousand lines. The numbers are the client's, not this end's.
            Log.WarnOccasionally("client loss",
                $"the client reports {lost} lost packet(s) over {overMs} ms; " +
                $"the last frame it had whole was {lastGoodFrame}");

            Volatile.Write(ref _lastLossTicks, _clock.Elapsed.Ticks);
            Interlocked.Add(ref _packetsLost, lost);
        };
        _control.FecReported += fec => _fec.Add(fec);
        _fec.LossObserved += () => Volatile.Write(ref _lastLossTicks, _clock.Elapsed.Ticks);


        // Rumble goes back over the same channel, one byte widened to two (x257: 0xFF to 0xFFFF).
        // Not to a client that turned haptics off.
        _rumble = feedback =>
        {
            if (!_input.HapticsEnabled) return;

            _control.SendRumble((ushort)feedback.Index,
                (ushort)(feedback.LowFrequencyMotor * 257),
                (ushort)(feedback.HighFrequencyMotor * 257));
        };

        _gamepads.Feedback += _rumble;
    }

    // Kept so that it can be taken off the hub again: the hub outlives every session, and a
    // handler left behind would rumble a client that has gone.
    private readonly Action<GamepadFeedback> _rumble;

    internal void Start()
    {
        _control.Start();
        _video.Start();
        _audio?.Start();

        _running = true;
        // Above normal so the OS scheduler does not sit on this thread mid frame: VideoStream's
        // own pacer spins rather than sleeps, and a preempted spin reads in the log as a stall.
        _thread = new Thread(CaptureAndEncode) { IsBackground = true, Name = "stream",
                                                 Priority = ThreadPriority.Highest };
        _thread.Start();

        _tray.SetState(Describe());

        // The end of a stream is recorded three ways; without this the log read, with Debug
        // off, as a stream that ended without ever starting.
        Log.Event($"the stream started: {Describe()}" +
                  (ClientId is null ? string.Empty : $" [client {GameStreamServer.ShortId(ClientId)}]"));
    }

    // The picture, from the screen to the wire. One frame per tick of the negotiated rate whether
    // or not anything changed: a stream that stops looks to the client like one that broke.
    private void CaptureAndEncode()
    {
        DisplayAdaptation? display = null;
        StartingCard? card = null;
        DesktopDuplicator? duplicator = null;
        ColourConverter? converter = null;
        IVideoEncoder? encoder = null;
        var clock = Stopwatch.StartNew();
        uint frameIndex = 0;

        // Keeps the display composing: network input is not "local" to Windows. On this thread,
        // since the state is the setting thread's own; set elsewhere it was never cleared.
        Kernel32.SetThreadExecutionState(
            Kernel32.ES_CONTINUOUS | Kernel32.ES_SYSTEM_REQUIRED | Kernel32.ES_DISPLAY_REQUIRED);

        try
        {
            if (_notice is not null)
            {
                SendNotice();
                return;
            }

            // HDR only for a game, when the client asked and the card/codec (HEVC or AV1) can send
            // ten bits; whether the screen really is in HDR is for the capture below to answer.
            var desktop = AppId == AppParameters.Protocol.DesktopAppId;
            var hdr = _negotiation.HdrRequested && !desktop &&
                      ((_negotiation.Codec == VideoCodec.Hevc && _capabilities.Hdr) ||
                       (_negotiation.Codec == VideoCodec.Av1 && _capabilities.Av1Hdr));

            // Said here rather than left to the capture to discover, because this is the only
            // place that knows the client asked at all.
            HdrState = DescribeHdr(hdr);
            if (_negotiation.HdrRequested && !hdr) Log.Info($"HDR: {HdrState}");

            // Before any capture: the screen is moved as close to the request as it goes, so its
            // size and rectangle are read afterwards. Scaling is for a desktop stream only.

            // Already done at /launch, before this game read the screen, when the client sent
            // mode/hdrMode there; otherwise done here, same as it always was.
            display = _preAdapted ?? DisplayAdaptation.Apply(_output, _negotiation.Width,
                _negotiation.Height, _negotiation.Fps, hdr, _capabilities.AnyHdr,
                scaleForClient: desktop, _scales, isGame: !desktop);

            _input.SetScreen(display.Bounds);

            // The pointer is whatever Windows shows, game or desktop alike. With no mouse here it
            // shows none, so MouseKeys is switched on first and the pointer nudged into view.
            _mouseKeysOn = _mouseKeys.TurnOnForStream();

            duplicator = DesktopDuplicator.Create(_output, preferHdr: hdr);
            ClientInput.ShowPointer();

            // The screen may have refused HDR, or DXGI handed back the ordinary form: the encoder
            // is told what is in the texture, not what was asked for.
            var tenBit = duplicator.IsHdrDesktop;
            var sentHdr = tenBit;
            if (hdr && !tenBit)
            {
                Log.Warn("high dynamic range was agreed with the client, but the desktop came " +
                         "back in eight bits; the stream is standard range");

                // HDR is turned off again for this stream. That is a mode change, which the
                // duplication does not survive, so it is opened again once the screen settles.
                if (display.DropHdr())
                {
                    duplicator.Dispose();
                    duplicator = OpenCaptureAfterModeChange();
                }
            }

            if (duplicator.Width != _negotiation.Width || duplicator.Height != _negotiation.Height)
            {
                // There is no scaler here: what the card captured is what it encodes. The client
                // reads the real size out of the stream; the line is for the person wondering.
                var pair = (_negotiation.Width, _negotiation.Height, duplicator.Width, duplicator.Height);
                bool firstTime;
                lock (SizeMismatchWarned) firstTime = SizeMismatchWarned.Add(pair);

                if (firstTime)
                    Log.Warn(
                        $"The client asked for {_negotiation.Width}x{_negotiation.Height} and this\n" +
                        $"screen is {duplicator.Width}x{duplicator.Height}. The screen's own size is\n" +
                        "what is sent: this server does not scale the picture. Set the client's\n" +
                        "resolution to match the screen to avoid the client scaling it instead.");
            }

            try
            {
                // The shader turns the half-float capture into ten-bit P010 only, never 4:4:4, so
                // both asked for together would otherwise mismatch what the driver is fed.
                if (tenBit && _negotiation.Yuv444)
                {
                    Log.Info("4:4:4 colour was asked for together with HDR; HDR sends 4:2:0 " +
                             "chroma only, so this stream keeps 4:2:0");
                }

                (converter, encoder) = OpenEncoding(duplicator, tenBit, !tenBit && _negotiation.Yuv444);
            }
            catch (Exception error) when (tenBit)
            {
                // Eight bits instead of no stream; the screen leaves HDR too, since half floats
                // are not something the eight-bit encoder can read.
                Log.Warn($"the ten-bit path would not open ({error.Message}); " +
                         "the stream falls back to eight bits");

                converter?.Dispose();
                converter = null;

                if (display.DropHdr())
                {
                    duplicator.Dispose();
                    duplicator = OpenCaptureAfterModeChange();
                }

                (converter, encoder) = OpenEncoding(duplicator, tenBit: false, _negotiation.Yuv444);

                sentHdr = false;
            }

            // What is really going out, now that the capture and the encoder have answered. The
            // tray and the page read these rather than the negotiation, which can differ.
            SentWidth = duplicator.Width;
            SentHeight = duplicator.Height;
            SentHdr = sentHdr;
            SentRefreshHz = duplicator.RefreshRate;
            HdrState = DescribeHdr(sentHdr);

            // Made before a single frame has been sent, so the first thing the client ever sees
            // of this machine is the card and not its desktop. It costs one drawing and one copy.
            if (_splash != SplashMode.Never && _gameTitle is not null && !_gameIsUp() &&
                !(_splash == SplashMode.Auto && _windowWaiting()))
            {
                card = StartingCard.Create(duplicator.Device, duplicator.Context,
                    duplicator.Width, duplicator.Height, duplicator.FrameFormat,
                    _gameTitle, _posterPath);
            }

            var cardShownAt = clock.Elapsed;

            // Whether the card, set to Always, has been said to stand over a waiting window. Once
            // per window, not per frame.
            var windowUnderCardSaid = false;
            var frameInterval = TimeSpan.FromSeconds(1.0 / SendFps(duplicator));

            // One interval ahead, so that the first turn of the loop waits for a picture rather
            // than sending the empty texture it starts with.
            var nextFrame = clock.Elapsed + frameInterval;

            // What the loop is doing, counted and written out now and then: whether the desktop
            // produced frames and whether anything was sent, which a black screen needs.
            var report = new FrameReport(clock);

            // Whether the client has been told what colour the stream is. Once per stream, after
            // the first frame: see below.
            var hdrAnnounced = false;

            // Consecutive lost duplications with nothing captured between: a mode change costs one,
            // a screen gone for good must not be reopened for ever. Withheld desktops are not counted.
            var lostInARow = 0;

            // When the desktop became unavailable (a prompt, the lock screen, a hand-over), all of
            // which end on their own, so the stream is held on its last picture. Zeroed on a frame.
            var unavailableSince = TimeSpan.MinValue;

            // Says once per run of unavailability what is being waited for, rather than every
            // two hundred milliseconds.
            var unavailableSaid = false;

            // Whether the desktop is unavailable now, and for how long. The stream ends only after
            // the whole patience: a client left on a still picture for ever is worse than one told.
            bool WaitOutUnavailable()
            {
                var now = clock.Elapsed;
                if (unavailableSince == TimeSpan.MinValue) unavailableSince = now;

                if (!unavailableSaid)
                {
                    unavailableSaid = true;
                    Log.Warn(SecureDesktopNotice());
                }

                if (now - unavailableSince <=
                    TimeSpan.FromMilliseconds(UnavailablePatienceMs))
                {
                    Thread.Sleep(RecreateDelayMs);
                    return true;
                }

                Log.Warn(
                    "The desktop has been unavailable for " +
                    $"{(now - unavailableSince).TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} " +
                    "minutes — a prompt or a sign-in screen nobody has answered. The stream is\n" +
                    "ending rather than holding the client on a picture that will not change.");

                _ended("the desktop stayed unavailable");
                return false;
            }

            // When the last key frame went out, for the rationing further down. MinValue rather
            // than zero: the first frame of a stream is a key frame and must not wait for it.
            var lastKeyFrame = TimeSpan.MinValue;

            // When anything at all was last sent, and when the picture last changed, for the
            // still-desktop case below.
            var lastSent = TimeSpan.MinValue;
            var lastChange = TimeSpan.Zero;

            // A turn of this loop is a sixtieth of a second's work; when one takes a second the
            // picture has stopped, and which call it stopped in is the whole diagnosis.
            var stepStarted = clock.Elapsed;

            void Step(string what)
            {
                var taken = clock.Elapsed - stepStarted;
                stepStarted = clock.Elapsed;

                if (taken < SlowStep) return;

                Log.Warn($"the stream stopped for " +
                         $"{taken.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s " +
                         $"in {what}");
            }

            while (_running)
            {
                stepStarted = clock.Elapsed;

                // One capture at least, then as many as fit before the frame is due. The waiting
                // is inside AcquireNextFrame, not a sleep, which cost the stream half its frames.
                CaptureStatus status;
                var deskChanged = false;
                do
                {
                    var untilFrame = nextFrame - clock.Elapsed;
                    var timeout = untilFrame <= TimeSpan.Zero
                        ? 0
                        : (int)Math.Min(AcquireTimeoutMs,
                                        Math.Ceiling(untilFrame.TotalMilliseconds));

                    status = duplicator.TryCapture(timeout);
                    if (status == CaptureStatus.Frame) deskChanged = true;
                    report.Captured(status, duplicator.LastAccumulatedFrames);
                }
                while (_running && status is CaptureStatus.Frame or CaptureStatus.Idle &&
                       clock.Elapsed < nextFrame);

                // A screen at the stream's own rate hands each frame over about when it is due; one
                // a moment late was skipped and the last sent twice, a judder. It is waited for.
                if (_running && status == CaptureStatus.Idle && !deskChanged && card is null &&
                    clock.Elapsed - lastChange < frameInterval * 2)
                {
                    status = duplicator.TryCapture((int)Math.Ceiling(frameInterval.TotalMilliseconds / 2));
                    report.Captured(status, duplicator.LastAccumulatedFrames);

                    if (status == CaptureStatus.Frame)
                    {
                        // The next is due one interval after this one came, not after it was due.
                        deskChanged = true;
                        nextFrame = clock.Elapsed;
                    }
                }

                Step("the capture");

                if (status == CaptureStatus.Lost)
                {
                    var width = duplicator.Width;
                    var height = duplicator.Height;
                    var format = duplicator.FrameFormat;

                    var outcome = duplicator.Reopen();

                    // Windows withholds the screen on purpose (a prompt, the lock screen): not a
                    // failure. Falls through to the sending, or a client sent nothing gives up in 7 s.
                    if (outcome == ReopenOutcome.Unavailable)
                    {
                        if (!WaitOutUnavailable()) return;
                    }
                    else if (outcome == ReopenOutcome.Failed)
                    {
                        if (duplicator.DeviceLost &&
                            CaptureOnANewDevice(hdr, say: lostInARow == 0) is { } fresh)
                        {
                            // Everything made on the dead device goes with it, the card included.
                            card?.Dispose();
                            card = null;
                            converter?.Dispose();
                            converter = null;
                            encoder.Dispose();
                            duplicator.Dispose();
                            duplicator = fresh;

                            Log.Event("the graphics device was lost (a driver reset or a mode change); " +
                                      "the capture and the encoder were made again on a new one");

                            var freshTenBit = duplicator.IsHdrDesktop && hdr;
                            (converter, encoder) = OpenEncoding(duplicator, freshTenBit,
                                !freshTenBit && _negotiation.Yuv444);
                            frameInterval = TimeSpan.FromSeconds(1.0 / SendFps(duplicator));
                            _keyFrameWanted = true;
                            lostInARow = 0;

                            continue;
                        }

                        if (++lostInARow > MaxLostInARow)
                        {
                            Log.Warn(
                                "The desktop has not produced a frame for a long time, however often\n" +
                                "the duplication is opened again. The stream is ending rather than\n" +
                                "sending a still picture that nothing will replace.");
                            _ended("the desktop stopped producing frames");
                            return;
                        }

                        Thread.Sleep(RecreateDelayMs);
                        continue;
                    }
                    else
                    {
                        lostInARow = 0;
                        unavailableSince = TimeSpan.MinValue;
                        unavailableSaid = false;

                        // Reopen() always hands back a new frame texture, same size or not; keeping
                        // the old encoder was seen crashing on it once (NV_ENC_ERR_INVALID_PARAM).
                        if (duplicator.Width != width || duplicator.Height != height ||
                            duplicator.FrameFormat != format)
                        {
                            Log.Info($"the screen changed to {duplicator.Width}x{duplicator.Height} " +
                                     $"(format {duplicator.FrameFormat}); the encoder is being rebuilt");
                        }
                        else
                        {
                            Log.Info("the desktop capture was reopened; the encoder is being rebuilt " +
                                     "with it");
                        }

                        // The shader follows the capture (a new size, or a desktop back in eight
                        // bits), and the encoder takes what the shader writes or the capture itself.
                        converter?.Dispose();
                        converter = null;
                        encoder.Dispose();

                        var reopenedTenBit = duplicator.IsHdrDesktop && hdr;
                        (converter, encoder) = OpenEncoding(duplicator, reopenedTenBit,
                            !reopenedTenBit && _negotiation.Yuv444);
                        frameInterval = TimeSpan.FromSeconds(1.0 / SendFps(duplicator));
                        _keyFrameWanted = true;

                        continue;
                    }
                }
                else if (status == CaptureStatus.Unavailable)
                {
                    // The same waiting reached the other way: AcquireNextFrame refused rather than
                    // the reopen. Falls through to the sending for the same reason.
                    if (!WaitOutUnavailable()) return;
                }
                else
                {
                    lostInARow = 0;
                    unavailableSince = TimeSpan.MinValue;
                    unavailableSaid = false;
                }

                report.KeyFramesAsked(Interlocked.Exchange(ref _keyFramesAsked, 0));
                report.PacketsLost(Interlocked.Exchange(ref _packetsLost, 0));

                var now = clock.Elapsed;

                // Exactly one interval, so the rate does not drift with the time a frame took; a
                // stream a whole frame behind starts from now rather than catching up in a burst.
                nextFrame += frameInterval;
                if (nextFrame < now) nextFrame = now + frameInterval;

                // Nothing is sent before the client's first ping, because there is nowhere to
                // send it: the ping is what reveals the port its side of the network chose.
                if (!_video.HasPeer) continue;

                // The card stands in until the game is on screen, the player presses something, a
                // window waits for them under Auto, or it has stood long enough that something is wrong.
                if (card is not null)
                {
                    var reason =
                        _gameIsUp() ? "the game is on screen" :
                        _cardDismissed ? "the client pressed something" :
                        _splash == SplashMode.Auto && _windowWaiting() ? "a window such as a launcher waits for the player" :
                        clock.Elapsed - cardShownAt > CardPatience ? "the game is taking too long" :
                        null;

                    if (reason is not null)
                    {
                        Log.Info($"the starting card is going away: {reason}");
                        card.Dispose();
                        card = null;

                        // The picture changes completely, so the client needs a frame it can
                        // start again from rather than a difference against a card.
                        _keyFrameWanted = true;
                    }
                    else
                    {
                        // Always keeps the card over the window, as it was set to; said in the log,
                        // since a store's update behind the card looks like a game that never starts.
                        var windowWaiting = _splash == SplashMode.Always && _windowWaiting();
                        if (windowWaiting && !windowUnderCardSaid)
                        {
                            Log.Info($"a window waits in front of \"{_gameTitle}\", but this game's " +
                                     "starting card is set to Always, so the card stays over it");
                        }
                        windowUnderCardSaid = windowWaiting;

                        card.Update();
                    }
                }

                // The pointer is composited once, for the frame about to go out: drawn while
                // capturing, a move over an unchanged desktop leaves it beside the last one.
                var pointerMoved = card is null && duplicator.DrawPointer();
                Step("the pointer");

                if (deskChanged || pointerMoved) lastChange = now;

                // A desktop nobody has touched is the same picture sixty times a second, and never
                // while it is in use: the rate control expects frames at the rate it was opened with.
                var still = card is null && !deskChanged && !pointerMoved && !_keyFrameWanted &&
                            now - lastChange > StillAfter;

                if (still && now - lastSent < StillFrameEvery) continue;

                lastSent = now;

                // Rationed, and harder while the client reports loss: a key frame is the largest
                // thing on the wire, and answering every request left the stream broken until closed.
                var underLoss = now - TimeSpan.FromTicks(Volatile.Read(ref _lastLossTicks)) < LossFreshFor;
                var keyFrameGap = underLoss ? BetweenKeyFramesUnderLoss : BetweenKeyFrames;
                var wantKeyFrame = _keyFrameWanted &&
                                   (lastKeyFrame == TimeSpan.MinValue ||
                                    now - lastKeyFrame >= keyFrameGap);

                if (wantKeyFrame)
                {
                    _keyFrameWanted = false;
                    lastKeyFrame = now;
                }

                // The captured frame, or the ten-bit conversion of it: an HDR desktop reaches the
                // encoder only through the shader.
                var picture = card?.Texture ?? duplicator.FrameTexture;
                if (converter is not null)
                {
                    // Only ever the desktop's own pointer, and only when this frame is the
                    // desktop's: the starting card draws nothing DrawPointer would recognise.
                    converter.Convert(picture, card is null ? duplicator.CursorOverlay : 0);
                    picture = converter.Output;
                }

                var unit = encoder.Encode(picture, wantKeyFrame);
                Step("the encoder");
                if (unit.IsEmpty) continue;

                frameIndex++;
                _video.SendFrame(unit.Span, wantKeyFrame, frameIndex,
                    (uint)(now.TotalSeconds * RtpClockHz));
                report.Sent(unit.Length, wantKeyFrame, card is not null,
                            again: card is null && !deskChanged,
                            network: TakeNetworkReport());
                Step("sending the frame");

                // Once, after the first frame: whether the picture is high dynamic range is not
                // in the stream, and the control channel drops anything sent before it connects.
                if (!hdrAnnounced)
                {
                    hdrAnnounced = true;
                    _control.SendHdrMode(SentHdr, duplicator.Hdr);

                    if (SentHdr)
                    {
                        Log.Info("the client was told the stream is high dynamic range, and what " +
                                 $"this screen shows: up to {duplicator.Hdr.MaxLuminance} nits, " +
                                 $"{duplicator.Hdr.MaxFullFrameLuminance} over a whole white frame");

                        // The game reads the same peak and grades to it, so a bright TV gets a
                        // picture squeezed for a dim monitor. Only the person can change that.
                        var firstTime = false;
                        if (duplicator.Hdr.IsDim)
                        {
                            lock (DimHdrWarned) firstTime = DimHdrWarned.Add(_output.DeviceName);
                        }

                        if (firstTime)
                        {
                            var peak = duplicator.Hdr.MaxLuminance;
                            Log.Warn(
                                $"This screen says it shows at most {peak} nits, and games grade their HDR\n" +
                                "picture to what the screen says: the client gets highlights squeezed under\n" +
                                $"{peak} nits, which on a brighter TV looks flat, too light and banded.\n" +
                                "What to do: run Windows HDR Calibration (Microsoft Store) inside a stream, on\n" +
                                "the client's screen, so that this screen reports the TV's range (the profile\n" +
                                "then belongs to this screen); or set the game's own HDR peak brightness to\n" +
                                "the TV's; or stream this game in SDR.");
                        }
                    }
                }
            }
        }
        catch (Exception error)
        {
            Log.Error("the stream stopped", error);
            if (_running) _ended("the capture or the encoder failed");
        }
        finally
        {
            card?.Dispose();
            encoder?.Dispose();
            converter?.Dispose();
            duplicator?.Dispose();

            // Last, after the duplication is gone: putting the screen back is itself a mode
            // change, which a live duplication would not survive.
            display?.Dispose();
            if (_mouseKeysOn) _mouseKeys.PutBack();

            // The hold on the display and the system, and the input desktop this thread attached
            // itself to for the capture: both are this thread's own and go with it.
            Kernel32.SetThreadExecutionState(Kernel32.ES_CONTINUOUS);
            InputDesktop.Detach();
        }
    }

    // The whole stream of a program without one: the card on a device of its own, encoded for
    // NoticeFor once the client listens, then a clean end so the client returns to its list.
    private unsafe void SendNotice()
    {
        void* adapter = null;
        void* device = null;
        void* context = null;
        StartingCard? card = null;
        IVideoEncoder? encoder = null;

        try
        {
            var factory = Dxgi.CreateFactory();
            try
            {
                Com.Check(Dxgi.EnumAdapters1(factory, (uint)_output.AdapterIndex, out adapter),
                    $"IDXGIFactory1::EnumAdapters1({_output.AdapterIndex})");
            }
            finally
            {
                Com.Release(factory);
            }

            D3D11.CreateDevice(adapter, out device, out context, out _);

            var width = _negotiation.Width;
            var height = _negotiation.Height;

            card = StartingCard.Create((nint)device, (nint)context, width, height,
                       Dxgi.DXGI_FORMAT_B8G8R8A8_UNORM, _gameTitle ?? "Program", _posterPath, _notice)
                   ?? throw new InvalidOperationException("the notice could not be drawn");

            encoder = VideoEncoders.Open((nint)device, _capabilities, _negotiation.Codec, width, height,
                _negotiation.BitrateKbps, _negotiation.Fps, hdr: false, yuv444: _negotiation.Yuv444,
                quality: _quality);

            SentWidth = width;
            SentHeight = height;

            var clock = Stopwatch.StartNew();
            var interval = TimeSpan.FromSeconds(1.0 / Math.Max(1, _negotiation.Fps));
            var nextFrame = interval;
            var firstSent = TimeSpan.MinValue;
            uint frameIndex = 0;

            while (_running)
            {
                var wait = nextFrame - clock.Elapsed;
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                nextFrame += interval;

                if (!_video.HasPeer)
                {
                    if (clock.Elapsed < NoticePatience) continue;

                    _ended("the client never started receiving the notice");
                    return;
                }

                var keyFrame = _keyFrameWanted;
                _keyFrameWanted = false;

                var unit = encoder.Encode(card.Texture, keyFrame);
                if (unit.IsEmpty) continue;

                frameIndex++;
                _video.SendFrame(unit.Span, keyFrame, frameIndex,
                    (uint)(clock.Elapsed.TotalSeconds * RtpClockHz));

                if (firstSent == TimeSpan.MinValue) firstSent = clock.Elapsed;

                if (clock.Elapsed - firstSent >= NoticeFor)
                {
                    _ended("the program runs on the host without a stream");
                    return;
                }
            }
        }
        finally
        {
            card?.Dispose();
            encoder?.Dispose();
            Com.ReleaseAndClear(ref context);
            Com.ReleaseAndClear(ref device);
            Com.ReleaseAndClear(ref adapter);
        }
    }

    // A capture on a new graphics device after the old one was removed, or null while Windows is
    // not ready to give one; the caller asks again and gives up as for any lost desktop.
    private DesktopDuplicator? CaptureOnANewDevice(bool hdr, bool say)
    {
        try
        {
            return DesktopDuplicator.Create(_output, preferHdr: hdr);
        }
        catch (Exception error)
        {
            if (say)
            {
                Log.Info("the graphics device was lost and the desktop cannot be opened on a new " +
                         $"one yet ({error.Message}); asking again");
            }

            return null;
        }
    }

    // Opens the capture again after a colour-state change, which the desktop is away for: asked a
    // few times over a couple of seconds, and the last refusal is thrown.
    private DesktopDuplicator OpenCaptureAfterModeChange()
    {
        const int attempts = 10;

        for (var attempt = 1; ; attempt++)
        {
            Thread.Sleep(RecreateDelayMs);

            try
            {
                return DesktopDuplicator.Create(_output, preferHdr: false);
            }
            catch (Exception error) when (attempt < attempts)
            {
                Log.Info($"the desktop is not back yet after the HDR change ({error.Message}); " +
                         "asking again");
            }
        }
    }

    internal readonly record struct NetworkReport(int Asked, int Lost, long FecReports,
        long FecReportsWithLoss, long FecDataMissing, long FecParityMissing, long FecHoles,
        int TransientSends);

    // Control and UDP errors arrive on other threads. One atomic hand-off per frame gives the
    // ten-second report a coherent batch without holding a lock in the receive path.
    private NetworkReport TakeNetworkReport()
    {
        _lastTransientSends = _video.TransientSendFailures;

        var fec = _fec.Take();

        return new NetworkReport(
            Interlocked.Exchange(ref _keyFramesAsked, 0),
            Interlocked.Exchange(ref _packetsLost, 0),
            fec.Reports,
            fec.ReportsWithMissingData,
            fec.MissingData,
            fec.MissingParity,
            fec.SequenceGaps,
            _lastTransientSends);
    }

    private int _lastTransientSends;

    // What the capture loop did, written under Debug at the first frame and then every ten
    // seconds: frames, bytes, and the split between fresh captures and re-sent still pictures.
    private sealed class FrameReport(Stopwatch clock)
    {
        private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

        private TimeSpan _since = clock.Elapsed;
        private int _fresh, _idle, _unavailable, _sent, _keyFrames, _asked, _lost, _again;
        private long _fecReports, _fecReportsWithLoss, _fecDataMissing, _fecParityMissing, _fecHoles;
        private int _transientSends, _previousTransientSends;
        private long _composed;
        private long _bytes;
        private bool _first = true;

        internal void Captured(CaptureStatus status, uint accumulated)
        {
            switch (status)
            {
                case CaptureStatus.Frame: _fresh++; break;
                case CaptureStatus.Idle: _idle++; break;
                case CaptureStatus.Unavailable: _unavailable++; break;
            }

            // What the desktop actually composed, which is not what this end captured: the two
            // apart say the picture is slow because this end is late, not because nothing moved.
            _composed += accumulated;
        }

        // Key frames the client asked for, whether or not they were sent: the two numbers apart are
        // how a stream saying "I cannot decode this" is told from one nobody is asking anything of.
        internal void KeyFramesAsked(int count) => _asked += count;

        internal void PacketsLost(int count) => _lost += count;

        private void Network(NetworkReport report)
        {
            _asked += report.Asked;
            _lost += report.Lost;
            _fecReports += report.FecReports;
            _fecReportsWithLoss += report.FecReportsWithLoss;
            _fecDataMissing += report.FecDataMissing;
            _fecParityMissing += report.FecParityMissing;
            _fecHoles += report.FecHoles;
            _transientSends += Math.Max(0, report.TransientSends - _previousTransientSends);
            _previousTransientSends = report.TransientSends;
        }

        // again: the same picture as the frame before, because the desktop gave no new one in time.
        internal void Sent(int bytes, bool keyFrame, bool card, bool again = false,
                           NetworkReport network = default)
        {
            _sent++;
            if (again) _again++;
            _bytes += bytes;
            if (keyFrame) _keyFrames++;
            Network(network);

            if (_first)
            {
                _first = false;
                Log.Event($"first frame sent: {bytes} bytes, {(keyFrame ? "a key frame" : "not a key frame")}" +
                         (card ? ", the starting card" : ", the desktop"));
            }

            var elapsed = clock.Elapsed - _since;
            if (elapsed < Every) return;

            var kbit = _bytes * 8 / Math.Max(1.0, elapsed.TotalSeconds) / 1000;
            Log.Info($"stream: {_sent} frames sent in {elapsed.TotalSeconds:0} s " +
                     $"({kbit.ToString("0", CultureInfo.InvariantCulture)} kbit/s, " +
                     (_again > 0 ? $"{_again} of them the picture before again, " : string.Empty) +
                     $"{_keyFrames} key frame(s)" +
                     (_asked > _keyFrames ? $" of {_asked} asked for" : string.Empty) +
                     (_lost > 0 ? $", {_lost} packet(s) lost on the way" : string.Empty) +
                     (_fecReports > 0
                         ? $", FEC: {_fecReports} incomplete block(s), " +
                           $"{_fecDataMissing} data and {_fecParityMissing} parity packet(s) " +
                           $"absent before reconstruction, {_fecHoles} contiguous sequence gap(s)"
                         : string.Empty) +
                     (_transientSends > 0 ? $", {_transientSends} video packet(s) dropped after transient send retries" : string.Empty) +
                     $"); the desktop changed {_fresh} times" +
                     (_composed > _fresh ? $" of {_composed} it composed" : string.Empty) +
                     $" and was " +
                     $"idle {_idle} times" +
                     (_unavailable > 0 ? $", unavailable {_unavailable} times" : string.Empty));

            _since = clock.Elapsed;
            _fresh = _idle = _unavailable = _sent = _keyFrames = _asked = _lost = _again = 0;
            _fecReports = _fecReportsWithLoss = _fecDataMissing = _fecParityMissing = _fecHoles = 0;
            _transientSends = 0;
            _composed = 0;
            _bytes = 0;
        }
    }

    public void Dispose()
    {
        var whole = Stopwatch.StartNew();
        _running = false;

        _gamepads.Feedback -= _rumble;
        _input.Release();

        // Never from the capture thread itself, which would be a wait that cannot end.
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            var joined = _thread.Join(2000);
            if (!joined)
            {
                Log.Warn($"the capture thread did not stop within 2000 ms; its own teardown " +
                         "(the screen restore, most likely) is still running in the background");
            }
            else if (whole.ElapsedMilliseconds > 500)
            {
                Log.Info($"the capture thread stopped in {whole.ElapsedMilliseconds} ms");
            }
        }

        // The control stream last: it is the one that says goodbye, and it should still be able
        // to when the picture has already stopped.
        var audioStarted = whole.ElapsedMilliseconds;
        _audio?.Dispose();
        if (_audio is not null && whole.ElapsedMilliseconds - audioStarted > 500)
            Log.Info($"the sound was put back in {whole.ElapsedMilliseconds - audioStarted} ms");

        _video.Dispose();
        _control.Dispose();

        if (whole.ElapsedMilliseconds > 1000)
            Log.Warn($"ending this stream took {whole.ElapsedMilliseconds} ms in total");
    }
}
