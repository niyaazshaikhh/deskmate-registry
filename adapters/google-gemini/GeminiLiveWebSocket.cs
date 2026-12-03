using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using DeskMate.Domain;

namespace DeskMate.Providers.GeminiLive;

public interface IGeminiLiveTransport : IDisposable
{
    Task ConnectAsync(string credential, CancellationToken cancellationToken);
    ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);
    ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
    Task CloseAsync(CancellationToken cancellationToken);
}

internal sealed class GeminiLiveWebSocket : IGeminiLiveTransport
{
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = ConnectPublicEndpointAsync
    });

    public async Task ConnectAsync(string credential, CancellationToken cancellationToken)
    {
        var uri = new UriBuilder(GeminiLiveBidiAdapter.Endpoint) { Query = "key=" + Uri.EscapeDataString(credential) }.Uri;
        _socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await _socket.ConnectAsync(uri, _http, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            throw _socket.HttpStatusCode switch
            {
                HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new GeminiLiveException("The provider rejected the connection. Check your API key and model access."),
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    new GeminiLiveException("The provider is busy or the account quota was reached. Try again later."),
                _ => new GeminiLiveException("Could not open a connection to the provider.")
            };
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) =>
        _socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken);

    public async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            throw _socket.CloseStatus switch
            {
                WebSocketCloseStatus.PolicyViolation or WebSocketCloseStatus.InvalidPayloadData =>
                    new GeminiLiveException("The provider rejected this session. Check your account and model access."),
                WebSocketCloseStatus.InternalServerError =>
                    new GeminiLiveException("The provider ended the session after a server error."),
                _ => new GeminiLiveException("The provider closed the live connection.")
            };
        }

        return result;
    }

    public Task CloseAsync(CancellationToken cancellationToken) =>
        _socket.State is WebSocketState.Open or WebSocketState.CloseReceived
            ? _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, cancellationToken)
            : Task.CompletedTask;

    public void Dispose()
    {
        _socket.Dispose();
        _http.Dispose();
    }

    private static async ValueTask<Stream> ConnectPublicEndpointAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var approved = GeminiLiveBidiAdapter.Endpoint;
        if (!StringComparer.OrdinalIgnoreCase.Equals(endpoint.Host, approved.IdnHost) || endpoint.Port != approved.Port)
        {
            throw new HttpRequestException("The connection target is not approved.");
        }

        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        foreach (var address in addresses.Where(ProviderEndpointPolicy.IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, endpoint.Port, cancellationToken).ConfigureAwait(false);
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

        throw new HttpRequestException("The provider could not be reached at a public address.");
    }
}

internal sealed class GeminiLiveException(string message) : Exception(message);
