using DeveUpdater.Core.Client;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// One update as a trip along the status bar's line, from the left (it starts) to the right (it is done), for the
/// little train and the track gang. Each step of the update has its own stretch: asking the server and looking at the
/// player's files first; then the long stretch where the train brings what is downloaded while the track gang, on a
/// second track, builds the rest from the player's own files (both at once, each at its own pace); then the signal,
/// which clears once both are done; then putting the new files in place, up to the end of the line.
/// </summary>
/// <remarks>
/// Nothing ever goes back during one trip: a step that starts over (a newer build was published meanwhile, a few parts
/// are downloaded again) waits where it is until it gets further than that.
/// </remarks>
public sealed class Trip
{
    /// <summary>Where the downloading and building start, as a part of the whole line.</summary>
    public const double WorkStart = 0.14;

    /// <summary>Where the signal stands: the end of the downloading and building.</summary>
    public const double WorkEnd = 0.84;

    /// <summary>How far along the line the train is, 0 (the start) to 1 (done).</summary>
    public double Train { get; private set; }

    /// <summary>
    /// How far the track gang is along its stretch (the downloading and building), 0 to 1; -1 when nothing on this trip
    /// is built from the player's files.
    /// </summary>
    public double Gang { get; private set; } = -1;

    /// <summary>Whether the signal shows the way is clear: downloading and building are both done.</summary>
    public bool Clear { get; private set; }

    /// <summary>A new trip: back to the start, no gang, the signal at stop.</summary>
    public void Reset()
    {
        Train = 0;
        Gang = -1;
        Clear = false;
    }

    /// <summary>Moves on with a progress report of the update.</summary>
    public void Report(UpdateProgress progress)
    {
        double target;
        switch (progress.Stage)
        {
            case UpdateStage.Checking:
                target = 0;
                break;
            case UpdateStage.Scanning:
                target = WorkStart * progress.Fraction;
                break;
            case UpdateStage.Downloading:
                target = Along(progress.Fraction);
                if (progress.BuildTotal > 0)
                {
                    Gang = Math.Max(Gang, progress.BuildFraction); // building at the same time
                }

                break;
            case UpdateStage.Building:
                target = WorkEnd; // nothing to download: the train goes up to the signal and waits for the gang
                Gang = Math.Max(Gang, progress.Fraction);
                break;
            default:
                Clear = true;
                if (Gang >= 0)
                {
                    Gang = 1;
                }

                target = WorkEnd + ((1 - WorkEnd) * progress.Fraction);
                break;
        }

        Train = Math.Max(Train, target);
    }

    private static double Along(double fraction) => WorkStart + ((WorkEnd - WorkStart) * fraction);
}
