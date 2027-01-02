using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Agent;
using Procurement.Api.Presentation;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Conversations;

public interface IConversationHistoryService
{
    Task<ConversationSummaryResponse> CreateAsync(string ownerUserId, string? industryCode, CancellationToken cancellationToken);
    Task<ConversationListResponse> ListAsync(string ownerUserId, int take, int skip, CancellationToken cancellationToken);
    Task<ConversationHistoryResponse?> GetAsync(string ownerUserId, string conversationId, int take, int? beforeMessageId, CancellationToken cancellationToken);
    Task<ConversationTurnStart?> BeginAgentTurnAsync(string ownerUserId, string conversationId, string clientMessageId, string content, CancellationToken cancellationToken);
    /// <summary>What was said and recommended in this conversation before the given message, for a follow-up. Empty for somebody else's conversation.</summary>
    Task<ConversationContext> ContextAsync(string ownerUserId, string conversationId, string clientMessageId, CancellationToken cancellationToken);
    Task SaveAgentResponseAsync(string ownerUserId, string conversationId, string clientMessageId, ProcurementRunResponse response, string? costCentreCode, CancellationToken cancellationToken);
    /// <summary>What the requester gets of a run, measured against the catalogue as it is now.</summary>
    Task<RequesterRunView> PresentAsync(ProcurementRunResponse run, CancellationToken cancellationToken);
    Task<bool> SaveOfflineTurnAsync(string ownerUserId, string conversationId, SaveOfflineTurnRequest request, CancellationToken cancellationToken);
    Task<bool> DeleteAsync(string ownerUserId, string conversationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ClearAsync(string ownerUserId, CancellationToken cancellationToken);
}

/// <summary>Starts a turn. <paramref name="Unanswered"/> is the assistant's last answer when it was a clarification question that this message now answers.</summary>
public sealed record ConversationTurnStart(ProcurementRunResponse? CompletedResponse, ProcurementRunResponse? Unanswered = null);

/// <summary>Owns persistence and owner-scoped access to assistant conversations.</summary>
public sealed class ConversationHistoryService(ProcurementDbContext db, TimeProvider time) : IConversationHistoryService
{
    private const int ContextTurns = 8;
    private const int ContextTextLength = 600;
    private const int ContextMessages = 60;
    private const int ContextRecommendations = 3;
    private const string NewChatTitle = "New Chat";
    private const int TitleMaxLength = 120;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<ConversationSummaryResponse> CreateAsync(string ownerUserId, string? industryCode, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var conversation = new AssistantConversation
        {
            Id = Guid.NewGuid().ToString("N"),
            OwnerUserId = ownerUserId,
            Title = NewChatTitle,
            IndustryCode = industryCode,
            CreatedAtUtc = now,
            LastUpdatedAtUtc = now,
        };

        db.AssistantConversations.Add(conversation);
        await db.SaveChangesAsync(cancellationToken);
        return Summary(conversation, 0);
    }

    public async Task<ConversationListResponse> ListAsync(string ownerUserId, int take, int skip, CancellationToken cancellationToken)
    {
        var page = await db.AssistantConversations.AsNoTracking()
            .Where(c => c.OwnerUserId == ownerUserId)
            .OrderByDescending(c => c.LastUpdatedAtUtc)
            .ThenByDescending(c => c.Id)
            .Skip(skip)
            .Take(take + 1)
            .Select(c => new
            {
                c.Id,
                c.Title,
                c.IndustryCode,
                c.CreatedAtUtc,
                c.LastUpdatedAtUtc,
                MessageCount = db.ChatMessages.Count(m => m.ConversationId == c.Id),
            })
            .ToListAsync(cancellationToken);

        var hasMore = page.Count > take;
        var conversations = page.Take(take)
            .Select(c => new ConversationSummaryResponse(c.Id, c.Title, c.IndustryCode, Utc(c.CreatedAtUtc), Utc(c.LastUpdatedAtUtc), c.MessageCount))
            .ToList();
        return new ConversationListResponse(conversations, hasMore, skip + conversations.Count);
    }

