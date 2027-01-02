using System.Diagnostics;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Writes Dampf's small files (its settings and its log) one after another, away from the window's thread. A write
/// usually takes a few milliseconds, but while the disk is busy (a game being installed, a virus scanner going through
/// it) it can take seconds: the window stood still that long, for instance before hidden mode's wave.
/// </summary>
internal static class DiskQueue
{
    private static readonly object Gate = new();
    private static Task s_last = Task.CompletedTask;

    /// <summary>Does <paramref name="work"/> after everything asked for before it.</summary>
    public static void Add(Action work)
    {
        lock (Gate)
        {
            s_last = s_last.ContinueWith(
                _ =>
                {
                    try
                    {
                        work();
                    }
                    catch (Exception e)
                    {
                        Trace.WriteLine(e); // the next ones still have their turn
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Waits until everything asked for so far is written: before Dampf ends, and before one of these files is read.
    /// False when that took longer than <paramref name="atMost"/>.
    /// </summary>
    public static bool Finish(TimeSpan atMost)
    {
        Task last;
        lock (Gate)
        {
            last = s_last;
        }

        return last.Wait(atMost);
    }
}
