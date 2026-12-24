using System.Text.Json;
using Bohm.Runtime.Host.Agent;
using Bohm.Runtime.Host.Llm;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// An answer with a sum that does not come out as written, or with figures of a page that was not read again, is asked for
/// once more. Sums that are right, rounded, or written in a way that is not understood are left alone, and so are figures
/// that were read, said or worked out.
/// </summary>
public sealed class WebAgentCheckedAnswerTests : IDisposable
{
    private readonly FakeChatModel _model = new();

    public void Dispose() => _model.Dispose();

    [Theory]
    [InlineData("차이: 594,000원 − 499,800원 = 68,400원", 94200)]
    [InlineData("**49,000원** × 12개월 = **688,000원**", 588000)]
    [InlineData("660,000 × 90% = 584,000", 594000)]
    [InlineData("660,000원 - 10% = 600,000원", 594000)]
    [InlineData("2,000 + 3 × 500 = 2,500", 3500)]
    [InlineData("8시간 × 10,320원 = 85,560원", 82560)]
    [InlineData("$1,200 / 12 = $120", 100)]
    public void A_sum_that_does_not_come_out_is_found_with_its_result(string answer, int result)
    {
        Assert.Equal(result, Assert.Single(WrongSum.Find(answer)).Result);
        Assert.Contains(result.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture), WrongSum.Asking(answer), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("594,000원 − 499,800원 = 94,200원")]
    [InlineData("월 49,000원 × 12 = 588,000원, 할인 15% 적용 시 약 499,800원")]
    [InlineData("660,000원 × 0.9 = 594,000원")]
    [InlineData("10 ÷ 3 = 3.3")]
    [InlineData("100,000 ÷ 3 = 약 33,333원")]
    [InlineData("5,600 ÷ 49,000 = 11.4%")]
    [InlineData("15% − 10% = 5%")]
    [InlineData("1시간 30분 + 45분 = 2시간 15분")]
    [InlineData("50분 + 20분 = 1시간 10분")]
    [InlineData("12월 28일 + 5일 = 1월 2일")]
    [InlineData("3만 원 × 12 = 36만 원")]
    [InlineData("(49,000 + 3,000) × 12 = 624,000")]
    [InlineData("전화 02-555-0101 = 대표 번호, 2026-12-24 = 오늘")]
    [InlineData("3 × 4 = 12 × 1")]
    [InlineData("요금은 22,000원입니다. 비율 = 3")]
    public void A_right_a_rounded_or_an_unclear_sum_is_left_alone(string answer) => Assert.Empty(WrongSum.Find(answer));

    private const string LeftOut = "Read earlier in this conversation; the page text is left out here. Call read_page again if it is needed.";

    private static List<ChatMessage> Later(string question, string? notice = LeftOut, string page = "Title: 도시\nAddress: https://wiki.example/city") => WebAgent.ParseConversation(JsonElement.Parse(JsonSerializer.Serialize(new
    {
        messages = new object[]
        {
            new { role = "user", text = "이 글을 요약해 줘" },
            new { role = "assistant", toolCalls = new[] { new { id = "r1", name = "read_page", arguments = new { tab = "web-1" } } } },
            new { role = "tool", toolCallId = "r1", text = page, notice },
            new { role = "assistant", text = "2012년에 생긴 도시로, 인구는 391,965명입니다." },
            new { role = "user", text = question },
        },
    })));

    private const string Invented = "인구 추이입니다.\n2012년 351,238명\n2013년 365,165명\n2014년 373,013명\n2015년 390,301명";

    [Fact]
    public async Task Figures_from_nowhere_about_a_page_not_read_again_are_taken_back_and_the_page_is_read()
    {
        _model.Script.Enqueue(new TextContent(Invented));
        _model.Script.Enqueue(new FunctionCallContent("c1", "read_page", new Dictionary<string, object?> { ["tab"] = "web-1" }));
        var restarts = 0;

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Later("인구가 어떻게 늘었는지 표로 정리해 줘"), DateTimeOffset.UnixEpoch,
            null, TestContext.Current.CancellationToken, onRestart: _ => { restarts++; return Task.CompletedTask; });

        Assert.Equal(1, restarts);
        Assert.Equal("requires_action", turn.Status);
        Assert.Equal("read_page", Assert.Single(turn.ToolCalls).Name);
        Assert.Equal(UnreadAnswer.Note, _model.Calls[1].Messages[^1].Text);
    }

    [Fact]
    public void Figures_said_before_a_page_still_here_and_a_question_with_a_reading_of_its_own_are_left_alone()
    {
        // The figure was said in this conversation, and two more are few enough to have been worked out.
        Assert.Null(UnreadAnswer.Asking("391,965명이고, 열 해 뒤에는 400,000명, 스무 해 뒤에는 410,000명쯤입니다.", Later("몇 명이야?")));
        // The earlier reading is still in the conversation: the model has its text.
        Assert.Null(UnreadAnswer.Asking(Invented, Later("표로 정리해 줘", notice: null)));
        // Read for this question.
        var read = Later("표로 정리해 줘");
        read.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("r2", "read_page")]));
        read.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("r2", "Title: 도시")]));
        Assert.Null(UnreadAnswer.Asking(Invented, read));
    }

    [Fact]
    public async Task A_wrong_sum_is_asked_for_once_more_and_the_second_answer_stands()
    {
        _model.Script.Enqueue(new TextContent("더 내는 돈은 68,400원입니다. 594,000원 − 499,800원 = 68,400원"));
        _model.Script.Enqueue(new TextContent("더 내는 돈은 94,200원입니다. 594,000원 − 499,800원 = 94,200원"));

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Later("얼마나 더 내?"), DateTimeOffset.UnixEpoch,
            null, TestContext.Current.CancellationToken);

        Assert.StartsWith("더 내는 돈은 94,200원", turn.Text, StringComparison.Ordinal);
        Assert.Equal(2, _model.Calls.Count);
    }
}
