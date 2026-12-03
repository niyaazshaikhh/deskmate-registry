using DeskMate.Application.Providers;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.GeminiLive;

public sealed class GeminiLiveBidiAdapter : IModelProtocolAdapter
{
    public const string ProtocolId = "gemini-live-bidi";
    internal const string Gemini4LiveModel = "gemini-4-live";
    internal const string ExtendedModel = "gemini-3.8-live-extended-thinking";
    internal static readonly Uri Endpoint = new(
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent");
    private readonly Func<IGeminiLiveTransport> _createTransport;

    public GeminiLiveBidiAdapter() : this(static () => new GeminiLiveWebSocket()) { }

    public GeminiLiveBidiAdapter(Func<IGeminiLiveTransport> createTransport) =>
        _createTransport = createTransport ?? throw new ArgumentNullException(nameof(createTransport));

    public string AdapterId => ProtocolId;
    public bool IsLive => true;
    public bool SupportsLiveAudio => true;
    public bool SupportsScreenFrames => true;
    public bool SupportsExtendedThinking => true;

    public bool CanHandle(ProviderCatalogEntry provider, ModelCatalogEntry model) => Accepts(provider, model);

    internal static bool Accepts(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        provider.Id == "google-gemini" && provider.ProtocolAdapter == ProtocolId &&
        model.Id is Gemini4LiveModel or ExtendedModel or "gemini-3.8-live" &&
        model.ProviderId == provider.Id && provider.Models.Any(entry => entry.Id == model.Id) &&
        Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint) &&
        string.Equals(endpoint.AbsoluteUri, Endpoint.AbsoluteUri, StringComparison.Ordinal) &&
        provider.Auth is { Mode: ProviderAuthMode.QueryParam, HeaderOrParamName: "key" } auth &&
        auth.CanSendCredential(provider.Id, Endpoint, endpoint);

    public IModelSessionClient CreateSessionClient() => new GeminiLiveSessionClient(_createTransport());
}
