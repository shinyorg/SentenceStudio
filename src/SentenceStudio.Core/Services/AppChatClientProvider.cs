using Microsoft.Extensions.AI;
using Shiny.AiConversation;

namespace SentenceStudio.Services;

/// <summary>Hands Shiny.AiConversation the app's chat client, so conversations follow the key in Settings.</summary>
public class AppChatClientProvider(IChatClient client) : IChatClientProvider
{
    public Task<IChatClient> GetChatClient(CancellationToken cancelToken = default) => Task.FromResult(client);
    public int? ContextWindow => 128_000;
}
