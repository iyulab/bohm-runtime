// The administration page of a runtime run as an organization's server. Its words follow the browser's language.
(function () {
  "use strict";
  var words = {
    en: {
      title: "Bohm company server", adminOnly: "administration — for the administrator only", lanOnly: "Company network only",
      lockedTitle: "Open the administration address",
      lockedBody: "This page is for the person who runs the server. Open the administration address the server printed when it started (with Docker: docker logs bohm).",
      ready: "The server is ready", readyNote: "It runs the same runtime as Bohm on people's computers and needs no internet.",
      installTitle: "Installed", installNote: "one container, which starts again by itself when the server restarts; data stays in one folder on this server.",
      httpsTitle: "Company certificate", httpsNote: "HTTPS with your organization's certificate: colleagues' browsers show no warning.",
      httpTitle: "No certificate yet", httpNote: "served over HTTP: browsers call the address not secure and turn some features off. Give the server your organization's certificate (step 3 of the setup sheet).",
      portTitle: "Firewall", portNote: function (port) { return "Only port " + port + " of this server, from the company network."; },
      codeTitle: "Give Bohm the connection code",
      codeNote: "Paste it into Bohm › Settings › Company server on the computer of whoever will share applications. A code works for 24 hours; it can be used more than once.",
      copy: "Copy", renew: "New code", copied: "Copied — the code and this server's address",
      expires: function (hours) { return hours <= 1 ? "Expires within the hour." : "Expires in " + hours + " hours."; },
      peopleTitle: "Connected people", peopleEmpty: "Nobody yet. Once someone pastes the code in Bohm, they appear here.",
      since: function (date) { return "since " + date; },
      appsTitle: "Applications shared on this server", appsEmpty: "None yet. In Bohm, open an application and choose «Share…»; it appears here.",
      appNote: function (owner, invited, date) { return owner + " · " + invited + " invited · since " + date; },
      keepsTitle: "What this server keeps to",
      keepsData: "Data stays on this server's disk.",
      keepsOut: "The server makes no connection outside the company network.",
      keepsAi: "No AI keys are on this server — AI calls from colleagues' browsers are off.",
      failed: "The server could not be read just now. Reload the page."
    },
    ko: {
      title: "Bohm 회사 서버", adminOnly: "관리자만 보는 화면", lanOnly: "사내망 안에서만",
      lockedTitle: "관리 주소로 여세요",
      lockedBody: "이 화면은 서버를 놓은 사람이 봅니다. 서버가 켜질 때 알린 «관리 주소»를 여세요(Docker 라면 docker logs bohm).",
      ready: "서버가 준비됐습니다", readyNote: "사람들의 PC 에서 도는 Bohm 과 같은 런타임이 돕니다. 인터넷이 필요 없습니다.",
      installTitle: "설치", installNote: "컨테이너 하나 · 서버가 켜지면 저절로 시작 · 데이터는 이 서버 디스크의 한 폴더",
      httpsTitle: "사내 인증서", httpsNote: "회사 인증서로 HTTPS: 동료 브라우저에 경고가 뜨지 않습니다.",
      httpTitle: "인증서 아직 없음", httpNote: "HTTP 로 열려 있어 브라우저가 «안전하지 않음»으로 보이고 일부 기능을 끕니다. 서버에 회사 인증서를 주세요(안내 글 3 단계).",
      portTitle: "방화벽", portNote: function (port) { return "이 서버의 " + port + " 하나만, 사내망에서"; },
      codeTitle: "Bohm 에 연결 코드 건네기",
      codeNote: "앱을 올릴 사람의 Bohm 설정 › 회사 서버에 붙여 넣습니다. 코드는 24시간 동안 쓸 수 있고 여러 사람이 써도 됩니다.",
      copy: "복사", renew: "새 코드", copied: "복사했습니다 — 코드와 이 서버의 주소",
      expires: function (hours) { return hours <= 1 ? "한 시간 안에 만료됩니다." : hours + "시간 뒤 만료됩니다."; },
      peopleTitle: "연결한 사람", peopleEmpty: "아직 없습니다. 누군가 Bohm 에 코드를 붙여 넣으면 여기에 나타납니다.",
      since: function (date) { return date + " 부터"; },
      appsTitle: "이 서버에서 함께 쓰는 앱", appsEmpty: "아직 없습니다. Bohm 에서 앱을 열고 «함께 쓰기…»를 고르면 여기에 나타납니다.",
      appNote: function (owner, invited, date) { return owner + " · 초대 " + invited + "명 · " + date + " 부터"; },
      keepsTitle: "지킬 것",
      keepsData: "데이터는 이 서버 디스크에만 있습니다.",
      keepsOut: "서버는 사내망 밖으로 연결하지 않습니다.",
      keepsAi: "AI 키는 이 서버에 없습니다 — 동료 브라우저의 AI 호출은 꺼져 있습니다.",
      failed: "지금 서버를 읽지 못했습니다. 화면을 새로 고치세요."
    }
  };
  var lang = /^ko\b/i.test(navigator.language || "") ? "ko" : "en";
  var t = words[lang];
  document.documentElement.lang = lang;
  document.title = t.title;
  Array.prototype.forEach.call(document.querySelectorAll("[data-t]"), function (el) {
    var value = t[el.getAttribute("data-t")];
    if (typeof value === "string") el.textContent = value;
  });
  var $ = function (id) { return document.getElementById(id); };
  var port = location.port || (location.protocol === "https:" ? "443" : "80");
  var current = null;

  function show(view) {
    current = view;
    $("locked").hidden = true;
    $("failed").hidden = true;
    $("admin").hidden = false;
    $("meta").textContent = (view.serverName ? view.serverName + " · " : "") + view.version + " · " + t.adminOnly;
    if (view.serverName) document.title = view.serverName;
    $("https-ok").hidden = !view.https;
    $("https-no").hidden = view.https;
    $("port-note").textContent = t.portNote(port);
    $("code").textContent = view.code;
    var hours = Math.max(1, Math.round((new Date(view.codeExpiresAt) - new Date()) / 3600000));
    $("expires").textContent = t.expires(hours);
    fill("people", view.people.map(function (p) { return [p.personName, t.since(day(p.connectedAt))]; }));
    fill("apps", view.apps.map(function (a) { return [a.title, t.appNote(a.ownerName, a.invited, day(a.sharedAt))]; }));
  }

  function day(at) { return new Date(at).toLocaleDateString(lang); }

  // A list of names, each with a note — or its «none yet» line.
  function fill(id, rows) {
    var list = $(id);
    list.textContent = "";
    $(id + "-empty").hidden = rows.length > 0;
    rows.forEach(function (row) {
      var item = document.createElement("li");
      var name = document.createElement("span");
      name.textContent = row[0];
      var note = document.createElement("span");
      note.className = "muted";
      note.textContent = row[1];
      item.appendChild(name);
      item.appendChild(note);
      list.appendChild(item);
    });
  }

  function fail() {
    $("admin").hidden = true;
    $("failed").hidden = false;
    $("failed").textContent = t.failed;
  }

  function load(method, path) {
    return fetch(path, { method: method, credentials: "same-origin", headers: method === "GET" ? {} : { "X-Bohm-Request": "1" } })
      .then(function (r) {
        if (r.status === 401) { $("admin").hidden = true; $("locked").hidden = false; return null; }
        if (!r.ok) throw new Error(String(r.status));
        return r.json();
      })
      .then(function (view) { if (view) show(view); })
      .catch(fail);
  }

  function start() {
    var token = location.hash.length > 1 ? decodeURIComponent(location.hash.slice(1)) : null;
    if (!token) return load("GET", "/__share/v1/admin");
    // The token leaves the address bar at once: it is not kept in history or shown over a shoulder.
    history.replaceState(null, "", location.pathname);
    return fetch("/__share/v1/admin/session", {
      method: "POST", credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-Bohm-Request": "1" },
      body: JSON.stringify({ token: token })
    }).then(function () { return load("GET", "/__share/v1/admin"); }, fail);
  }

  $("renew").addEventListener("click", function () { load("POST", "/__share/v1/admin/code"); });
  $("copy").addEventListener("click", function () {
    if (!current) return;
    var text = current.code + " " + location.origin;
    var done = function () { $("copied").hidden = false; setTimeout(function () { $("copied").hidden = true; }, 2500); };
    if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(text).then(done, function () { select(text); });
    else select(text);
    function select(value) {
      var field = document.createElement("textarea");
      field.value = value;
      document.body.appendChild(field);
      field.select();
      try { document.execCommand("copy"); done(); } finally { field.remove(); }
    }
  });
  start();
})();
