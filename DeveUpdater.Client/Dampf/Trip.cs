using DeveUpdater.Core.Client;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// One update as the building of a line to the new version, for the status bar (see
/// <see cref="Controls.ProgressTrain"/>). Each step of the update is a crew working its way along the whole line,
/// in the order the steps come: the ground crew while Dampf looks at the files the player already has (quick when
/// there are none), the track gang while the new parts are downloaded and the rest is built from the player's own
/// files (both at once: the gang is as far as both together), and the train when the line is finished, while the new
/// files are put in place. Asking the server needs no crew: it takes a moment.
/// </summary>
/// <remarks>
/// Nothing ever goes back during one update: a step that starts over (a newer build was published meanwhile, a few
/// parts are downloaded again) waits where it is until it gets further than that. A step that comes means the ones
/// before it are done.
/// </remarks>
public sealed class Trip
{
    /// <summary>How far the ground crew is, 0 to 1; -1 before it starts.</summary>
    public double Ground { get; private set; } = -1;

    /// <summary>How far the track gang is (downloading and building from the player's files together), 0 to 1; -1 before it starts.</summary>
    public double Track { get; private set; } = -1;

    /// <summary>How far the train is along the line (putting the new files in place), 0 to 1.</summary>
    public double Train { get; private set; }

    /// <summary>Whether the signal shows the way is clear: the line is finished.</summary>
    public bool Clear { get; private set; }

    /// <summary>A new update: nothing built yet.</summary>
    public void Reset()
    {
        Ground = Track = -1;
        Train = 0;
        Clear = false;
    }

    /// <summary>Moves on with a progress report of the update.</summary>
    public void Report(UpdateProgress progress)
    {
        switch (progress.Stage)
        {
            case UpdateStage.Checking:
                break;
            case UpdateStage.Scanning:
                Ground = Math.Max(Ground, progress.Fraction);
                break;
            case UpdateStage.Downloading:
            case UpdateStage.Building:
                Ground = 1;
                long total = progress.Total + (progress.Stage == UpdateStage.Downloading ? progress.BuildTotal : 0);
                long done = progress.Done + (progress.Stage == UpdateStage.Downloading ? progress.BuildDone : 0);
                Track = Math.Max(Track, total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0);
                break;
            default:
                Ground = 1;
                if (Track >= 0)
                {
                    Track = 1;
                }

                Clear = true;
                Train = Math.Max(Train, progress.Fraction);
                break;
        }
    }
}
