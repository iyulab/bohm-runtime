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

    // A list whose rows turn into fields when the person presses the row's edit button, all drawn again on every change.
    // __SAVE__ is the record the save starts from: the one the row was drawn with, or one read again at that moment.
    private const string RowEditApp = """
        <!doctype html>
        <html><head><meta charset="utf-8"><title>대출 장부</title></head>
        <body>
          <input id="title"><button id="add">추가</button>
          <table><tbody id="list"></tbody></table>
          <script>
            const body = document.getElementById('list');
            let loans = [], editing = null;
            const el = (tag, props, ...kids) => { const e = Object.assign(document.createElement(tag), props); e.append(...kids); return e; };
            function render() {
              body.textContent = '';
              loans.forEach((l) => {
                if (editing !== l._id) {
                  body.append(el('tr', {}, el('td', { className: 't' }, l.title), el('td', { className: 'w' }, l.who || ''),
                    el('td', {}, el('button', { className: 'edit', onclick: () => { editing = l._id; render(); } }, '수정'))));
                  return;
                }
                const title = el('input', { id: 'eTitle', value: l.title }), who = el('input', { id: 'eWho', value: l.who || '' });
                body.append(el('tr', {}, el('td', {}, title), el('td', {}, who), el('td', {},
                  el('button', { id: 'save', onclick: () => { bohmRecords.put('loans', Object.assign({}, __SAVE__, { title: title.value, who: who.value })); editing = null; render(); } }, '저장'),
                  el('button', { id: 'cancel', onclick: () => { editing = null; render(); } }, '취소'))));
              });
            }
            document.getElementById('add').onclick = () => { bohmRecords.put('loans', { title: document.getElementById('title').value, who: '정우진' }); document.getElementById('title').value = ''; };
            bohmRecords.subscribe('loans', (rows) => { loans = rows; render(); });
            loans = bohmRecords.list('loans'); render();
          </script>
        </body></html>
        """;

    // The edit form is part of the page and stays; the record is read again when saving.
    private const string FormEditApp = """
        <!doctype html>
        <html><head><meta charset="utf-8"><title>대출 장부</title></head>
        <body>
          <input id="title"><button id="add">추가</button>
          <form id="f" hidden><input id="eTitle"><input id="eWho"><button id="save">저장</button></form>
          <table><tbody id="list"></tbody></table>
          <script>
            let editing = null;
            const $ = (id) => document.getElementById(id);
            function render(loans) {
              $('list').innerHTML = loans.map((l) => '<tr><td class="t">' + l.title + '</td><td class="w">' + (l.who || '') + '</td><td><button class="edit" data-id="' + l._id + '">수정</button></td></tr>').join('');
              document.querySelectorAll('.edit').forEach((b) => b.onclick = () => { editing = b.dataset.id; const l = bohmRecords.get('loans', editing); $('eTitle').value = l.title; $('eWho').value = l.who; $('f').hidden = false; });
            }
            $('f').onsubmit = (e) => { e.preventDefault(); bohmRecords.put('loans', Object.assign({}, bohmRecords.get('loans', editing), { title: $('eTitle').value, who: $('eWho').value })); $('f').hidden = true; };
            $('add').onclick = () => { bohmRecords.put('loans', { title: $('title').value, who: '정우진' }); $('title').value = ''; };
            bohmRecords.subscribe('loans', render); render(bohmRecords.list('loans'));
          </script>
        </body></html>
        """;

    public static TheoryData<string, bool> EditingApps => new()
    {
        { RowEditApp.Replace("__SAVE__", "l", StringComparison.Ordinal), true },
        { RowEditApp.Replace("__SAVE__", "l", StringComparison.Ordinal), false },
        { RowEditApp.Replace("__SAVE__", "bohmRecords.get('loans', l._id)", StringComparison.Ordinal), true },
        { RowEditApp.Replace("__SAVE__", "bohmRecords.get('loans', l._id)", StringComparison.Ordinal), false },
        { FormEditApp, true },
        { FormEditApp, false },
    };

    private async Task<(IPage First, IPage Second)> TwoPeopleAsync(string app, string title)
    {
        var id = await _desktop.AdoptAsync(app);
        var first = await OpenAsync(id);
        var second = await OpenAsync(id);
        await AddAsync(first.MainFrame, title);
        await Assertions.Expect(second.Locator("td.t")).ToHaveTextAsync([title], new() { Timeout = 15000 });
        return (first, second);
    }

    /// <summary>The first page's person changes the first record's "who", the way a person does.</summary>
    private static async Task ChangeWhoAsync(IPage page, string who)
    {
        await page.Locator(".edit").First.ClickAsync();
        await page.FillAsync("#eWho", who);
        await page.ClickAsync("#save");
        await Assertions.Expect(page.Locator("td.w").First).ToHaveTextAsync(who);
    }

    [Theory]
    [MemberData(nameof(EditingApps))]
    public async Task What_a_person_is_typing_into_an_open_edit_survives_someone_elses_change_and_both_values_are_shown_on_saving(string app, bool typedBefore)
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var (first, second) = await TwoPeopleAsync(app, "모모");

        await second.ClickAsync(".edit");
        if (typedBefore) await second.FillAsync("#eWho", "정우진(5층)");
        await ChangeWhoAsync(first, "정우진(3층)");
        await first.WaitForFunctionAsync("bohmRecords.unsaved() === 0");
        await Task.Delay(1500, Cancel);   // well after the news reached the page: the pace of a person

        if (typedBefore) await Assertions.Expect(second.Locator("#eWho")).ToHaveValueAsync("정우진(5층)");
        else await second.FillAsync("#eWho", "정우진(5층)");
        await second.ClickAsync("#save");

        var card = second.Locator("[data-bohm-records-card] .card");
        await Assertions.Expect(card.Locator(".theirs")).ToContainTextAsync("정우진 → 정우진(3층)", new() { Timeout = 15000 });
        await Assertions.Expect(card.Locator(".mine")).ToContainTextAsync("정우진 → 정우진(5층)");
        await Assertions.Expect(first.Locator("td.w")).ToHaveTextAsync(["정우진(3층)"]);
    }

    [Fact]
    public async Task Someone_adding_another_record_does_not_disturb_an_open_edit_and_shows_once_the_edit_is_closed()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var (first, second) = await TwoPeopleAsync(RowEditApp.Replace("__SAVE__", "l", StringComparison.Ordinal), "모모");
        await second.ClickAsync(".edit");
        await second.FillAsync("#eWho", "박서연(5층)");
        await AddAsync(first.MainFrame, "데미안");
        await first.WaitForFunctionAsync("bohmRecords.unsaved() === 0");
        await Task.Delay(1500, Cancel);
        await Assertions.Expect(second.Locator("#eWho")).ToHaveValueAsync("박서연(5층)");

        await second.ClickAsync("#cancel");
        await Assertions.Expect(second.Locator("td.t")).ToHaveTextAsync(["모모", "데미안"], new() { Timeout = 5000 });

        // An edit nobody else touched saves without a card, and the news that waited arrives with it.
        await second.Locator(".edit").First.ClickAsync();
        await second.FillAsync("#eWho", "박서연(5층)");
        await AddAsync(first.MainFrame, "코스모스");
        await first.WaitForFunctionAsync("bohmRecords.unsaved() === 0");
        await second.ClickAsync("#save");
        await Assertions.Expect(second.Locator("td.t")).ToHaveTextAsync(["모모", "데미안", "코스모스"], new() { Timeout = 5000 });
        await Assertions.Expect(first.Locator("td.w").First).ToHaveTextAsync("박서연(5층)", new() { Timeout = 15000 });
        await Assertions.Expect(second.Locator("[data-bohm-records-card]")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Text_left_in_the_field_for_a_new_record_does_not_hold_back_what_others_add()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        var (first, second) = await TwoPeopleAsync(RowEditApp.Replace("__SAVE__", "l", StringComparison.Ordinal), "모모");
        await second.FillAsync("#title", "적다 만 제목");
        await AddAsync(first.MainFrame, "데미안");
        await Assertions.Expect(second.Locator("td.t")).ToHaveTextAsync(["모모", "데미안"], new() { Timeout = 5000 });
        await Assertions.Expect(second.Locator("#title")).ToHaveValueAsync("적다 만 제목");
    }

    [Fact]
    public async Task A_page_drawn_whole_again_keeps_what_was_typed_and_a_table_of_fields_keeps_hearing_others()
    {
        Assert.SkipWhen(_browser is null, NoBrowser);
        const string App = """
            <!doctype html>
            <html><head><meta charset="utf-8"><title>비품</title></head><body><div id="root"></div>
              <script>
                const root = document.getElementById('root');
                function render(rows) {
                  root.innerHTML = '<input id="title" placeholder="새 비품"><button id="add">추가</button><table>' + rows.map((r) => '<tr><td class="t">' + r.title + '</td><td><input class="n" data-id="' + r._id + '" value="' + r.count + '"></td></tr>').join('') + '</table>';
                  root.querySelector('#add').onclick = () => bohmRecords.put('items', { title: root.querySelector('#title').value, count: '7' });
                  root.querySelectorAll('.n').forEach((i) => i.onchange = () => bohmRecords.put('items', Object.assign({}, bohmRecords.get('items', i.dataset.id), { count: i.value })));
                }
                bohmRecords.subscribe('items', render); render(bohmRecords.list('items'));
              </script></body></html>
            """;
        var (first, second) = await TwoPeopleAsync(App, "토너");
        await second.Locator("#title").PressSequentiallyAsync("복사");
        await AddAsync(first.MainFrame, "풀");
        await Assertions.Expect(second.Locator("td.t")).ToHaveTextAsync(["토너", "풀"], new() { Timeout = 5000 });
        await second.Keyboard.TypeAsync("지");   // still in the field, where the person left off
        await Assertions.Expect(second.Locator("#title")).ToHaveValueAsync("복사지");

        await second.Locator(".n").First.FillAsync("8");
        await second.Locator(".n").First.PressAsync("Tab");
        await Assertions.Expect(first.Locator(".n").First).ToHaveValueAsync("8", new() { Timeout = 5000 });
        await AddAsync(first.MainFrame, "가위");
        await Assertions.Expect(second.Locator("td.t")).ToHaveTextAsync(["토너", "풀", "가위"], new() { Timeout = 5000 });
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

        // Switching to a new version: a page being replaced may say «out of reach» on its way out (WebKit fails its waiting request
        // as the frame moves on). That is not the server's state, and no such line is left over the new version.
        frame = colleague.Frames.Single(f => f.Url.Contains("/app?t=", StringComparison.Ordinal));
        await frame.EvaluateAsync("() => addEventListener('beforeunload', () => parent.postMessage({ bohmRecords: 'status', online: false, unsaved: 0 }, '*'))");
        using (var control = _desktop.ControlClient())
        using (var revised = await control.PostAsync($"/__control/apps/{id}/revisions", new ByteArrayContent(Encoding.UTF8.GetBytes(LoansApp + "<p id=\"second\">2</p>")), Cancel))
            Assert.True(revised.IsSuccessStatusCode, await revised.Content.ReadAsStringAsync(Cancel));
        await colleague.Locator("#fresh-go").ClickAsync(new() { Timeout = 30000 });
        await Assertions.Expect(app.Locator("#second")).ToBeVisibleAsync(new() { Timeout = 15000 });
        await Assertions.Expect(colleague.Locator("#fresh")).ToBeHiddenAsync();
        await Assertions.Expect(colleague.Locator("#strip")).ToBeHiddenAsync();

        // The new version still says when the server really is out of reach.
        await colleagueContext.SetOfflineAsync(true);
        frame = colleague.Frames.Single(f => f.Url.Contains("/app?t=", StringComparison.Ordinal));
        await AddAsync(frame, "침묵의 봄");
        await Assertions.Expect(colleague.Locator("#strip")).ToContainTextAsync("회사 서버에 닿지 않습니다", new() { Timeout = 20000 });
    }
}
