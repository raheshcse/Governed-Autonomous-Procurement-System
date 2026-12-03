using Microsoft.Extensions.AI;

namespace Procurement.Api.Agent;

/// <summary>Creates the provider client from configuration. This is the one place that knows about OpenAI; swap it to change provider.</summary>
public static class ChatClientFactory
{
    public static IChatClient CreateOpenAi(string model, string apiKey) =>
        new OpenAI.Chat.ChatClient(model, apiKey).AsIChatClient();
}
