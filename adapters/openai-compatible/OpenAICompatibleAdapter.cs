using System.Net;
using System.Net.Sockets;
using DeskMate.Application.Providers;
using DeskMate.Domain;

namespace DeskMate.Providers.OpenAICompatible;

public sealed class OpenAICompatibleAdapter : IModelProtocolAdapter
{
    public const string ProtocolId = "openai-compatible-chat";
    private const string ProviderId = "openai-compatible";
    private const string CompletionsPath = "/chat/completions";
    internal static readonly Uri OpenAIOrigin = new("https://api.openai.com");
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(2);

    public string AdapterId => ProtocolId;
    // DeskMate uses this flag to route capture and prompts to its real session client.
    public bool IsLive => true;
    public bool SupportsLiveAudio => false;
    public bool SupportsScreenFrames => true;
    public bool SupportsExtendedThinking => true;

    public bool CanHandle(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        FindModel(provider, model) is not null && GetEndpoint(provider) is not null;

    internal static ModelCatalogEntry? FindModel(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        provider.ProtocolAdapter == ProtocolId && model.ProviderId == provider.Id
            ? provider.Models.FirstOrDefault(entry => entry.Id == model.Id &&
                ModelPath(entry) == ModelPath(model) && !string.IsNullOrWhiteSpace(ModelPath(entry)))
            : null;

    internal static string ModelPath(ModelCatalogEntry model) => model.ApiModelPath ?? model.Id;

    internal static Uri? GetEndpoint(ProviderCatalogEntry provider)
    {
        if (!Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var approved) ||
            !ProviderEndpointPolicy.HasOrigin(approved) || approved.Query.Length != 0 || approved.Fragment.Length != 0 ||
            approved.Scheme != Uri.UriSchemeHttps || !ProviderEndpointPolicy.IsPublicHost(approved) ||
            ProviderEndpointPolicy.IsPlaceholderHost(approved))
        {
            return null;
        }

        var path = approved.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith(CompletionsPath, StringComparison.Ordinal))
        {
            path += CompletionsPath;
        }

        var endpoint = new Uri(approved.GetLeftPart(UriPartial.Authority) + path);
        if (StringComparer.OrdinalIgnoreCase.Equals(provider.Id, ProviderId) &&
            (!ProviderEndpointPolicy.IsSameOrigin(OpenAIOrigin, endpoint) ||
             endpoint.AbsolutePath != "/v1" + CompletionsPath))
        {
            return null;
        }

        return provider.Auth is { Mode: ProviderAuthMode.BearerHeader, HeaderOrParamName: null } auth &&
            auth.CanSendCredential(provider.Id, approved, endpoint) ? endpoint : null;
    }

    internal static Uri GetModelEndpoint(Uri completionsEndpoint, string modelId) =>
        new(completionsEndpoint.AbsoluteUri[..^CompletionsPath.Length] + "/models/" + Uri.EscapeDataString(modelId));

    public IModelSessionClient CreateSessionClient() => new OpenAICompatibleSessionClient(
        new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // Keep OS TLS validation and check the resolved address before opening a socket.
            ConnectCallback = ConnectEndpointAsync
        }) { Timeout = TurnTimeout }, TurnTimeout);

    private static async ValueTask<Stream> ConnectEndpointAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var target = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(target.Host.Trim('[', ']'), cancellationToken)
            .ConfigureAwait(false);
        foreach (var address in addresses.Where(ProviderEndpointPolicy.IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, target.Port, cancellationToken).ConfigureAwait(false);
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

        throw new HttpRequestException("The provider could not be reached at an approved address.");
    }
}
