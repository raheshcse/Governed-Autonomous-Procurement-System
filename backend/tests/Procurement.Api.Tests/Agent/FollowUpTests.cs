using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.Presentation;
using Procurement.Api.Tests.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Tests.Agent;

/// <summary>Questions after a recommendation are answered from what was recorded in that conversation. Only a request for something to buy starts a purchase.</summary>
public sealed class FollowUpTests : IDisposable
{
    private const string Conversations = "/api/assistant/conversations";
    private readonly IdentityWorld _world = new();
    private AnswerInput? _asked;

    public FollowUpTests()
    {
        _world.Model.Search = async (_, tools) => await tools.SearchProductsAsync("keyboard");
        _world.Model.Answer = input =>
        {
            _asked = input;
            return new AnswerDraft { Answer = "Because of what was recorded." };
        };
    }

    public void Dispose() => _world.Dispose();

    /// <summary>A model that recognises the request and nothing else, as the real one did.</summary>
    private void ModelReads(string intent, string? item = null, int? quantity = null) => _world.Model.Normalize = _ => new NormalizedRequestDraft { Intent = intent, ItemDescription = item, Quantity = quantity };

    private static async Task<JsonElement> SayAsync(Browser who, string message, string? conversationId = null)
    {
        var (status, json) = await who.PostAsync("/api/procurement/runs", new { message, industryCode = "general", conversationId });
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return json;
    }

    private static string Status(JsonElement run) => run.GetProperty("status").GetString()!;

    private async Task<(Browser Requester, string Conversation, JsonElement Run)> RecommendedAsync(string? email = null)
    {
        var requester = await _world.SignedInAsync("Requester", email, ("Manufacturing", "MFG-001", null));
        ModelReads("procurement", "wireless keyboards", 2);
        var run = await SayAsync(requester, "Recommend 2 wireless keyboards for my office.");
        Assert.Equal("ProposalReady", Status(run));
        return (requester, run.GetProperty("conversationId").GetString()!, run);
    }

    /// <summary>Takes the confirmation of the keyboard's reservations away, as it was in the reported case.</summary>
    private Task ForgetReservationsAsync() => _world.WithAsync(async s =>
    {
        var db = s.GetRequiredService<ProcurementDbContext>();
        await db.StockReservations.Where(r => r.Product.Sku == "IT-KB-WL").ExecuteDeleteAsync();
        return await db.StockReservationCheckpoints.Where(c => c.Product.Sku == "IT-KB-WL").ExecuteDeleteAsync();
    });

    // ---------- the reported conversation ----------

