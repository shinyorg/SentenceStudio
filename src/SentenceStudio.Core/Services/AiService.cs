using Shiny;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Messages;
using Shiny.Speech;
using TextToSpeechOptions = Shiny.Speech.TextToSpeechOptions;

namespace SentenceStudio.Services;

/// <summary>
/// The original's AI entry point, minus the API gateway: every call goes straight to the provider with the key
/// from Settings (<see cref="AppChatClient"/>), and speech synthesis goes through the engine picked in Settings.
/// </summary>
[Singleton(Type = typeof(IAiService))]
public class AiService(
    IChatClient fast,
    [FromKeyedServices(AiTierExtensions.ReasoningKey)] IChatClient reasoning,
    ITextToSpeechService tts,
    IConnectivityService connectivity,
    ILogger<AiService> logger
) : IAiService
{
    IChatClient Client(AiTier tier) => tier == AiTier.Reasoning ? reasoning : fast;

    public Task<T> SendPrompt<T>(string prompt, AiTier tier = AiTier.Fast, string? reasoningEffort = null)
        => this.SendPrompt<T>(prompt, CancellationToken.None, tier, reasoningEffort);

    public Task<T> SendPrompt<T>(string prompt, CancellationToken cancellationToken, AiTier tier = AiTier.Fast, string? reasoningEffort = null)
        => this.WhenOnline(nameof(SendPrompt), async () =>
        {
            if (!AiChatOptionsFactory.IsSupportedReasoningEffort(reasoningEffort))
                throw new ArgumentOutOfRangeException(nameof(reasoningEffort), "Reasoning effort must be one of: minimal, low, medium, high.");

            var response = await this.Client(tier).GetResponseAsync<T>(
                [new ChatMessage(ChatRole.User, prompt)],
                AiJson.Options,
                AiChatOptionsFactory.Create(reasoningEffort: reasoningEffort),
                cancellationToken: cancellationToken
            );
            return response.Result;
        });

    public Task<T> SendPromptWithInstructions<T>(string instructions, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return this.WhenOnline(nameof(SendPromptWithInstructions), async () =>
        {
            var response = await this.Client(AiTier.Fast).GetResponseAsync<T>(
                [new ChatMessage(ChatRole.User, message)],
                AiJson.Options,
                AiChatOptionsFactory.Create(instructions: instructions)
            );
            return response.Result;
        });
    }

    public async Task<string> SendImage(string imagePath, string prompt)
    {
        if (!connectivity.IsInternetAvailable)
        {
            WeakReferenceMessenger.Default.Send(new ConnectivityChangedMessage(false));
            return String.Empty;
        }

        try
        {
            var message = new ChatMessage(ChatRole.User, prompt);
            if (imagePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || imagePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var http = new HttpClient();
                var bytes = await http.GetByteArrayAsync(imagePath);
                var mediaType = imagePath.Contains(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                message.Contents.Add(new DataContent(bytes, mediaType));
            }
            else if (imagePath.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                message.Contents.Add(new DataContent(new Uri(imagePath), mediaType: "image/jpeg"));
            }
            else
            {
                var bytes = await File.ReadAllBytesAsync(imagePath);
                var mediaType = imagePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                message.Contents.Add(new DataContent(bytes, mediaType));
            }

            // vision/description grading is a reasoning task
            var response = await this.Client(AiTier.Reasoning).GetResponseAsync([message]);
            return response.Text;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error occurred in SendImage for path {ImagePath}", imagePath);
            return String.Empty;
        }
    }

    public async Task<Stream> TextToSpeechAsync(string text, string voice, float speed = 1.0f)
    {
        if (!connectivity.IsInternetAvailable)
        {
            WeakReferenceMessenger.Default.Send(new ConnectivityChangedMessage(false));
            return Stream.Null;
        }

        var options = new TextToSpeechOptions { SpeechRate = speed };
        if (!String.IsNullOrWhiteSpace(voice))
        {
            var voices = await tts.GetVoicesAsync();
            var match = voices.FirstOrDefault(x => String.Equals(x.Id, voice, StringComparison.OrdinalIgnoreCase) || String.Equals(x.Name, voice, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                options = new TextToSpeechOptions { SpeechRate = speed, Voice = match };
        }
        return await tts.SynthesizeToStreamAsync(text, options);
    }

    async Task<T> WhenOnline<T>(string operation, Func<Task<T>> send)
    {
        if (!connectivity.IsInternetAvailable)
        {
            logger.LogWarning("No internet connection available for AI prompt");
            WeakReferenceMessenger.Default.Send(new ConnectivityChangedMessage(false));
            return default!;
        }
        try
        {
            return await send();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error occurred in {Operation}", operation);
            throw;
        }
    }
}
