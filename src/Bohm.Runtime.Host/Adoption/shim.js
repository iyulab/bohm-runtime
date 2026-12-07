// The runtime's own script, injected ahead of an adopted application's markup after the storage
// channel's script (which replaces window.localStorage and defines window.__bohm) and before problem
// reporting. It adds what only this runtime does: usage facts the page alone can see, and AI provider
// calls relayed through the runtime. The application's own code is not modified.
//
// This file must stay ASCII: it is spliced into documents of any ASCII-compatible encoding.
(function () {
  "use strict";
  var boot = __BOHM_BOOT__;
  // The page may replace fetch (this script does, below); the runtime's own traffic uses the original.
  var nativeFetch = window.fetch.bind(window);

  function usage(body) {
    body.tab = boot.tab;
    nativeFetch("/__bohm/usage", {
      method: "POST",
      credentials: "same-origin",
      keepalive: true,
      headers: { "Content-Type": "application/json", "X-Bohm-Request": "1" },
      body: JSON.stringify(body)
    }).catch(function () { /* usage is best-effort */ });
  }

  // The first input. It carries nothing the person typed.
  function onFirstInput() {
    window.removeEventListener("keydown", onFirstInput, true);
    window.removeEventListener("pointerdown", onFirstInput, true);
    window.removeEventListener("input", onFirstInput, true);
    usage({ kind: "input" });
  }
  window.addEventListener("keydown", onFirstInput, true);
  window.addEventListener("pointerdown", onFirstInput, true);
  // Text that arrives without a key or a pointer (pasted from a menu, dictated, filled in by an assistant) is input too.
  window.addEventListener("input", onFirstInput, true);

  // How this page's reads match the data it was given: keys asked for that the data does not have
  // (and that this page has not written), and given keys never read. A revision whose data shape
  // changed shows both. Counts only reach the runtime, never key names. Listing the keys counts as
  // reading them all. The storage channel's localStorage is wrapped, not replaced: every call still
  // goes to it.
  var store = window.localStorage;
  var seeded = new Set(Object.keys(store));
  var readSeeded = new Set();
  var missingReads = new Set();
  var written = new Set();
  function noteRead(key) {
    key = String(key);
    if (store.getItem(key) !== null) { if (seeded.has(key)) readSeeded.add(key); }
    else if (!written.has(key)) missingReads.add(key);
  }
  function noteListed() { seeded.forEach(function (k) { readSeeded.add(k); }); }
  function noteWritten(key) { written.add(String(key)); }

  // Web storage keeps text: a value is turned into a string before it is stored. For text, numbers,
  // booleans, null ("null" reads back through JSON.parse) and objects that describe themselves in text
  // (a Date, a URL) that string still carries the value. For undefined, a function, a symbol, an array
  // (["x"] and [] become "x" and "", which JSON.parse cannot read) or an object that becomes
  // "[object Object]" it does not, and writing it replaces the data the key held with something no read
  // can turn back. Such a write is an application error, not data: it is refused, the stored value stays
  // as it was, and the error reaches the page like any other, so the person is told and the application
  // can be fixed.
  function unreadable(value) {
    var type = typeof value;
    if (value === undefined || type === "function" || type === "symbol") return type;
    if (type !== "object" || value === null) return null;
    if (Array.isArray(value)) return "an array";
    var text;
    try { text = String(value); } catch (e) { return "an object"; }
    return /^\[object [^\]]*\]$/.test(text) ? "an object" : null;
  }
  function checkWritable(key, value) {
    var what = unreadable(value);
    if (what === null) return;
    throw new TypeError("localStorage: refused to store " + what + " under \"" + String(key) +
      "\" -- it would be saved as text that cannot be read back; the stored value is unchanged" +
      (what === "an array" || what === "an object" ? " (store JSON.stringify(value) instead)" : ""));
  }

  var methods = {
    getItem: function (key) { noteRead(key); return store.getItem(key); },
    setItem: function (key, value) { checkWritable(key, value); noteWritten(key); return store.setItem(key, value); },
    removeItem: function (key) { noteWritten(key); return store.removeItem(key); },
    clear: function () { Object.keys(store).forEach(noteWritten); return store.clear(); },
    key: function (index) { noteListed(); return store.key(index); }
  };
  var tracked = new Proxy(store, {
    // A property read counts as reading a stored key, but a missing name is not counted: libraries probe
    // arbitrary names (toJSON, then) that were never the application's keys.
    get: function (target, name) {
      if (typeof name === "string" && Object.prototype.hasOwnProperty.call(methods, name)) return methods[name];
      if (typeof name !== "string" || name === "length" || name in Object.prototype) return target[name];
      var value = target[name];
      if (value !== null && value !== undefined) noteRead(name);
      return value;
    },
    set: function (target, name, value) { checkWritable(name, value); noteWritten(name); target[name] = value; return true; },
    deleteProperty: function (target, name) { noteWritten(name); return delete target[name]; },
    ownKeys: function (target) { noteListed(); return Reflect.ownKeys(target); }
  });
  Object.defineProperty(window, "localStorage", { value: tracked, configurable: true, enumerable: true });

  // One report per page, a few seconds after load, when the application has read what it needs to
  // draw itself. Only when there was data to read.
  window.addEventListener("load", function () {
    setTimeout(function () {
      // A page that keeps its records one by one (the records channel) reads them there: the keys its earlier code kept them
      // in stay as they were, unread on purpose: not a sign that the shape of the data changed.
      if (seeded.size === 0 || window.bohmRecords) return;
      var unread = 0;
      seeded.forEach(function (k) { if (!readSeeded.has(k)) unread++; });
      usage({ kind: "keys", missing: missingReads.size, unread: unread, seeded: seeded.size });
    }, 5000);
  });

  // The application's IndexedDB, mirrored into its folder (the runtime does not hold the browser's storage): a copy of the folder -
  // a backup, an export - then carries it, and the runtime fills the databases from it on a computer that does not hold them yet.
  // Taken a moment after the page has drawn, after each change (gathered), and as the page is left. Only for a page that uses it.
  var openDatabase = window.indexedDB && IDBFactory.prototype.open;
  var listDatabases = window.indexedDB && IDBFactory.prototype.databases;
  if (boot.mirrorStores && window.indexedDB && listDatabases) {
    var mirrorTimer = 0;
    var encode = function (v) {
      if (v instanceof Date) return { $b: "d", v: v.toISOString() };
      if (Array.isArray(v)) return v.map(encode);
      if (v instanceof Map) return { $b: "m", v: Array.from(v.entries()).map(function (p) { return [encode(p[0]), encode(p[1])]; }) };
      if (v instanceof Set) return { $b: "s", v: Array.from(v.values()).map(encode) };
      if (v === null || typeof v !== "object") return typeof v === "function" ? undefined : v;
      if (v instanceof Blob || v instanceof ArrayBuffer || ArrayBuffer.isView(v)) return { $b: "x" };  // not carried
      var out = {};
      Object.keys(v).forEach(function (k) { out[k] = encode(v[k]); });
      return Object.prototype.hasOwnProperty.call(v, "$b") ? { $b: "o", v: out } : out;
    };
    var readDatabase = function (info) {
      return new Promise(function (resolve) {
        var open = openDatabase.call(indexedDB, info.name);
        open.onerror = function () { resolve(null); };
        open.onupgradeneeded = function () { open.transaction.abort(); };
        open.onsuccess = function () {
          var db = open.result;
          var names = Array.from(db.objectStoreNames);
          var result = { name: db.name, version: db.version, stores: [] };
          if (names.length === 0) { db.close(); resolve(result); return; }
          var tx = db.transaction(names, "readonly");
          names.forEach(function (n) {
            var store = tx.objectStore(n);
            var entry = { name: n, keyPath: store.keyPath, autoIncrement: store.autoIncrement, indexes: [], records: [] };
            Array.from(store.indexNames).forEach(function (i) {
              var index = store.index(i);
              entry.indexes.push({ name: index.name, keyPath: index.keyPath, unique: index.unique, multiEntry: index.multiEntry });
            });
            store.openCursor().onsuccess = function (e) {
              var cursor = e.target.result;
              if (!cursor) return;
              entry.records.push([encode(cursor.primaryKey), encode(cursor.value)]);
              cursor.continue();
            };
            result.stores.push(entry);
          });
          tx.oncomplete = function () { db.close(); resolve(result); };
          tx.onerror = tx.onabort = function () { db.close(); resolve(null); };
        };
      });
    };
    var mirror = function () {
      mirrorTimer = 0;
      listDatabases.call(indexedDB).then(function (list) {
        return Promise.all(list.filter(function (d) { return d.name; }).map(readDatabase));
      }).then(function (databases) {
        databases = databases.filter(function (d) { return d; });
        nativeFetch("/__bohm/stores", {
          method: "POST", credentials: "same-origin", keepalive: false,
          headers: { "Content-Type": "application/json", "X-Bohm-Request": "1" },
          body: JSON.stringify({ databases: databases })
        }).catch(function () { /* the next change tries again */ });
      }, function () { /* not readable: nothing mirrored */ });
    };
    var soon = function () { if (!mirrorTimer) mirrorTimer = setTimeout(mirror, 500); };
    ["put", "add", "delete", "clear"].forEach(function (m) {
      var original = IDBObjectStore.prototype[m];
      IDBObjectStore.prototype[m] = function () { soon(); return original.apply(this, arguments); };
    });
    window.addEventListener("load", function () { setTimeout(mirror, 3000); });
    // Hidden (another tab, the window put away) the page still runs, so a pending mirror finishes; pagehide may not finish one.
    var flush = function () { if (mirrorTimer) { clearTimeout(mirrorTimer); mirror(); } };
    document.addEventListener("visibilitychange", function () { if (document.visibilityState === "hidden") flush(); });
    window.addEventListener("pagehide", flush);
  }

  // Databases whose records the runtime carried into the records channel: this version's own code gets a database of its own under
  // the same name, so it cannot carry them again, and the earlier version's stays as it was for going back.
  if (boot.asideStores && window.indexedDB) {
    var aside = "bohm-aside:";
    var nameOf = function (name) { return boot.asideStores.indexOf(String(name)) >= 0 ? aside + name : name; };
    var removeDatabase = IDBFactory.prototype.deleteDatabase;
    IDBFactory.prototype.open = function (name, version) {
      return arguments.length > 1 && version !== undefined ? openDatabase.call(this, nameOf(name), version) : openDatabase.call(this, nameOf(name));
    };
    IDBFactory.prototype.deleteDatabase = function (name) { return removeDatabase.call(this, nameOf(name)); };
    if (listDatabases) IDBFactory.prototype.databases = function () {
      return listDatabases.call(this).then(function (list) {
        return list.filter(function (d) { return boot.asideStores.indexOf(d.name) < 0; }).map(function (d) {
          return { name: d.name.indexOf(aside) === 0 ? d.name.slice(aside.length) : d.name, version: d.version };
        });
      });
    };
  }

  // AI provider calls. An application that asks for a provider's API key with prompt() gets a
  // placeholder instead of a dialog; its requests to a known provider go to the same origin, where
  // the runtime puts the real key in and relays them. The key itself never enters the page.
  var llmProvider = /\b(gemini|google ai|anthropic|claude|openai|gpt|openrouter|groq|mistral)\b/i;
  var keyWord = /api[\s_-]?key/i;
  var nativePrompt = window.prompt;
  window.prompt = function (message) {
    var text = String(message === undefined ? "" : message);
    if (llmProvider.test(text) && keyWord.test(text) && !/github/i.test(text)) return boot.llmPlaceholder;
    return nativePrompt.apply(window, arguments);
  };

  // An application written for the organization's model server calls its address directly; that
  // address is on another host, so the call goes through the runtime too, which adds the server's key.
  function toProxy(url) {
    try {
      var parsed = new URL(url, location.href);
      if (parsed.protocol === "https:" && boot.llmHosts.indexOf(parsed.hostname.toLowerCase()) >= 0)
        return location.origin + "/__bohm/llm/" + parsed.hostname.toLowerCase() + parsed.pathname + parsed.search;
      var plain = parsed.origin + parsed.pathname;
      if (boot.companyBase && (plain + "/").indexOf(boot.companyBase) === 0)
        return location.origin + "/__bohm/llm/company-model/" + plain.substring(boot.companyBase.length) + parsed.search;
    } catch (e) { /* not a URL; leave it alone */ }
    return null;
  }

  window.fetch = function (input, init) {
    var url = typeof input === "string" ? input : input instanceof URL ? input.href : input && input.url;
    var proxied = url ? toProxy(url) : null;
    if (!proxied) return nativeFetch(input, init);
    return nativeFetch(input instanceof Request ? new Request(proxied, input) : proxied, init);
  };

  // A link to another site leaves through a new window, which the browser around the application asks about and
  // opens elsewhere. This origin answers with a Connection-Allowlist of itself, so WebRTC stays inside the content
  // security policy; that also stops the page from navigating away itself, and the link would end on the browser's
  // error page. Only a plain click the page did not handle: a modified click, a download or a link that opens a
  // window already takes the browser's own way.
  window.addEventListener("click", function (e) {
    if (e.defaultPrevented || e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    var link = e.target && e.target.closest ? e.target.closest("a[href]") : null;
    if (!link || link.hasAttribute("download")) return;
    var target = (link.getAttribute("target") || "").toLowerCase();
    if (target && target !== "_self" && target !== "_top" && target !== "_parent") return;
    var to;
    try { to = new URL(link.href, location.href); } catch (err) { return; }
    if ((to.protocol !== "http:" && to.protocol !== "https:") || to.origin === location.origin) return;
    e.preventDefault();
    window.open(to.href, "_blank", "noopener");
  });

  var nativeOpen = XMLHttpRequest.prototype.open;
  XMLHttpRequest.prototype.open = function (method, url) {
    var proxied = toProxy(String(url));
    if (proxied) arguments[1] = proxied;
    return nativeOpen.apply(this, arguments);
  };
})();
