using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Host.Agent;
using Bohm.Runtime.Host.Llm;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// An answer that falls into the same few characters over and over is ended there: the tail is left out, what was written before
/// it stands when it is finished, and the turn is asked once more when it is not.
/// </summary>
public sealed class WebAgentRunawayTests
{
    /// <summary>A model whose answers start as told and, where asked, go on with a piece that never ends.</summary>
    private sealed class EndlessModel(params (string Start, string? Piece)[] answers) : IChatClient
    {
        private readonly Queue<(string Start, string? Piece)> _answers = new(answers);
        public List<List<ChatMessage>> Asked { get; } = [];
        public int Written { get; private set; }
        public int Ended { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Asked.Add([.. messages]);
            var (start, piece) = _answers.Dequeue();
            try
            {
                yield return Text(start);
                for (var i = 0; piece is not null && i < 20_000; i++)
                {
                    await Task.Yield();
                    Written += piece.Length;
                    yield return Text(piece);
                }

                yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop, ModelId = "endless" };
            }
            finally
            {
                Ended++;
            }
        }

        private static ChatResponseUpdate Text(string text) => new(ChatRole.Assistant, text) { ModelId = "endless", ResponseId = "r" };

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static async Task<(TurnResult Turn, string Shown, int Restarts)> RunAsync(EndlessModel model, bool last = false)
    {
        var shown = new StringBuilder();
        var restarts = 0;
        var turn = await WebAgent.RunTurnAsync(model, "endless", onThisComputer: false, ModelLimits.Unknown,
            WebAgent.ParseConversation(JsonElement.Parse("""{"messages":[{"role":"user","text":"왜 안 넘어가?"}]}""")), DateTimeOffset.UnixEpoch,
            (text, _) => { shown.Append(text); return Task.CompletedTask; }, TestContext.Current.CancellationToken, last,
            onRestart: _ => { shown.Clear(); restarts++; return Task.CompletedTask; });
        return (turn, shown.ToString(), restarts);
    }

    [Theory]
    [InlineData("«")]
    [InlineData("확인합니다. ")]
    [InlineData("\n")]
    public async Task A_finished_answer_stands_without_its_repeated_tail_and_the_request_is_ended(string piece)
    {
        const string answer = "합계가 3703.5여야 하는데 3704로 적혀 있었습니다! ";
        using var model = new EndlessModel((answer, piece));

        var (turn, shown, restarts) = await RunAsync(model);

        Assert.Equal(("done", answer.Trim()), (turn.Status, turn.Text));
        Assert.Equal((answer.Trim(), 1), (shown, restarts));
        Assert.Null(turn.Stopped);
        Assert.Single(model.Asked);
        Assert.InRange(model.Written, 1, 6000);
        Assert.Equal(1, model.Ended);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("이 오류의 원인은 ", false)]
    [InlineData("이 오류의 원인은 ", true)]
    public async Task An_unfinished_answer_is_asked_for_once_more(string start, bool last)
    {
        using var model = new EndlessModel((start, "«"), ("합계 금액이 틀렸습니다.", null));

        var (turn, shown, restarts) = await RunAsync(model, last);

        Assert.Equal(("done", "합계 금액이 틀렸습니다."), (turn.Status, turn.Text));
        Assert.Equal(("합계 금액이 틀렸습니다.", 1), (shown, restarts));
        Assert.Equal(Runaway.Note, model.Asked[1][^1].Text);
    }

    [Fact]
    public async Task Repeating_itself_twice_ends_as_cut_short_with_what_there_is()
    {
        using var model = new EndlessModel(("원인은 ", "«"), ("원인은 합계", "»"));

        var (turn, _, _) = await RunAsync(model);

        Assert.Equal(("원인은 합계", ProposalFailedException.OutputLimit), (turn.Text, turn.Stopped));
        Assert.Equal(2, model.Asked.Count);
    }

    [Fact]
    public async Task Repeating_itself_twice_with_nothing_else_is_a_failure()
    {
        using var model = new EndlessModel(("", "«"), ("", "«"));

        await Assert.ThrowsAsync<EmptyAnswerException>(() => RunAsync(model));
    }

    [Fact]
    public void What_an_answer_may_repeat_is_left_alone()
    {
        static int Start(string text) => Runaway.Start(new StringBuilder(text));

        Assert.Equal(-1, Start("| 이름 | 값 |\n|" + new string('-', 1200) + "|" + new string('-', 1200)));
        Assert.Equal(-1, Start("정리했습니다.\n" + new string('─', 1000)));
        Assert.Equal(-1, Start("```\n[" + string.Concat(Enumerable.Repeat("0, ", 400))));
        Assert.Equal(-1, Start("하하" + new string('하', 300)));
        Assert.Equal(-1, Start(string.Concat(Enumerable.Range(1, 200).Select(n => $"| {n} | 승인 | 2026-11-{n % 28 + 1:00} |\n"))));
        Assert.Equal(4, Start("이유는 " + new string('가', 400)));
        Assert.Equal(6, Start("정리했다.\n" + new string('-', 5000)));
    }
}
