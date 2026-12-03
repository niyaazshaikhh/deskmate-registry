using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.OpenAiRealtime;

internal interface IOpenAiRealtimeTransport : IDisposable
{
    Task ConnectAsync(Uri endpoint, string credential, CancellationToken cancellationToken);
    ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);
    ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
    Task CloseAsync(CancellationToken cancellationToken);
}

internal sealed class OpenAiRealtimeWebSocket : IOpenAiRealtimeTransport
{
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = ConnectPublicAsync
    });

    public async Task ConnectAsync(Uri endpoint, string credential, CancellationToken cancellationToken)
    {
        _socket.Options.CollectHttpResponseDetails = true;
        _socket.Options.SetRequestHeader("Authorization", "Bearer " + credential);
        try
        {
            await _socket.ConnectAsync(endpoint, _http, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException) when (!cancellationToken.IsCancellationRequested)
        {
            var message = _socket.HttpStatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    "OpenAI rejected the API key or access to this Realtime model.",
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    "OpenAI is busy or the account quota was reached.",
                _ => "Could not open the OpenAI Realtime WebSocket connection."
            };
            throw new OpenAiRealtimeException(SessionFailureCode.ConnectionFailed, message);
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) =>
        _socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    public ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        _socket.ReceiveAsync(buffer, cancellationToken);

    public Task CloseAsync(CancellationToken cancellationToken) =>
        _socket.State is WebSocketState.Open or WebSocketState.CloseReceived
            ? _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, cancellationToken)
            : Task.CompletedTask;

    public void Dispose()
    {
        _socket.Dispose();
        _http.Dispose();
    }

    private static async ValueTask<Stream> ConnectPublicAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var approved = OpenAiRealtimeAdapter.Endpoint;
        var destination = context.DnsEndPoint;
        if (!StringComparer.OrdinalIgnoreCase.Equals(destination.Host, approved.IdnHost) ||
            destination.Port != approved.Port)
        {
            throw new HttpRequestException("The connection target is not approved.");
        }

        var addresses = await Dns.GetHostAddressesAsync(destination.Host, cancellationToken).ConfigureAwait(false);
        foreach (var address in addresses.Where(ProviderEndpointPolicy.IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, destination.Port, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("OpenAI could not be reached at a public address.");
    }
}
