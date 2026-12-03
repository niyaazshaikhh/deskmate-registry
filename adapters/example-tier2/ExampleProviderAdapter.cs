using System.Runtime.CompilerServices;
using DeskMate.Application.Providers;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Adapters.ExampleTier2;

/// <summary>
/// Minimal open-source Tier 2 adapter skeleton compiled solely against <c>DeskMate.Contracts</c>.
/// Loaded dynamically by DeskMate inside a collectible <c>AssemblyLoadContext</c>.
/// </summary>
public sealed class ExampleProviderAdapter : IModelProtocolAdapter
{
    public const string ProtocolId = "example-tier2-adapter";
    private static readonly Uri ApprovedEndpoint = new("https://api.example-tier2.deskmate.dev/v1");

    public string AdapterId => ProtocolId;
    public bool IsLive => false;
    public bool SupportsLiveAudio => false;
    public bool SupportsScreenFrames => true;
    public bool SupportsExtendedThinking => true;

    public bool CanHandle(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        StringComparer.OrdinalIgnoreCase.Equals(provider.ProtocolAdapter, ProtocolId) &&
        Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpointUri) &&
        ProviderEndpointPolicy.IsSameOrigin(ApprovedEndpoint, endpointUri) &&
        ProviderEndpointPolicy.IsPublicHost(endpointUri);

    public IModelSessionClient CreateSessionClient() => new ExampleSessionClient();

    private sealed class ExampleSessionClient : IModelSessionClient
    {
        private ModelInteractionStatus _status = ModelInteractionStatus.Idle;
        private bool _connected;

        public ModelInteractionStatus InteractionStatus => _status;

        public Task ConnectAsync(ModelSessionStartRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!Uri.TryCreate(request.Provider.Endpoint, UriKind.Absolute, out var endpointUri) ||
                request.Provider.Auth is not { } auth ||
                !auth.CanSendCredential(request.Provider.Id, ApprovedEndpoint, endpointUri))
            {
                throw new InvalidOperationException("Provider endpoint or credential binding rejected.");
            }

            _connected = true;
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, bool interruptActiveGeneration = false, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            return Task.CompletedTask;
        }

        public Task SendScreenFrameAsync(ReadOnlyMemory<byte> encodedImage, string mimeType, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendAudioChunkAsync(ReadOnlyMemory<byte> pcmBytes, string mimeType, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<ModelSessionEvent> ReceiveEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!_connected)
            {
                yield break;
            }

            _status = ModelInteractionStatus.InProgress;
            yield return new ModelInteractionStatusEvent(ModelInteractionStatus.InProgress);
            yield return new ModelTextDeltaEvent("Replace ExampleProviderAdapter with live HTTPS/WebSocket transport.");
            _status = ModelInteractionStatus.Idle;
            yield return new ModelInteractionStatusEvent(ModelInteractionStatus.Idle);
            yield return new ModelTurnCompletedEvent();
            await Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _connected = false;
            _status = ModelInteractionStatus.Idle;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _connected = false;
            return ValueTask.CompletedTask;
        }
    }
}
