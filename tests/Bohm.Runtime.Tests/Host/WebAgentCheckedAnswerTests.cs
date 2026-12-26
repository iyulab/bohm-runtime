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

    private const string Five = "- 청년 창업 공간 (2026-12-12)\n- 판로 개척 (2026-12-19)\n- 혁신 바우처 (2026-12-24)\n- 벤처 육성 (2026-12-30)\n- 효율 진단 (2026-12-31)";

    [Theory]
    [InlineData("전체 24건 중 마감이 2026년 12월인 공고는 총 6건입니다:\n\n" + Five, "총 6건")]
    [InlineData("마감이 12월인 공고는 **모두 6건**이며, 각각 다음과 같습니다.\n\n" + Five + "\n\n참고: 21번은 1월 마감입니다.", "모두 6건")]
    [InlineData("총 4명입니다:\n1. 김하나\n   - 서울\n2. 이두리\n   - 부산\n\n3. 박세찬", "총 4명")]
    [InlineData("모두 3건입니다:\n\n| 이름 | 마감 |\n|---|---|\n| 가 | 12-01 |\n| 나 | 12-02 |", "모두 3건")]
    [InlineData("There are 3 notices:\n- One\n- Two", "There are 3 notices")]
    public void A_count_that_is_not_the_number_listed_under_it_is_found(string answer, string said)
    {
        Assert.Equal(said, WrongCount.Find(answer)?.Said);
        Assert.Contains(said, WrongCount.Asking(answer), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("마감이 12월인 공고는 총 5건입니다:\n" + Five)]
    [InlineData("총 24건 중 12월 마감은 다음과 같습니다:\n" + Five)]
    [InlineData("총 24건입니다. 대표적인 것은 다음과 같습니다:\n" + Five)]
    [InlineData("총 24건입니다:\n" + Five + "\n- 외 19건")]
    [InlineData("총 24건입니다:\n" + Five + "\n\n나머지는 다음 쪽에 있습니다.")]
    [InlineData("총 24건입니다:\n- 승인: 14건\n- 반려: 10건")]
    [InlineData("총 10건입니다:\n\n" + Five + "\n\n부산은 다음과 같습니다:\n\n" + Five)]
    [InlineData("총 3개월 동안 할 일은 다음과 같습니다:\n- 계획\n- 실행")]
    [InlineData("신청은 총 6건 들어왔습니다.\n\n" + Five)]
    [InlineData("총 6건입니다.")]
    [InlineData(Five)]
    public void A_count_that_agrees_or_is_not_the_lists_is_left_alone(string answer) => Assert.Null(WrongCount.Find(answer));

    [Fact]
    public async Task A_count_that_differs_from_its_list_is_asked_for_once_more_and_the_second_answer_stands()
    {
        _model.Script.Enqueue(new TextContent("총 6건입니다:\n" + Five));
        _model.Script.Enqueue(new TextContent("총 5건입니다:\n" + Five));

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Later("12월 마감이 몇 건이야?"), DateTimeOffset.UnixEpoch,
            null, TestContext.Current.CancellationToken);

        Assert.StartsWith("총 5건", turn.Text, StringComparison.Ordinal);
        Assert.Equal(WrongCount.Note("총 6건", 5), _model.Calls[1].Messages[^1].Text);
        Assert.Equal(2, _model.Calls.Count);
    }

    private const string FirstPage = "Title: Reports\nAddress: https://intra.example/reports\nText:\n23 Report 23 (Form) Open\n22 Report 22 (Notice) Open\n21 Report 21 (Form) Open\n20 Report 20 (Notice) Open\nNext";

    private static List<ChatMessage> Reports(string page = FirstPage, string question = "List every report") => WebAgent.ParseConversation(JsonElement.Parse(JsonSerializer.Serialize(new
    {
        messages = new object[]
        {
            new { role = "user", text = question },
            new { role = "assistant", toolCalls = new[] { new { id = "r1", name = "read_page", arguments = new { tab = "web-1" } } } },
            new { role = "tool", toolCallId = "r1", text = page },
        },
    })));

    [Theory]
    [InlineData("- Report 23 (Form)\n- Report 22 (Notice)\n- Report 21 (Form)\n- Report 20 (Notice)\n- Report 19 (Form)\n- Report 18 (Notice)")]
    [InlineData("1. **Report 23** — Form\n2. **Report 22** — Notice\n3. **Report 19** — Form\n4. **Report 18** — Notice")]
    [InlineData("| No. | Title | Kind |\n|---|---|---|\n| 23 | Report 23 | Form |\n| 22 | Report 22 | Notice |\n| 19 | Report 19 | Form |\n| 18 | Report 18 | Notice |")]
    [InlineData("No.\tTitle\n23\tReport 23 — Form\n22\tReport 22 — Notice\n19\tReport 19 — Form\n18\tReport 18 — Notice")]
    public void Items_carried_on_past_what_was_read_are_found(string answer)
    {
        Assert.Equal(["Report 19", "Report 18"], UnseenItems.Find(answer, Reports()).Select(i => i.Split(" (")[0]));
        Assert.Contains("«Report 19", UnseenItems.Asking(answer, Reports()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("- Report 23 (Form)\n- Report 22 (Notice)\n- Report 21 (Form)\n- Report 20 (Notice)")]
    [InlineData("- Report 23\n- Report 22\n- Report 21\n- Report 19")]                                      // one alone is no pattern
    [InlineData("- Step 1: open\n- Step 2: read\n- Step 3: copy\n- Step 4: send")]                       // the model's own names
    [InlineData("- 2026-12-01\n- 2026-12-02\n- 1,200원\n- 3,400원\n- 5월\n- 6월")]
    [InlineData("There are 23 reports. Report 23 and Report 22 were read; Report 19 and Report 18 were not.")]
    public void Items_that_were_read_or_are_the_models_own_are_left_alone(string answer) => Assert.Empty(UnseenItems.Find(answer, Reports()));

    [Fact]
    public void Items_the_person_named_the_model_said_before_or_a_picture_may_show_are_left_alone()
    {
        const string All = "- Report 23\n- Report 22\n- Report 19\n- Report 18";
        Assert.Empty(UnseenItems.Find(All, Reports(question: "Are Report 19 and Report 18 there too?")));
        // Names only the model has said are not a list it read.
        var own = Reports("Title: Notes\nText:\nnothing here");
        own.Insert(1, new ChatMessage(ChatRole.Assistant, "Report 23, Report 22"));
        Assert.Empty(UnseenItems.Find(All, own));
        var seen = Reports();
        seen.Add(new ChatMessage(ChatRole.User, [new DataContent(ImageInput.RedSquare, "image/png")]));
        Assert.Empty(UnseenItems.Find(All, seen));
    }

    [Fact]
    public async Task A_list_carried_on_past_what_was_read_is_asked_for_once_more_and_the_second_answer_stands()
    {
        _model.Script.Enqueue(new TextContent("- Report 23\n- Report 22\n- Report 19\n- Report 18"));
        _model.Script.Enqueue(new TextContent("- Report 23\n- Report 22\nThe next page could not be opened."));

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Reports(), DateTimeOffset.UnixEpoch,
            null, TestContext.Current.CancellationToken);

        Assert.EndsWith("could not be opened.", turn.Text, StringComparison.Ordinal);
        Assert.Equal(2, _model.Calls.Count);
        Assert.Contains("«Report 19», «Report 18»", _model.Calls[1].Messages[^1].Text, StringComparison.Ordinal);
    }
}
