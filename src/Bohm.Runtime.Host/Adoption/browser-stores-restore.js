// Served once in place of an application whose folder carries a copy of its IndexedDB databases that this computer's browser
// storage does not hold yet (taken in from a backup or an export made elsewhere): fills the databases from the copy, tells the
// runtime they are filled, and loads the application. Values come in the tagged JSON the mirror in shim.js writes.
//
// This file must stay ASCII.
(function () {
  "use strict";
  var snapshot = __BOHM_SNAPSHOT__;

  function decode(v) {
    if (Array.isArray(v)) return v.map(decode);
    if (v === null || typeof v !== "object") return v;
    if (v.$b === "d") return new Date(v.v);
    if (v.$b === "m") return new Map(v.v.map(function (p) { return [decode(p[0]), decode(p[1])]; }));
    if (v.$b === "s") return new Set(v.v.map(decode));
    if (v.$b === "x") return null;
    if (v.$b === "o") v = v.v;
    var out = {};
    Object.keys(v).forEach(function (k) { out[k] = decode(v[k]); });
    return out;
  }

  function fill(db) {
    return new Promise(function (resolve, reject) {
      var open = indexedDB.open(db.name, db.version);
      open.onupgradeneeded = function () {
        var handle = open.result;
        db.stores.forEach(function (s) {
          if (handle.objectStoreNames.contains(s.name)) return;
          var options = { autoIncrement: !!s.autoIncrement };
          if (s.keyPath !== null && s.keyPath !== undefined) options.keyPath = s.keyPath;
          var store = handle.createObjectStore(s.name, options);
          (s.indexes || []).forEach(function (i) { store.createIndex(i.name, i.keyPath, { unique: !!i.unique, multiEntry: !!i.multiEntry }); });
        });
      };
      open.onerror = function () { reject(open.error); };
      open.onsuccess = function () {
        var handle = open.result;
        var names = db.stores.map(function (s) { return s.name; }).filter(function (n) { return handle.objectStoreNames.contains(n); });
        if (names.length === 0) { handle.close(); resolve(); return; }
        var tx = handle.transaction(names, "readwrite");
        db.stores.forEach(function (s) {
          if (names.indexOf(s.name) < 0) return;
          var store = tx.objectStore(s.name);
          s.records.forEach(function (r) {
            if (store.keyPath !== null) store.put(decode(r[1]));
            else store.put(decode(r[1]), decode(r[0]));
          });
        });
        tx.oncomplete = function () { handle.close(); resolve(); };
        tx.onerror = function () { handle.close(); reject(tx.error); };
      };
    });
  }

  // Filled or not, the application loads next: one that could not be filled is not kept from running, and the runtime keeps the
  // copy aside and tells the person.
  function done(failure) {
    return fetch("/__bohm/stores/restored", {
      method: "POST", credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-Bohm-Request": "1" },
      body: JSON.stringify(failure ? { failed: String(failure && failure.message || failure).slice(0, 300) } : {})
    });
  }

  snapshot.databases.reduce(function (p, db) { return p.then(function () { return fill(db); }); }, Promise.resolve())
    .then(function () { return done(null); }, function (e) { return done(e || "failed"); })
    .then(function () { location.reload(); }, function () { location.reload(); });
})();
