using System.Diagnostics;

namespace SleepTimer;

internal sealed class Countdown
{
    private readonly Stopwatch elapsed = new();

    public TimeSpan Duration { get; private set; }
    public bool IsRunning => elapsed.IsRunning;

    public TimeSpan Remaining
    {
        get
        {
            var remaining = Duration - elapsed.Elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void SetDuration(TimeSpan duration)
    {
        elapsed.Reset();
        Duration = duration;
    }

    public void Resume()
    {
        if (Remaining == TimeSpan.Zero)
            elapsed.Reset();

        elapsed.Start();
    }

    public void Pause() => elapsed.Stop();
}
