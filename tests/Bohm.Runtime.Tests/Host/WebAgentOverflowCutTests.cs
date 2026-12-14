using Bohm.Runtime.Host.Agent;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// The pages cut after the model refuses a request for length: the cut request must fit, although only the pages are cut
/// and the rest of the request (instructions, tools declared) is counted in the model's tokens but is not in the text.
/// </summary>
public sealed class WebAgentOverflowCutTests
{
    private const int Window = 32768;

    /// <summary>A model that counts <paramref name="fixedTokens"/> for what is not the pages, and <paramref name="perChar"/> tokens a page character.</summary>
    private static int Count(IReadOnlyList<ChatMessage> conversation, int fixedTokens, double perChar) =>
        fixedTokens + (int)Math.Ceiling(WebAgent.MaterialLength(conversation) * perChar);

    private static List<ChatMessage> Conversation(int pageLength) =>
    [
        new(ChatRole.User, "Summarize tab 1."),
        new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_page", new Dictionary<string, object?> { ["tab"] = "web-1" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c1", "Title: Long\n" + new string('x', pageLength))]),
    ];

    [Theory]
    [InlineData(6_000)]    // instructions and a few tools
    [InlineData(15_000)]   // many tools declared: the first cut errs, the second fits
    public void A_page_cut_after_a_refusal_fits_the_window_within_two_cuts(int fixedTokens)
    {
        const double perChar = 0.18;
        var original = Conversation(520_000);
        var refusals = new List<WebAgent.OverflowPoint>();
        IReadOnlyList<ChatMessage> sent = original;
        var tokens = Count(sent, fixedTokens, perChar);
        Assert.True(tokens > Window);

        for (var cut = 0; cut < 2 && tokens > Window; cut++)
        {
            refusals.Add(new WebAgent.OverflowPoint(WebAgent.MaterialLength(sent), tokens));
            sent = Assert.IsAssignableFrom<IReadOnlyList<ChatMessage>>(WebAgent.Shortened(original, Window, refusals));
            tokens = Count(sent, fixedTokens, perChar);
        }

        Assert.True(tokens <= Window, $"{tokens} tokens for a window of {Window}");
        var page = (string)Assert.IsType<FunctionResultContent>(Assert.Single(sent[2].Contents)).Result!;
        Assert.StartsWith("Title: Long", page, StringComparison.Ordinal);
        Assert.EndsWith("[The rest of this page was left out to fit the model's context.]", page, StringComparison.Ordinal);
        // Not cut far below what fits: at least half the room is used.
        Assert.True(tokens > Window / 2, $"{tokens} tokens — cut too far");
    }

    [Fact]
    public void Nothing_is_cut_when_no_page_is_long_enough()
    {
        var conversation = Conversation(10);
        Assert.Null(WebAgent.Shortened(conversation, Window, [new WebAgent.OverflowPoint(WebAgent.MaterialLength(conversation), 40_000)]));
    }
}
