using System.Diagnostics;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>A running agent process, as the link sees it.</summary>
public interface IAgentProcess : IDisposable
{
    bool HasExited { get; }
    int ExitCode { get; }
    void Kill();
}

/// <summary>Starts the agent; every line it writes goes to <c>onLine</c> (on another thread).</summary>
public delegate IAgentProcess AgentLauncher(Action<string> onLine);

public enum AgentState { Off, WaitingForMtgo, Starting, Watching, Paused, Stopped }

/// <summary>
/// Runs the MTGO agent (architecture §7.1) while the add-on is enabled (the user's toggle and the server's switch) and
/// MTGO is running. It never starts MTGO. A crash restarts it after a growing pause, at most 3 times per MTGO session;
/// the agent's own guard (exit code 3: something patched MTGO) stops it for good until the App restarts.
/// </summary>
public sealed class MtgoAgentLink(AgentLauncher launch, MtgoAgentHints hints, Func<bool>? mtgoRunning = null, TimeProvider? time = null) : IDisposable
{
    public const int GuardExitCode = 3;
    public const int MaxCrashes = 3;
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(10);
    /// <summary>After a clean exit (MTGO closed, logged out) with MTGO still there, the pause before attaching again.</summary>
    public static readonly TimeSpan RestartAfterExit = TimeSpan.FromSeconds(15);

    private readonly Func<bool> _mtgoRunning = mtgoRunning ?? MtgoPaths.IsRunning;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private IAgentProcess? _process;
    private int _crashes;
    private bool _stoppedForGood;
    private DateTimeOffset _nextStart = DateTimeOffset.MinValue;
    private volatile AgentState _state = AgentState.Off;
    private volatile string? _detail;

    /// <summary>The user's toggle and the server's switch, both on. Set by the App.</summary>
    public bool Enabled { get; set; }
    public AgentState State => _state;
    public string? Detail => _detail;

    /// <summary>Notes worth a log line (never a notification).</summary>
    public event Action<string>? Message;

    /// <summary>A timed tournament's round clock changed (on the agent's reading thread).</summary>
    public event Action<AgentClock>? Clock;

    /// <summary>One look: start, stop or restart the agent as the switches and MTGO say. Call every few seconds.</summary>
    public void Step()
    {
        if (!Enabled)
        {
            StopProcess();
            Set(AgentState.Off, null);
            return;
        }
        if (_process is not null)
        {
            if (!_process.HasExited) return;
            Exited(_process.ExitCode);
        }
        if (_stoppedForGood) return;
        if (!_mtgoRunning())
        {
            _crashes = 0;   // a new MTGO session gets its own tries
            Set(AgentState.WaitingForMtgo, null);
            return;
        }
        if (_time.GetUtcNow() < _nextStart) return;
        try
        {
            _process = launch(OnLine);
            Set(AgentState.Starting, null);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            _stoppedForGood = true;
            Set(AgentState.Stopped, $"The MTGO add-on couldn't start: {e.Message}");
        }
    }

    private void Exited(int code)
    {
        _process!.Dispose();
        _process = null;
        var now = _time.GetUtcNow();
        if (code == 0)
        {
            _nextStart = now + RestartAfterExit;
            Set(AgentState.WaitingForMtgo, null);
        }
        else if (code == GuardExitCode)
        {
            _stoppedForGood = true;
            Set(AgentState.Stopped, "The MTGO add-on stopped itself: it found a change inside MTGO it didn't make. The game logs carry on without it.");
        }
        else if (++_crashes >= MaxCrashes)
        {
            _stoppedForGood = true;
            Set(AgentState.Stopped, $"The MTGO add-on stopped after {MaxCrashes} crashes. The game logs carry on without it.");
        }
        else
        {
            _nextStart = now + FirstBackoff * Math.Pow(3, _crashes - 1);
            Message?.Invoke($"MTGO add-on exited with code {code}; retrying");
            Set(AgentState.WaitingForMtgo, null);
        }
    }

    private void OnLine(string line)
    {
        if (AgentMessage.Parse(line) is not { } m) return;
        switch (m.Kind)
        {
            case AgentMessage.Hello:
                hints.ScreenName = m.ScreenName;
                Set(AgentState.Watching, null);
                break;
            case AgentMessage.Status:
                Set(m.State switch { "watching" => AgentState.Watching, "paused" => AgentState.Paused, "waiting" => AgentState.Starting, _ => _state }, m.Detail);
                break;
            case AgentMessage.MatchKind when m.Match is not null:
                hints.Put(m.Match);
                break;
            case AgentMessage.HandKind when m.Hand is not null:
                hints.PutHand(m.Hand);
                break;
            case AgentMessage.BoardKind when m.Board is not null:
                hints.PutBoard(m.Board);
                break;
            case AgentMessage.GameDeckKind when m.GameDeck is not null:
                hints.PutGameDeck(m.GameDeck);
                break;
            case AgentMessage.ClockKind when m.Clock is not null:
                Clock?.Invoke(m.Clock);
                break;
            case AgentMessage.Log when m.Detail is not null:
                Message?.Invoke($"MTGO add-on: {m.Detail}");
                break;
        }
    }

    private void Set(AgentState state, string? detail)
    {
        (_state, _detail) = (state, detail);
        hints.Watching = state == AgentState.Watching;
    }

    private void StopProcess()
    {
        if (_process is null) return;
        try { if (!_process.HasExited) _process.Kill(); } catch (InvalidOperationException) { }
        _process.Dispose();
        _process = null;
    }

    public void Dispose() => StopProcess();
}

/// <summary>The real agent: <c>Companion.MtgoAgent.exe</c>, no window, its standard output read line by line.</summary>
public sealed class AgentProcess : IAgentProcess
{
    private readonly Process _process;

    private AgentProcess(Process process) => _process = process;

    public static AgentLauncher Launcher(string exePath) => onLine =>
    {
        var p = new Process
        {
            StartInfo = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            },
            EnableRaisingEvents = true,
        };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        p.ErrorDataReceived += (_, _) => { };   // drained, never shown: libraries may print the user's name
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return new AgentProcess(p);
    };

    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;
    public void Kill() => _process.Kill(entireProcessTree: true);
    public void Dispose() => _process.Dispose();
}
