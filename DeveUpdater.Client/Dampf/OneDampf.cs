using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Only one Dampf at a time (per Dampf folder and user): a second start asks the running one to show itself (out of
/// the tray, or to the front) and ends. Started by the system at login while one runs already, it just ends.
/// </summary>
/// <remarks>
/// A named mutex says whether one runs (for all of the user's login sessions); a named pipe (a local socket on Linux)
/// carries the "show yourself".
/// </remarks>
public static class OneDampf
{
    private static Mutex? s_mutex;
    private static CancellationTokenSource? s_listening;

    /// <summary>The name for this Dampf's folder and this user.</summary>
    public static string NameFor(string? programDirectory)
    {
        string key = (programDirectory ?? "development") + "|" + Environment.UserName;
        if (!OperatingSystem.IsLinux())
        {
            key = key.ToUpperInvariant(); // the same folder written differently on Windows
        }

        return "Dampf-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    }

    /// <summary>
    /// True: this is the only Dampf (it carries on). False: another one runs; when <paramref name="show"/>, it was
    /// asked to show itself. When it cannot be told, Dampf carries on.
    /// </summary>
    public static bool Claim(string name, bool show)
    {
        try
        {
            // On Linux a name is only seen within one login session unless it says Global (a launcher may start every
            // program in a session of its own); the user is part of the name, so other users do not get in the way.
            // On Windows the session is the user's, which is what is wanted.
            var mutex = new Mutex(initiallyOwned: true, OperatingSystem.IsWindows() ? name : @"Global\" + name, out bool createdNew);
            if (createdNew)
            {
                s_mutex = mutex;
                return true;
            }

            mutex.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or NotSupportedException or ArgumentException)
        {
            Trace.WriteLine(e);
            return true;
        }

        if (show)
        {
            Knock(name);
        }

        return false;
    }

    /// <summary>Asks the running Dampf to show itself.</summary>
    private static void Knock(string name)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out);
            pipe.Connect(3000);
            pipe.WriteByte(1);
            pipe.Flush();
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Trace.WriteLine(e);
        }
    }

    /// <summary>Listens for a second start; <paramref name="show"/> runs (on a background thread) for each.</summary>
    public static void Listen(string name, Action show)
    {
        var stop = s_listening = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(stop.Token);
                    var one = new byte[1];
                    if (await server.ReadAsync(one, stop.Token) > 0)
                    {
                        show();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine(e);
                    await Task.Delay(1000, CancellationToken.None);
                }
            }
        });
    }

    /// <summary>Lets go (the program ends, or a test is done).</summary>
    public static void Release()
    {
        s_listening?.Cancel();
        s_listening = null;
        try
        {
            s_mutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released on another thread already.
        }

        s_mutex?.Dispose();
        s_mutex = null;
    }
}
