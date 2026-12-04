using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Haul.Core.Downloads;

/// <summary>
/// Connects like a browser does ("Happy Eyeballs", RFC 8305): a site often has several addresses and
/// some may be unreachable from a given network. Instead of waiting out a dead address, the next one
/// is tried in parallel after a short delay and the first connection wins. Addresses that failed are
/// tried last for a while.
/// </summary>
public static class FastConnect
{
    private static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RememberFailure = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<IPAddress, DateTime> FailedUntil = new();

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endPoint = context.DnsEndPoint;
        IPAddress[] addresses = IPAddress.TryParse(endPoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endPoint.Host, cancellationToken).ConfigureAwait(false);

        var socket = await ConnectAsync(addresses, endPoint.Port, cancellationToken).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    internal static async Task<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken cancellationToken)
    {
        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var ordered = Order(addresses);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attempts = new Dictionary<Task<Socket>, IPAddress>();
        Exception? lastError = null;
        var next = 0;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (next < ordered.Count)
                {
                    var address = ordered[next++];
                    attempts[ConnectOneAsync(address, port, race.Token)] = address;
                }

                if (attempts.Count == 0)
                {
                    throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
                }

                // Wait for an attempt to finish, or for the moment to start the next address.
                var waits = new List<Task>(attempts.Keys);
                if (next < ordered.Count)
                {
                    waits.Add(Task.Delay(AttemptDelay, race.Token));
                }

                var finished = await Task.WhenAny(waits).ConfigureAwait(false);
                if (finished is not Task<Socket> attempt)
                {
                    continue; // timer: start the next address alongside
                }

                var failedAddress = attempts[attempt];
                attempts.Remove(attempt);
                if (attempt.IsCompletedSuccessfully)
                {
                    FailedUntil.TryRemove(failedAddress, out _);
                    return attempt.Result;
                }

                lastError = attempt.Exception?.InnerException ?? lastError;
                if (!cancellationToken.IsCancellationRequested)
                {
                    FailedUntil[failedAddress] = DateTime.UtcNow + RememberFailure;
                }
            }
        }
        finally
        {
            // Stop the losers; close any that connect anyway.
            await race.CancelAsync().ConfigureAwait(false);
            foreach (var loser in attempts.Keys)
            {
                _ = loser.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        t.Result.Dispose();
                    }
                }, TaskScheduler.Default);
            }
        }
    }

    /// <summary>Alternates IPv6 and IPv4 (RFC 8305) and moves recently failed addresses to the end.</summary>
    private static List<IPAddress> Order(IReadOnlyList<IPAddress> addresses)
    {
        var now = DateTime.UtcNow;
        bool Bad(IPAddress a) => FailedUntil.TryGetValue(a, out var until) && until > now;

        var v6 = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6));
        var v4 = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily != AddressFamily.InterNetworkV6));
        var interleaved = new List<IPAddress>(addresses.Count);
        while (v6.Count > 0 || v4.Count > 0)
        {
            if (v6.Count > 0)
            {
                interleaved.Add(v6.Dequeue());
            }
            if (v4.Count > 0)
            {
                interleaved.Add(v4.Dequeue());
            }
        }

        return [.. interleaved.Where(a => !Bad(a)), .. interleaved.Where(Bad)];
    }

    private static async Task<Socket> ConnectOneAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