    public async Task<ConversationHistoryResponse?> GetAsync(string ownerUserId, string conversationId, int take, int? beforeMessageId, CancellationToken cancellationToken)
    {
        var conversation = await db.AssistantConversations.AsNoTracking()
            .Where(c => c.OwnerUserId == ownerUserId && c.Id == conversationId)
            .Select(c => new
            {
                c.Id,
                c.Title,
                c.IndustryCode,
                c.CreatedAtUtc,
                c.LastUpdatedAtUtc,
                MessageCount = db.ChatMessages.Count(m => m.ConversationId == c.Id),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (conversation is null)
        {
            return null;
        }

        var messagesQuery = db.ChatMessages.AsNoTracking().Where(m => m.ConversationId == conversationId);
        if (beforeMessageId is { } before)
        {
            messagesQuery = messagesQuery.Where(m => m.Id < before);
        }

        var page = await messagesQuery.OrderByDescending(m => m.Id).Take(take + 1).ToListAsync(cancellationToken);
        var hasMore = page.Count > take;
        var shown = page.Take(take).Reverse().Select(m => (Message: m, Run: m.RunResponseJson is null ? null : Run(m.RunResponseJson))).ToList();
        var orders = await OrdersOfAsync(ownerUserId, shown.Select(m => m.Run).OfType<ProcurementRunResponse>(), cancellationToken);
        var offered = await StillOfferedAsync(shown.Select(m => m.Run).OfType<ProcurementRunResponse>(), cancellationToken);
        var messages = shown.Select(m => Message(m.Message, m.Run is null ? null : RequesterRunView.From(WithOrder(m.Run with { Message = m.Message.Content }, orders), offered(m.Run)))).ToList();
        int? nextBeforeMessageId = hasMore && messages.Count > 0 ? messages[0].Id : null;

        return new ConversationHistoryResponse(
            new ConversationSummaryResponse(conversation.Id, conversation.Title, conversation.IndustryCode, Utc(conversation.CreatedAtUtc), Utc(conversation.LastUpdatedAtUtc), conversation.MessageCount),
            messages,
            hasMore,
            nextBeforeMessageId);
    }

    public async Task<ConversationTurnStart?> BeginAgentTurnAsync(string ownerUserId, string conversationId, string clientMessageId, string content, CancellationToken cancellationToken)
    {
        var conversation = await db.AssistantConversations.SingleOrDefaultAsync(c => c.OwnerUserId == ownerUserId && c.Id == conversationId, cancellationToken);
        if (conversation is null)
        {
            return null;
        }

        var existingUser = await db.ChatMessages.SingleOrDefaultAsync(
            m => m.ConversationId == conversationId && m.ClientMessageId == clientMessageId && m.Role == ChatMessageRole.User,
            cancellationToken);
        if (existingUser is not null && !string.Equals(existingUser.Content, content, StringComparison.Ordinal))
        {
            throw new ConversationMessageConflictException("This message identifier has already been used for different content.");
        }

        var existingAssistant = await db.ChatMessages.SingleOrDefaultAsync(
            m => m.ConversationId == conversationId && m.ClientMessageId == clientMessageId && m.Role == ChatMessageRole.Assistant,
            cancellationToken);
        if (existingAssistant is not null)
        {
            if (existingUser is null || existingAssistant.RunResponseJson is null)
            {
                throw new ConversationMessageConflictException("This message identifier was already used for another turn.");
            }

            var answered = Run(existingAssistant.RunResponseJson);
            return new ConversationTurnStart(WithOrder(answered, await OrdersOfAsync(ownerUserId, [answered], cancellationToken)));
        }

        if (existingUser is null)
        {
            var now = time.GetUtcNow().UtcDateTime;
            db.ChatMessages.Add(new ChatMessage
            {
                ConversationId = conversationId,
                ClientMessageId = clientMessageId,
                Role = ChatMessageRole.User,
                Content = content,
                CreatedAtUtc = now,
            });
            UpdateConversation(conversation, content, now);
            await db.SaveChangesAsync(cancellationToken);
        }

        return new ConversationTurnStart(null, await UnansweredQuestionAsync(conversationId, cancellationToken));
    }

    /// <summary>
    /// The clarification question that is still open in this conversation, or null. Only the latest assistant message counts, so any later answer ends it, and it is deleted with
    /// the conversation. The caller has already checked that the conversation belongs to the person.
    /// </summary>
    private async Task<ProcurementRunResponse?> UnansweredQuestionAsync(string conversationId, CancellationToken cancellationToken)
    {
        await foreach (var latest in db.ChatMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.Role == ChatMessageRole.Assistant)
            .OrderByDescending(m => m.Id)
            .Select(m => m.RunResponseJson)
            .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var response = latest is null ? null : Run(latest);
            if (response is not { Status: RunStatus.Answered }) // a question in between leaves the request open
            {
                return response is { Status: RunStatus.ClarificationNeeded } ? response : null;
            }
        }

        return null;
    }

    public async Task<ConversationContext> ContextAsync(string ownerUserId, string conversationId, string clientMessageId, CancellationToken cancellationToken)
    {
        var saved = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.ClientMessageId != clientMessageId
                && db.AssistantConversations.Any(c => c.Id == conversationId && c.OwnerUserId == ownerUserId))
            .OrderByDescending(m => m.Id)
            .Take(ContextMessages)
            .ToListAsync(cancellationToken);
        saved.Reverse();
        var recommendations = saved.Where(m => m.RunResponseJson is not null).Select(m => Run(m.RunResponseJson!)).Where(r => r.Proposal is not null).TakeLast(ContextRecommendations).ToList();
        var orders = await OrdersOfAsync(ownerUserId, recommendations, cancellationToken);
        var offered = await StillOfferedAsync(recommendations, cancellationToken);
        return new ConversationContext(
            saved.TakeLast(ContextTurns).Select(m => Turn(m.Role, m.Content)).ToList(),
            recommendations.Select(r => RecommendationFactsBuilder.From(r, orders.GetValueOrDefault(r.RecommendationId ?? string.Empty), offered(r))).ToList());
    }

