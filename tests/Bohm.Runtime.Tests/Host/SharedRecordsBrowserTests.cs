using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bohm.Runtime.Host;
using Bohm.Runtime.Host.Sharing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Bohm.Runtime.Tests.Host;

/// <summary>
/// The records channel (<c>window.bohmRecords</c>) in a real Chromium-family browser: two pages of one application on this
/// computer, and an application shared on a company server opened by a colleague from the link — the wrapper page, the
/// sandboxed frame and the key carried in the address's fragment. Skipped where no such browser is installed.
/// </summary>
[Collection("browser")]
public sealed class SharedRecordsBrowserTests : IAsyncLifetime
{
    private const string LoansApp = """
        <!doctype html>
        <html><head><meta charset="utf-8"><title>대출 장부</title></head>
        <body>
          <input id="title"><button id="add">추가</button>
          <ul id="list"></ul>
          <script>
            const render = (rows) => {
              document.getElementById('list').innerHTML = rows.map(r => '<li>' + r.title + ' · ' + r._changedBy + '</li>').join('');
            };
            document.getElementById('add').onclick = () => {
              bohmRecords.put('loans', { title: document.getElementById('title').value });
              document.getElementById('title').value = '';
            };
            bohmRecords.subscribe('loans', render);
            render(bohmRecords.list('loans'));
          </script>
        </body></html>
        """;

    private const string NoBrowser = "No Chromium browser is installed (Microsoft Edge, Google Chrome or Playwright's Chromium).";

    private RunningHost _desktop = null!;
    private IPlaywright _playwright = null!;
    private IBrowser? _browser;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _desktop = await RunningHost.StartAsync();
        _playwright = await Playwright.CreateAsync();
        foreach (var channel in new[] { "msedge", "chrome", null })
        {
            try
            {
                _browser = await _playwright.Chromium.LaunchAsync(new() { Channel = channel });
                break;
            }
            catch (PlaywrightException)
            {
                _browser = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright.Dispose();
        await _desktop.DisposeAsync();
    }

    private async Task<IPage> OpenAsync(string appId)
    {
        var page = await _browser!.NewPageAsync(new() { Locale = "ko-KR" });   // the words the records channel shows follow the page's language
        await page.GotoAsync($"http://{appId}.localhost:{_desktop.Port}/");
        return page;
    }

    private static async Task AddAsync(IFrame frame, string title)
    {
        await frame.FillAsync("#title", title);
        await frame.ClickAsync("#add");
    }

    private static Task ShowsAsync(ILocator list, params string[] rows) =>
        Assertions.Expect(list.Locator("li")).ToHaveTextAsync(rows, new() { Timeout = 15000 });

    [Fact]
    public async Task Two_pages_of_one_application_see_each_others_records_and_keep_them_across_a_reload()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var id = await _desktop.AdoptAsync(LoansApp);
        var first = await OpenAsync(id);
        var second = await OpenAsync(id);

        await AddAsync(first.MainFrame, "데미안");
        await AddAsync(second.MainFrame, "모모");
        await ShowsAsync(first.Locator("#list"), "데미안 · 나", "모모 · 나");
        await ShowsAsync(second.Locator("#list"), "데미안 · 나", "모모 · 나");
        await first.WaitForFunctionAsync("bohmRecords.unsaved() === 0");

        await first.ReloadAsync();
        await ShowsAsync(first.Locator("#list"), "데미안 · 나", "모모 · 나");
    }

    [Fact]
    public async Task A_record_someone_changed_first_is_not_overwritten_and_the_person_chooses_which_value_stays()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var id = await _desktop.AdoptAsync(LoansApp);
        var first = await OpenAsync(id);
        var second = await OpenAsync(id);
        await AddAsync(first.MainFrame, "데미안");
        await ShowsAsync(second.Locator("#list"), "데미안 · 나");
        var record = await second.EvaluateAsync<string>("bohmRecords.list('loans')[0]._id");

        // The second page is cut off while the first changes the record; its own change, made from the old one, waits.
        await second.Context.SetOfflineAsync(true);
        await first.EvaluateAsync($"bohmRecords.put('loans', {{ _id: '{record}', title: '데미안 (김민수)' }})");
        await ShowsAsync(first.Locator("#list"), "데미안 (김민수) · 나");
        await second.EvaluateAsync($"bohmRecords.put('loans', {{ _id: '{record}', title: '데미안 (김민준)' }})");
        await second.Context.SetOfflineAsync(false);

        // Not applied: the other value stands, and a card shows both, what each changed from what.
        var card = second.Locator("[data-bohm-records-card] .card");
        await Assertions.Expect(card).ToContainTextAsync("나 님이 이 기록을 먼저 고쳤습니다", new() { Timeout = 15000 });
        await Assertions.Expect(card).ToContainTextAsync("«데미안» — 두 분이 같은 기록을 다르게 바꿨습니다");
        await Assertions.Expect(card.Locator(".theirs")).ToContainTextAsync("데미안 → 데미안 (김민수)");
        await Assertions.Expect(card.Locator(".mine")).ToContainTextAsync("데미안 → 데미안 (김민준)");
        await ShowsAsync(second.Locator("#list"), "데미안 (김민수) · 나");

