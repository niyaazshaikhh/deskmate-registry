using DeskMate.Application.Providers;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.XaiGrokVoice;

public sealed class XaiGrokVoiceAdapter : IModelProtocolAdapter
{
    public const string ProtocolId = "xai-grok-voice-ws";
    private const string ProviderId = "xai-grok-voice";
    private const string ModelId = "grok-voice-latest";
    internal static readonly Uri Endpoint = new("wss://api.x.ai/v1/realtime");
    internal static readonly Uri ModelEndpoint = new(Endpoint.AbsoluteUri + "?model=" + ModelId);

    public string AdapterId => ProtocolId;
    public bool IsLive => true;
    public bool SupportsLiveAudio => true;
    public bool SupportsScreenFrames => false;
    public bool SupportsExtendedThinking => true;

    public bool CanHandle(ProviderCatalogEntry provider, ModelCatalogEntry model) => Accepts(provider, model);

    internal static bool Accepts(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        provider.Id == ProviderId && provider.ProtocolAdapter == ProtocolId &&
        model.Id == ModelId && model.ProviderId == ProviderId &&
        provider.Models.Any(entry => entry.Id == ModelId) &&
        Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint) &&
        StringComparer.Ordinal.Equals(endpoint.AbsoluteUri, Endpoint.AbsoluteUri) &&
        provider.Auth is { Mode: ProviderAuthMode.BearerHeader, HeaderOrParamName: null } auth &&
        auth.CanSendCredential(ProviderId, Endpoint, ModelEndpoint);

    public IModelSessionClient CreateSessionClient() => new XaiGrokVoiceSession(new XaiGrokVoiceWebSocket());

    internal static string ReadChoice(ModelSessionStartRequest request, string key, string fallback)
    {
        if (!request.ModelOptions.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var definition = ModelOptionSecurity.FindDefinition(request.Model, key);
        if (definition is { Kind: ModelSettingKind.Choice } &&
            ModelOptionSecurity.TryNormalizeValue(definition, value, out var normalized) &&
            normalized is not null)
        {
            return normalized;
        }

        throw new XaiGrokVoiceException(SessionFailureCode.ConnectionFailed,
            $"Choose a supported Grok Voice {definition?.Label.ToLowerInvariant() ?? key}.");
    }
}

internal sealed class XaiGrokVoiceException(SessionFailureCode code, string message) : Exception(message)
{
    public SessionFailureCode Code { get; } = code;
}
