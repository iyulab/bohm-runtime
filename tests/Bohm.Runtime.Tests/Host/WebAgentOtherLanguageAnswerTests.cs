using System.Text.Json;
using Bohm.Runtime.Host.Agent;
using Bohm.Runtime.Host.Llm;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// An answer in another language than the question is asked for once more, in the person's language: a Korean question
/// answered wholly in English, about a page in English, or in Korean with a Chinese word in it that no one wrote. A Korean
/// answer with English names in it, an English question, a short Latin answer, Han characters the page wrote, and a Japanese
/// question are not.
/// </summary>
public sealed class WebAgentOtherLanguageAnswerTests : IDisposable
{
    private readonly FakeChatModel _model = new();

    public void Dispose() => _model.Dispose();

    private const string Page = "Title: Path extended\nAddress: https://news.example/path\nText:\nThe city council voted on Tuesday to extend the riverside walking path by another two kilometres.";

    private static List<ChatMessage> Conversation(string question) => WebAgent.ParseConversation(JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        messages = new object[]
        {
            new { role = "user", text = question },
            new { role = "assistant", toolCalls = new[] { new { id = "r1", name = "read_page", arguments = new { tab = "web-1" } } } },
            new { role = "tool", toolCallId = "r1", text = Page },
        },
    })).RootElement);

    private const string English = "The city council voted on Tuesday to extend the riverside walking path by another two kilometres, with work starting in spring.";
    private const string Korean = "시의회가 화요일에 강변 산책로를 2 km 더 늘리기로 했습니다(Riverside Path · City Council). 공사는 봄에 시작합니다.";

    [Fact]
    public void An_english_answer_to_a_korean_question_differs_and_a_korean_one_with_names_does_not()
    {
        Assert.Equal(OtherLanguageAnswer.Note, OtherLanguageAnswer.Asking(English, Conversation("이 페이지 요약해 줘")));
        Assert.Null(OtherLanguageAnswer.Asking(Korean, Conversation("이 페이지 요약해 줘")));
        Assert.Null(OtherLanguageAnswer.Asking(English, Conversation("Summarize this page")));
        // A short answer (a name, a code) is not looked at.
        Assert.Null(OtherLanguageAnswer.Asking("Eva Geller", Conversation("이름이 뭐야?")));
        Assert.Equal(OtherLanguageAnswer.Note, OtherLanguageAnswer.Asking(English, Conversation("Кратко перескажи страницу")));
    }

    private const string Mixed = "시의회가 화요일에 강변 산책로를 2 km 扩大到 늘리기로 했습니다. 공사는 봄에 进行修改 시작합니다.";

    [Fact]
    public void A_korean_answer_with_chinese_words_no_one_wrote_is_asked_again_naming_them()
    {
        var asking = OtherLanguageAnswer.Asking(Mixed, Conversation("이 페이지 요약해 줘"));
        Assert.NotNull(asking);
        Assert.Contains("«扩大到», «进行修改»", asking);
        // One Han character alone (a unit, a symbol) is not a word of another language.
        Assert.Null(OtherLanguageAnswer.Asking("시의회가 화요일에 강변 산책로를 2 km 더 늘리기로 했습니다. 예산은 3억 円 입니다.", Conversation("이 페이지 요약해 줘")));
    }

    [Fact]
    public void Han_words_the_page_or_the_person_wrote_and_a_japanese_question_are_not_fragments()
    {
        static List<ChatMessage> WithPage(string question, string page) => WebAgent.ParseConversation(JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            messages = new object[]
            {
                new { role = "user", text = question },
                new { role = "assistant", toolCalls = new[] { new { id = "r1", name = "read_page", arguments = new { tab = "web-1" } } } },
                new { role = "tool", toolCallId = "r1", text = page },
            },
        })).RootElement);

        // Quoted from a Chinese page.
        Assert.Null(OtherLanguageAnswer.Asking("페이지 제목은 «扩大到河边» 이고, 산책로를 늘린다는 내용입니다.", WithPage("이 페이지 요약해 줘", "Title: 扩大到河边\nText:\n…")));
        // Written by the person.
        Assert.Null(OtherLanguageAnswer.Asking("«株式會社» 는 주식회사를 한자로 쓴 것입니다.", Conversation("株式會社 가 무슨 뜻이야?")));
        // A Japanese question: kanji are its own words, and the answer is not Hangul anyway.
        Assert.Null(OtherLanguageAnswer.Asking("市議会は火曜日に遊歩道を延長することを決めました。", Conversation("このページを要約して")));
    }

    [Fact]
    public void Han_characters_the_person_asked_for_are_not_fragments()
    {
        // A translation into Chinese, asked in Korean.
        Assert.Null(OtherLanguageAnswer.Asking("번역입니다: 市议会周二投票决定将河边步道再延长两公里。", Conversation("이 페이지를 중국어로 번역해 줘")));
        // How a word is written in hanja.
        Assert.Null(OtherLanguageAnswer.Asking("대한민국은 한자로 大韓民國 이라고 씁니다.", Conversation("대한민국을 한자로 어떻게 써?")));
        // Hanja written beside a word, in brackets.
        Assert.Null(OtherLanguageAnswer.Asking("대한민국(大韓民國)의 수도는 서울입니다. 시의회가 산책로를 늘립니다.", Conversation("이 페이지 요약해 줘")));
        // A translation into Japanese: kana in the answer.
        Assert.Null(OtherLanguageAnswer.Asking("요약: 市議会は遊歩道を延長します。", Conversation("이 페이지 요약해 줘")));
    }

    [Fact]
    public void At_most_five_words_are_named_back()
    {
        var asking = OtherLanguageAnswer.Asking("시의회가 甲乙 丙丁 戊己 庚辛 壬癸 子丑 寅卯 를 정했습니다.", Conversation("이 페이지 요약해 줘"));
        Assert.Contains("«甲乙», «丙丁», «戊己», «庚辛», «壬癸»)", asking);
        Assert.DoesNotContain("子丑", asking);
    }

    [Fact]
    public async Task A_mixed_answer_is_taken_back_and_asked_for_once_more()
    {
        _model.Script.Enqueue(new TextContent(Mixed));
        _model.Script.Enqueue(new TextContent(Korean));

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Conversation("이 페이지 요약해 줘"), DateTimeOffset.UnixEpoch,
            null, TestContext.Current.CancellationToken);

        Assert.Equal(Korean, turn.Text);
        Assert.Equal(2, _model.Calls.Count);
        Assert.StartsWith("Your answer above has words of another language mixed into it («扩大到», «进行修改»)", _model.Calls[1].Messages[^1].Text);
    }

    [Fact]
    public async Task An_answer_in_another_language_is_taken_back_and_asked_for_once_more()
    {
        _model.Script.Enqueue(new TextContent(English));
        _model.Script.Enqueue(new TextContent(Korean));
        var pieces = new List<string>();
        var restarts = 0;

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Conversation("이 페이지 요약해 줘"), DateTimeOffset.UnixEpoch,
            (text, _) => { pieces.Add(text); return Task.CompletedTask; }, TestContext.Current.CancellationToken,
            onRestart: _ => { restarts++; pieces.Clear(); return Task.CompletedTask; });

        Assert.Equal(Korean, turn.Text);
        Assert.Equal(1, restarts);
        Assert.Equal(Korean, string.Concat(pieces));
        Assert.Equal(2, _model.Calls.Count);
        Assert.Equal(OtherLanguageAnswer.Note, _model.Calls[1].Messages[^1].Text);
    }

    [Fact]
    public async Task The_second_answer_stands_even_in_another_language()
    {
        _model.Script.Enqueue(new TextContent(English));
        _model.Script.Enqueue(new TextContent(English));

        var turn = await WebAgent.RunTurnAsync(_model, "test", onThisComputer: false, ModelLimits.Unknown, Conversation("이 페이지를 영어로 번역해 줘"), DateTimeOffset.UnixEpoch,
            null, TestContext.Current.CancellationToken);

        Assert.Equal(English, turn.Text);
        Assert.Equal(2, _model.Calls.Count);
    }
}
