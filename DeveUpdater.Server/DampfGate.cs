using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DeveUpdater.Core;

namespace DeveUpdater.Server;

/// <summary>
/// Dampf's way in: checks the Dampf password (DAMPF_PASSWORD) at sign-in, hands out its ticket, and checks the ticket
/// that comes with every list of games. The password for hidden games (HIDDEN_GAMES_PASSWORD) works the same way, with
/// a ticket of its own that shows the hidden games too. A wrong password costs a second, and an address that keeps
/// guessing is told to wait (<see cref="MaxWrongTries"/> per <see cref="Window"/>, both passwords together).
/// </summary>
public sealed class DampfGate(ServerOptions options)
{
    /// <summary>Wrong passwords an address may try per <see cref="Window"/> before it is told to wait.</summary>
    public const int MaxWrongTries = 10;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _wrong = new(StringComparer.Ordinal);

    /// <summary>How long a wrong password waits before its answer (tests make it zero).</summary>
    public TimeSpan WrongPasswordDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Whether Dampf can sign in at all: the server has a Dampf password.</summary>
    public bool Enabled => options.DampfPassword != null;

    /// <summary>What a request may see of the games.</summary>
    public enum Access
    {
        /// <summary>No (valid) ticket: nothing.</summary>
        None,

        /// <summary>The Dampf password's ticket: every game except the hidden ones.</summary>
        Players,

        /// <summary>The ticket of the password for hidden games (or the admin): every game.</summary>
        AllGames,
    }

    public enum Outcome
    {
        /// <summary>The right password: here is the ticket.</summary>
        Signed,

        /// <summary>The server has no Dampf password, so nobody can sign in.</summary>
        NoPassword,

        /// <summary>Not the password.</summary>
        Wrong,

        /// <summary>Too many wrong passwords from this address lately: wait a minute.</summary>
        TooMany,
    }

    /// <summary>
    /// Checks <paramref name="password"/> for a sign-in from <paramref name="address"/>: the Dampf password, or with
    /// <paramref name="hiddenGames"/> the password for hidden games.
    /// </summary>
    public async Task<(Outcome Outcome, string? Ticket)> SignInAsync(string password, string address, CancellationToken token, bool hiddenGames = false)
    {
        if ((hiddenGames ? options.HiddenGamesPassword : options.DampfPassword) is not { } right)
        {
            return (Outcome.NoPassword, null);
        }

        var now = Clock.GetUtcNow();
        if (WrongTries(address, now) >= MaxWrongTries)
        {
            return (Outcome.TooMany, null);
        }

        if (SameText(password, right))
        {
            return (Outcome.Signed, hiddenGames ? Dampf.HiddenTicketFor(right) : Dampf.TicketFor(right));
        }

        NoteWrong(address, now);
        await Task.Delay(WrongPasswordDelay, token);
        return (Outcome.Wrong, null);
    }

    /// <summary>
    /// Whether <paramref name="path"/> is about a game: /api/apps/{name}/… (its info, builds, files, sessions) and
    /// /icon/{name}. Not: the list of games (/api/apps, which asks for the admin's password itself), and Dampf's own
    /// routes (its icon, its downloads, and the update the games' retired downloaders ask for, which is Dampf).
    /// </summary>
    public static bool IsGameRoute(PathString path)
    {
        // Routes match whatever the case (/API/Apps/…), so these do too.
        string[] parts = (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool Is(int i, string text) => parts.Length > i && parts[i].Equals(text, StringComparison.OrdinalIgnoreCase);
        if (Is(0, "icon"))
        {
            return parts.Length > 1 && !Is(1, Dampf.Name);
        }

        return Is(0, "api") && Is(1, "apps") && parts.Length > 2 && !Is(2, Dampf.Name)
            && !(Is(3, "downloader") || (Is(3, "downloaders") && parts.Length == 4));
    }

    /// <summary>
    /// The game a route of a game (see <see cref="IsGameRoute"/>) is about, as written in the path (maybe
    /// "{game}@{system}"); null for other routes.
    /// </summary>
    public static string? GameOf(PathString path)
    {
        if (!IsGameRoute(path))
        {
            return null;
        }

        string[] parts = (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts[0].Equals("icon", StringComparison.OrdinalIgnoreCase) ? parts[1] : parts[2];
    }

    /// <summary>
    /// What the request may see: "Authorization: Bearer {ticket}" with the ticket of the current Dampf password
    /// (<see cref="Access.Players"/>) or of the password for hidden games (<see cref="Access.AllGames"/>).
    /// </summary>
    public Access AccessOf(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Access.None;
        }

        string ticket = header[7..].Trim();
        return options.HiddenGamesPassword is { } hidden && SameText(ticket, Dampf.HiddenTicketFor(hidden)) ? Access.AllGames
            : options.DampfPassword is { } password && SameText(ticket, Dampf.TicketFor(password)) ? Access.Players
            : Access.None;
    }

    /// <summary>Whether the request carries the ticket of the Dampf password or of the password for hidden games.</summary>
    public bool IsSignedIn(HttpContext context) => AccessOf(context) != Access.None;

    /// <summary>Compares in constant time (hashes first, so the length does not show either).</summary>
    private static bool SameText(string given, string expected)
        => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

    private int WrongTries(string address, DateTimeOffset now)
    {
        if (!_wrong.TryGetValue(address, out var tries))
        {
            return 0;
        }

        lock (tries)
        {
            while (tries.Count > 0 && now - tries.Peek() > Window)
            {
                tries.Dequeue();
            }

            return tries.Count;
        }
    }

    private void NoteWrong(string address, DateTimeOffset now)
    {
        // Anyone can try, from many addresses: forget the ones that stopped guessing rather than grow forever.
        if (_wrong.Count > 10_000)
        {
            foreach (var (key, old) in _wrong)
            {
                lock (old)
                {
                    if (old.Count == 0 || now - old.Last() > Window)
                    {
                        _wrong.TryRemove(key, out _);
                    }
                }
            }
        }

        var tries = _wrong.GetOrAdd(address, _ => new Queue<DateTimeOffset>());
        lock (tries)
        {
            tries.Enqueue(now);
            while (tries.Count > MaxWrongTries)
            {
                tries.Dequeue();
            }
        }
    }
}
