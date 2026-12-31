using System.Net;
using System.Net.Sockets;
using HearthSearch.Core.Configuration;

namespace HearthSearch.Crawling;

public interface IDnsResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

public sealed class SystemDnsResolver : IDnsResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);
}

public sealed record DestinationValidationResult(bool IsAllowed, IPAddress[] Addresses, string? Reason = null);

public sealed class DestinationValidator
{
    private readonly HashSet<string> allowedInternalHosts;
    private readonly IDnsResolver dnsResolver;

    public DestinationValidator(CrawlingOptions options, IDnsResolver? dnsResolver = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        allowedInternalHosts = new HashSet<string>(
            options.AllowedInternalHosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()),
            StringComparer.OrdinalIgnoreCase);
        this.dnsResolver = dnsResolver ?? new SystemDnsResolver();
    }

    public async Task<DestinationValidationResult> ValidateAsync(Uri url, CancellationToken cancellationToken)
    {
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            return new DestinationValidationResult(false, [], "Only absolute http and https URLs are allowed.");
        }

        if (url.UserInfo.Length > 0)
        {
            return new DestinationValidationResult(false, [], "URLs containing credentials are not allowed.");
        }

        string host = url.IdnHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            return new DestinationValidationResult(false, [], "URL host is empty.");
        }

        bool internalAllowed = allowedInternalHosts.Contains(host);

        if (IPAddress.TryParse(host, out var literalAddress))
        {
            if (!internalAllowed && IsRestrictedAddress(literalAddress))
            {
                return new DestinationValidationResult(
                    false, [], $"Destination IP address {literalAddress} is restricted.");
            }

            return new DestinationValidationResult(true, [literalAddress]);
        }

        IPAddress[] resolved;
        try
        {
            resolved = await dnsResolver.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException exception)
        {
            return new DestinationValidationResult(
                false, [], $"Unable to resolve host '{host}': {exception.Message}");
        }

        if (resolved.Length == 0)
        {
            return new DestinationValidationResult(false, [], $"Host '{host}' resolved to no addresses.");
        }

        if (!internalAllowed)
        {
            foreach (var address in resolved)
            {
                if (IsRestrictedAddress(address))
                {
                    return new DestinationValidationResult(
                        false, [], $"Host '{host}' resolved to restricted address {address}.");
                }
            }
        }

        return new DestinationValidationResult(true, resolved);
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler.ConnectCallback"/> that validates resolved addresses
    /// at connection time to prevent DNS rebinding to private or loopback networks.
    /// </summary>
    public Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> CreateConnectCallback()
    {
        return async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            var validation = await ValidateAsync(
                new UriBuilder(Uri.UriSchemeHttp, host, context.DnsEndPoint.Port).Uri,
                cancellationToken).ConfigureAwait(false);

            if (!validation.IsAllowed)
            {
                throw new HttpRequestException(validation.Reason ?? "Destination blocked by crawl policy.");
            }

            Exception? lastError = null;
            foreach (var address in validation.Addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    socket.Dispose();
                    lastError = exception;
                }
            }

            throw lastError ?? new HttpRequestException($"Unable to connect to '{host}'.");
        };
    }

    public static bool IsRestrictedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.Broadcast) || address.Equals(IPAddress.None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true,                                            // 0.0.0.0/8 ("this" network)
                10 => true,                                           // 10.0.0.0/8 (RFC 1918)
                100 when bytes[1] is >= 64 and <= 127 => true,        // 100.64.0.0/10 (CGNAT)
                127 => true,                                          // 127.0.0.0/8 (loopback)
                169 when bytes[1] == 254 => true,                     // 169.254.0.0/16 (link-local)
                172 when bytes[1] is >= 16 and <= 31 => true,         // 172.16.0.0/12 (RFC 1918)
                192 when bytes[1] == 168 => true,                     // 192.168.0.0/16 (RFC 1918)
                >= 224 => true,                                       // multicast and reserved
                _ => false,
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }

            byte[] bytes = address.GetAddressBytes();
            // fc00::/7 (unique local addresses)
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return true;
            }
        }

        return false;
    }
}
