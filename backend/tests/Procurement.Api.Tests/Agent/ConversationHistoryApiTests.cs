using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Infrastructure.Persistence;
using Procurement.Api.Tests.Identity;
using Procurement.Core.Domain.Entities;

namespace Procurement.Api.Tests.Agent;

public sealed class ConversationHistoryApiTests : IDisposable
{
    private readonly IdentityWorld _world = new();

    public void Dispose() => _world.Dispose();

    private static void ConfigureReadyModel(IdentityWorld world)
    {
        world.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = "A4 copy paper", Quantity = 1 };
        world.Model.Search = async (_, tools) =>
        {
            foreach (var category in (await tools.GetCategoriesAsync()).Data ?? [])
            {
                await tools.SearchProductsAsync(categoryId: category.Id, maxResults: 25);
            }
        };
        world.Model.Select = input => new SelectionDraft
        {
            SelectedProductIds = input.Candidates.Select(candidate => candidate.Id).Take(1).ToList(),
            Rationale = "It is the first eligible candidate.",
        };
    }

    [Fact]
    public async Task The_requester_can_create_reopen_and_page_a_persisted_agent_conversation()
    {
        ConfigureReadyModel(_world);
        using var requester = await _world.SignedInAsync("Requester");
        var (createdStatus, created) = await requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        Assert.Equal(HttpStatusCode.Created, createdStatus);
        var conversationId = created.GetProperty("id").GetString()!;

        var firstId = "message-000000000001";
        var firstRequest = new { message = "I need 1 A4 copy paper", industryCode = "general", conversationId, clientMessageId = firstId };
        var (runStatus, firstRun) = await requester.PostAsync("/api/procurement/runs", firstRequest);
        Assert.Equal(HttpStatusCode.OK, runStatus);
        Assert.Equal(conversationId, firstRun.GetProperty("conversationId").GetString());

        var (secondStatus, _) = await requester.PostAsync("/api/procurement/runs", new
        {
            message = "Show another option",
            industryCode = "general",
            conversationId,
            clientMessageId = "message-000000000002",
        });
        Assert.Equal(HttpStatusCode.OK, secondStatus);

        var (historyStatus, history) = await requester.GetAsync($"/api/assistant/conversations/{conversationId}?take=10");
        Assert.Equal(HttpStatusCode.OK, historyStatus);
        Assert.Equal("I need 1 A4 copy paper", history.GetProperty("conversation").GetProperty("title").GetString());
        var messages = history.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(4, messages.Length);
        Assert.Equal(["User", "Assistant", "User", "Assistant"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("agent", messages[1].GetProperty("source").GetString());
        Assert.Equal("ProposalReady", messages[1].GetProperty("run").GetProperty("status").GetString());
        Assert.True(messages.Zip(messages.Skip(1), (a, b) => a.GetProperty("id").GetInt32() < b.GetProperty("id").GetInt32()).All(x => x));
        Assert.False(history.GetProperty("hasMore").GetBoolean());

        var (pageStatus, firstPage) = await requester.GetAsync($"/api/assistant/conversations/{conversationId}?take=2");
        Assert.Equal(HttpStatusCode.OK, pageStatus);
        Assert.True(firstPage.GetProperty("hasMore").GetBoolean());
        var cursor = firstPage.GetProperty("nextBeforeMessageId").GetInt32();
        var (_, older) = await requester.GetAsync($"/api/assistant/conversations/{conversationId}?take=2&beforeMessageId={cursor}");
        Assert.Equal(["User", "Assistant"], older.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.False(older.GetProperty("hasMore").GetBoolean());

        await requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var (listStatus, list) = await requester.GetAsync("/api/assistant/conversations?take=1&skip=0");
        Assert.Equal(HttpStatusCode.OK, listStatus);
        Assert.Equal(1, list.GetProperty("conversations").GetArrayLength());
        Assert.True(list.GetProperty("hasMore").GetBoolean());
        var (_, listPage) = await requester.GetAsync("/api/assistant/conversations?take=1&skip=1");
        Assert.Equal(conversationId, listPage.GetProperty("conversations")[0].GetProperty("id").GetString());
        Assert.Equal(4, listPage.GetProperty("conversations")[0].GetProperty("messageCount").GetInt32());
    }

    [Fact]
    public async Task A_retried_agent_turn_returns_the_saved_response_without_duplicate_messages_or_recommendations()
    {
        ConfigureReadyModel(_world);
        using var requester = await _world.SignedInAsync("Requester");
        var (_, created) = await requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var conversationId = created.GetProperty("id").GetString()!;
        var request = new { message = "I need 1 A4 copy paper", industryCode = "general", conversationId, clientMessageId = "message-retry-000001" };

        var (firstStatus, first) = await requester.PostAsync("/api/procurement/runs", request);
        var recommendationCount = await _world.WithAsync(s => s.GetRequiredService<Procurement.Infrastructure.Persistence.ProcurementDbContext>().Recommendations.CountAsync());
        var (retryStatus, retry) = await requester.PostAsync("/api/procurement/runs", request);
        var history = (await requester.GetAsync($"/api/assistant/conversations/{conversationId}")).Json;
        var afterRetryRecommendationCount = await _world.WithAsync(s => s.GetRequiredService<Procurement.Infrastructure.Persistence.ProcurementDbContext>().Recommendations.CountAsync());

        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal(HttpStatusCode.OK, retryStatus);
        Assert.Equal(first.GetProperty("runId").GetString(), retry.GetProperty("runId").GetString());
        Assert.Equal(2, history.GetProperty("messages").GetArrayLength());
        Assert.Equal(recommendationCount, afterRetryRecommendationCount);
    }

    [Fact]
    public async Task An_unanswered_message_is_sent_again_under_the_id_the_history_gives_and_is_answered_once()
    {
        ConfigureReadyModel(_world);
        var work = _world.Model.Search;
        _world.Model.Search = (_, _) => throw new ProcurementModelException(ModelFailureKind.ProviderUnavailable, "The agent is not available now.");
        using var requester = await _world.SignedInAsync("Requester");
        var conversationId = (await requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" })).Json.GetProperty("id").GetString()!;
        Task<(HttpStatusCode Status, System.Text.Json.JsonElement Json)> Ask(string id) =>
            requester.PostAsync("/api/procurement/runs", new { message = "I need 1 A4 copy paper", industryCode = "general", conversationId, clientMessageId = id });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Ask("message-unanswered-01")).Status);

        var kept = (await requester.GetAsync($"/api/assistant/conversations/{conversationId}")).Json.GetProperty("messages").EnumerateArray().Single();
        _world.Model.Search = work;
        var (status, answer) = await Ask(kept.GetProperty("clientMessageId").GetString()!);
        var (_, same) = await Ask("message-unanswered-01");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(answer.GetProperty("runId").GetString(), same.GetProperty("runId").GetString());
        var messages = (await requester.GetAsync($"/api/assistant/conversations/{conversationId}")).Json.GetProperty("messages").EnumerateArray();
        Assert.Equal(["User", "Assistant"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(1, await _world.WithAsync(s => s.GetRequiredService<ProcurementDbContext>().Recommendations.CountAsync()));
    }

    [Fact]
    public async Task Conversation_and_message_apis_are_owned_by_the_signed_in_requester()
    {
        using var owner = await _world.SignedInAsync("Requester", "owner@example.test");
        using var stranger = await _world.SignedInAsync("Requester", "stranger@example.test");
        var (_, created) = await owner.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var id = created.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/assistant/conversations/{id}")).Status);
        Assert.Empty((await stranger.GetAsync("/api/assistant/conversations")).Json.GetProperty("conversations").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync("/api/procurement/runs", new
        {
            message = "I need 1 A4 copy paper",
            industryCode = "general",
            conversationId = id,
            clientMessageId = "message-cross-owner-001",
        })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/assistant/conversations/{id}/offline-turns", new
        {
            clientMessageId = "message-cross-owner-002",
            userMessage = "hello",
            assistantMessage = "offline",
        })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await stranger.SendAsync(HttpMethod.Delete, "/api/assistant/conversations")).Status);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/api/assistant/conversations/{id}")).Status);
    }

    [Fact]
    public async Task Offline_turns_are_saved_once_and_a_reused_id_with_different_content_is_rejected()
    {
        using var requester = await _world.SignedInAsync("Requester");
        var (_, created) = await requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var id = created.GetProperty("id").GetString()!;
        var turn = new
        {
            clientMessageId = "offline-message-0001",
            userMessage = "paper",
            assistantMessage = "Catalogue-only demonstration.",
            matchedProductIds = new[] { 1 },
        };

        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/assistant/conversations/{id}/offline-turns", turn)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await requester.PostAsync($"/api/assistant/conversations/{id}/offline-turns", turn)).Status);
        var history = (await requester.GetAsync($"/api/assistant/conversations/{id}")).Json;
        var messages = history.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(2, messages.Length);
        Assert.Equal("offline-demo", messages[1].GetProperty("source").GetString());
        Assert.Equal(1, messages[1].GetProperty("matchedProductIds")[0].GetInt32());

        Assert.Equal(HttpStatusCode.Conflict, (await requester.PostAsync($"/api/assistant/conversations/{id}/offline-turns", new
        {
            clientMessageId = turn.clientMessageId,
            userMessage = "different",
            assistantMessage = turn.assistantMessage,
            matchedProductIds = turn.matchedProductIds,
        })).Status);
    }

    [Fact]
    public async Task A_new_conversation_does_not_reuse_clarification_context_from_another_conversation()
    {
        _world.Model.Normalize = input => input.Message == "secret request"
            ? new NormalizedRequestDraft { ItemDescription = "secret item" }
            : new NormalizedRequestDraft { Quantity = 3 };
        using var requester = await _world.SignedInAsync("Requester");
        var (_, first) = await requester.PostAsync("/api/procurement/runs", new { message = "secret request", industryCode = "general" });
        var (_, secondConversation) = await requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var firstConversationId = first.GetProperty("conversationId").GetString();
        var secondConversationId = secondConversation.GetProperty("id").GetString();

        Assert.NotEqual(firstConversationId, secondConversationId);
        var (_, nextRun) = await requester.PostAsync("/api/procurement/runs", new
        {
            message = "3",
            industryCode = "general",
            conversationId = secondConversationId,
            clientMessageId = "message-isolation-0001",
        });

        Assert.Null(nextRun.GetProperty("normalizedRequest").GetProperty("itemDescription").GetString());
    }

    [Fact]
    public async Task Clearing_history_removes_only_owned_conversation_rows_and_messages()
    {
        ConfigureReadyModel(_world);
        using var owner = await _world.SignedInAsync("Requester", "owner@example.test");
        using var other = await _world.SignedInAsync("Requester", "other@example.test");
        var (_, ownerConversation) = await owner.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var (_, otherConversation) = await other.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var ownerId = ownerConversation.GetProperty("id").GetString();
        var otherId = otherConversation.GetProperty("id").GetString();
        await owner.PostAsync("/api/procurement/runs", new
        {
            message = "I need 1 A4 copy paper",
            industryCode = "general",
            conversationId = ownerId,
            clientMessageId = "message-delete-000001",
        });
        var before = await _world.WithAsync(async services =>
        {
            var db = services.GetRequiredService<Procurement.Infrastructure.Persistence.ProcurementDbContext>();
            return (await db.Recommendations.CountAsync(), await db.ChatMessages.CountAsync());
        });

        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, "/api/assistant/conversations")).Status);
        var after = await _world.WithAsync(async services =>
        {
            var db = services.GetRequiredService<Procurement.Infrastructure.Persistence.ProcurementDbContext>();
            return (await db.Recommendations.CountAsync(), await db.ChatMessages.CountAsync());
        });

        Assert.True(before.Item1 > 0);
        Assert.Equal((before.Item1, 0), after);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/assistant/conversations/{ownerId}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync($"/api/assistant/conversations/{otherId}")).Status);
    }

    [Fact]
    public async Task Deleting_one_conversation_removes_only_its_messages_and_is_owner_scoped()
    {
        using var owner = await _world.SignedInAsync("Requester", "owner@example.test");
        using var other = await _world.SignedInAsync("Requester", "other@example.test");
        var (_, selectedConversation) = await owner.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var (_, retainedConversation) = await owner.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var (_, otherConversation) = await other.PostAsync("/api/assistant/conversations", new { industryCode = "general" });
        var selectedId = selectedConversation.GetProperty("id").GetString()!;
        var retainedId = retainedConversation.GetProperty("id").GetString()!;
        var otherId = otherConversation.GetProperty("id").GetString()!;

        await owner.PostAsync($"/api/assistant/conversations/{selectedId}/offline-turns", new
        {
            clientMessageId = "delete-selected-0001",
            userMessage = "selected question",
            assistantMessage = "selected answer",
        });
        await owner.PostAsync($"/api/assistant/conversations/{retainedId}/offline-turns", new
        {
            clientMessageId = "delete-retained-0001",
            userMessage = "retained question",
            assistantMessage = "retained answer",
        });

        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(HttpMethod.Delete, $"/api/assistant/conversations/{selectedId}")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(HttpMethod.Delete, $"/api/assistant/conversations/{selectedId}")).Status);

        var ownerHistory = (await owner.GetAsync("/api/assistant/conversations")).Json.GetProperty("conversations").EnumerateArray().ToArray();
        var retainedHistory = (await owner.GetAsync($"/api/assistant/conversations/{retainedId}")).Json.GetProperty("messages").EnumerateArray().ToArray();
        var counts = await _world.WithAsync(async services =>
        {
            var db = services.GetRequiredService<Procurement.Infrastructure.Persistence.ProcurementDbContext>();
            return (
                await db.AssistantConversations.CountAsync(c => c.Id == selectedId),
                await db.ChatMessages.CountAsync(m => m.ConversationId == selectedId),
                await db.AssistantConversations.CountAsync(c => c.Id == retainedId),
                await db.ChatMessages.CountAsync(m => m.ConversationId == retainedId));
        });

        Assert.Equal([retainedId], ownerHistory.Select(c => c.GetProperty("id").GetString()));
        Assert.Equal(2, retainedHistory.Length);
        Assert.Equal((0, 0, 1, 2), counts);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync($"/api/assistant/conversations/{otherId}")).Status);
    }

    [Fact]
    public async Task An_unanswered_question_is_continued_after_a_restart_only_by_its_owner_and_only_in_its_own_chat()
    {
        static NormalizedRequestDraft Understand(NormalizationInput input) => input.Message == "7"
            ? new NormalizedRequestDraft { Quantity = 7 }
            : new NormalizedRequestDraft { ItemDescription = "stapler" };
        _world.Model.Normalize = Understand;
        string conversationId;
        using (var owner = await _world.SignedInAsync("Requester", "owner@example.test"))
        {
            var (_, asked) = await owner.PostAsync("/api/procurement/runs", new { message = "I need staplers", industryCode = "general" });
            Assert.Equal("ClarificationNeeded", asked.GetProperty("status").GetString());
            conversationId = asked.GetProperty("conversationId").GetString()!;
        }

        await _world.AddAsync("Requester", "stranger@example.test");
        using var restarted = new IdentityWorld { Folder = _world.Folder, SharesFolder = true }; // nothing in memory, the same files
        restarted.Model.Normalize = Understand;
        foreach (var (email, password) in _world.Passwords)
        {
            restarted.Passwords[email] = password;
        }

        using var stranger = restarted.Open();
        await stranger.SignInAsync("stranger@example.test");
        using var again = restarted.Open();
        await again.SignInAsync("owner@example.test");

        var refused = await stranger.PostAsync("/api/procurement/runs", new { message = "7", industryCode = "general", conversationId });
        var (_, elsewhere) = await again.PostAsync("/api/procurement/runs", new { message = "7", industryCode = "general" });
        var (status, continued) = await again.PostAsync("/api/procurement/runs", new { message = "7", industryCode = "general", conversationId });

        Assert.Equal(HttpStatusCode.NotFound, refused.Status);
        Assert.Null(elsewhere.GetProperty("normalizedRequest").GetProperty("itemDescription").GetString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotEqual("ClarificationNeeded", continued.GetProperty("status").GetString());
        Assert.Equal("stapler", continued.GetProperty("normalizedRequest").GetProperty("itemDescription").GetString());
        Assert.Equal(7, continued.GetProperty("normalizedRequest").GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task A_question_that_was_answered_is_not_continued_and_keeps_nothing_in_the_history()
    {
        ConfigureReadyModel(_world);
        using var requester = await _world.SignedInAsync("Requester");
        var (_, run) = await requester.PostAsync("/api/procurement/runs", new { message = "I need 1 A4 copy paper", industryCode = "general" });
        Assert.Equal("ProposalReady", run.GetProperty("status").GetString());
        var id = run.GetProperty("conversationId").GetString();
        _world.Model.Normalize = _ => new NormalizedRequestDraft { Quantity = 2 };

        var (_, next) = await requester.PostAsync("/api/procurement/runs", new { message = "2", industryCode = "general", conversationId = id });
        var saved = (await requester.GetAsync($"/api/assistant/conversations/{id}")).Json.GetProperty("messages")[1].GetProperty("run");

        Assert.Equal("ClarificationNeeded", next.GetProperty("status").GetString()); // a finished request is not carried on
        Assert.Equal(System.Text.Json.JsonValueKind.Null, saved.GetProperty("normalizedRequest").ValueKind);
    }

    [Fact]
    public async Task Migration_preserves_legacy_chat_messages_as_unowned_history()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ProcurementDbContext>().UseSqlite(connection).Options;
        await using var db = new ProcurementDbContext(options);
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync("20261227151449_AddOrderWorkflow");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"ChatMessages\" (\"ConversationId\", \"Role\", \"Content\", \"CreatedAtUtc\") VALUES ({ "legacy-conversation" }, { "User" }, { "legacy message" }, { DateTime.UtcNow })");
        await migrator.MigrateAsync();

        var migratedMessage = await db.ChatMessages.SingleAsync();
        var archivedConversation = await db.AssistantConversations.SingleAsync();
        Assert.Equal("legacy message", migratedMessage.Content);
        Assert.Equal("Archived conversation", archivedConversation.Title);
        Assert.Equal(string.Empty, archivedConversation.OwnerUserId);
        Assert.Null(archivedConversation.IndustryCode);
    }
}
