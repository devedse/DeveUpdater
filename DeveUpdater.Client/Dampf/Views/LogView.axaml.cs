using Avalonia.Controls;

namespace DeveUpdater.Client.Dampf.Views;

/// <summary>Dampf's log: every install and update (and the ones that failed or were stopped), a group per day.</summary>
public sealed partial class LogView : UserControl
{
    public LogView()
    {
        InitializeComponent();
    }
}
