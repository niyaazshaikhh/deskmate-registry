using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DeskMate.Application.Providers;
using DeskMate.Domain.Session;

namespace DeskMate.Providers.XaiGrokVoice;

internal sealed class XaiGrokVoiceSession(IXaiGrokVoiceTransport transport) : IModelSessionClient
{
    private const string Instructions = "You are DeskMate. Give concise, step-by-step guidance based on what the user " +
        "tells you. You cannot see their screen. Never ask for credentials.";
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _sendGate = new(1);
    private readonly ArrayBufferWriter<byte> _receiveBuffer = new(8192);
    private volatile string? _activeResponseId;
    private volatile ModelInteractionStatus _interactionStatus;
    private volatile bool _ready;
    private int _setupStarted;
    private int _disposed;

    public ModelInteractionStatus InteractionStatus => _interactionStatus;

    public async Task ConnectAsync(ModelSessionStartRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!XaiGrokVoiceAdapter.Accepts(request.Provider, request.Model))
        {
            throw new XaiGrokVoiceException(SessionFailureCode.ConnectionFailed, "The Grok Voice provider configuration is invalid.");
        }

        if (string.IsNullOrWhiteSpace(request.CredentialSecret))
        {
            throw new XaiGrokVoiceException(SessionFailureCode.CredentialRequired, "An xAI API key is required.");
        }

