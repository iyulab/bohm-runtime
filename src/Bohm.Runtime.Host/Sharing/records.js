// The records channel: window.bohmRecords, for an application that keeps its lists record by record so that several people
// can write them at once. Records are read synchronously from what the page was given and has heard since; every change goes
// to the ledger (on this computer, or on the company server the application is shared on), which gives it its place in
// order, its time and its author.
//
//   bohmRecords.list(name)          -> [record]  the records of a collection, oldest first; each carries _id, _changedBy, _changedAt,
//                                                and _rev (the version it is; _unsaved while not kept yet)
//   bohmRecords.get(name, id)       -> record or null
//   bohmRecords.put(name, record)   -> record    adds one (no _id) or replaces the one with that _id; a record that still carries
//                                                the _rev it was read with is a change of that version - if someone changed it
//                                                since, it is a conflict, however long the person took to edit it
//   bohmRecords.remove(name, id)
//   bohmRecords.subscribe(name, fn) -> stop()    fn(list) after any change to the collection, the page's own or another person's
//   bohmRecords.unsaved()           -> number of changes not yet kept by the ledger
//
// Delivery: at most one write request is in flight; every operation carries a per-page number and stays unacknowledged until
// the ledger confirms it, so sending again is always safe. A change made from a record that someone else changed meanwhile is
// not applied: the page is told ("bohm-records-conflict", cancelable) and shows the record as it now stands. Unless the page
// takes the event (preventDefault), a card asks the person which value to keep, theirs or the other person's - never a silent
// overwrite either way.
//
// A page usually draws its whole list again on every change, and with it the row a person has open for editing. So while an
// edit is open, what other people changed waits: neither the listeners nor list() and get() hear of it until the edit is
// closed, and saving it is a change of the version the person saw. Their own changes are heard at once, as always.
//
// This file must stay ASCII: it is spliced into documents of any ASCII-compatible encoding.
(function () {
  "use strict";
  var boot = __BOHM_RECORDS_BOOT__;
  var nativeFetch = window.fetch.bind(window);
  var headers = { "Content-Type": "application/json" };
  Object.keys(boot.headers || {}).forEach(function (name) { headers[name] = boot.headers[name]; });
  var credentials = boot.credentials || "same-origin";
  // On a company server the page is a sandbox whose key arrives in the address's fragment (#k=...): it is taken from there
  // once, sent with every call, and removed from the address.
  if (boot.keyFromHash) {
    var hash = window.location.hash.slice(1).split("&");
    var kept = hash.filter(function (part) {
      if (part.indexOf("k=") !== 0) return true;
      headers[boot.keyFromHash] = decodeURIComponent(part.slice(2));
      return false;
    });
    if (kept.length !== hash.length) {
      try { window.history.replaceState(window.history.state, "", window.location.pathname + window.location.search + (kept.join("") ? "#" + kept.join("&") : "")); }
      catch (e) { /* the address keeps the fragment */ }
    }
  }

  var seq = boot.seq || 0;           // the ledger's revision this page has heard up to
  var server = new Map();            // key -> state as the ledger last said ({c, id, rev, created, at, by, v})
  var local = new Map();             // key -> { v, base, n } changes not yet kept
  var unacked = [];                  // operations sent or to send, in number order
  var n = 0;
  var inflight = false;
  var timer = 0;
  var retryDelay = 500;
  var online = true;
  var refused = false;               // the ledger said this page may no longer read or write (an invitation taken back)
  var listeners = new Map();         // collection -> Set(fn)
  var dirty = new Set();
  var notifyScheduled = false;
  var own = new Map();               // key + rev -> the rev a change of this page's was made from, for the versions it made
  var versions = new Map();          // key + rev -> value of a version this page held before a newer one came (a few hundred)
  var was = new Map();               // operation number -> the record's value it was made from (what the person changed)

  // What this script itself says to the person (the conflict card), in their language: words come with the boot.
  var words = (function () {
    var all = boot.words || {};
    var lang = String(window.navigator.language || "").slice(0, 2).toLowerCase();
    return all[lang] || all.en || {};
  })();
  function say(name) {
    var args = Array.prototype.slice.call(arguments, 1);
    var w = words[name];
    return typeof w === "string" ? w.replace(/\{(\d)\}/g, function (_, i) { return String(args[+i]); }) : name;
  }

  function key(c, id) { return c + "\u0000" + id; }
  (boot.records || []).forEach(function (s) { server.set(key(s.c, s.id), s); });

  function newId() {
    var bytes = new Uint8Array(8);
    window.crypto.getRandomValues(bytes);
    return "r" + Array.prototype.map.call(bytes, function (b) { return (b < 16 ? "0" : "") + b.toString(16); }).join("");
  }

  function copy(value) { return value === null || value === undefined ? value : JSON.parse(JSON.stringify(value)); }

  function view(s, pending) {
    var v = pending ? pending.v : s.v;
    if (!v) return null;
    var out = copy(v);
    out._id = pending ? pending.id : s.id;
    out._changedBy = pending ? boot.me : s.by;
    out._changedAt = pending ? pending.at : s.at;
    out._rev = pending ? pending.base : s.rev;
    if (pending) out._unsaved = true;
    return out;
  }

  function list(c) {
    c = String(c);
    var rows = [];
    server.forEach(function (s, k) {
      if (s.c !== c) return;
      var row = view(s, local.get(k));
      if (row) rows.push({ order: s.created, row: row });
    });
    local.forEach(function (p, k) {
      if (p.c !== c || server.has(k)) return;
      var row = view(null, p);
      if (row) rows.push({ order: Number.MAX_SAFE_INTEGER - 1e9 + p.n, row: row });
    });
    rows.sort(function (a, b) { return a.order - b.order; });
    return rows.map(function (r) { return r.row; });
  }

  function get(c, id) {
    var k = key(String(c), String(id));
    var p = local.get(k);
    var s = server.get(k);
    return p ? view(s || null, p) : s ? view(s, null) : null;
  }

  function changed(c) {
    dirty.add(c);
    if (notifyScheduled) return;
    notifyScheduled = true;
    Promise.resolve().then(function () {
      notifyScheduled = false;
      var names = Array.from(dirty);
      dirty.clear();
      names.forEach(function (name) {
        var fns = listeners.get(name);
        if (!fns) return;
        var rows = list(name);
        fns.forEach(function (fn) { try { fn(rows); } catch (e) { setTimeout(function () { throw e; }); } });
      });
    });
  }

  function status() {
    var detail = { online: online, unsaved: unacked.length, refused: refused };
    window.dispatchEvent(new CustomEvent("bohm-records-status", { detail: detail }));
    // On a company server the page that frames this one says when the server is out of reach and how much waits to be sent.
    try { if (window.parent !== window) window.parent.postMessage({ bohmRecords: "status", online: online, unsaved: unacked.length }, "*"); } catch (e) { /* nobody to tell */ }
  }

  // 401 / 403: not a network failure to wait out but an answer. Stop asking, and tell the page that framed this one (on a company
  // server, the page that says who invited whom), so the person sees why at once rather than at its next look.
  function refuse() {
    if (refused) return;
    refused = true;
    status();
    try { if (window.parent !== window) window.parent.postMessage({ bohmRecords: "refused" }, "*"); } catch (e) { /* nobody to tell */ }
  }
  function answered(response, what) {
    if (response.status === 401 || response.status === 403) refuse();
    if (!response.ok) throw new Error("records: " + what + " refused (" + response.status + ")");
    return response.json();
  }

  // rev: the version the change was made from, when the page says so (a record put back with the _rev it was read with).
  // Without it the change is taken as made from what this page last heard. The value it changed from is only known when
  // that version is the one this page holds.
  // The version this page made from version rev of the record at key k, or null.
  function ownFrom(k, rev) {
    var found = null;
    own.forEach(function (from, at) {
      var cut = at.lastIndexOf("\u0000");
      if (from === rev && at.slice(0, cut) === k) found = Number(at.slice(cut + 1));
    });
    return found;
  }

  function write(c, id, v, rev) {
    var k = key(c, id);
    var s = server.get(k);
    var before = local.get(k);
    var heard = before ? before.base : (s ? s.rev : 0);
    var base = typeof rev === "number" && rev >= 0 && rev <= heard ? rev : heard;
    // Versions this page made itself since then are no one else's change: a form saved twice, or one read while its first
    // save was on its way, is not in conflict with itself.
    if (v && s) base = Math.min(base, startedFrom(k, s, v));
    for (var next = ownFrom(k, base); next !== null && next <= heard; next = ownFrom(k, base)) base = next;
    var op = { n: ++n, c: c, id: id, base: base, v: v };
    was.set(op.n, before && base === before.base ? before.was : (s && base === s.rev ? copy(s.v) : (versions.get(k + "\u0000" + base) || null)));
    local.set(k, { c: c, id: id, v: v, base: op.base, n: op.n, at: new Date().toISOString(), was: was.get(op.n) });
    unacked.push(op);
    if (v) committed(v);
    changed(c);
    status();
    schedule(0);
  }

  function put(c, record) {
    c = String(c);
    if (record === null || typeof record !== "object" || Array.isArray(record))
      throw new TypeError("bohmRecords.put: a record is an object");
    var id = record._id ? String(record._id) : newId();
    var v = {};
    Object.keys(record).forEach(function (name) { if (name.charAt(0) !== "_") v[name] = copy(record[name]); });
    write(c, id, v, record._id && typeof record._rev === "number" ? record._rev : undefined);
    return get(c, id);
  }

  function remove(c, id) {
    c = String(c); id = String(id);
    if (!get(c, id)) return;
    write(c, id, null);
  }

  function post(ops, keepalive) {
    return nativeFetch(boot.endpoint, {
      method: "POST", credentials: credentials, keepalive: keepalive, headers: headers,
      body: JSON.stringify({ tab: boot.tab, ops: ops })
    }).then(function (response) { return answered(response, "write"); });
  }

  function settle(result) {
    var touched = new Set();
    var made = new Map();   // key -> the versions this answer made, in order (each from one of this page's changes)
    (result.applied || []).forEach(function (s) {
      take(s); touched.add(s.c);
      var k = key(s.c, s.id);
      if (!made.has(k)) made.set(k, []);
      made.get(k).push(s.rev);
    });
    var conflictsByN = new Map();
    (result.conflicts || []).forEach(function (x) { conflictsByN.set(x.n, x); });
    unacked = unacked.filter(function (op) {
      if (op.n > result.ack) return true;
      var k = key(op.c, op.id);
      var p = local.get(k);
      if (p && p.n === op.n) local.delete(k);
      var conflict = conflictsByN.get(op.n);
      var mine = !conflict && made.get(k);
      if (mine && mine.length) { own.set(k + "\u0000" + mine.shift(), op.base); if (own.size > 500) own.delete(own.keys().next().value); }
      if (conflict) {
        if (conflict.current) take(conflict.current);
        var detail = { collection: op.c, id: op.id, current: conflict.current ? view(conflict.current, null) : null, yours: copy(op.v), was: copy(was.get(op.n)),
          by: conflict.current ? conflict.current.by : null, at: conflict.current ? conflict.current.at : null };
        var told = new CustomEvent("bohm-records-conflict", { detail: detail, cancelable: true });
        if (window.dispatchEvent(told)) ask(detail);
      }
      was.delete(op.n);
      touched.add(op.c);
      return false;
    });
    hear([], touched);
  }

  function take(s) {
    var k = key(s.c, s.id);
    var known = server.get(k);
    if (!known || known.rev < s.rev) {
      // The version it replaces stays known for a while: a change made from it (a form opened before) shows what it changed from.
      if (known) { versions.set(k + "\u0000" + known.rev, copy(known.v)); if (versions.size > 500) versions.delete(versions.keys().next().value); }
      server.set(k, s);
    }
  }

  function pump() {
    timer = 0;
    if (inflight || refused || unacked.length === 0) return;
    inflight = true;
    var failed = false;
    post(unacked.slice(), false).then(function (result) {
      retryDelay = 500;
      setOnline(true);
      settle(result);
    }, function () {
      failed = true;
      setOnline(false);
      retryDelay = Math.min(retryDelay * 2, 10000);
    }).then(function () {
      inflight = false;
      status();
      if (unacked.length > 0 && !refused) schedule(failed ? retryDelay : 0);
    });
  }

  // News - what others changed, and what the ledger answered - is applied and told at once, or kept in order while the person
  // has an edit open (see the top of this file) or is in the middle of composing a character.
  var waiting = [];
  var waitingNames = new Set();
  var waitTimer = 0;
  function hear(changes, names) {
    changes.forEach(function (s) { waiting.push(s); });
    names.forEach(function (name) { waitingNames.add(name); });
    release();
  }
  function release() {
    if (waiting.length === 0 && waitingNames.size === 0) return;
    if (composing || editOpen()) {
      if (!waitTimer) waitTimer = setTimeout(function () { waitTimer = 0; release(); }, 200);
      return;
    }
    var names = waitingNames;
    waiting.forEach(function (s) { take(s); names.add(s.c); });
    waiting = [];
    waitingNames = new Set();
    var typing = typedFields();
    names.forEach(changed);
    if (typing.length) Promise.resolve().then(function () { putBack(typing); });   // after the listeners, told in the microtask before
  }

  // What the person has under their hands. A field counts as part of an open edit when a script put it on the page after it
  // loaded and it held a value of a record then: a row that turned into fields, a dialog drawn for a record. A page whose
  // records are always fields (a table of inputs) never shows records without them, so there only the field in use counts.
  var drawn = new WeakMap();         // a field a script put on the page -> whether it held a record's value then, and which value
  var starts = new WeakMap();        // field -> its value before the person typed in it
  var typedTo = new WeakMap();       // field -> its value after the person last typed in it
  var composing = false;
  var seenPlain = false;             // records were once shown with none of their values in a field
  var lastAct = 0;
  var IDLE = 60000;                  // an edit opened but not typed in holds news back this long after the person's last act

  function isText(el) {
    if (el.tagName === "TEXTAREA") return true;
    return el.tagName === "INPUT" && /^(text|email|tel|url|number|date|time|datetime-local|month|week)$/.test(el.type || "text");
  }
  function textFields(root) {
    return Array.prototype.filter.call(root.querySelectorAll("input, textarea"), isText);
  }
  function shown(el) { return el.isConnected && el.getClientRects().length > 0; }
  function same(value, text) { return value !== null && value !== undefined && typeof value !== "object" && String(value).trim() === text.trim(); }
  function recordValues() {
    var values = new Set();
    var add = function (v) {
      if (v) Object.keys(v).forEach(function (name) { if (v[name] !== null && typeof v[name] !== "object" && String(v[name]).trim()) values.add(String(v[name]).trim()); });
    };
    server.forEach(function (s) { add(s.v); });
    local.forEach(function (p) { add(p.v); });
    return values;
  }
  function typed(el) { return typedTo.has(el) && el.value === typedTo.get(el) && el.value !== (starts.get(el) || ""); }

  function editOpen() {
    var fields = textFields(document).filter(function (el) { return drawn.has(el) && shown(el); });
    var ofRecord = fields.filter(function (el) { return drawn.get(el).ofRecord; });
    if (ofRecord.length === 0) return false;
    if (ofRecord.some(typed)) return true;
    if (seenPlain && fields.some(typed)) return true;
    if (Date.now() - lastAct > IDLE) return false;
    return seenPlain || ofRecord.indexOf(document.activeElement) >= 0;
  }

  function act() {
    lastAct = Date.now();
    if (seenPlain || server.size + local.size === 0) return;
    var values = recordValues();
    seenPlain = values.size > 0 && !textFields(document).some(function (el) { return shown(el) && values.has(el.value.trim()); });
  }
  // Heard before the page's own handlers: what stood on the page when the person acted.
  ["pointerdown", "click", "keydown"].forEach(function (name) { window.addEventListener(name, act, true); });
  function begin(event) {
    var el = event.composedPath ? event.composedPath()[0] : event.target;
    if (el && el.tagName && isText(el) && (!starts.has(el) || el.value !== typedTo.get(el))) starts.set(el, el.value);
  }
  window.addEventListener("focusin", begin, true);
  window.addEventListener("beforeinput", begin, true);
  window.addEventListener("input", function (event) {
    var el = event.composedPath ? event.composedPath()[0] : event.target;
    lastAct = Date.now();
    if (!el || !el.tagName || !isText(el)) return;
    if (!starts.has(el)) starts.set(el, drawn.has(el) ? drawn.get(el).value : el.defaultValue || "");
    typedTo.set(el, el.value);
  }, true);
  window.addEventListener("compositionstart", function () { composing = true; }, true);
  window.addEventListener("compositionend", function () { composing = false; }, true);
  window.addEventListener("focusout", function () { composing = false; }, true);
  new MutationObserver(function (list) {
    if (document.readyState === "loading") return;
    var values = null;
    list.forEach(function (m) {
      Array.prototype.forEach.call(m.addedNodes, function (node) {
        if (node.nodeType !== 1) return;
        var fields = textFields(node);
        if (/^(INPUT|TEXTAREA)$/.test(node.tagName) && isText(node)) fields.push(node);
        fields.forEach(function (el) {
          if (drawn.has(el)) return;
          values = values || recordValues();
          drawn.set(el, { ofRecord: values.has(el.value.trim()), value: el.value });
        });
      });
    });
  }).observe(document, { childList: true, subtree: true });

  // The version the person's change began from, told by the field: it held a value the record no longer has, but had in a version
  // this page held before. (A page that reads the record again when saving says nothing of it.)
  function startedFrom(k, s, v) {
    var from = s.rev;
    var fields = textFields(document).filter(function (el) { return typedTo.has(el) && starts.has(el) && shown(el); });
    if (fields.length === 0 || !s.v) return from;
    Object.keys(v).forEach(function (name) {
      if (JSON.stringify(v[name]) === JSON.stringify(s.v[name])) return;
      fields.forEach(function (el) {
        var start = starts.get(el);
        if (!start.trim() || !same(v[name], el.value) || same(s.v[name], start)) return;
        versions.forEach(function (old, at) {
          var cut = at.lastIndexOf("\u0000");
          if (at.slice(0, cut) === k && old && same(old[name], start)) from = Math.min(from, Number(at.slice(cut + 1)));
        });
      });
    });
    return from;
  }
  // What was typed is in a record now: the field is no longer an edit under way.
  function committed(v) {
    textFields(document).forEach(function (el) {
      if (typedTo.has(el) && Object.keys(v).some(function (name) { return same(v[name], el.value); })) { starts.set(el, el.value); typedTo.delete(el); }
    });
  }

  // A page that draws its fields for a new record again too: what was typed goes into the field that took the old one's place.
  function typedFields() {
    var all = fields();
    return all.map(function (el, i) {
      if (!isText(el) || !typed(el) || !shown(el)) return null;
      var at = null;
      try { at = [el.selectionStart, el.selectionEnd]; } catch (e) { /* a type without a selection */ }
      return { el: el, keys: fieldKeys(el, i), value: el.value, start: starts.get(el) || "", focused: document.activeElement === el, at: at };
    }).filter(Boolean);
  }
  function putBack(typing) {
    var here = null;
    typing.forEach(function (t) {
      if (t.el.isConnected) return;
      here = here || fields();
      var match = here.filter(function (el, i) { return isText(el) && fieldKeys(el, i).some(function (k) { return t.keys.indexOf(k) >= 0; }); });
      if (match.length !== 1 || match[0].value === t.value || match[0].value !== t.start) return;
      var el = match[0];
      starts.set(el, t.start);
      el.value = t.value;
      el.dispatchEvent(new Event("input", { bubbles: true }));
      if (!t.focused) return;
      el.focus();
      try { if (t.at && t.at[0] !== null) el.setSelectionRange(t.at[0], t.at[1]); } catch (e) { /* a type without a selection */ }
    });
  }

  function schedule(delay) { if (!timer) timer = setTimeout(pump, delay); }

  function setOnline(value) {
    if (online === value) return;
    online = value;
    status();
  }

  // News from the ledger: what changed since the revision this page has heard up to, waiting for it when there is none.
  var pollDelay = 1000;
  function poll() {
    if (refused) return;
    nativeFetch(boot.endpoint + "?since=" + seq + "&wait=25", { credentials: credentials, headers: headers }).then(function (response) {
      return answered(response, "read");
    }).then(function (page) {
      pollDelay = 1000;
      setOnline(true);
      seq = Math.max(seq, page.seq);
      hear(page.changes || [], new Set());
      setTimeout(poll, 0);
    }, function () {
      if (refused) return;
      setOnline(false);
      pollDelay = Math.min(pollDelay * 2, 10000);
      setTimeout(poll, pollDelay);
    });
  }

  function flushOnLeave() {
    if (unacked.length === 0 || refused) return;
    var body = JSON.stringify(unacked);
    post(unacked.slice(), body.length < 60000).then(settle, function () { /* kept as unsaved */ });
  }
  window.addEventListener("pagehide", flushOnLeave);
  document.addEventListener("visibilitychange", function () { if (document.visibilityState === "hidden") flushOnLeave(); });

  // The conflict card: someone else changed the record first. Both values side by side; the other person's stands until the
  // person chooses theirs, which is then written from the record as it now is. One card at a time.
  var asking = [];
  function ask(detail) {
    asking.push(detail);
    if (asking.length === 1) card(detail);
  }
  function next() {
    asking.shift();
    if (asking.length > 0) card(asking[0]);
  }
  function text(v) {
    if (v === null || v === undefined || v === "") return "\u2014";
    return typeof v === "object" ? JSON.stringify(v) : String(v);
  }
  // What people call a record: a field named like a title or a name first, then any other text that is not an identifier
  // (a field named id or ...Id, or one word of letters and digits such as a generated key).
  function label(values) {
    var named = /^(title|name|subject|label|\uc81c\ubaa9|\uc774\ub984|\u984c\u540d|\u540d\u524d|\u6807\u9898|\u540d\u79f0)$/i;
    var idName = /(^id$|^key$|^uuid$|Id$|_id$)/;
    var idValue = /^(?=.*[0-9])(?=.*[A-Za-z])[A-Za-z0-9_-]{8,}$/;
    var pick = function (test) {
      for (var i = 0; i < values.length; i++) {
        var v = values[i];
        if (!v) continue;
        var names = Object.keys(v);
        for (var j = 0; j < names.length; j++) {
          var text = typeof v[names[j]] === "string" ? v[names[j]].trim() : "";
          if (text && names[j].charAt(0) !== "_" && test(names[j], text)) return text;
        }
      }
      return "";
    };
    return pick(function (name) { return named.test(name); })
      || pick(function (name, text) { return !idName.test(name) && !idValue.test(text); });
  }
  function plain(v) {
    if (!v) return null;
    var out = {};
    Object.keys(v).forEach(function (name) { if (name.charAt(0) !== "_") out[name] = v[name]; });
    return out;
  }
  function changes(from, to, other) {
    // The fields where the two people disagree, each as "was -> now" from this side.
    var names = Object.keys(Object.assign({}, from || {}, to || {}, other || {})).filter(function (name) {
      return JSON.stringify((to || {})[name]) !== JSON.stringify((other || {})[name]);
    });
    if (!to) return [say("removed")];
    return names.slice(0, 4).map(function (name) {
      var a = from ? from[name] : undefined, b = to[name];
      return JSON.stringify(a) === JSON.stringify(b) ? text(b) : text(a) + " \u2192 " + text(b);
    });
  }
  function card(detail) {
    var theirs = plain(detail.current), mine = plain(detail.yours), before = plain(detail.was);
    var who = detail.by || "";
    var at = detail.at ? new Date(detail.at) : null;
    var host = document.createElement("div");
    host.setAttribute("data-bohm-records-card", "");
    var root = host.attachShadow ? host.attachShadow({ mode: "open" }) : host;
    var style = document.createElement("style");
    style.textContent =
      ":host{all:initial}" +
      ".dim{position:fixed;inset:0;background:rgba(20,18,14,.28);z-index:2147483646}" +
      ".card{position:fixed;left:50%;top:96px;transform:translateX(-50%);width:min(560px,calc(100vw - 32px));box-sizing:border-box;" +
      "background:#fff;color:#1f1d1a;border-radius:14px;box-shadow:0 10px 30px rgba(20,18,14,.18),0 0 0 1px rgba(20,18,14,.06);" +
      "padding:18px 20px;display:grid;gap:12px;z-index:2147483647;font:14px/1.5 system-ui,-apple-system,'Segoe UI',sans-serif}" +
      "h3{margin:0;font-size:16px}p{margin:0;color:#57534e}" +
      ".cmp{display:grid;grid-template-columns:1fr 1fr;gap:10px}" +
      ".cmp>div{border:1px solid #e7e5e4;border-radius:10px;padding:10px 12px;display:grid;gap:4px;min-width:0;overflow-wrap:anywhere}" +
      ".cmp>div.mine{border-color:#3b6fb6;box-shadow:0 0 0 2px rgba(59,111,182,.15)}" +
      ".k{font-size:12px;color:#78716c}.acts{display:flex;gap:8px;justify-content:flex-end;flex-wrap:wrap}" +
      "button{font:inherit;border:1px solid #d6d3d1;background:#fff;color:inherit;border-radius:8px;padding:6px 14px;cursor:pointer}" +
      "button.primary{background:#3b6fb6;border-color:#3b6fb6;color:#fff}";
    var dim = document.createElement("div");
    dim.className = "dim";
    var box = document.createElement("div");
    box.className = "card";
    box.setAttribute("role", "alertdialog");
    var title = document.createElement("h3");
    title.textContent = !theirs ? (who ? say("removedFirst", who) : say("removedFirstSomeone")) : !mine ? say("editedBeforeRemove", who) : say("editedFirst", who);
    var lead = document.createElement("p");
    var name = label([before, theirs, mine]);
    lead.textContent = (name ? say("whichOf", name) : say("which"));
    box.setAttribute("aria-label", title.textContent);
    var cmp = document.createElement("div");
    cmp.className = "cmp";
    function side(cls, heading, lines) {
      var d = document.createElement("div");
      d.className = cls;
      var k = document.createElement("span");
      k.className = "k";
      k.textContent = heading;
      d.appendChild(k);
      lines.forEach(function (line) { var b = document.createElement("b"); b.textContent = line; d.appendChild(b); });
      return d;
    }
    var time = at && !isNaN(at) ? " \u00b7 " + at.toLocaleTimeString() : "";
    cmp.appendChild(side("theirs", (who ? say("theirs", who) : say("someone")) + time, theirs ? changes(before, theirs, mine) : [say("removed")]));
    cmp.appendChild(side("mine", say("mine"), changes(before, mine, theirs)));
    var acts = document.createElement("div");
    acts.className = "acts";
    var keep = document.createElement("button");
    keep.type = "button";
    keep.textContent = !theirs ? say("keepRemoved") : !mine ? say("keepRecord") : say("keepTheirs", who);
    var use = document.createElement("button");
    use.type = "button";
    use.className = "primary";
    use.textContent = !theirs ? say("restoreMine") : !mine ? say("removeAnyway") : say("useMine");
    function close() { if (host.parentNode) host.parentNode.removeChild(host); next(); }
    keep.onclick = close;
    use.onclick = function () {
      if (mine) put(detail.collection, Object.assign({ _id: detail.id }, mine)); else remove(detail.collection, detail.id);
      close();
    };
    acts.appendChild(keep);
    acts.appendChild(use);
    box.appendChild(title);
    box.appendChild(lead);
    box.appendChild(cmp);
    box.appendChild(acts);
    root.appendChild(style);
    root.appendChild(dim);
    root.appendChild(box);
    (document.body || document.documentElement).appendChild(host);
    setTimeout(function () { use.focus(); }, 0);
  }

  Object.defineProperty(window, "bohmRecords", {
    value: Object.freeze({
      list: list,
      get: get,
      put: put,
      remove: remove,
      subscribe: function (c, fn) {
        c = String(c);
        if (typeof fn !== "function") throw new TypeError("bohmRecords.subscribe: give a function");
        if (!listeners.has(c)) listeners.set(c, new Set());
        listeners.get(c).add(fn);
        return function () { var fns = listeners.get(c); if (fns) fns.delete(fn); };
      },
      unsaved: function () { return unacked.length; },
      online: function () { return online; },
      me: function () { return boot.me; }
    }),
    enumerable: false, writable: false, configurable: false
  });

  // A new revision of the application, on a company server: what the person was typing goes with them. The page that frames this
  // one asks for the fields filled in here, loads the new revision, and hands them back; a field the new revision no longer has
  // is answered back, so the person still sees what they typed.
  function fieldLabel(el) {
    if (el.labels && el.labels.length) return (el.labels[0].textContent || "").trim();
    var around = el.closest ? el.closest("label") : null;
    return around ? (around.textContent || "").trim() : "";
  }
  function fieldKeys(el, index) {
    var keys = [];
    if (el.id) keys.push("#" + el.id);
    if (el.name) keys.push("n:" + el.name);
    if (el.placeholder) keys.push("p:" + el.placeholder);
    var label = fieldLabel(el);
    if (label) keys.push("l:" + label);
    // Its place among the fields only for a field known by nothing else: a new revision may add fields before it.
    if (!keys.length) keys.push("i:" + index);
    return keys;
  }
  function fields() {
    return Array.prototype.filter.call(document.querySelectorAll("input, textarea, select"), function (el) {
      var type = (el.type || "").toLowerCase();
      return type !== "hidden" && type !== "password" && type !== "file" && type !== "submit" && type !== "button" && type !== "reset";
    });
  }
  function filled(el) {
    var type = (el.type || "").toLowerCase();
    if (type === "checkbox" || type === "radio") return el.checked !== el.defaultChecked;
    if (el.tagName === "SELECT") return Array.prototype.some.call(el.options, function (o) { return o.selected !== o.defaultSelected; });
    return el.value !== "" && el.value !== el.defaultValue;
  }
  function collect() {
    return fields().map(function (el, i) {
      if (!filled(el)) return null;
      var type = (el.type || "").toLowerCase();
      return { keys: fieldKeys(el, i), label: fieldLabel(el) || el.placeholder || el.name || "", value: type === "checkbox" || type === "radio" ? (el.checked ? el.value || "on" : "") : el.value, checked: el.checked };
    }).filter(Boolean);
  }
  function restore(given) {
    var here = fields();
    var byKey = new Map();
    here.forEach(function (el, i) { fieldKeys(el, i).forEach(function (k) { if (!byKey.has(k)) byKey.set(k, el); }); });
    var used = new Set();
    return given.filter(function (f) {
      var el = null;
      for (var i = 0; i < f.keys.length && !el; i++) {
        var found = byKey.get(f.keys[i]);
        if (found && !used.has(found)) el = found;
      }
      if (!el) return true;
      used.add(el);
      var type = (el.type || "").toLowerCase();
      if (type === "checkbox" || type === "radio") el.checked = !!f.checked; else el.value = f.value;
      el.dispatchEvent(new Event("input", { bubbles: true }));
      el.dispatchEvent(new Event("change", { bubbles: true }));
      return false;
    }).map(function (f) { return { label: f.label, value: f.value }; });
  }
  window.addEventListener("message", function (event) {
    if (window.parent === window || event.source !== window.parent || !event.data) return;
    var asked = event.data.bohmRecords;
    if (asked === "collect") window.parent.postMessage({ bohmRecords: "collected", fields: collect(), unsaved: unacked.length }, "*");
    else if (asked === "restore" && Array.isArray(event.data.fields)) {
      // The new revision may draw its fields once its records arrive: give it a moment before calling a field missing.
      var left = restore(event.data.fields);
      setTimeout(function () {
        if (left.length) left = restore(event.data.fields.filter(function (f) { return left.some(function (l) { return l.label === f.label && l.value === f.value; }); }));
        window.parent.postMessage({ bohmRecords: "restored", left: left }, "*");
      }, left.length ? 600 : 0);
    }
  });

  status();   // the page that frames this one hears that a new page is here
  setTimeout(poll, 0);
})();
