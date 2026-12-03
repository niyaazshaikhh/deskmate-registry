using System.Text.RegularExpressions;
using DeskMate.Application.Providers;
using DeskMate.Domain;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.QwenOmniRealtime;

public sealed class QwenOmniRealtimeAdapter : IModelProtocolAdapter
{
    public const string ProtocolId = "qwen-omni-realtime-ws";
    private const string ProviderId = "qwen-omni-realtime";
    private const string PlusModel = "qwen3.5-omni-plus-realtime";
    private const string FlashModel = "qwen3.8-omni-flash-realtime";
    private const string RealtimePath = "/api-ws/v1/realtime";
    private static readonly Uri CatalogEndpoint = new("wss://dashscope-intl.aliyuncs.com" + RealtimePath);

    public string AdapterId => ProtocolId;
    public bool IsLive => true;
    public bool SupportsLiveAudio => true;
    public bool SupportsScreenFrames => true;
    public bool SupportsExtendedThinking => false;

    public bool CanHandle(ProviderCatalogEntry provider, ModelCatalogEntry model) => Accepts(provider, model);

    internal static bool Accepts(ProviderCatalogEntry provider, ModelCatalogEntry model) =>
        provider.Id == ProviderId && provider.ProtocolAdapter == ProtocolId &&
        model.Id is PlusModel or FlashModel && model.ProviderId == ProviderId &&
        provider.Models.Any(entry => entry.Id == model.Id) &&
        Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint) &&
        StringComparer.Ordinal.Equals(endpoint.AbsoluteUri, CatalogEndpoint.AbsoluteUri) &&
        provider.Auth is { Mode: ProviderAuthMode.BearerHeader, HeaderOrParamName: null } auth &&
        auth.CanSendCredential(ProviderId, CatalogEndpoint, endpoint);

    public IModelSessionClient CreateSessionClient() => new QwenOmniRealtimeSession(new QwenOmniRealtimeWebSocket());

    internal static (Uri Endpoint, string Voice) ResolveOptions(ModelSessionStartRequest request)
    {
        var region = ReadChoice(request, "region", "Singapore");
        var voice = ReadChoice(request, "voice", "Tina");
        var singapore = region switch
        {
            "Singapore" => true,
            "Beijing" => false,
            _ => throw new QwenOmniRealtimeException(SessionFailureCode.ConnectionFailed,
                "Choose Singapore or Beijing for the Model Studio region.", "region")
        };

        var host = singapore ? CatalogEndpoint.IdnHost : "dashscope.aliyuncs.com";
        if (request.Model.Id == FlashModel)
        {
            var workspaceId = request.ModelOptions.GetValueOrDefault("workspaceId");
            if (string.IsNullOrEmpty(workspaceId))
            {
                throw new QwenOmniRealtimeException(SessionFailureCode.ConnectionFailed,
                    "Enter the Model Studio workspace ID for Qwen 3.8 Omni Flash Realtime.", "workspaceId");
            }

            // A workspace ID becomes one DNS label, which also has a 63-character limit.
            if (!Regex.IsMatch(workspaceId, @"\A[a-zA-Z0-9-]{1,64}\z", RegexOptions.CultureInvariant) ||
                workspaceId.Length > 63 || workspaceId[0] == '-' || workspaceId[^1] == '-')
            {
                throw new QwenOmniRealtimeException(SessionFailureCode.ConnectionFailed,
                    "The Model Studio workspace ID must be a DNS label of up to 63 letters, digits, or hyphens.", "workspaceId");
            }

            var workspaceRegion = singapore ? "ap-southeast-1" : "cn-beijing";
            host = $"{workspaceId}.{workspaceRegion}.maas.aliyuncs.com";
        }

        // The destinations and model IDs are restricted to the routes reviewed for this adapter.
        var endpoint = new UriBuilder(Uri.UriSchemeWss, host)
        {
            Path = RealtimePath,
            Query = "model=" + request.Model.Id
        }.Uri;
        if (!StringComparer.OrdinalIgnoreCase.Equals(endpoint.IdnHost, host) ||
            !ProviderEndpointPolicy.IsPublicHost(endpoint))
        {
            throw new QwenOmniRealtimeException(SessionFailureCode.ConnectionFailed,
                "The Model Studio endpoint is invalid.");
        }

        return (endpoint, voice);
    }

    private static string ReadChoice(ModelSessionStartRequest request, string key, string fallback)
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

        throw new QwenOmniRealtimeException(SessionFailureCode.ConnectionFailed,
            $"Choose a supported Model Studio {key}.", key);
    }
}

internal sealed class QwenOmniRealtimeException(SessionFailureCode code, string message, string? settingKey = null)
    : Exception(message)
{
    public SessionFailureCode Code { get; } = code;
    public string? SettingKey { get; } = settingKey;
}
