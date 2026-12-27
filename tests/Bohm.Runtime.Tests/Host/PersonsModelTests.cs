using System.Net;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Host;
using Bohm.Runtime.Host.Llm;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// An application written for one provider's API, with no key connected for that provider, answered by the model the person
/// chose for their own questions or changes — whatever format that model's server speaks.
/// </summary>
public sealed class PersonsModelTests : IAsyncLifetime
{
    private const string Key = "sk-chosen-0123456789";
    private const string OpenAIChat = "/__bohm/llm/api.openai.com/v1/chat/completions";
    private const string Question = """{"model":"gpt-4o-mini","temperature":0.2,"top_p":0.9,"messages":[{"role":"user","content":"Capital of France?"}]}""";

    private FakeProvider _provider = null!;
    private RunningHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _provider = await FakeProvider.StartAsync();
        _host = await RunningHost.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _provider.DisposeAsync();
    }

    [Theory]
    [InlineData("anthropic-messages", "agent")]
    [InlineData("anthropic-messages", "edit")]
    [InlineData("openai-chat", "agent")]
    [InlineData("openai-responses", "agent")]
    [InlineData("google-gemini", "agent")]
    public async Task The_chosen_model_answers_in_the_shape_the_application_expects(string api, string chosenFor)
    {
        await DeclareAsync(_host, "gateway", api);
        await ConnectAsync(_host, "gateway");
        await ChooseAsync(_host, chosenFor, "gateway");
        var app = await _host.AdoptAsync("<p>x</p>");

        using var response = await PostAsync(_host, app, OpenAIChat, Question);

        HttpAssert.Status(HttpStatusCode.OK, response);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("chat.completion", body.GetProperty("object").GetString());
        Assert.Equal(FakeProvider.Reply, Assert.Single(body.GetProperty("choices").EnumerateArray()).GetProperty("message").GetProperty("content").GetString());

        // The server's own model is asked, with its key and without sampling values written for another model.
        var asked = Assert.Single(_provider.Asked);
        Assert.Contains("model-a", asked.PathAndQuery + asked.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-4o-mini", asked.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("temperature", asked.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("top_p", asked.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(asked.Headers.Values, v => v.Contains(Key, StringComparison.Ordinal));

        Assert.Empty((await StatusAsync(_host, app)).GetProperty("needsKey").EnumerateArray());
        var egress = JsonElement.Parse(await _host.ControlClient().GetStringAsync("/__control/egress"));
        Assert.Contains(egress.GetProperty("sent").EnumerateArray(), h => h.GetProperty("host").GetString() == _provider.Address.Authority);
    }

    [Theory]
    [InlineData("/__bohm/llm/api.anthropic.com/v1/messages", """{"model":"claude","max_tokens":64,"messages":[{"role":"user","content":"Hi"}]}""")]
    [InlineData("/__bohm/llm/generativelanguage.googleapis.com/v1beta/models/g:generateContent", """{"contents":[{"role":"user","parts":[{"text":"Hi"}]}]}""")]
    [InlineData(OpenAIChat, """{"model":"m","stream":true,"messages":[{"role":"user","content":"Hi"}]}""")]
    public async Task Every_chat_shape_and_a_stream_are_answered(string path, string request)
    {
        await DeclareAsync(_host, "gateway", "anthropic-messages");
        await ConnectAsync(_host, "gateway");
        await ChooseAsync(_host, "agent", "gateway");
        var app = await _host.AdoptAsync("<p>x</p>");

        using var response = await PostAsync(_host, app, path, request);

        HttpAssert.Status(HttpStatusCode.OK, response);
        Assert.Contains("provider", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(_provider.Asked);
    }

    [Fact]
    public async Task A_provider_that_was_connected_but_not_chosen_is_not_asked()
    {
        await DeclareAsync(_host, "gateway", "anthropic-messages");
        await ConnectAsync(_host, "gateway");
        var app = await _host.AdoptAsync("<p>x</p>");

        using var response = await PostAsync(_host, app, OpenAIChat, Question);

        HttpAssert.Status(HttpStatusCode.Unauthorized, response);
        Assert.Empty(_provider.Received);
        Assert.Equal("openai", Assert.Single((await StatusAsync(_host, app)).GetProperty("needsKey").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task A_chosen_provider_whose_key_is_gone_leaves_the_application_asking_for_a_key()
    {
        await DeclareAsync(_host, "gateway", "anthropic-messages");
        await ChooseAsync(_host, "agent", "gateway");
        var app = await _host.AdoptAsync("<p>x</p>");

        using var response = await PostAsync(_host, app, OpenAIChat, Question);

        HttpAssert.Status(HttpStatusCode.Unauthorized, response);
        Assert.Empty(_provider.Received);
    }

    [Fact]
    public async Task A_model_on_this_computer_still_answers_first_so_nothing_starts_leaving_it()
    {
        var local = new FakeChatModel { Reply = "from here" };
        await using var host = await RunningHost.StartAsync(configure: o => o with { LocalModel = new LocalModelOptions { ModelPath = "unused.gguf", Client = local } });
        await DeclareAsync(host, "gateway", "anthropic-messages");
        await ConnectAsync(host, "gateway");
        await ChooseAsync(host, "agent", "gateway");
        var app = await host.AdoptAsync("<p>x</p>");

        using var response = await PostAsync(host, app, OpenAIChat, Question);

        HttpAssert.Status(HttpStatusCode.OK, response);
        Assert.Contains("from here", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(_provider.Received);
    }

    [Fact]
    public async Task A_refusal_reaches_the_application_as_an_error_in_its_providers_shape()
    {
        await DeclareAsync(_host, "gateway", "anthropic-messages");
        await ConnectAsync(_host, "gateway");
        await ChooseAsync(_host, "agent", "gateway");
        var app = await _host.AdoptAsync("<p>x</p>");
        _provider.Refusal = (400, """{"type":"error","error":{"type":"invalid_request_error","message":"no such thing"}}""");

        using var response = await PostAsync(_host, app, OpenAIChat, Question);

        HttpAssert.Status(HttpStatusCode.ServiceUnavailable, response);
        var error = JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("error");
        Assert.Equal("connected_model_failed", error.GetProperty("code").GetString());
        Assert.DoesNotContain(Key, error.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_control_api_says_the_chosen_model_answers()
    {
        await DeclareAsync(_host, "gateway", "anthropic-messages");
        await ConnectAsync(_host, "gateway");
        Assert.Equal(JsonValueKind.Null, (await AnsweredByAsync()).ValueKind);

        await ChooseAsync(_host, "agent", "gateway");

        Assert.Equal("chosen", (await AnsweredByAsync()).GetString());
    }

    private async Task<JsonElement> AnsweredByAsync() =>
        JsonElement.Parse(await _host.ControlClient().GetStringAsync("/__control/llm")).EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == "openai").GetProperty("answeredBy");

    private static async Task<JsonElement> StatusAsync(RunningHost host, string app) =>
        JsonElement.Parse(await host.ControlClient().GetStringAsync($"/__control/apps/{app}/status"));

    private async Task DeclareAsync(RunningHost host, string id, string api)
    {
        using var response = await host.ControlClient().PutAsync("/__control/llm/providers", Json($$"""
            { "id": "{{id}}", "name": "{{id}}", "baseUrl": "{{_provider.Address}}{{(api.StartsWith("openai", StringComparison.Ordinal) ? "v1/" : "")}}", "api": "{{api}}", "auth": { "style": "{{(api == "google-gemini" ? "google" : "bearer")}}" },
              "models": [ { "id": "model-a", "contextWindow": 8192, "maxTokens": 1024 } ] }
            """));
        HttpAssert.Status(HttpStatusCode.OK, response);
    }

    private static async Task ConnectAsync(RunningHost host, string id)
    {
        using var response = await host.ControlClient().PutAsync($"/__control/llm/{id}/key", new StringContent(Key));
        HttpAssert.Status(HttpStatusCode.OK, response);
    }

    private static async Task ChooseAsync(RunningHost host, string which, string provider)
    {
        using var response = await host.ControlClient().PutAsync($"/__control/{which}/model", Json($$"""{"provider":"{{provider}}","model":"model-a"}"""));
        HttpAssert.Status(HttpStatusCode.OK, response);
    }

    private static async Task<HttpResponseMessage> PostAsync(RunningHost host, string app, string path, string body)
    {
        var client = host.ClientForApp(app);
        using var load = await client.GetAsync("/");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json(body) };
        request.Headers.Add("Cookie", Assert.Single(load.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