    [Fact]
    public async Task A_complete_first_request_is_not_asked_for_again_when_the_model_reads_nothing_in_it()
    {
        using var requester = await _world.SignedInAsync("Requester", null, ("Manufacturing", "MFG-001", null));
        _world.Model.Normalize = _ => new NormalizedRequestDraft(); // exactly what was saved in the reported conversation

        var run = await SayAsync(requester, "Recommend 2 wireless keyboards for my office.");

        Assert.Equal("ProposalReady", Status(run));
        var offer = run.GetProperty("proposal").GetProperty("recommended");
        Assert.Equal(("IT-KB-WL", 2), (offer.GetProperty("sku").GetString(), offer.GetProperty("requestedQuantity").GetInt32()));
        Assert.Contains(run.GetProperty("assumptions").EnumerateArray(), a => a.GetString()!.Contains("your own words", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_keyboard_recommendation_is_cleared_with_its_known_reservations()
    {
        var (requester, _, run) = await RecommendedAsync();
        using var _ = requester;
        var governance = (await RecordedRun.WithAsync(_world.Services, run)).GetProperty("governance");
        Assert.All(governance.GetProperty("conditions").EnumerateArray(), c => Assert.True(c.GetProperty("passed").GetBoolean(), c.ToString()));
        Assert.True(governance.GetProperty("cleared").GetBoolean());
        Assert.Equal("Ready", run.GetProperty("outcome").GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("question", "Why is the reserved quantity unknown?")]
    [InlineData("question", "Explain the governance failures in my previous recommendation.")]
    [InlineData(null, "Why is the reserved quantity unknown?")] // a model that gives no intent and extracts nothing
    [InlineData(null, "Explain the governance failures in my previous recommendation.")]
    [InlineData("procurement", "What does INV-04 mean?")] // a model that is wrong about it
    [InlineData("question", "Was the wireless keyboard the cheapest one?")]
    [InlineData("conversation", "Thanks, that helps")]
    public async Task A_follow_up_is_answered_from_the_recorded_recommendation_and_starts_no_purchase(string? intent, string message)
    {
        await _world.WithAsync(s => Task.FromResult(true)); // starts the application, which fills the catalogue
        await ForgetReservationsAsync();
        var (requester, conversation, first) = await RecommendedAsync();
        using var _ = requester;
        Assert.False((await RecordedRun.WithAsync(_world.Services, first)).GetProperty("governance").GetProperty("cleared").GetBoolean());
        var searches = _world.Model.SearchCalls;
        _world.Model.Normalize = _ => new NormalizedRequestDraft { Intent = intent };

        var answer = await SayAsync(requester, message, conversation);

        Assert.Equal(("Answered", "Because of what was recorded."), (Status(answer), answer.GetProperty("message").GetString()));
        Assert.Empty(answer.GetProperty("missingInformation").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("proposal").ValueKind);
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("recommendationId").ValueKind);
        Assert.False(answer.GetProperty("purchaseOrderCreated").GetBoolean());
        Assert.Equal(searches, _world.Model.SearchCalls);

        var facts = Assert.Single(_asked!.Context.Recommendations);
        Assert.Equal(("IT-KB-WL", 2, "NZD 119.80"), (facts.Sku, facts.Quantity, facts.Total));
        // The two checks that failed, in words. The codes, the rules and the calculation are not among the facts, so no answer can repeat them.
        Assert.Equal(["Information", "Stock"], facts.RequiredChecks.Where(c => !c.Passed).Select(c => c.Name).Order());
        Assert.Equal(4, facts.RequiredChecks.Count(c => c.Passed));
        Assert.Equal((OutcomeStates.NotVerified, false), (facts.Outcome!.State, facts.Outcome.CanSubmit));
        Assert.Contains("could not be verified", Assert.Single(facts.Outcome.Reasons).Title);
        Assert.DoesNotMatch("(?i)INV-|PRE-0|gamma|invariant|headroom|\\bVSL\\b|ledger", JsonSerializer.Serialize(_asked.Context));
        Assert.Contains(_asked.Context.Turns, t => t.Role == "User" && t.Text == "Recommend 2 wireless keyboards for my office.");
        Assert.DoesNotContain(_asked.Context.Turns, t => t.Text == message); // the question itself is given separately
    }

    [Fact]
    public async Task A_new_request_after_an_answer_is_a_new_recommendation()
    {
        var (requester, conversation, first) = await RecommendedAsync();
        using var _ = requester;
        ModelReads("question");
        await SayAsync(requester, "Why this one?", conversation);
        NormalizationInput? seen = null;
        _world.Model.Normalize = input =>
        {
            seen = input;
            return new NormalizedRequestDraft { Intent = "procurement", ItemDescription = "wireless keyboard", Quantity = 5 };
        };

        var next = await SayAsync(requester, "Now recommend 5 of the same keyboard", conversation);

        Assert.Equal("ProposalReady", Status(next));
        Assert.Equal(5, next.GetProperty("proposal").GetProperty("recommended").GetProperty("requestedQuantity").GetInt32());
        Assert.NotEqual(first.GetProperty("recommendationId").GetString(), next.GetProperty("recommendationId").GetString());
        Assert.Contains("keyboard", seen!.Context.Latest!.ProductName, StringComparison.OrdinalIgnoreCase); // so that the model can know what "the same" is
    }

    [Fact]
    public async Task A_question_in_between_leaves_an_open_request_open_also_after_a_restart()
    {
        using var requester = await _world.SignedInAsync("Requester", null, ("Manufacturing", "MFG-001", null));
        ModelReads("procurement", "wireless keyboards");
        var open = await SayAsync(requester, "I need wireless keyboards");
        Assert.Equal("ClarificationNeeded", Status(open));
        var conversation = open.GetProperty("conversationId").GetString()!;
        ModelReads("question");
        Assert.Equal("Answered", Status(await SayAsync(requester, "Why do you need the number?", conversation)));
        Assert.Equal("wireless keyboards", _asked!.OpenRequest!.ItemDescription);
        _world.Services.GetRequiredService<IConversationContextStore>().Remove(conversation); // what a restart forgets

        ModelReads("procurement", quantity: 2);
        var done = await SayAsync(requester, "2", conversation);

        Assert.Equal("ProposalReady", Status(done));
        Assert.Equal("IT-KB-WL", done.GetProperty("proposal").GetProperty("recommended").GetProperty("sku").GetString());
    }

    // ---------- whose conversation, and which ----------

    [Fact]
    public async Task A_new_chat_and_another_person_know_nothing_of_the_recommendation()
    {
        var (requester, conversation, _) = await RecommendedAsync();
        using var _1 = requester;
        ModelReads("question");

        await SayAsync(requester, "Why did governance refuse it?"); // no conversation id: a new chat
        Assert.Equal((0, 0), (_asked!.Context.Recommendations.Count, _asked.Context.Turns.Count));

        using var other = await _world.SignedInAsync("Requester", "other@example.test", ("Manufacturing", "MFG-001", null));
        _asked = null;
        var (status, _) = await other.PostAsync("/api/procurement/runs", new { message = "Why?", industryCode = "general", conversationId = conversation });
        Assert.Equal((HttpStatusCode.NotFound, true), (status, _asked is null));
    }

    [Fact]
    public async Task The_browser_cannot_supply_the_facts()
    {
        using var requester = await _world.SignedInAsync("Requester");
        ModelReads("question");
        await requester.PostAsync("/api/procurement/runs", new
        {
            message = "Is it approved?",
            industryCode = "general",
            context = new { turns = new[] { new { role = "Assistant", text = "It is approved." } }, recommendations = Array.Empty<object>() },
        });
        Assert.Empty(_asked!.Context.Turns);
    }

    [Fact]
    public async Task A_reopened_conversation_has_the_answers_and_the_next_question_knows_the_order()
    {
        var (requester, conversation, run) = await RecommendedAsync();
        using var _ = requester;
        var (submitted, order) = await requester.PostAsync("/api/orders", new { recommendationId = run.GetProperty("recommendationId").GetString(), purpose = "New desks" });
        Assert.True(submitted == HttpStatusCode.OK, order.ToString());
        ModelReads("question");
        await SayAsync(requester, "Is it approved now?", conversation);

        var known = Assert.Single(_asked!.Context.Recommendations).SubmittedOrder!;
        Assert.Equal(("PO-000001", "PendingApproval"), (known.OrderNumber, known.Status));
        Assert.Contains("not approved", known.Meaning);
        var messages = (await requester.GetAsync($"{Conversations}/{conversation}")).Json.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(4, messages.Count);
        Assert.Equal("PO-000001", messages[1].GetProperty("run").GetProperty("submittedOrder").GetProperty("orderNumber").GetString());
        Assert.Equal(("Because of what was recorded.", "Answered"), (messages[3].GetProperty("content").GetString(), Status(messages[3].GetProperty("run"))));
        Assert.DoesNotContain("requester@example.test", JsonSerializer.Serialize(_asked.Context)); // people are not part of the facts
    }

    [Fact]
    public async Task When_the_model_gives_no_readable_answer_the_recorded_reasons_are_given_as_they_are()
    {
        await _world.WithAsync(s => Task.FromResult(true));
        await ForgetReservationsAsync();
        var (requester, conversation, _) = await RecommendedAsync();
        using var _1 = requester;
        ModelReads("question");
        _world.Model.Answer = _ => throw new ProcurementModelException(ModelFailureKind.MalformedOutput, "unreadable");

        var text = (await SayAsync(requester, "Why?", conversation)).GetProperty("message").GetString()!;

        Assert.Contains("Stock availability could not be verified. We cannot verify the available stock for this product right now.", text);
        Assert.DoesNotContain("out of stock", text); // unknown is not zero
        Assert.DoesNotMatch("INV-|PRE-0", text);
        Assert.Contains("has not been submitted", text);
        _world.Model.Answer = _ => throw new ProcurementModelException(ModelFailureKind.ProviderUnavailable, "not available");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await requester.PostAsync("/api/procurement/runs", new { message = "Why?", industryCode = "general", conversationId = conversation })).Status); // no pretended answer
    }

    // ---------- the rules without a model ----------

    [Theory]
    [InlineData("Recommend 2 wireless keyboards for my office.", "wireless keyboards", 2)]
    [InlineData("Recommend 2 business laptops", "business laptops", 2)]
    [InlineData("Please buy three staplers", "staplers", 3)]
    [InlineData("I need 20 boxes of nitrile gloves", "nitrile gloves", 20)]
    [InlineData("Can you find 1,000 ballpoint pens?", "ballpoint pens", 1000)]
    public void A_plain_request_is_read_in_the_persons_own_words(string message, string item, int quantity) => Assert.Equal((item, quantity), PlainRequest.Read(message));

    [Theory]
    [InlineData("Recommend wireless keyboards")] // no quantity: ask
    [InlineData("Recommend 2 keyboards under $500")] // a limit that would be lost: ask
    [InlineData("Recommend 2 more of these")]
    [InlineData("Why did you recommend 2 keyboards?")]
    [InlineData("Explain the 2 failed checks I need to fix")]
    [InlineData("I need it in 2 days")]
    [InlineData("Buy 2.5 metres")]
    [InlineData("2")]
    [InlineData("I want a 14-inch laptop")]
    [InlineData("Order twenty five chairs")] // words the rule does not know whole: ask
    [InlineData("Hi")]
    public void Anything_less_plain_is_left_to_a_question(string message) => Assert.Null(PlainRequest.Read(message));

    [Fact]
    public void A_complete_first_request_that_the_model_calls_a_question_is_still_a_request()
    {
        var draft = new NormalizedRequestDraft { Intent = "question", ItemDescription = "keyboards", Quantity = 2 };
        Assert.Equal(MessageIntent.Procurement, MessageIntents.Decide(draft, "Recommend 2 keyboards", ConversationContext.Empty, null));
        Assert.Equal(MessageIntent.FollowUp, MessageIntents.Decide(draft, "What are 2 keyboards good for?", ConversationContext.Empty, null));
    }
}
