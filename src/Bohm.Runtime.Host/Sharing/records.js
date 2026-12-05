// The records channel: window.bohmRecords, for an application that keeps its lists record by record so that several people
// can write them at once. Records are read synchronously from what the page was given and has heard since; every change goes
// to the ledger (on this computer, or on the company server the application is shared on), which gives it its place in
// order, its time and its author.
//
//   bohmRecords.list(name)          -> [record]  the records of a collection, oldest first; each carries _id, _changedBy, _changedAt
//   bohmRecords.get(name, id)       -> record or null
//   bohmRecords.put(name, record)   -> record    adds one (no _id) or replaces the one with that _id
//   bohmRecords.remove(name, id)
//   bohmRecords.subscribe(name, fn) -> stop()    fn(list) after any change to the collection, the page's own or another person's
//   bohmRecords.unsaved()           -> number of changes not yet kept by the ledger
//
// Delivery: at most one write request is in flight; every operation carries a per-page number and stays unacknowledged until
// the ledger confirms it, so sending again is always safe. A change made from a record that someone else changed meanwhile is
// not applied: the page is told ("bohm-records-conflict") and shows the record as it now stands.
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
    window.dispatchEvent(new CustomEvent("bohm-records-status", { detail: { online: online, unsaved: unacked.length, refused: refused } }));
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

  function write(c, id, v) {
    var k = key(c, id);
    var s = server.get(k);
    var before = local.get(k);
    var op = { n: ++n, c: c, id: id, base: before ? before.base : (s ? s.rev : 0), v: v };
    local.set(k, { c: c, id: id, v: v, base: op.base, n: op.n, at: new Date().toISOString() });
    unacked.push(op);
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
    write(c, id, v);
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
    (result.applied || []).forEach(function (s) { take(s); touched.add(s.c); });
    var conflictsByN = new Map();
    (result.conflicts || []).forEach(function (x) { conflictsByN.set(x.n, x); });
    unacked = unacked.filter(function (op) {
      if (op.n > result.ack) return true;
      var k = key(op.c, op.id);
      var p = local.get(k);
      if (p && p.n === op.n) local.delete(k);
      var conflict = conflictsByN.get(op.n);
      if (conflict) {
        if (conflict.current) take(conflict.current);
        window.dispatchEvent(new CustomEvent("bohm-records-conflict", {
          detail: { collection: op.c, id: op.id, current: conflict.current ? view(conflict.current, null) : null, yours: copy(op.v) }
        }));
      }
      touched.add(op.c);
      return false;
    });
    touched.forEach(changed);
  }

  function take(s) {
    var k = key(s.c, s.id);
    var known = server.get(k);
    if (!known || known.rev < s.rev) server.set(k, s);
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
      var touched = new Set();
      (page.changes || []).forEach(function (s) { take(s); touched.add(s.c); });
      seq = Math.max(seq, page.seq);
      touched.forEach(changed);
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

  setTimeout(poll, 0);
})();