    /// <summary>An answer that was saved with internal names in it must not teach them to the next answer.</summary>
    private static ConversationTurn Turn(ChatMessageRole role, string content)
    {
        var text = role == ChatMessageRole.Assistant ? BusinessWords.WithoutInternalNames(content) : content;
        return new ConversationTurn(role.ToString(), text.Length <= ContextTextLength ? text : text[..ContextTextLength] + "…");
    }

    public async Task<RequesterRunView> PresentAsync(ProcurementRunResponse run, CancellationToken cancellationToken) =>
        RequesterRunView.From(run, (await StillOfferedAsync([run], cancellationToken))(run));

    /// <summary>Whether the catalogue still offers what these runs recommended. The runs themselves are history and stay as they are.</summary>
    private async Task<Func<ProcurementRunResponse, bool>> StillOfferedAsync(IEnumerable<ProcurementRunResponse> runs, CancellationToken cancellationToken)
    {
        var ids = runs.Select(r => r.Proposal?.Recommended.ProductId).OfType<int>().Distinct().ToList();
        var products = ids.Count == 0 ? [] : await db.Products.AsNoTracking().Include(p => p.Supplier).Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        return run => run.Proposal?.Recommended is not { } offer || RequesterRunView.StillOffered(products.GetValueOrDefault(offer.ProductId), offer.UnitPriceCents, offer.SupplierId);
    }

