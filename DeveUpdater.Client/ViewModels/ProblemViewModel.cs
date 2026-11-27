namespace DeveUpdater.Client.ViewModels;

/// <summary>Shown instead of the downloader when it does not know its server (a development build started without arguments).</summary>
public sealed record ProblemViewModel(string Message);
