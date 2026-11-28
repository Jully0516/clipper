using System.Diagnostics;

namespace Clipper;

/// <summary>
/// Knows whether Valorant is running (by process name only; nothing is opened or read in the
/// game). Valorant has no event API, so kills are found by analysing the captured screen
/// (see <see cref="ValorantKillFeed"/>), and only while this reports the game as running.
/// </summary>
public sealed class ValorantWatcher : IDisposable
{
    private const string ProcessName = "VALORANT-Win64-Shipping";

    private readonly Timer _timer;

    public event Action<string>? StatusChanged;
    public bool IsRunning { get; private set; }
    public string Status => IsRunning ? "Valorant: 게임 감지됨" : "Valorant: 게임 대기 중";

    public ValorantWatcher()
    {
        _timer = new Timer(_ => Check(), null, 0, 5000);
    }

    private void Check()
    {
        bool running;
        try
        {
            var processes = Process.GetProcessesByName(ProcessName);
            running = processes.Length > 0;
            foreach (var p in processes) p.Dispose();
        }
        catch
        {
            return;
        }

        if (running == IsRunning) return;
        IsRunning = running;
        Log.Write($"valorant: {(running ? "started" : "exited")}");
        StatusChanged?.Invoke(Status);
    }

    /// <summary>The running game's process id, looked up right now; null if it is not running.</summary>
    public static int? FindProcessId()
    {
        try
        {
            var processes = Process.GetProcessesByName(ProcessName);
            int? id = processes.Length > 0 ? processes[0].Id : null;
            foreach (var p in processes) p.Dispose();
            return id;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => _timer.Dispose();
}