    /// <summary>The orders that this requester made from these recommendations, by recommendation id.</summary>
    private async Task<Dictionary<string, SubmittedOrderReference>> OrdersOfAsync(string ownerUserId, IEnumerable<ProcurementRunResponse> runs, CancellationToken cancellationToken)
    {
        var ids = runs.Select(r => r.RecommendationId).OfType<string>().Distinct().ToList();
        return ids.Count == 0
            ? []
            : await db.Orders.AsNoTracking()
                .Where(o => o.RequesterUserId == ownerUserId && o.RecommendationId != null && ids.Contains(o.RecommendationId))
                .ToDictionaryAsync(
                    o => o.RecommendationId!,
                    o => new SubmittedOrderReference(o.Id, o.OrderNumber, o.Status.ToString(), o.SubmittedAtUtc is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null),
                    cancellationToken);
    }

    private static ProcurementRunResponse Run(string json) =>
        JsonSerializer.Deserialize<ProcurementRunResponse>(json, JsonOptions) ?? throw new InvalidOperationException("The stored assistant response is invalid.");

    /// <summary>
    /// A saved recommendation as it stands now. The saved row is history and is not changed; whether an order was made from it is looked up each time it is read.
    /// </summary>
    private static ProcurementRunResponse WithOrder(ProcurementRunResponse run, IReadOnlyDictionary<string, SubmittedOrderReference> orders) =>
        run.RecommendationId is { } id && orders.TryGetValue(id, out var order)
            ? run with
            {
                SubmittedOrder = order,
                PurchaseOrderCreated = true,
                Message = WithoutOldEnding(run.Message),
                Notice = $"This recommendation was submitted as {order.OrderNumber}. One recommendation can become one order only. For another order, ask for a new recommendation.",
            }
            : run;

    private static string WithoutOldEnding(string message) =>
        new[] { RunNotices.RecommendationOnly, RunNotices.EarlierRecommendationOnly }.FirstOrDefault(end => message.EndsWith(end, StringComparison.Ordinal)) is { } found
            ? message[..^found.Length]
            : message;

