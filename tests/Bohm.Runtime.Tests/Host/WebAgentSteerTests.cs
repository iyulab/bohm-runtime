using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Host.Agent;
using Bohm.Runtime.Host.Llm;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// What the person adds to a question while its turn runs («also look at X») reaches the model without stopping the turn: in the
/// request running now when the model is writing its answer, or — when the request ends at tool calls the host runs — at the head
/// of the next request, after the results. Nothing the turn accepted is lost; a turn that has ended takes nothing.
/// </summary>
public sealed class WebAgentSteerTests
{
    /// <summary>A model that answers as scripted, one answer a request, and holds its first request until told to go on.</summary>
    private sealed class HeldModel(params AIContent[] answers) : IChatClient
    {
        private readonly Queue<AIContent> _answers = new(answers);
        public List<List<ChatMessage>> Asked { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var first = Asked.Count == 0;
            Asked.Add([.. messages]);
            var answer = _answers.Dequeue();
            if (first)
            {
                Started.TrySetResult();
                await Go.Task.WaitAsync(cancellationToken);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [answer]) { ModelId = "held", ResponseId = "r" + Asked.Count };
            yield return new ChatResponseUpdate { FinishReason = answer is FunctionCallContent ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop, ModelId = "held", ResponseId = "r" + Asked.Count };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static FunctionCallContent Read(string id, string tab) => new(id, "read_page", new Dictionary<string, object?> { ["tab"] = tab });

    private static List<ChatMessage> Conversation(string json) => WebAgent.ParseConversation(JsonDocument.Parse(json).RootElement);

    private static Task<TurnResult> RunAsync(HeldModel model, IReadOnlyList<ChatMessage> conversation, TurnSteering steering, List<(string Id, string Said)> applied) =>
        WebAgent.RunTurnAsync(model, "held", onThisComputer: false, ModelLimits.Unknown, conversation, DateTimeOffset.UnixEpoch, null, TestContext.Current.CancellationToken,
            steering: steering, onSteer: (id, said, _) => { applied.Add((id, said)); return Task.CompletedTask; });

    [Fact]
    public async Task A_message_added_while_the_answer_is_written_gets_another_round_in_the_same_request()
    {
        var model = new HeldModel(new TextContent("The page lists three cafés."), new TextContent("The page lists three cafés; the bakery on tab 2 opens at 7."));
        var steering = new TurnSteering();
        var applied = new List<(string Id, string Said)>();

        var running = RunAsync(model, Conversation("""{"messages":[{"role":"user","text":"What is on tab 1?"}]}"""), steering, applied);
        await model.Started.Task;
        Assert.True(steering.Steer("s1", "Also check tab 2."));
        model.Go.SetResult();
        var turn = await running;

        // Applied in this request: the answer finished before it is what was said, and the turn's text answers the message.
        Assert.Equal([("s1", "The page lists three cafés.")], applied);
        Assert.Equal("done", turn.Status);
        Assert.Equal("The page lists three cafés; the bakery on tab 2 opens at 7.", turn.Text);
        Assert.Null(turn.Carried);
        Assert.Equal(2, model.Asked.Count);
        Assert.Equal("Also check tab 2.", model.Asked[1][^1].Text);
        Assert.Equal(ChatRole.User, model.Asked[1][^1].Role);
    }

    [Fact]
    public async Task A_message_added_while_calls_are_written_is_carried_to_the_next_request_after_the_results()
    {
        // Round one ends at a call the host makes: the message is accepted, not applied, and reported as carried.
        var model = new HeldModel(Read("c1", "web-1"));
        var steering = new TurnSteering();
        var applied = new List<(string Id, string Said)>();
        var running = RunAsync(model, Conversation("""{"messages":[{"role":"user","text":"Compare the prices on tab 1."}]}"""), steering, applied);
        await model.Started.Task;
        Assert.True(steering.Steer("s1", "Also look at tab 2."));
        model.Go.SetResult();
        var first = await running;

        Assert.Equal("requires_action", first.Status);
        Assert.Equal(["s1"], first.Carried);
        Assert.Empty(applied);

        // Round two: the host sends the result, then the message — applied as the request starts, and the model reads it after the
        // page it asked for. It reads the second tab, and the third round answers with both.
        var next = new HeldModel(Read("c2", "web-2"), new TextContent("Tab 1: 3,000 won. Tab 2: 2,500 won."));
        next.Go.SetResult();
        var second = await RunAsync(next, Conversation("""
            {"messages":[
              {"role":"user","text":"Compare the prices on tab 1."},
              {"role":"assistant","toolCalls":[{"id":"c1","name":"read_page","arguments":{"tab":"web-1"}}]},
              {"role":"tool","toolCallId":"c1","text":"Coffee 3,000 won"},
              {"role":"user","text":"Also look at tab 2.","steer":"s1"}
            ]}
            """), new TurnSteering(), applied);

        Assert.Equal([("s1", "")], applied);
        Assert.Equal("requires_action", second.Status);
        Assert.Equal("web-2", Assert.Single(second.ToolCalls).Arguments.GetProperty("tab").GetString());
        var asked = next.Asked[0];
        Assert.Equal(ChatRole.Tool, asked[^2].Role);
        Assert.Equal((ChatRole.User, "Also look at tab 2."), (asked[^1].Role, asked[^1].Text));

        var third = await RunAsync(next, Conversation("""
            {"messages":[
              {"role":"user","text":"Compare the prices on tab 1."},
              {"role":"assistant","toolCalls":[{"id":"c1","name":"read_page","arguments":{"tab":"web-1"}}]},
              {"role":"tool","toolCallId":"c1","text":"Coffee 3,000 won"},
              {"role":"user","text":"Also look at tab 2.","steer":"s1"},
              {"role":"assistant","toolCalls":[{"id":"c2","name":"read_page","arguments":{"tab":"web-2"}}]},
              {"role":"tool","toolCallId":"c2","text":"Coffee 2,500 won"}
            ]}
            """), new TurnSteering(), applied);

        Assert.Equal("done", third.Status);
        Assert.Single(applied);   // not applied again: the message is no longer at the head
        Assert.Contains("Also look at tab 2.", next.Asked[1].Select(m => m.Text));
    }

    [Fact]
    public async Task A_turn_that_ended_takes_no_message_so_it_goes_to_the_head_of_the_next()
    {
        var model = new HeldModel(new TextContent("Done."));
        model.Go.SetResult();
        var steering = new TurnSteering();
        var turn = await RunAsync(model, Conversation("""{"messages":[{"role":"user","text":"q"}]}"""), steering, []);

        Assert.Equal("done", turn.Status);
        Assert.False(steering.Steer("late", "And tab 3?"));
        Assert.False(new RunningTurns().Steer("no-such-turn", "s", "And tab 3?"));
    }

    [Fact]
    public async Task Through_the_control_plane_a_message_for_a_running_turn_comes_back_as_a_steer_line()
    {
        var model = new HeldModel(new TextContent("Three cafés."), new TextContent("Three cafés, and the bakery opens at 7."));
        await using var host = await RunningHost.StartAsync(configure: o => o with { LocalModel = new LocalModelOptions { ModelPath = "unused.gguf", Client = model } });
        var control = host.ControlClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/__control/agent/turns")
        {
            Content = new StringContent("""{"turn":"q-1","messages":[{"role":"user","text":"What is on tab 1?"}]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/x-ndjson");
        var sending = control.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        await model.Started.Task;

        using (var steer = await control.PostAsync("/__control/agent/steer", Json("""{"turn":"q-1","id":"s1","text":"Also check tab 2."}"""), TestContext.Current.CancellationToken))
        {
            HttpAssert.Status(HttpStatusCode.OK, steer);
            Assert.True(JsonDocument.Parse(await steer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("accepted").GetBoolean());
        }

        // Another turn's name, and a message with no text: not taken.
        using (var other = await control.PostAsync("/__control/agent/steer", Json("""{"turn":"q-2","id":"s2","text":"Hello"}"""), TestContext.Current.CancellationToken))
            Assert.False(JsonDocument.Parse(await other.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("accepted").GetBoolean());
        using (var empty = await control.PostAsync("/__control/agent/steer", Json("""{"turn":"q-1","id":"s3","text":" "}"""), TestContext.Current.CancellationToken))
            HttpAssert.Status(HttpStatusCode.BadRequest, empty);

        model.Go.SetResult();
        using var response = await sending;
        var lines = (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

        var steered = Assert.Single(lines, l => l.TryGetProperty("steer", out _));
        Assert.Equal("s1", steered.GetProperty("steer").GetString());
        Assert.Equal("Three cafés.", steered.GetProperty("said").GetString());
        var turn = lines[^1];
        Assert.Equal("done", turn.GetProperty("status").GetString());
        Assert.Equal("Three cafés, and the bakery opens at 7.", turn.GetProperty("text").GetString());
        Assert.False(turn.TryGetProperty("carried", out _));

        // The turn is over: a message now is not taken — the caller sends it with the next.
        using var late = await control.PostAsync("/__control/agent/steer", Json("""{"turn":"q-1","id":"s4","text":"And tab 3?"}"""), TestContext.Current.CancellationToken);
        Assert.False(JsonDocument.Parse(await late.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("accepted").GetBoolean());
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
