using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TimeSloth.SignalWorker;

/// <summary>
/// Something listening on <c>PORT</c>, for a platform that only keeps a container
/// alive while a port answers (a Serverless Container). Off when <c>PORT</c> is unset
/// — under Aspire, or anywhere the worker runs as a plain process.
/// </summary>
/// <remarks>
/// It answers every connection with an empty <c>204</c> and closes it, so a TCP and
/// an HTTP probe both pass. It says nothing about the sweep on purpose: the sweep's
/// health is <c>SignalSweepState.LastSweptAt</c>, which the dashboard already reads
/// ("silence must not look like health"), and a liveness answer that claimed more
/// would get the container restarted mid-sweep for a slow query. Nothing is served,
/// so nothing needs guarding — and the container should be private regardless.
/// </remarks>
public sealed class ProbeListener(ILogger<ProbeListener> logger, int port) : BackgroundService
{
    private static readonly byte[] Response =
        Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(IPAddress.IPv6Any, port);
        listener.Server.DualMode = true;
        listener.Start();
        logger.LogInformation("Probe listener on port {Port}", port);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stoppingToken);
                try
                {
                    await client.GetStream().WriteAsync(Response, stoppingToken);
                }
                catch (IOException)
                {
                    // A TCP probe closes before reading; that is a pass, not an error.
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
        }
    }
}
