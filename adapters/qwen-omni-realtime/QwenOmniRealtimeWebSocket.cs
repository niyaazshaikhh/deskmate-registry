using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.QwenOmniRealtime;

internal interface IQwenOmniRealtimeTransport : IDisposable
{
    Task ConnectAsync(Uri endpoint, string credential, CancellationToken cancellationToken);
    ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);
    ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
    Task CloseAsync(CancellationToken cancellationToken);
}

internal sealed class QwenOmniRealtimeWebSocket : IQwenOmniRealtimeTransport
{
    private readonly ClientWebSocket _socket = new();
    private HttpMessageInvoker? _http;

    public async Task ConnectAsync(Uri endpoint, string credential, CancellationToken cancellationToken)
    {
        _http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = (context, token) => ConnectPublicAsync(endpoint, context.DnsEndPoint, token)
        });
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
                    "Model Studio rejected the API key or model access. Check the selected region and workspace.",
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    "Model Studio is busy or the account quota was reached.",
                _ => "Could not open the Model Studio WebSocket connection."
            };
            throw new QwenOmniRealtimeException(SessionFailureCode.ConnectionFailed, message);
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
        _http?.Dispose();
    }

    private static async ValueTask<Stream> ConnectPublicAsync(
        Uri approvedEndpoint, DnsEndPoint destination, CancellationToken cancellationToken)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(destination.Host, approvedEndpoint.IdnHost) ||
            destination.Port != approvedEndpoint.Port)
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

        throw new HttpRequestException("Model Studio could not be reached at a public address.");
    }
}
