using System.Net;
using System.Net.Http.Headers;

namespace Wisp.Core.Rendering;

/// <summary>
/// Downloads external images only when the user allowed it. No cookies, no referrer,
/// size and time limits, images only, nothing written to disk.
/// </summary>
public static class RemoteImageLoader
{
    const long MaxBytes = 5 * 1024 * 1024;
    const int MaxRedirects = 3;

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false, // redirects are followed by hand: every hop is checked again
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Mozilla", "5.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        return client;
    }

    public static async Task<byte[]?> LoadAsync(string url, CancellationToken ct)
    {
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;

        try
        {
            for (var redirects = 0; ; redirects++)
            {
                if (redirects > MaxRedirects || await IsForbiddenAsync(uri, ct)) return null;

                using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
                {
                    uri = new Uri(uri, next);
                    continue;
                }
                if (!response.IsSuccessStatusCode) return null;
                if (response.Content.Headers.ContentType?.MediaType is { } type && !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
                if (response.Content.Headers.ContentLength > MaxBytes) return null;

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > MaxBytes) return null;
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    static async Task<bool> IsForbiddenAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme is not ("http" or "https") || uri.IsLoopback || IsPrivateName(uri.Host)) return true;
        try
        {
            // A harmless-looking host name can resolve into the local network as well.
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            return addresses.Any(IsPrivateAddress);
        }
        catch (Exception)
        {
            return true; // does not resolve: not a real image host
        }
    }

    static bool IsPrivateName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var ip) && IsPrivateAddress(ip);

    static bool IsPrivateAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal) return true;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork && !ip.IsIPv4MappedToIPv6) return false;
        var b = ip.MapToIPv4().GetAddressBytes();
        return b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || b[0] == 0;
    }
}
