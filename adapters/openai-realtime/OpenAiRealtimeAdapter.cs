using DeskMate.Application.Providers;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.OpenAiRealtime;

public sealed class OpenAiRealtimeAdapter : IModelProtocolAdapter
{
    public const string ProtocolId = "openai-realtime-ws";
    private const string ProviderId = "openai-realtime";
    internal static readonly Uri Endpoint = new("wss://api.openai.com/v1/realtime");

    public string AdapterId => ProtocolId;
    public bool IsLive => true;
    public bool SupportsLiveAudio => true;
    public bool SupportsScreenFrames => true;
    public bool SupportsExtendedThinking => true;

    public bool CanHandle(ProviderCatalogEntry provider, ModelCatalogEntry model) => Accepts(provider, model);

    internal static bool Accepts(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        provider.Id == ProviderId && provider.ProtocolAdapter == ProtocolId &&
        model.Id is "gpt-realtime-2.1" or "gpt-realtime-2.1-mini" &&
        model.ProviderId == ProviderId && provider.Models.Any(entry => entry.Id == model.Id) &&
        Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint) &&
        StringComparer.Ordinal.Equals(endpoint.AbsoluteUri, Endpoint.AbsoluteUri) &&
        provider.Auth is { Mode: ProviderAuthMode.BearerHeader, HeaderOrParamName: null } auth &&
        auth.CanSendCredential(ProviderId, Endpoint, endpoint);

    public IModelSessionClient CreateSessionClient() =>
        new OpenAiRealtimeSession(new OpenAiRealtimeWebSocket(), TimeProvider.System);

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

        throw new OpenAiRealtimeException(SessionFailureCode.ConnectionFailed,
            $"Choose a supported OpenAI Realtime {definition?.Label.ToLowerInvariant() ?? key}.");
    }
}

internal sealed class OpenAiRealtimeException(SessionFailureCode code, string message) : Exception(message)
{
    public SessionFailureCode Code { get; } = code;
}