        // Choosing one's own writes it over the record as it now is.
        await card.GetByRole(AriaRole.Button, new() { Name = "내 것으로 바꾸기" }).ClickAsync();
        await Assertions.Expect(second.Locator("[data-bohm-records-card]")).ToHaveCountAsync(0);
        await ShowsAsync(first.Locator("#list"), "데미안 (김민준) · 나");
        await ShowsAsync(second.Locator("#list"), "데미안 (김민준) · 나");
    }

    [Fact]
    public async Task A_change_saved_from_a_form_opened_before_someone_else_changed_the_record_is_not_applied_silently()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var id = await _desktop.AdoptAsync(LoansApp);
        var first = await OpenAsync(id);
        var second = await OpenAsync(id);
        await AddAsync(first.MainFrame, "모모");
        await ShowsAsync(second.Locator("#list"), "모모 · 나");

        // The second person opens the record to edit it (the page keeps it as read); the first changes it meanwhile, and the
        // second page hears that change well before its person saves - at the pace of a person, not of a race.
        await second.EvaluateAsync("window.opened = bohmRecords.list('loans')[0]");
        await first.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, bohmRecords.list('loans')[0], { title: '모모 (오세훈)' }))");
        await ShowsAsync(second.Locator("#list"), "모모 (오세훈) · 나");
        await second.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, window.opened, { title: '모모 (유재석)' }))");

        var card = second.Locator("[data-bohm-records-card] .card");
        await Assertions.Expect(card).ToContainTextAsync("나 님이 이 기록을 먼저 고쳤습니다", new() { Timeout = 15000 });
        await Assertions.Expect(card.Locator(".theirs")).ToContainTextAsync("모모 → 모모 (오세훈)");
        await Assertions.Expect(card.Locator(".mine")).ToContainTextAsync("모모 → 모모 (유재석)");
        await ShowsAsync(first.Locator("#list"), "모모 (오세훈) · 나");

        // Keeping the other person's leaves it; a change made from the version now shown goes through without a card.
        await card.GetByRole(AriaRole.Button, new() { Name = "나 님 것 남기기" }).ClickAsync();
        await ShowsAsync(second.Locator("#list"), "모모 (오세훈) · 나");
        await second.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, bohmRecords.list('loans')[0], { title: '모모 (오세훈, 반납)' }))");
        await ShowsAsync(first.Locator("#list"), "모모 (오세훈, 반납) · 나");
        await Assertions.Expect(second.Locator("[data-bohm-records-card]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_person_is_never_in_conflict_with_their_own_earlier_change()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var id = await _desktop.AdoptAsync(LoansApp);
        var page = await OpenAsync(id);
        var other = await OpenAsync(id);
        await AddAsync(page.MainFrame, "코스모스");
        await ShowsAsync(other.Locator("#list"), "코스모스 · 나");

        // One form, saved twice; then a record read while its own change was not yet sent, changed again once it was.
        await page.EvaluateAsync("window.opened = bohmRecords.list('loans')[0]");
        await page.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, window.opened, { title: '코스모스 1' }))");
        await ShowsAsync(other.Locator("#list"), "코스모스 1 · 나");
        await page.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, window.opened, { title: '코스모스 2' }))");
        await ShowsAsync(other.Locator("#list"), "코스모스 2 · 나");
        await page.Context.SetOfflineAsync(true);
        await page.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, bohmRecords.list('loans')[0], { title: '코스모스 3' }))");
        await page.EvaluateAsync("window.unsaved = bohmRecords.list('loans')[0]");
        await page.Context.SetOfflineAsync(false);
        await ShowsAsync(other.Locator("#list"), "코스모스 3 · 나");
        await page.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, window.unsaved, { title: '코스모스 4' }))");
        await ShowsAsync(other.Locator("#list"), "코스모스 4 · 나");
        await Assertions.Expect(page.Locator("[data-bohm-records-card]")).ToHaveCountAsync(0);

        // Someone else's change in between still counts, after one's own: the card, and «use mine» writes over it.
        await page.EvaluateAsync("window.opened = bohmRecords.list('loans')[0]");
        await page.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, window.opened, { title: '코스모스 5' }))");
        await ShowsAsync(other.Locator("#list"), "코스모스 5 · 나");
        await other.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, bohmRecords.list('loans')[0], { title: '코스모스 (다른 사람)' }))");
        await ShowsAsync(page.Locator("#list"), "코스모스 (다른 사람) · 나");
        await page.EvaluateAsync("bohmRecords.put('loans', Object.assign({}, window.opened, { title: '코스모스 6' }))");
        var card = page.Locator("[data-bohm-records-card] .card");
        await Assertions.Expect(card.Locator(".theirs")).ToContainTextAsync("코스모스 5 → 코스모스 (다른 사람)", new() { Timeout = 15000 });
        await card.GetByRole(AriaRole.Button, new() { Name = "내 것으로 바꾸기" }).ClickAsync();
        await ShowsAsync(other.Locator("#list"), "코스모스 6 · 나");
        await Assertions.Expect(page.Locator("[data-bohm-records-card]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_colleague_opens_the_link_and_both_people_see_what_the_other_adds()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        await using var server = await RunningHost.StartAsync(configure: o => o with
        {
            Server = new CompanyServerOptions { Port = 0, Address = IPAddress.Loopback, Name = "Test server", Time = TimeProvider.System },
        });
        var company = server.Services.GetRequiredService<CompanyServer>();
        var code = await company.State.CurrentCodeAsync(renew: false, Cancel);
        using (var control = _desktop.ControlClient())
        using (await control.PostAsync("/__control/sharing/server",
            new StringContent(JsonSerializer.Serialize(new { connection = $"{code.Code} http://127.0.0.1:{server.NetworkPort}", name = "박지민" }), Encoding.UTF8, "application/json"), Cancel)) { }

        var id = await _desktop.AdoptAsync(LoansApp);
        var mine = await OpenAsync(id);
        await AddAsync(mine.MainFrame, "데미안");
        await mine.WaitForFunctionAsync("bohmRecords.unsaved() === 0");
        await mine.CloseAsync();

        string link;
        using (var control = _desktop.ControlClient())
        {
            using (await control.PostAsync($"/__control/apps/{id}/sharing", null, Cancel)) { }
            using var invited = await control.PostAsync($"/__control/apps/{id}/sharing/people", JsonContent.Create(new { name = "한현우" }), Cancel);
            link = (string)JsonNode.Parse(await invited.Content.ReadAsStringAsync(Cancel))!["invited"]!["link"]!;
        }

        // The colleague's browser, in a context of its own (another person's computer).
        await using var colleagueContext = await _browser!.NewContextAsync(new() { Locale = "ko-KR" });
        var colleague = await colleagueContext.NewPageAsync();
        await colleague.GotoAsync(link);
        await Assertions.Expect(colleague.Locator("#about")).ToContainTextAsync("박지민 님이 함께 쓰자고 했습니다");
        await Assertions.Expect(colleague.Locator("#who")).ToContainTextAsync("한현우");
        Assert.DoesNotContain("#k=", colleague.Url, StringComparison.Ordinal);
        var app = colleague.FrameLocator("#frame");
        await ShowsAsync(app.Locator("#list"), "데미안 · 박지민");

        // The sandboxed frame has no origin of its own: nothing it keeps reaches the server's own storage.
        var frame = colleague.Frames.Single(f => f.Url.Contains("/app?t=", StringComparison.Ordinal));
        Assert.Equal("null", await frame.EvaluateAsync<string>("self.origin"));

        // The sharer's page on their computer and the colleague's page write to the same records.
        mine = await OpenAsync(id);
        await ShowsAsync(mine.Locator("#list"), "데미안 · 박지민");
        await AddAsync(frame, "모모");
        await ShowsAsync(mine.Locator("#list"), "데미안 · 박지민", "모모 · 한현우");
        await AddAsync(mine.MainFrame, "코스모스");
        await ShowsAsync(app.Locator("#list"), "데미안 · 박지민", "모모 · 한현우", "코스모스 · 박지민");

        // Out of reach: the line above says so and how much waits in this window; once it answers, «n건 보냈습니다» and it is there.
        await colleagueContext.SetOfflineAsync(true);
        await AddAsync(frame, "어린 왕자");
        await Assertions.Expect(colleague.Locator("#strip")).ToContainTextAsync("회사 서버에 닿지 않습니다", new() { Timeout = 20000 });
        await Assertions.Expect(colleague.Locator("#strip")).ToContainTextAsync("입력한 1건은 이 창에만 있습니다");
        await colleagueContext.SetOfflineAsync(false);
        await Assertions.Expect(colleague.Locator("#strip")).ToContainTextAsync("1건 보냈습니다", new() { Timeout = 20000 });
        await ShowsAsync(mine.Locator("#list"), "데미안 · 박지민", "모모 · 한현우", "코스모스 · 박지민", "어린 왕자 · 한현우");

        // A reload of the link (the key is kept by the browser now) opens it again.
        await colleague.ReloadAsync();
        await ShowsAsync(colleague.FrameLocator("#frame").Locator("#list"), "데미안 · 박지민", "모모 · 한현우", "코스모스 · 박지민", "어린 왕자 · 한현우");
    }
}
