using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DeveUpdater.Core;

namespace DeveUpdater.Server;

/// <summary>
/// Dampf's way in: checks the Dampf password (DAMPF_PASSWORD) at sign-in, hands out its ticket, and checks the ticket
/// that comes with every list of games. A wrong password costs a second, and an address that keeps guessing is told
/// to wait (<see cref="MaxWrongTries"/> per <see cref="Window"/>).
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

    /// <summary>Checks <paramref name="password"/> for a sign-in from <paramref name="address"/>.</summary>
    public async Task<(Outcome Outcome, string? Ticket)> SignInAsync(string password, string address, CancellationToken token)
    {
        if (options.DampfPassword is not { } right)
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
            return (Outcome.Signed, Dampf.TicketFor(right));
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

    /// <summary>Whether the request carries "Authorization: Bearer {ticket}" with the ticket of the current Dampf password.</summary>
    public bool IsSignedIn(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        return options.DampfPassword is { } password
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && SameText(header[7..].Trim(), Dampf.TicketFor(password));
    }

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
