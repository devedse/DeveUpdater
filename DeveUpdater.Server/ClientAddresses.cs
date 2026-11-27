using System.Net;

namespace DeveUpdater.Server;

/// <summary>
/// Where a request came from: the address that connected to the server, and the player's own address as the reverse
/// proxy reports it.
/// </summary>
/// <remarks>
/// <code>
/// player 84.1.2.3 ──► Cloudflare ──► cloudflared ──► NPMplus 10.88.50.3 ──► DeveUpdater
///                     CF-Connecting-IP: 84.1.2.3
///                     X-Forwarded-For:  84.1.2.3, 172.18.0.4
/// Direct = 10.88.50.3   Player = 84.1.2.3   ForwardedFor = "84.1.2.3, 172.18.0.4"
/// </code>
/// <para>The player's address is CF-Connecting-IP when Cloudflare is in front, otherwise the first entry of
/// X-Forwarded-For, otherwise X-Real-IP, otherwise the direct address. Proxy headers can be made up by anyone who
/// reaches the server directly, so the direct address is kept too.</para>
/// </remarks>
public sealed record ClientAddresses(string? Direct, string? Player, string? ForwardedFor)
{
    /// <summary>The key under which the addresses of a request are kept (read before any proxy header is applied).</summary>
    public const string ItemKey = "DeveUpdater.ClientAddresses";

    public static ClientAddresses From(HttpContext context)
    {
        string? direct = Text(context.Connection.RemoteIpAddress);
        string? forwarded = Header(context, "X-Forwarded-For");
        string? player = Address(Header(context, "CF-Connecting-IP"))
            ?? Address(forwarded?.Split(',')[0])
            ?? Address(Header(context, "X-Real-IP"))
            ?? direct;
        return new ClientAddresses(direct, player, forwarded);
    }

    /// <summary>The addresses of the current request, as recorded when it arrived.</summary>
    public static ClientAddresses Of(HttpContext context) => context.Items[ItemKey] as ClientAddresses ?? From(context);

    private static string? Header(HttpContext context, string name) => context.Request.Headers[name].ToString() is { Length: > 0 } v ? v.Trim() : null;

    /// <summary>A valid IP address in its usual form, or null ("[::1]:443" and "1.2.3.4:5678" lose the port).</summary>
    private static string? Address(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        if (IPEndPoint.TryParse(text, out var endpoint))
        {
            return Text(endpoint.Address);
        }

        return IPAddress.TryParse(text.Trim('[', ']'), out var ip) ? Text(ip) : null;
    }

    private static string? Text(IPAddress? ip) => ip == null ? null : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
}