    public async Task SaveAgentResponseAsync(string ownerUserId, string conversationId, string clientMessageId, ProcurementRunResponse response, string? costCentreCode, CancellationToken cancellationToken)
    {
        var conversation = await db.AssistantConversations.SingleOrDefaultAsync(c => c.OwnerUserId == ownerUserId && c.Id == conversationId, cancellationToken)
            ?? throw new InvalidOperationException("The conversation is no longer available.");

        var existingAssistant = await db.ChatMessages.SingleOrDefaultAsync(
            m => m.ConversationId == conversationId && m.ClientMessageId == clientMessageId && m.Role == ChatMessageRole.Assistant,
            cancellationToken);
        if (existingAssistant is not null)
        {
            return;
        }

        if (!await db.ChatMessages.AnyAsync(
                m => m.ConversationId == conversationId && m.ClientMessageId == clientMessageId && m.Role == ChatMessageRole.User,
                cancellationToken))
        {
            throw new InvalidOperationException("The user message was not saved before its assistant response.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        db.ChatMessages.Add(new ChatMessage
        {
            ConversationId = conversationId,
            ClientMessageId = clientMessageId,
            Role = ChatMessageRole.Assistant,
            Content = response.Message,
            RunResponseJson = JsonSerializer.Serialize(HistoryResponse(response), JsonOptions),
            CostCentreCode = string.IsNullOrWhiteSpace(costCentreCode) ? null : costCentreCode.Trim(),
            CreatedAtUtc = now,
        });
        conversation.LastUpdatedAtUtc = now;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> SaveOfflineTurnAsync(string ownerUserId, string conversationId, SaveOfflineTurnRequest request, CancellationToken cancellationToken)
    {
        var conversation = await db.AssistantConversations.SingleOrDefaultAsync(c => c.OwnerUserId == ownerUserId && c.Id == conversationId, cancellationToken);
        if (conversation is null)
        {
            return false;
        }

        var userContent = TextSanitizer.Clean(request.UserMessage, 2000)!;
        var assistantContent = TextSanitizer.Clean(request.AssistantMessage, 8000)!;
        var existingUser = await db.ChatMessages.SingleOrDefaultAsync(
            m => m.ConversationId == conversationId && m.ClientMessageId == request.ClientMessageId && m.Role == ChatMessageRole.User,
            cancellationToken);
        var existingAssistant = await db.ChatMessages.SingleOrDefaultAsync(
            m => m.ConversationId == conversationId && m.ClientMessageId == request.ClientMessageId && m.Role == ChatMessageRole.Assistant,
            cancellationToken);
        if (existingUser is not null || existingAssistant is not null)
        {
            if (existingUser?.Content == userContent
                && existingAssistant?.Content == assistantContent
                && existingAssistant.OfflineProductIdsJson == JsonSerializer.Serialize(request.MatchedProductIds))
            {
                return true;
            }

            throw new ConversationMessageConflictException("This message identifier has already been used for different content.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.ChatMessages.AddRange(
            new ChatMessage
            {
                ConversationId = conversationId,
                ClientMessageId = request.ClientMessageId,
                Role = ChatMessageRole.User,
                Content = userContent,
                CreatedAtUtc = now,
            },
            new ChatMessage
            {
                ConversationId = conversationId,
                ClientMessageId = request.ClientMessageId,
                Role = ChatMessageRole.Assistant,
                Content = assistantContent,
                OfflineProductIdsJson = JsonSerializer.Serialize(request.MatchedProductIds),
                CreatedAtUtc = now,
            });
        UpdateConversation(conversation, userContent, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<string>> ClearAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var ids = await db.AssistantConversations.AsNoTracking()
            .Where(c => c.OwnerUserId == ownerUserId)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);
        if (ids.Count > 0)
        {
            await db.AssistantConversations.Where(c => c.OwnerUserId == ownerUserId).ExecuteDeleteAsync(cancellationToken);
        }

        return ids;
    }

    public async Task<bool> DeleteAsync(string ownerUserId, string conversationId, CancellationToken cancellationToken) =>
        await db.AssistantConversations
            .Where(c => c.OwnerUserId == ownerUserId && c.Id == conversationId)
            .ExecuteDeleteAsync(cancellationToken) > 0;

    private static void UpdateConversation(AssistantConversation conversation, string firstMessage, DateTime now)
    {
        if (conversation.Title == NewChatTitle)
        {
            conversation.Title = TitleFrom(firstMessage);
        }

        conversation.LastUpdatedAtUtc = now;
    }

    private static string TitleFrom(string message)
    {
        var normalized = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= TitleMaxLength ? normalized : normalized[..(TitleMaxLength - 1)].TrimEnd() + "…";
    }

    private static ConversationSummaryResponse Summary(AssistantConversation conversation, int messageCount) =>
        new(conversation.Id, conversation.Title, conversation.IndustryCode, Utc(conversation.CreatedAtUtc), Utc(conversation.LastUpdatedAtUtc), messageCount);

    private static ProcurementRunResponse HistoryResponse(ProcurementRunResponse response) =>
        // What was understood so far is kept only while a question is open: it is needed to continue the request.
        response with { OriginalRequest = string.Empty, NormalizedRequest = response.Status == RunStatus.ClarificationNeeded ? response.NormalizedRequest : null, Plan = null };

    private static ConversationMessageResponse Message(ChatMessage message, RequesterRunView? run)
    {
        var productIds = message.OfflineProductIdsJson is null ? null : JsonSerializer.Deserialize<int[]>(message.OfflineProductIdsJson, JsonOptions);
        return new ConversationMessageResponse(
            message.Id,
            message.Role,
            run?.Message ?? message.Content,
            Utc(message.CreatedAtUtc),
            run is not null ? "agent" : productIds is not null ? "offline-demo" : null,
            run,
            message.CostCentreCode,
            productIds,
            message.ClientMessageId); // lets the page send an unanswered message again as the same message
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
