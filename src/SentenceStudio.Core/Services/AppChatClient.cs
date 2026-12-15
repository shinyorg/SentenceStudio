using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using SentenceStudio.Settings;

namespace SentenceStudio.Services;

/// <summary>
/// The app's <see cref="IChatClient"/>: an OpenAI(-compatible) client built from the key and endpoint in Settings,
/// rebuilt whenever they change. Throws <see cref="AiNotConfiguredException"/> until a key is entered.
/// </summary>
public class AppChatClient : IChatClient
{
    readonly ISettingsService settings;
    readonly AiTier tier;
    readonly Lock gate = new();
    IChatClient? inner;
    string? builtFor;

    public AppChatClient(ISettingsService settings, AiTier tier)
    {
        this.settings = settings;
        this.tier = tier;
    }

    public AiTier Tier => this.tier;

    IChatClient Inner
    {
        get
        {
            var s = this.settings.Current;
            if (!s.HasAi)
                throw new AiNotConfiguredException();

            var model = this.tier == AiTier.Reasoning ? s.ReasoningModel : s.FastModel;
            var signature = $"{s.OpenAiApiKey}|{s.OpenAiEndpoint}|{model}";
            lock (this.gate)
            {
                if (this.inner == null || this.builtFor != signature)
                {
                    var options = new OpenAIClientOptions();
                    if (!String.IsNullOrWhiteSpace(s.OpenAiEndpoint))
                        options.Endpoint = new Uri(s.OpenAiEndpoint);

                    var key = String.IsNullOrWhiteSpace(s.OpenAiApiKey) ? "none" : s.OpenAiApiKey;
                    this.inner = new OpenAIClient(new ApiKeyCredential(key), options)
                        .GetChatClient(model)
                        .AsIChatClient();
                    this.builtFor = signature;
                }
                return this.inner;
            }
        }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => this.Inner.GetResponseAsync(messages, options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => this.Inner.GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType.IsInstanceOfType(this) ? this : this.inner?.GetService(serviceType, serviceKey);

    public void Dispose() => this.inner?.Dispose();
}

public class AiNotConfiguredException() : InvalidOperationException("AI isn't set up yet. Add an OpenAI API key (or an OpenAI-compatible endpoint) in Settings.");
