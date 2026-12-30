// The page an invitation link opens on a company server. It keeps the link's key for this browser (the address's fragment is
// never sent to the server), asks the server whom the key belongs to, and shows the application in a sandboxed frame with a
// line saying who invited whom, where the records are kept and that the application cannot connect outside. Before the key
// is checked it names nothing: an address without a good key looks the same for every application, and for none.
(function () {
  "use strict";
  var ko = /^ko\b/i.test(navigator.language || "");
  var words = ko ? {
    invited: function (who) { return "· " + who + " 님이 함께 쓰자고 했습니다 · 회사 서버에 저장 · 이 앱은 밖으로 연결하지 못합니다"; },
    viewing: function (n, me) { return n + "명 보는 중 · " + me + " 이름으로 들어옴"; },
    offline: "회사 서버에 닿지 않습니다",
    offlineText: function (n) { return n > 0 ? "· 입력한 " + n + "건은 이 창에만 있습니다 — 서버에 닿으면 저절로 보냅니다. 이 창을 닫지 마세요." : "— 다시 닿으면 저절로 이어집니다."; },
    retrying: "다시 시도 중",
    sent: function (n) { return n + "건 보냈습니다"; },
    needLink: "이 주소를 열려면 링크가 필요합니다",
    needLinkText: "함께 쓰자고 한 사람이 보낸 링크로 여세요. 링크를 받은 사람만 열 수 있습니다.",
    revoked: "초대가 거둬졌습니다",
    revokedText: "함께 쓰자고 한 사람이 이 초대를 거둬, 이제 이 앱을 열거나 저장할 수 없습니다. 다시 함께 쓰려면 그 사람에게 새 링크를 받으세요.",
    revokedOpen: "— 이 창에서는 더 저장하지 않습니다. 칸에 적던 글과 저장되지 않은 것은 이 창에만 있으니 필요하면 복사하세요. 다시 함께 쓰려면 새 링크를 받으세요.",
    ended: function (by) { return by + " 님이 함께 쓰기를 끝냈습니다"; },
    endedText: function (by) { return "이 앱은 이제 " + by + " 님의 PC 에만 있어, 여기서 열거나 저장할 수 없습니다. 지금까지 모두가 저장한 기록은 그 PC 로 옮겨졌습니다."; },
    endedOpen: function (by) { return "— 지금까지 저장한 기록은 " + by + " 님의 PC 로 옮겨졌습니다. 이 창에서는 더 저장하지 않으니, 적어 둔 입력은 복사해 전하세요."; },
    fresh: function (note) { return "새 판이 있습니다" + (note ? " — " + note : ""); },
    freshText: function (by) { return by + " 님이 앱을 고쳤습니다. 기록은 모두 그대로이고, 지금 칸에 적던 것은 새 판으로 함께 옮겨집니다."; },
    freshGo: "새 판으로 바꾸기",
    freshSending: "보내지 않은 입력을 먼저 보내는 중…",
    left: "새 판에 자리가 없는 입력",
    leftText: function (rows) { return "— 아래 내용을 복사해 알맞은 칸에 다시 적으세요: " + rows; },
    leftOk: "닫기",
    refused: "이 링크로는 열 수 없습니다",
    refusedText: "초대가 거둬졌거나 맞지 않는 링크입니다. 함께 쓰자고 한 사람에게 새 링크를 받으세요.",
    unreachable: "회사 서버에 닿지 않습니다",
    unreachableText: "사내망에 연결되어 있는지 확인한 뒤 새로 고치세요."
  } : {
    invited: function (who) { return "· " + who + " invited you · kept on your company server · this app cannot connect outside"; },
    viewing: function (n, me) { return n + " looking · you are " + me; },
    offline: "Your company server does not answer",
    offlineText: function (n) { return n > 0 ? "· " + n + " entered here are only in this window — they are sent as soon as the server answers. Keep this window open." : "— it picks up again on its own once the server answers."; },
    retrying: "Trying again",
    sent: function (n) { return n + " sent"; },
    needLink: "This address needs a link",
    needLinkText: "Open it with the link the person who invited you sent. Only people with a link can open it.",
    revoked: "Your invitation was taken back",
    revokedText: "The person who invited you took this invitation back, so this app can no longer be opened or saved here. Ask them for a new link to work on it together again.",
    revokedOpen: "— nothing more is saved from this window. What you were typing and what is not saved are only in this window; copy what you need. Ask for a new link to work on it together again.",
    ended: function (by) { return by + " ended sharing this app"; },
    endedText: function (by) { return "This app is now only on " + by + "'s computer, so it can no longer be opened or saved here. Every record saved so far went to that computer."; },
    endedOpen: function (by) { return "— every record saved so far went to " + by + "'s computer. Nothing more is saved from this window; copy what you typed to pass it on."; },
    fresh: function (note) { return "A new version is ready" + (note ? " — " + note : ""); },
    freshText: function (by) { return by + " changed the app. Every record stays as it is, and what you are typing now moves to the new version with you."; },
    freshGo: "Switch to the new version",
    freshSending: "Sending what is not sent yet first…",
    left: "Typed here, with no place in the new version",
    leftText: function (rows) { return "— copy it into the right field again: " + rows; },
    leftOk: "Close",
    refused: "This link no longer opens it",
    refusedText: "The invitation was taken back, or the link is not right. Ask the person who invited you for a new link.",
    unreachable: "Your company server does not answer",
    unreachableText: "Check that you are on the company network, then reload."
  };
  document.documentElement.lang = ko ? "ko" : "en";

  var slug = location.pathname.split("/")[2];
  var store = "bohm-key-" + slug;
  var key = null;
  var parts = location.hash.slice(1).split("&");
  var kept = parts.filter(function (p) { if (p.indexOf("k=") === 0) { key = decodeURIComponent(p.slice(2)); return false; } return true; });
  if (key) {
    try { localStorage.setItem(store, key); } catch (e) { /* kept for this page only */ }
    history.replaceState(null, "", location.pathname + (kept.join("") ? "#" + kept.join("&") : ""));
  } else {
    try { key = localStorage.getItem(store); } catch (e) { key = null; }
  }

  // Another link opened in the same tab changes only the fragment — the page is not loaded again by the browser. Start over
  // with the new key rather than keep saying what the old one was told.
  window.addEventListener("hashchange", function () { if (/(^#|&)k=/.test(location.hash)) location.reload(); });

  var $ = function (id) { return document.getElementById(id); };
  var closed = false;
  function notice(title, text) {
    $("band").hidden = true;
    $("frame").hidden = true;
    $("strip").hidden = true;
    unsaved = 0;   // nothing here can be sent any more: leaving needs no question
    $("notice").hidden = false;
    $("notice-title").textContent = title;
    $("notice-text").textContent = text;
  }

  function me() {
    return fetch("/__share/v1/apps/" + slug + "/me", { headers: { "X-Bohm-Key": key }, credentials: "omit" }).then(function (response) {
      if (response.status === 403)
        return response.json().then(function (why) {
          return { refused: true, revoked: !!why && why.reason === "revoked", endedBy: why && why.reason === "ended" ? why.by || "" : null };
        }, function () { return { refused: true }; });
      if (!response.ok) throw new Error(String(response.status));
      return response.json();
    });
  }

  function band(who) {
    $("title").textContent = who.title;
    $("about").textContent = words.invited(who.inviter);
    $("who").textContent = words.viewing(Math.max(1, who.viewing), who.me);
    document.title = who.title;
  }

  // What the application's page says about its records: the server out of reach and how much waits in this window, then «n sent».
  // While the frame moves on to a new version, the page on its way out may still say «out of reach» (WebKit fails its waiting
  // request); nothing it says then is shown, until the new page has said it is there.
  var unsaved = 0, waited = 0, sentTimer = 0, replacing = false;
  function strip(kind, title, text, retry) {
    var el = $("strip");
    el.hidden = !kind;
    el.className = kind || "";
    $("strip-title").textContent = title || "";
    $("strip-text").textContent = text || "";
    $("strip-retry").textContent = retry || "";
  }
  function recordsStatus(online, count) {
    if (replacing && !online) return;
    replacing = false;
    unsaved = count;
    if (closed) return;
    if (!online) {
      clearTimeout(sentTimer);
      waited = Math.max(waited, count);
      strip("bad", words.offline, words.offlineText(count), words.retrying);
      return;
    }
    if (closed) return;
    if (count > 0) return;   // still sending
    if (waited > 0) {
      strip("good", words.sent(waited), "", "");
      waited = 0;
      clearTimeout(sentTimer);
      sentTimer = setTimeout(function () { strip(null); }, 3000);
    } else if ($("strip").className === "bad") strip(null);
  }
  // Leaving with entries only this window holds: the browser asks first.
  window.addEventListener("beforeunload", function (event) {
    if (unsaved > 0) { event.preventDefault(); event.returnValue = ""; }
  });

  // Refused: before the application was shown, a page that says why; with it open, a line over it — what the person typed stays in
  // its fields, to copy, since nothing more is saved from here.
  function refusedNotice(who) {
    var open = !$("frame").hidden;
    if (open && (who.revoked || who.endedBy !== null && who.endedBy !== undefined)) {
      closed = true;
      unsaved = 0;
      $("who").textContent = "";   // nobody is looking any more, and this window is no longer in
      $("fresh").hidden = true;
      if (who.revoked) strip("bad", words.revoked, words.revokedOpen, "");
      else strip("bad", words.ended(who.endedBy), words.endedOpen(who.endedBy), "");
      return;
    }
    if (who.revoked) notice(words.revoked, words.revokedText);
    else if (who.endedBy !== null && who.endedBy !== undefined) notice(words.ended(who.endedBy), words.endedText(who.endedBy));
    else notice(words.refused, words.refusedText);
  }

  // A new version of the application: said, never switched to on its own. Switching sends what waits first, takes the fields the
  // person filled in, loads the new version and puts them back; what has no place there is shown to copy.
  var shown = 0, carrying = null, inviter = "";
  function fresh(who) {
    if (closed || !(who.revision > shown) || carrying) return;
    $("fresh-title").textContent = words.fresh(who.note || "");
    $("fresh-text").textContent = words.freshText(who.inviter || inviter);
    var go = $("fresh-go");
    go.textContent = words.freshGo;
    go.hidden = false;
    go.disabled = false;
    go.onclick = switchVersion;
    $("fresh").hidden = false;
  }
  function switchVersion() {
    var go = $("fresh-go");
    go.disabled = true;
    var frame = $("frame");
    function ask() {
      if (closed) return;
      if (unsaved > 0) { $("fresh-text").textContent = words.freshSending; setTimeout(ask, 500); return; }
      carrying = { fields: null };
      frame.contentWindow.postMessage({ bohmRecords: "collect" }, "*");
    }
    ask();
  }
  function collected(data) {
    var frame = $("frame");
    if (!carrying || closed) return;
    if (Number(data.unsaved) > 0) { carrying = null; $("fresh-text").textContent = words.freshSending; setTimeout(switchVersion, 500); return; }
    carrying.fields = Array.isArray(data.fields) ? data.fields : [];
    me().then(function (who) {
      if (who.refused) { carrying = null; refusedNotice(who); return; }
      shown = who.revision || shown;
      band(who);
      replacing = true;
      frame.src = "/a/" + slug + "/app?t=" + encodeURIComponent(who.ticket) + "#k=" + encodeURIComponent(key);
    }, function () { carrying = null; $("fresh-go").disabled = false; });
  }
  function loaded() {
    replacing = false;
    if (!carrying || !carrying.fields) return;
    if (!carrying.fields.length) { carrying = null; $("fresh").hidden = true; return; }
    $("frame").contentWindow.postMessage({ bohmRecords: "restore", fields: carrying.fields }, "*");
  }
  function restored(data) {
    carrying = null;
    var left = Array.isArray(data.left) ? data.left : [];
    if (!left.length) { $("fresh").hidden = true; return; }
    $("fresh-title").textContent = words.left;
    $("fresh-text").textContent = words.leftText(left.map(function (f) { return (f.label ? f.label + ": " : "") + f.value; }).join(" · "));
    var go = $("fresh-go");
    go.textContent = words.leftOk;
    go.disabled = false;
    go.onclick = function () { $("fresh").hidden = true; };
    $("fresh").hidden = false;
  }

  if (!key) { notice(words.needLink, words.needLinkText); return; }
  me().then(function (who) {
    if (who.refused) { refusedNotice(who); return; }
    band(who);
    shown = who.revision || 0;
    inviter = who.inviter;
    $("band").hidden = false;
    $("notice").hidden = true;
    var frame = $("frame");
    frame.addEventListener("load", loaded);
    frame.src = "/a/" + slug + "/app?t=" + encodeURIComponent(who.ticket) + "#k=" + encodeURIComponent(key);
    frame.hidden = false;
    // The application's page says at once when the server refuses it (an invitation taken back) — ask why and say so.
    window.addEventListener("message", function (event) {
      if (event.source !== frame.contentWindow || !event.data) return;
      if (event.data.bohmRecords === "status") { recordsStatus(event.data.online !== false, Number(event.data.unsaved) || 0); return; }
      if (event.data.bohmRecords === "collected") { collected(event.data); return; }
      if (event.data.bohmRecords === "restored") { restored(event.data); return; }
      if (event.data.bohmRecords !== "refused") return;
      me().then(function (again) { if (again.refused) refusedNotice(again); }, function () { /* out of reach: the next look says */ });
    });
    // Who else is looking, and whether there is a new version, now and then.
    setInterval(function () {
      if (closed) return;
      me().then(function (again) { if (again.refused) refusedNotice(again); else { band(again); fresh(again); } }, function () { /* the frame says when the server is out of reach */ });
    }, 10000);
  }, function () { notice(words.unreachable, words.unreachableText); });
})();
