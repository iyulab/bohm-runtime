// The page an invitation link opens on a company server. It keeps the link's key for this browser (the address's fragment is
// never sent to the server), asks the server whom the key belongs to, and shows the application in a sandboxed frame with a
// line saying who invited whom, where the records are kept and that the application cannot connect outside. Before the key
// is checked it names nothing: an address without a good key looks the same for every application, and for none.
(function () {
  "use strict";
  var ko = /^ko\b/i.test(navigator.language || "");
  var words = ko ? {
    invited: function (who) { return "· " + who + " 님이 함께 쓰자고 했습니다 · 회사 서버에 저장 · 이 앱은 밖으로 연결하지 못합니다"; },
    viewing: function (n, me) { return n + "명 보는 중 · " + me + "로 들어옴"; },
    offline: "서버에 닿지 않음 — 다시 닿으면 저절로 저장합니다",
    unsaved: function (n) { return "저장 안 됨 " + n + "건"; },
    needLink: "이 주소를 열려면 링크가 필요합니다",
    needLinkText: "함께 쓰자고 한 사람이 보낸 링크로 여세요. 링크를 받은 사람만 열 수 있습니다.",
    revoked: "초대가 거둬졌습니다",
    revokedText: "함께 쓰자고 한 사람이 이 초대를 거둬, 이제 이 앱을 열거나 저장할 수 없습니다. 다시 함께 쓰려면 그 사람에게 새 링크를 받으세요.",
    refused: "이 링크로는 열 수 없습니다",
    refusedText: "초대가 거둬졌거나 맞지 않는 링크입니다. 함께 쓰자고 한 사람에게 새 링크를 받으세요.",
    unreachable: "회사 서버에 닿지 않습니다",
    unreachableText: "사내망에 연결되어 있는지 확인한 뒤 새로 고치세요."
  } : {
    invited: function (who) { return "· " + who + " invited you · kept on your company server · this app cannot connect outside"; },
    viewing: function (n, me) { return n + " looking · you are " + me; },
    offline: "Server out of reach — saved automatically once it answers",
    unsaved: function (n) { return n + " not saved yet"; },
    needLink: "This address needs a link",
    needLinkText: "Open it with the link the person who invited you sent. Only people with a link can open it.",
    revoked: "Your invitation was taken back",
    revokedText: "The person who invited you took this invitation back, so this app can no longer be opened or saved here. Ask them for a new link to work on it together again.",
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

  var $ = function (id) { return document.getElementById(id); };
  function notice(title, text) {
    $("band").hidden = true;
    $("frame").hidden = true;
    $("notice").hidden = false;
    $("notice-title").textContent = title;
    $("notice-text").textContent = text;
  }

  function me() {
    return fetch("/__share/v1/apps/" + slug + "/me", { headers: { "X-Bohm-Key": key }, credentials: "omit" }).then(function (response) {
      if (response.status === 403)
        return response.json().then(function (why) { return { refused: true, revoked: why && why.reason === "revoked" }; }, function () { return { refused: true }; });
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

  function refusedNotice(who) {
    if (who.revoked) notice(words.revoked, words.revokedText); else notice(words.refused, words.refusedText);
  }

  if (!key) { notice(words.needLink, words.needLinkText); return; }
  me().then(function (who) {
    if (who.refused) { refusedNotice(who); return; }
    band(who);
    $("band").hidden = false;
    $("notice").hidden = true;
    var frame = $("frame");
    frame.src = "/a/" + slug + "/app?t=" + encodeURIComponent(who.ticket) + "#k=" + encodeURIComponent(key);
    frame.hidden = false;
    // The application's page says at once when the server refuses it (an invitation taken back) — ask why and say so.
    window.addEventListener("message", function (event) {
      if (event.source !== frame.contentWindow || !event.data || event.data.bohmRecords !== "refused") return;
      me().then(function (again) { if (again.refused) refusedNotice(again); }, function () { /* out of reach: the next look says */ });
    });
    // Who else is looking, now and then.
    setInterval(function () {
      me().then(function (again) { if (again.refused) refusedNotice(again); else band(again); }, function () { /* the frame says when the server is out of reach */ });
    }, 20000);
  }, function () { notice(words.unreachable, words.unreachableText); });
})();
