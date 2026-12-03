//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.IO.Pipes;
using RemoteGameHub.App;
using RemoteGameHub.Library;
using RemoteGameHub.Native;

namespace RemoteGameHub.Session;

// A program run on the host without a stream (llama-server, a script). Started hidden as the
// signed-in person; its stdout and stderr are read into memory, never written to disk.
internal sealed class HostProgram : IDisposable
{
    private readonly Process _process;
    private readonly Action<long> _finished;
    private int _gone;

    // Empty for a program taken back after a restart: its pipe ended with the old worker.
    internal ProgramOutput Output { get; }

    // False for a program taken back after a restart: nothing reads its output any more.
    internal bool CapturesOutput { get; }

    internal long GameId { get; }
    internal int AppId { get; }
    internal string Title { get; }
    internal int ProcessId => _process.Id;
    internal DateTime StartedAt { get; }

    internal bool IsRunning
    {
        get
        {
            try
            {
                return !_process.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    private HostProgram(Process process, long gameId, int appId, string title, DateTime startedAt,
                        Action<long> finished, ProgramOutput output, bool capturesOutput = true)
    {
        _process = process;
        Output = output;
        CapturesOutput = capturesOutput;
        GameId = gameId;
        AppId = appId;
        Title = title;
        StartedAt = startedAt;
        _finished = finished;

        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => Finished();
        if (_process.HasExited) Finished();
    }

    // Null when nothing could be started; the reason is in the log.
    internal static HostProgram? Start(long gameId, int appId, LaunchTarget target, Action<long> finished)
    {
        var (file, arguments) = SessionLauncher.SplitCommand(target.FullCommand);
        var folder = new[] { target.InstallPath, target.WorkingDirectory }
            .FirstOrDefault(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f));

        // CreateProcess looks for a bare name in this server's folder, not in the one it starts in.
        if (folder is not null && !Path.IsPathRooted(file) && File.Exists(Path.Combine(folder, file)))
            file = Path.Combine(folder, file);

        folder ??= Path.IsPathRooted(file) ? Path.GetDirectoryName(file) : null;

        string application;
        string commandLine;

        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            application = file;
            commandLine = $"\"{file}\"" + (arguments.Length > 0 ? " " + arguments : string.Empty);
        }
        else
        {
            // A script and anything else through cmd; /s strips the outer quotes, the inner ones stay.
            application = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            commandLine = $"\"{application}\" /d /s /c \"\"{file}\"" +
                          (arguments.Length > 0 ? " " + arguments : string.Empty) + "\"";
        }

        var output = new ProgramOutput();
        Process? process;
        try
        {
            process = PlatformGuard.IsSystem
                ? StartAsConsoleUser(application, commandLine, folder, target.Title, output)
                : StartHere(application, commandLine, folder, output);
        }
        catch (Exception error)
        {
            Log.Warn($"\"{target.Title}\" could not be started: {error.Message}");
            return null;
        }

        if (process is null) return null;

        // A program's arguments are its own, and often hold an API key. The command that ran is
        // still identifiable without copying the secret into a log sent for support.
        Log.Event($"\"{target.Title}\" is running without a stream (pid {process.Id}): " +
                  CommandForLog(target.FullCommand));

        return new HostProgram(process, gameId, appId, target.Title, StartTime(process), finished, output);
    }

    // The parser is Windows-style: quotes may surround a whole argument or just its value.
    // A following option is not consumed as a value, except a quoted value beginning with '-'.
    // A missing argument is masked rather than copied or passed through to the log.
    internal static string CommandForLog(string command)
    {
        var result = new System.Text.StringBuilder();
        var position = 0;

        while (position < command.Length)
        {
            var token = NextToken(command, ref position);
            var text = token.Text;
            var equals = text.IndexOf('=');
            var name = equals >= 0 ? text[..equals] : text;

            if (!IsSecretOption(name))
            {
                result.Append(command, token.Start, token.End - token.Start);
                continue;
            }

            if (equals >= 0)
            {
                var equalsAt = command.IndexOf('=', token.Start, token.ContentEnd - token.Start);
                result.Append(command, token.Start, equalsAt - token.Start + 1);
                result.Append("<redacted>");
                result.Append(command, token.ContentEnd, token.End - token.ContentEnd);
            }
            else
            {
                result.Append(command, token.Start, token.ContentEnd - token.Start);
                result.Append(" <redacted>");

                var quotedValue = position < command.Length && command[position] is '\'' or '"';
                if (token.HasFollowingToken &&
                    (quotedValue || !NextTokenIsAnOption(command, position)))
                {
                    var value = NextToken(command, ref position);
                    result.Append(command, value.ContentEnd, value.End - value.ContentEnd);
                }
                else if (token.ContentEnd < token.End)
                {
                    // Keep the separator before a preserved following option, but do not eat '-'.
                    result.Append(command, token.ContentEnd, token.End - token.ContentEnd);
                }
            }
        }

        return result.ToString();
    }

    private static (int Start, int End, int ContentEnd, string Text, bool HasFollowingToken)
        NextToken(string command, ref int position)
    {
        var start = position;
        var text = new System.Text.StringBuilder();
        var contentEnd = start;
        var quote = '\0';

        while (position < command.Length)
        {
            var c = command[position];
            if (quote != '\0')
            {
                position++;
                if (c == quote)
                {
                    quote = '\0';
                    continue;
                }

                if (c == '\\' && position + 1 < command.Length && command[position + 1] == quote)
                {
                    position++;
                    c = command[position];
                }

                text.Append(c);
                continue;
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                position++;
                continue;
            }
            else if (char.IsWhiteSpace(c))
            {
                break;
            }

            text.Append(command[position++]);
        }

        contentEnd = position;
        while (position < command.Length && char.IsWhiteSpace(command[position])) position++;

        return (start, position, contentEnd, text.ToString(), position < command.Length);
    }

    private static bool NextTokenIsAnOption(string command, int position) =>
        position < command.Length && command[position] == '-';

    private static bool IsSecretOption(string name)
    {
        if (!name.StartsWith('-')) return false;
        name = name.TrimStart('-').ToLowerInvariant();
        return name is "api-key" or "api_key" or "apikey" or "access-token" or "access_token" or
            "auth-token" or "auth_token" or "token" or "password" or "passwd" or "secret" or
            "client-secret" or "client_secret" or "private-key" or "private_key";
    }

    // Takes back the program a previous worker started, if that very process is still running.
    internal static HostProgram? Adopt(RunningProgramRecord record, int appId, string title,
                                       Action<long> finished)
    {
        try
        {
            var process = Process.GetProcessById(record.ProcessId);
            var started = StartTime(process);

            if (process.HasExited ||
                Math.Abs((started - record.StartedAt.ToUniversalTime()).TotalSeconds) > 1)
            {
                process.Dispose();
                return null;
            }

            Log.Info($"\"{title}\" is still running without a stream (pid {record.ProcessId}); " +
                     "it is watched again");
            return new HostProgram(process, record.GameId, appId, title, started, finished, new ProgramOutput(), capturesOutput: false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Ends the program with everything it started: a script's children are the program itself.
    internal void Stop()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }

            Log.Event($"\"{Title}\" was stopped");
        }
        catch (Exception error)
        {
            Log.Warn($"\"{Title}\" could not be stopped: {error.Message}");
        }

        Finished();
    }

    private void Finished()
    {
        if (Interlocked.Exchange(ref _gone, 1) != 0) return;
        _finished(GameId);
    }

    private static DateTime StartTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception)
        {
            return DateTime.UtcNow;
        }
    }

    private static Process? StartHere(string application, string commandLine, string? folder,
                                      ProgramOutput output)
    {
        var (_, arguments) = SessionLauncher.SplitCommand(commandLine);
        var process = Process.Start(new ProcessStartInfo(application, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder ?? string.Empty,
        });

        if (process is null) return null;

        output.ReadFrom(process.StandardOutput.BaseStream);
        output.ReadFrom(process.StandardError.BaseStream);
        return process;
    }

    private static Process? StartAsConsoleUser(string application, string commandLine, string? folder,
                                               string title, ProgramOutput output)
    {
        // One pipe for both stdout and stderr; the child's end is inheritable, ours is not.
        var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        nint handle;

        try
        {
            handle = SessionLauncher.StartProgramAsConsoleUser(application, commandLine, folder, title,
                pipe.ClientSafePipeHandle.DangerousGetHandle());
        }
        finally
        {
            // Our copy of the child's end closed, or the read would never see the end of the output.
            pipe.DisposeLocalCopyOfClientHandle();
        }

        if (handle == 0)
        {
            pipe.Dispose();
            return null;
        }

        output.ReadFrom(pipe);

        try
        {
            // Opened while the handle is held, so the number cannot belong to anything else yet.
            return Process.GetProcessById((int)Kernel32.GetProcessId(handle));
        }
        finally
        {
            Kernel32.CloseHandle(handle);
        }
    }

    public void Dispose() => _process.Dispose();
}