        var setup = CreateSetup(request);
        if (Interlocked.Exchange(ref _setupStarted, 1) != 0)
        {
            throw new InvalidOperationException("An Grok Voice client can only open one session.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SetupTimeout);
        try
        {
            await transport.ConnectAsync(XaiGrokVoiceAdapter.ModelEndpoint, request.CredentialSecret, timeout.Token).ConfigureAwait(false);
            await WaitForAsync("session.created", timeout.Token).ConfigureAwait(false);
            await SendEventAsync(setup, timeout.Token).ConfigureAwait(false);
            await WaitForAsync("session.updated", timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            _ready = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
            {
                throw new XaiGrokVoiceException(SessionFailureCode.ConnectionFailed, "xAI did not finish setting up the Grok Voice session in time.");
            }

            if (error is XaiGrokVoiceException { Code: SessionFailureCode.ConnectionFailed })
            {
                throw;
            }

            throw new XaiGrokVoiceException(SessionFailureCode.ConnectionFailed, "Could not complete the Grok Voice session setup.");
        }
        finally
        {
            if (!_ready)
            {
                await DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static Dictionary<string, object> CreateSetup(ModelSessionStartRequest request)
    {
        var voice = XaiGrokVoiceAdapter.ReadChoice(request, "voice", "eve");
        var webSearch = XaiGrokVoiceAdapter.ReadChoice(request, "webSearch", "Off") == "On";
        var settings = new Dictionary<string, object>
        {
            ["voice"] = voice,
            ["instructions"] = Instructions,
            // Grok Voice supports high and none. High is the model's available DeskMate reasoning level.
            ["reasoning"] = new Dictionary<string, string> { ["effort"] = "high" },
            ["turn_detection"] = new Dictionary<string, string> { ["type"] = "server_vad" },
            ["audio"] = new Dictionary<string, object>
            {
                ["input"] = new Dictionary<string, object>
                {
                    ["format"] = new Dictionary<string, object> { ["type"] = "audio/pcm", ["rate"] = 16000 }
                },
                ["output"] = new Dictionary<string, object>
                {
                    ["format"] = new Dictionary<string, object> { ["type"] = "audio/pcm", ["rate"] = 24000 }
                }
            }
        };
        if (webSearch)
        {
            settings["tools"] = new[] { new Dictionary<string, string> { ["type"] = "web_search" } };
        }

        return new Dictionary<string, object> { ["type"] = "session.update", ["session"] = settings };
    }

    private async Task WaitForAsync(string eventType, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var message = await ReadEventAsync(cancellationToken).ConfigureAwait(false);
            var type = ReadString(message.RootElement, "type");
            if (type == eventType)
            {
                return;
            }

            if (type == "error")
            {
                throw new XaiGrokVoiceException(SessionFailureCode.ConnectionFailed,
                    "xAI rejected Grok Voice setup. Check the API key and model access.");
            }
        }
    }

    public async Task SendTextAsync(string text, bool interruptActiveGeneration = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(text.Length, 4096);

        using var timeout = CreateSendTimeout(cancellationToken);
        await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            if (interruptActiveGeneration && _activeResponseId is not null)
            {
                await SendEventAsync(new Dictionary<string, object> { ["type"] = "response.cancel" }, timeout.Token)
                    .ConfigureAwait(false);
            }

            await SendEventAsync(new Dictionary<string, object>
            {
                ["type"] = "conversation.item.create",
                ["item"] = new Dictionary<string, object>
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = new[] { new Dictionary<string, string> { ["type"] = "input_text", ["text"] = text } }
                }
            }, timeout.Token).ConfigureAwait(false);
            await SendEventAsync(new Dictionary<string, object> { ["type"] = "response.create" }, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    // The DeskMate host can still forward frames for an audio-only session.
    public Task SendScreenFrameAsync(ReadOnlyMemory<byte> encodedImage, string mimeType,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task SendAudioChunkAsync(ReadOnlyMemory<byte> pcmBytes, string mimeType,
        CancellationToken cancellationToken = default)
    {
        if (mimeType != "audio/pcm;rate=16000" || pcmBytes.Length is 0 or > 3200 || (pcmBytes.Length & 1) != 0)
        {
            throw new ArgumentException("Expected up to 100 ms of 16 kHz, signed 16-bit mono PCM.", nameof(pcmBytes));
        }

        using var queueTimeout = CreateSendTimeout(cancellationToken);
        await _sendGate.WaitAsync(queueTimeout.Token).ConfigureAwait(false);
        try
        {
            EnsureReady();
            cancellationToken.ThrowIfCancellationRequested();
            // Muting drops pending chunks. An already started write completes with its own timeout.
            using var writeTimeout = new CancellationTokenSource(SendTimeout);
            await SendEventAsync(new Dictionary<string, object>
            {
                ["type"] = "input_audio_buffer.append",
                ["audio"] = pcmBytes
            }, writeTimeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async ValueTask SendEventAsync(Dictionary<string, object> payload, CancellationToken cancellationToken)
    {
        // Keep serialization limited to BCL types to avoid retaining the collectible adapter.
        payload["event_id"] = "event_" + Guid.NewGuid().ToString("N");
        try
        {
            await transport.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected, "Could not send data to Grok Voice.");
        }
    }

    public async IAsyncEnumerable<ModelSessionEvent> ReceiveEventsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (_ready && !cancellationToken.IsCancellationRequested)
        {
            List<ModelSessionEvent> events;
            try
            {
                using var message = await ReadEventAsync(cancellationToken).ConfigureAwait(false);
                events = TranslateEvents(message.RootElement, ReadString(message.RootElement, "type"));
            }
            catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                _ready = false;
                var safe = error as XaiGrokVoiceException;
                events = [new ModelSessionFaultEvent(safe?.Code ?? SessionFailureCode.ProviderDisconnected,
                    safe?.Message ?? "The Grok Voice session ended unexpectedly.", IsRecoverable: true)];
            }

            foreach (var item in events)
            {
                yield return item;
            }
        }
    }

    private List<ModelSessionEvent> TranslateEvents(JsonElement message, string? type)
    {
        var events = new List<ModelSessionEvent>();
        switch (type)
        {
            case "input_audio_buffer.speech_started":
                _activeResponseId = null;
                events.Add(new ModelTurnInterruptedEvent());
                SetStatus(ModelInteractionStatus.Listening, events);
                break;
            case "input_audio_buffer.speech_stopped":
                SetStatus(ModelInteractionStatus.InProgress, events);
                break;
            case "response.created":
                if (message.TryGetProperty("response", out var created))
                {
                    _activeResponseId = ReadString(created, "id");
                    SetStatus(ModelInteractionStatus.InProgress, events);
                }
                break;
            case "response.output_audio.delta" or "response.audio.delta" when IsActiveResponse(message):
                if (message.TryGetProperty("delta", out var audio) && audio.ValueKind == JsonValueKind.String &&
                    audio.TryGetBytesFromBase64(out var pcm) && pcm.Length > 0 && (pcm.Length & 1) == 0)
                {
                    SetStatus(ModelInteractionStatus.Speaking, events);
                    events.Add(new ModelAudioChunkEvent(pcm, SampleRateHz: 24000));
                }
                break;
            case "response.output_audio_transcript.delta" or "response.text.delta" or "response.output_text.delta" when IsActiveResponse(message):
                if (ReadString(message, "delta") is { Length: > 0 } text)
                {
                    SetStatus(ModelInteractionStatus.Speaking, events);
                    events.Add(new ModelTextDeltaEvent(text));
                }
                break;
            case "response.done" when message.TryGetProperty("response", out var done) && IsActiveResponse(done, "id"):
                _activeResponseId = null;
                var status = ReadString(done, "status");
                if (status == "failed")
                {
                    throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected, "xAI could not complete the Grok Voice response.");
                }

                SetStatus(ModelInteractionStatus.Idle, events);
                events.Add(status == "cancelled" ? new ModelTurnInterruptedEvent() : new ModelTurnCompletedEvent());
                break;
            case "error":
                // Provider error fields can echo request data.
                throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected,
                    "xAI reported a Grok Voice session error. Check model access and account limits.");
        }

        return events;
    }

    private bool IsActiveResponse(JsonElement message, string property = "response_id") =>
        _activeResponseId is { } active && StringComparer.Ordinal.Equals(active, ReadString(message, property));

    private async Task<JsonDocument> ReadEventAsync(CancellationToken cancellationToken)
    {
        _receiveBuffer.Clear();
        ValueWebSocketReceiveResult result;
        do
        {
            var remaining = MaxMessageBytes - _receiveBuffer.WrittenCount;
            if (remaining == 0)
            {
                throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected, "xAI sent an oversized Grok Voice event.");
            }

            var buffer = _receiveBuffer.GetMemory(Math.Min(8192, remaining));
            result = await transport.ReceiveAsync(buffer[..Math.Min(buffer.Length, remaining)], cancellationToken).ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text)
            {
                throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected,
                    "xAI closed the Grok Voice connection or sent an unexpected event format.");
            }

            _receiveBuffer.Advance(result.Count);
        }
        while (!result.EndOfMessage);

        return JsonDocument.Parse(_receiveBuffer.WrittenMemory);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void SetStatus(ModelInteractionStatus status, List<ModelSessionEvent> events)
    {
        if (_interactionStatus != status)
        {
            _interactionStatus = status;
            events.Add(new ModelInteractionStatusEvent(status));
        }
    }

    private void EnsureReady()
    {
        if (!_ready)
        {
            throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected, "The Grok Voice session is not ready.");
        }
    }

    private static CancellationTokenSource CreateSendTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SendTimeout);
        return timeout;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _ready = false;
        if (_disposed != 0)
        {
            return;
        }

        using var timeout = CreateSendTimeout(cancellationToken);
        await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            await transport.CloseAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            throw new XaiGrokVoiceException(SessionFailureCode.ProviderDisconnected, "Could not close the Grok Voice session cleanly.");
        }
        finally
        {
            _interactionStatus = ModelInteractionStatus.Idle;
            _sendGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ready = false;
            _interactionStatus = ModelInteractionStatus.Idle;
            transport.Dispose();
            _sendGate.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
