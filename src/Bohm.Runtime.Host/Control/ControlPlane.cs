using LocalOrigin.Storage;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bohm.Runtime.Adoption;
using Bohm.Runtime.Credentials;
using Bohm.Runtime.Host.Credentials;
using Bohm.Runtime.Host.Adoption;
using Bohm.Runtime.Host.Llm;
using Bohm.Runtime.Pages;
using Bohm.Runtime.Usage;

namespace Bohm.Runtime.Host.Control;

/// <summary>
/// The API the process that started the runtime uses to drive it — the desktop shell, or a
/// headless deployment's configuration. It answers only on the loopback address itself (never on
/// an application origin) and only to requests bearing the per-launch secret. An error answers an RFC 9457
/// problem with a <c>reason</c> and a <c>detail</c> — the route's own, or the general one for its status (<see cref="ControlProblems"/>).
/// </summary>
/// <remarks>
/// <list type="table">
/// <item><term><c>GET /__control/runtime</c></term><description>Facts about this runtime: <c>contract</c>, the edition of the application contract it serves (<see cref="AppContract"/>).</description></item>
/// <item><term><c>GET /__control/apps</c></term><description>Adopted applications, oldest first, each with the last day it was used; an unsaved result says so, with when it was left and when it expires.</description></item>
/// <item><term><c>GET /__control/apps/unreadable</c></term><description>Application folders that could not be read — kind <c>cannotOpen</c> (the system could not open a file right now, e.g. kept only in the cloud while offline), <c>damaged</c>, or <c>interruptedRemoval</c> (a removal for good stopped before the recycle bin; the folder is still there). Nothing in them is changed; one unreadable application never hides the others.</description></item>
/// <item><term><c>POST /__control/apps/matches</c></term><description>Earlier adoptions of the HTML in the body, of a file at the same path (optional <c>X-Bohm-Original-Path</c>), or of a file beside it under the same name but for a browser's download number, each with how it matches.</description></item>
/// <item><term><c>POST /__control/apps</c></term><description>Adopts the HTML in the body (optional <c>X-Bohm-Original-Path</c>, URL-encoded). 400 <c>{ reason: not-html }</c> for a body with no tag or a binary file.</description></item>
/// <item><term><c>POST /__control/apps/{id}/revisions</c></term><description>Takes in the HTML in the body as a new revision of the application: same application, same data, new code (optional <c>X-Bohm-Original-Path</c>; <c>X-Bohm-Model</c>, URL-encoded, names the AI model that wrote it — kept as the revision's <c>generatedBy</c>). Pages still running the old code can no longer write.</description></item>
/// <item><term><c>POST /__control/apps/{id}/revisions/from-package</c></term><description>Takes in the code of the package (<c>.bohm</c>) at the full path in the body — the page of the revision in use there, after the checks taking a package in runs — as a new revision of this application, its data here unchanged (as <c>revisions</c> does; the package's data is not used). 400 <c>{ reason }</c> as for taking a package in; 409 when the package holds another application, or its code is the revision already in use.</description></item>
/// <item><term><c>POST /__control/apps/{id}/archive</c> · <c>/restore</c></term><description>Puts the application away or brings it back. Only a mark on its record changes — code, data, revisions and usage record stay; an archived application is not served. The caller closes its pages first.</description></item>
/// <item><term><c>POST /__control/results</c></term><description>Makes a page out of an answer the person was given — <c>{ title, text, sources?: [{ name, url? }], lang?, sourcesHeading? }</c> — and adds it as an unsaved result (201, the application). The page is the text as read, escaped, with its sources; no script. 400 when the body is not that shape.</description></item>
/// <item><term><c>PUT /__control/apps/{id}/name</c></term><description>Gives the application the name in <c>{ name }</c>. Its address, data and revisions stay, and later revisions keep the name. 400 <c>{ reason: invalid-name }</c> for an empty or too long one, 404 for an unknown id.</description></item>
/// <item><term><c>POST /__control/apps/{id}/keep</c></term><description>Keeps an unsaved result: it becomes one of the person's applications, with its data. 404 for an unknown id.</description></item>
/// <item><term><c>POST /__control/apps/{id}/left</c></term><description>The person left an unsaved result (closed its tab): its retention counts from now, and serving its page again ends it. Nothing changes for a saved application.</description></item>
/// <item><term><c>POST /__control/apps/{id}/export</c></term><description>Copies the application's folder, as it is, to the new folder whose full path is the body — the exchange format is the folder itself. The data is checkpointed first; the original is unchanged. 409 when something with that name is already there or its parent is missing.</description></item>
/// <item><term><c>POST /__control/apps/{id}/export?data=leave</c></term><description>Copies only what makes the application — its record, its code in every revision, the code it loads from other hosts and its sources' rules — leaving out its data, what its sources read, its usage record and the permissions to read. Whoever takes it in starts with none of them.</description></item>
/// <item><term><c>POST /__control/apps/{id}/tables</c></term><description>Writes the application's records out as tables a spreadsheet opens, into the new folder whose full path is the body: each collection in its data — a key holding a JSON array of objects — as one CSV, a column per field (UTF-8). Answers <c>{ path, tables: [{ collection, file, records, fields }] }</c>; with no collection, <c>tables</c> is empty and no folder is made. The application and its data are only read. 400 for a path that is not full; 409 when something with that name is already there or its parent is missing.</description></item>
/// <item><term><c>POST /__control/apps/{id}/package?data=none|all</c></term><description>Writes the application into a package (<c>.bohm</c>) at the full path in the body: a zip of <c>manifest.json</c> and the folder an export with the same data makes, each recorded original path shortened to its file name. <c>data</c> is required. Answers <c>{ id, path, version, contentSha256, data, includes, permissions }</c> — <c>version</c> goes up by one when the current code differs from the last package's. 400 for a path that is not full or does not end in <c>.bohm</c>, or a missing <c>data</c>; 409 when something with that name is already there or its folder is missing.</description></item>
/// <item><term><c>GET /__control/apps/{id}/sources</c></term><description>The web pages the application reads: <c>[{ name, rule: { site, selector, columns, read }, grant: { site, grantedAt } | null, lastReadAt }]</c>, in the order declared.</description></item>
/// <item><term><c>PUT /__control/apps/{id}/sources/{name}</c></term><description>Declares a source from <c>{ rule: { site, selector, columns, read? }, granted }</c> — <c>read</c>, what to read out of a page with no table in the person's words, in place of a <c>selector</c> (the caller reads the rows with <c>/__control/agent/rows</c>) — <c>granted</c> when the person has just allowed the site to be read — or replaces its rule; readings already kept stay. Names are lowercase letters, digits and hyphens. 400 for a bad name or rule.</description></item>
/// <item><term><c>POST /__control/apps/{id}/sources/{name}/readings</c></term><description>Keeps what was read, <c>{ source, columns, rows: [[cell, …]], scheduled? }</c>, and answers it as the application will read it — for a <c>scheduled</c> reading <c>{ changed, reading }</c>, where a reading that finds the rows last kept keeps nothing new (<c>changed: false</c>). Refused, with nothing kept: 403 <c>{ code: "not-granted" | "outside-grant" }</c> without permission or for a page not under the permitted site; 409 <c>{ code: "shape-mismatch", columns }</c> when the columns are not the rule's, in order, or a row lacks a cell. The application reads it at <c>/__bohm/sources/{name}</c> (see <see cref="SourcesServing"/>).</description></item>
/// <item><term><c>DELETE /__control/apps/{id}/sources/{name}/grant</c></term><description>Takes back the permission to read the source; its rule and readings stay — and its schedule ends.</description></item>
/// <item><term><c>PUT /__control/apps/{id}/sources/{name}/schedule</c></term><description>Sets how often the person wants the source read on its own while the browser runs — <c>{ everyMinutes, aiRead?, at? }</c>, at least 1 — <c>at</c> (<c>"09:00"</c>, local) reads once a day at that time, a turn missed while the browser was off read once when it runs again — or <c>{ everyMinutes: null }</c> to stop; for a source read by the model (<c>rule.read</c>) only with <c>aiRead: true</c>, the person's yes to sending the page's text to the model that answers on each reading (409 <c>ai-read-ask</c> without it — kept as <c>grant.aiRead</c>, ending with the schedule; a schedule kept without it stays stopped, reason <c>ai-read-consent</c>) — and answers the source, with <c>grant.every</c> and its <c>watch</c> (<c>{ nextAt, checkedAt, failures, lastFailure, reason, halted, failingSince }</c> — <c>failingSince</c> when the failures in a row began). Due at once when its last reading is older than the schedule. 400 <c>{ code: "too-often" }</c> under a minute; 409 <c>{ code: "not-granted" }</c> without permission; 404 for an unknown source.</description></item>
/// <item><term><c>GET /__control/sources/changes</c></term><description>The applications, not archived, with rows new or changed in what they read since the person last looked: <c>[{ app, added, changed }]</c>.</description></item>
/// <item><term><c>GET /__control/apps/{id}/sources/changes</c></term><description>What each source's rows became since the person last looked (since its first reading before they ever did), rows told apart by their first column: <c>[{ source, since, readAt, added: [row], changed: [{ before, after }], removed, count }]</c>, sources with nothing to tell left out. <c>POST …/sources/seen</c> — the person has seen it all (204).</description></item>
/// <item><term><c>GET /__control/sources/due</c></term><description>The sources due to be read on their schedule now, across the applications that are not archived: <c>[{ app, source }]</c>. Stopped ones (they wait for the person) are not among them.</description></item>
/// <item><term><c>POST /__control/apps/{id}/sources/{name}/failures</c></term><description>A scheduled reading failed, <c>{ kind: "transient" | "needs-person" | "shape-changed" | "refused", reason?, retryAfterSeconds? }</c>: <c>transient</c> waits the schedule, doubling with each in a row up to an hour (at least what the site asked for); <c>shape-changed</c> tries once more, then stops; the others stop until the person reads the source once. Answers the source. 404 for an unknown source or one not on a schedule; 400 for another body.</description></item>
/// <item><term><c>GET /__control/apps/page-targets</c></term><description>The applications a web page can be sent to — those whose manifest declares a <c>share_target</c> (GET) — in the catalog's order: <c>[{ id, params: { title, text, url } }]</c>, each param the query name the manifest gives it, or <c>null</c>. Archived applications are not among them.</description></item>
/// <item><term><c>POST /__control/apps/{id}/pages</c></term><description>Keeps a web page the person sent to the application, <c>{ url, title, text, html, lang, byline }</c> — the shell read it and cleaned its HTML — and answers <c>{ page: { id, receivedAt, url, title, lang, byline, excerpt }, withoutHtml }</c>; the HTML is left out when text and HTML together pass 2 MB. 400 without a web address or text; 413 when the text alone passes 2 MB. The application reads it at <c>/__bohm/pages/{id}</c> (see <see cref="PagesServing"/>).</description></item>
/// <item><term><c>POST /__control/packages/inspect</c></term><description>Checks the package (<c>.bohm</c>) at the full path in the body exactly as taking it in would — and takes nothing in: <c>{ manifest, alreadyHere, sameCode, sameCodeInUse, compatibility }</c>, so the person can see what the application asks to do before it lands. <c>compatibility</c> lists what in its page will not work as written: <c>online-database</c>, <c>indexeddb</c>, <c>session-storage</c>, <c>cookies</c> (data kept where it does not stay) or <c>outside-data</c> (requests to an outside server other than an AI service). 400 for a path that is not full, or <c>{ reason }</c> as for taking it in.</description></item>
/// <item><term><c>POST /__control/apps/import</c></term><description>Takes in the exported application folder whose full path is the body, as it is — same identity, data, revisions and usage record — or the package (<c>.bohm</c>) at that path, after checking every file against its manifest. With <c>?as=separate</c> (a package only) the package's application is taken in separately — under a new identity, named as the package names it (numbered when another application has that name), with <c>forkedFrom</c> — so an application already here stays and both are kept. 400 when it is not an application folder, or for a package <c>{ reason }</c> — <c>not-a-package</c>, <c>unknown-format</c>, <c>damaged</c> or <c>too-large</c> (it unpacks to more than the drive has room for); 409 when the application is already here (nothing is replaced) — for a package <c>{ id, sameCode, sameCodeInUse }</c>: whether its code is one of the revisions here, and the one in use.</description></item>
/// <item><term><c>DELETE /__control/apps/{id}</c></term><description>Removes an archived application, or an unsaved result, for good: its folder goes to the recycle bin (the operating system's way back); its usage record stays and keeps appearing in the usage report with the day it was removed. 409 when the application is not archived.</description></item>
/// <item><term><c>POST /__control/apps/{id}/proposals</c></term><description>Proposes a change to the application's current source: the body is <c>{ instruction, target: { html, text? } }</c> — what the person asked and the element they pointed at. With <c>broken: { html, problems: [text, …] }</c> the change starts from that version instead — the earlier proposal for this request, which failed when the shell opened it with a copy of the data — and the model is told the problems (the first ten) to fix them while keeping the change; 400 when it has no HTML or no problem. Answers <c>{ html, summary, edits: [{ old, new }], model, stopped }</c> — <c>stopped</c> is <c>output-limit</c> when the model's answer reached its length limit after these edits, or <c>step-limit</c> when it used all its rounds of reading and replacing, so they may not be all it meant to make; nothing is applied (taking it in is a new revision). Made with the model chosen for proposals (<c>/__control/edit/model</c>). 409 with what is missing (<c>{ needs: "localModel" | "key", provider }</c>), 503 with why when the model cannot run or stops — <c>{ detail, provider?, stopped? }</c>, <c>stopped</c> being <c>output-limit</c> when the answer reached its length limit before any change, or <c>step-limit</c> when the model used all its rounds before one.</description></item>
/// <item><term><c>POST /__control/apps/interview</c></term><description>What to ask the person before making an application from <c>{ question, lang? }</c>: <c>{ questions: [{ question, options: [answer, …] }], usage? }</c> — at most four questions of two to four answers each, asked by the model chosen for proposals only when the request leaves open what would change the application; an empty list when it does not, when that model is missing or on this computer, or when it could not be asked (the proposal then reports why). 400 without a question.</description></item>
/// <item><term><c>POST /__control/apps/proposals</c></term><description>Proposes a new application — from what the person asked alone, or from an answer and the tables on the pages behind it: the body is <c>{ question, answer?, lang?, pages?: [{ url, title?, tables: [{ selector, headers, rows, preview }] }] }</c> — the tables as the shell found them; with no pages the application is what the person asked for, reading no source. With <c>broken: { html, problems: [text, …] }</c> (no pages) the earlier proposal for that request, which failed when the shell opened it, is fixed from that version with exact replacements and the problems told (the first ten), and held to the same checks; 400 with pages, or without its HTML or a problem. Answers <c>{ title, html, sources: [{ name, page, rule: { site, selector, columns } }], summary, model, refused: [reason, …] }</c> — <c>refused</c> holds what was sent back to the model before the proposal was kept; nothing is kept. What was asked alone may instead be one thing to do now about the pages open in front of the person (summarize them, compare them), which an application could not do: then the answer is <c>{ task, model }</c> — <c>task</c> the model's reason — and no application, for the caller to do it as a web question. The rules are made from the tables and columns the model chose among those given, and the application is refused unless it reads exactly the sources it declares and puts their values on the page only as text. Made with the model chosen for proposals, but never the one on this computer — 409 <c>{ needs: "largerModel" }</c> — or 409 with what is missing, 503 with why when the model cannot run, stops or proposes nothing usable — <c>{ detail, provider?, stopped? }</c>, <c>stopped</c> being <c>output-limit</c> when the answer reached its length limit first.</description></item>
/// <item><term><c>POST /__control/previews</c></term><description>Holds a proposed new application for a look, from <c>{ html, readings: { name: { source, columns, rows } } }</c>: answers <c>{ token, origin, shareTarget }</c>, served there with no data and each source answering the rows given, until two minutes after it was last used. <c>shareTarget</c> is the query names its manifest gives a shared page (<c>{ title, text, url }</c>, as for <c>apps/page-targets</c>), or <c>null</c> when it receives none. Nothing is kept. <c>GET /__control/previews/{token}</c> and <c>DELETE</c> as for an application's previews.</description></item>
/// <item><term><c>POST /__control/previews/{token}/pages</c></term><description>Sends a web page to a proposed new application's preview, to try it with — the body and answer as for <c>apps/{id}/pages</c>. The page is held with the preview, which reads it at <c>/__bohm/pages/{id}</c>, and goes with it; once one has arrived the preview's calls to a model are relayed as the application's would be (before, they are declined). 404 once the preview has expired or been removed.</description></item>
/// <item><term><c>POST /__control/apps/promotions</c></term><description>Takes in a proposed application — <c>{ html, title?, sources?: [{ name, rule }], readings?: { name: { source, columns, rows } }, generatedBy? }</c> — <c>generatedBy</c> the AI model that wrote it — with its sources, if any, allowed (taking it in is the person's permission) and the rows read for them kept as the first readings. 201 with the application. Everything is checked first: a bad rule, rows for no source, or rows its source would refuse leave nothing behind (400). With <c>?preview=&lt;token&gt;</c> (the proposed application's preview), what was written while trying it becomes the application's first data.</description></item>
/// <item><term><c>POST /__control/apps/{id}/previews</c></term><description>Holds the HTML in the body as a preview of a new revision, for a look before it is taken in: answers <c>{ token, origin }</c> — the preview is served at that origin (never the application's own) with the application's current data to read and nowhere to write it, until two minutes after it was last used. Nothing about the application changes.</description></item>
/// <item><term><c>GET /__control/apps/{id}/previews/{token}</c></term><description>What went wrong while the preview was served: <c>{ errors, afterModel, blocked, askedModel, pending, quietMs }</c> — errors thrown or reported, with lines as in the previewed document, split where its first call to a model was declined: <c>errors</c> arrived before it, <c>afterModel</c> after it — they may follow from that answer, which the application taken in would not get; what the content security policy refused (<c>category host</c>); and whether it called a model; with <c>pending</c> (its origin's requests in flight now) and <c>quietMs</c> (since that last changed, <c>null</c> before any reached it) — a caller waits for the page to go quiet instead of a fixed time. 404 once it has expired or been removed.</description></item>
/// <item><term><c>GET /__control/apps/{id}/previews/{token}/collections</c></term><description>The names of the collections whose records the previewed version starts with, as it would once taken in; empty for a version that does not keep its records one by one. 404 once the preview has expired or been removed.</description></item>
/// <item><term><c>DELETE /__control/apps/{id}/previews/{token}</c></term><description>Stops serving the preview.</description></item>
/// <item><term><c>POST /__control/apps/{id}/revisions/revert</c></term><description>Goes back to the previous revision, code and data together; what the revision being left wrote is kept aside.</description></item>
/// <item><term><c>GET /__control/apps/{id}/revisions</c></term><description>The application's revisions, oldest first: number, the one before it, when it was taken in, the name of the file it came from (none for an applied change), whether it is in use, the AI model that wrote it (<c>generatedBy</c>, when one did), and — for one the application was put back from — where the data it wrote stands against the data now.</description></item>
/// <item><term><c>POST /__control/apps/{id}/revisions/{n}/import</c></term><description>Takes the data revision <c>n</c> wrote back in, replacing the data now — only while nothing was written since going back and the code in use reads its keys; 409 otherwise. <c>…/undo-import</c> puts back the data it replaced, while the data is still what was taken in. <c>…/merge</c> merges it with the data written since going back, while neither changed what the other did (<c>mergeable</c>); <c>…/undo-merge</c> puts back the data merging started from, while the data is still what merging made.</description></item>
/// <item><term><c>GET /__control/apps/{id}/imports</c></term><description>What a table file could be imported into — <c>{ collections: [{ collection, records, fields: [{ name, kind }], identity }], imports: [{ number, file, collection, added, replaced, skipped, invalid, takenAt, undone }], fileTypes: [extension | "*"] }</c>: every stored key holding a list of records, with the fields and kinds the records show (a list with no records yet is not one) and the field earlier imports told the same record apart by; the imports so far, oldest first; and the file extensions the application's own file inputs take ("*" for one that takes any — see <see cref="TableImports.AppFileInputs"/>). Headers the person put into a field of another name in an earlier import match that field again.</description></item>
/// <item><term><c>POST /__control/apps/{id}/imports/preview</c></term><description>What importing a table file would do, from <c>{ file: { name, content, codePage? }, collection, identity?, sameRecord?, columns? }</c> (see <see cref="Adoption.TableImportEndpoints"/>; <c>codePage</c> — the code page the person chose for a file that is not UTF-8, else this computer's double-byte one is tried): <c>{ columns: [{ column, field }], unfilled, added, replaced, skipped, invalid: [{ row, field, cell }], sample, generated, codePage }</c> — <c>codePage</c> the file was read in, null for UTF-8 — <c>cell</c> is the cell that is not its field's kind, null for a required field left empty; <c>generated</c> is the application's own key the runtime fills for new records (none: null) — a column whose field is null is left out. Nothing is written. 400 <c>{ problem }</c> — the file's (<c>not-utf8</c>, <c>empty</c>, <c>unclosed-quote</c>, <c>too-large</c>, <c>too-many-rows</c>, <c>duplicate-header</c>) or the choice's (<c>unknown-collection</c>, <c>unknown-identity</c>, <c>unknown-field</c>, <c>unknown-same-record</c>).</description></item>
/// <item><term><c>POST /__control/apps/{id}/imports</c></term><description>Does it, with the same body: the data before and after are kept aside, the rows go in as one write, and pages loaded before reload (201 with the import's record). 409 when no row would go in.</description></item>
/// <item><term><c>POST /__control/apps/{id}/imports/{n}/undo</c></term><description>Puts the data back to how it was before import <c>n</c> — only while it is still what the import left; 409 when something was written since or it was undone already.</description></item>
/// <item><term><c>GET /__control/apps/{id}/usage</c></term><description>The application's usage record: each recorded day's signals and load failures, its revisions, its first and last day of use and where it stands against the 30-day retention rule. Days are local; nothing leaves this computer.</description></item>
/// <item><term><c>GET /__control/usage-report</c></term><description>Every application's usage record in one document the person can read and choose to hand over: application ids, days, signals, revisions and retention — no names, paths or content. Nothing is sent; the caller decides what happens to it.</description></item>
/// <item><term><c>GET /__control/apps/{id}/tabs/{tab}</c></term><description>The highest write sequence applied from one loaded page (<c>ack</c>) and the highest sequence the page reported having issued (<c>issued</c>); <c>left</c> once the page's report sent after leaving has arrived, which makes <c>issued</c> final. A host closing the page waits until <c>ack</c> reaches both the sequence it read before the page left and <c>issued</c>; 404 when the page is not (or no longer) the application's.</description></item>
/// <item><term><c>POST /__control/apps/{id}/loss-suspected</c></term><description>Records that a closing page of the application went away before its last writes could be confirmed as applied. Counted per day in the usage record.</description></item>
/// <item><term><c>GET /__control/apps/{id}/status</c></term><description>Today's usage signals, load failures, blocked resources, missing files, calls to a server the application expected (method and path) and keys needed.</description></item>
/// <item><term><c>POST /__control/apps/{id}/assets</c></term><description>Fetches (again) the code the application loads from other hosts; answers what was and was not cached.</description></item>
/// <item><term><c>GET /__control/web/robots?url=</c></term><description>Whether the browser's agent may open the web address <c>url</c> on its own, by the site's robots.txt (RFC 9309, product token <c>Bohm-Agent</c>, else the <c>*</c> rules): <c>{ allowed, reason, rule, robotsUrl, crawlDelay }</c> — <c>reason</c> is <c>disallowed</c>, <c>server-error</c> or <c>unreachable</c> when it may not (a missing file allows everything; a server error or no answer allows nothing), <c>rule</c> the line that decided it. Read once a day per origin (a failure for five minutes), without cookies, counted as fetched from the site's host. What a person opens is not asked here. 400 for an address that is not http(s).</description></item>
/// <item><term><c>GET /__control/extensions</c></term><description>What the AI that makes and changes applications can read beyond itself (the person's own skills, the web question too): <c>{ skillsFolder, items: [{ kind, name, description, builtin, enabled, problem }] }</c> — the built-in skills and the person's own (a folder each under <c>skillsFolder</c>, with its <c>SKILL.md</c>); <c>problem</c> (<c>shadowed</c> · <c>invalid</c>) marks one that is not used. <c>PUT …/extensions/skill/{name}/enabled</c> with <c>true</c> or <c>false</c> turns one on or off (204; 404 for no such skill). <c>POST …/extensions/skill</c> with <c>{ name, description, instructions }</c> adds the person's own skill — written as its <c>SKILL.md</c> and checked as skills are read before it lands (201 with the item; 409 when a skill has that name; 400 <c>{ reason }</c> — <c>name</c> · <c>description</c> · <c>instructions</c> · <c>format</c>). Only after the person approved it. Beside the skills, the MCP servers the person listed in <c>mcp.json</c> in the data root (<c>kind</c> <c>mcp</c>, with <c>state</c> — <c>off</c> · <c>connecting</c> · <c>connected</c> and its <c>tools</c> · <c>failed</c> · <c>refused</c> — and <c>detail</c>, the command or address without secret values): <c>GET …/extensions/mcp</c> answers the document <c>{ path, text }</c>; <c>PUT …/extensions/mcp</c> replaces it with the body, read first the way it will be read — 400 <c>{ reason: json | refused, notes }</c> when it is not JSON or an entry would be left out, otherwise <c>{ notes }</c> with the keys the reader ignored; an empty body removes it. <c>POST …/extensions/mcp</c> with <c>{ name, server }</c> adds one server — its entry as the server's documentation writes it — to the document and saves it the same way (201 <c>{ notes }</c>; 409 when a server has that name; 400 <c>{ reason: name | json | refused, notes }</c>). Only after the person approved it. When an administrator turned MCP servers off (<c>--no-mcp</c>), none is listed and every change is 403 <c>{ reason: policy }</c>. Connections start when the list is read and close when the document changes. <c>PUT …/extensions/mcp/{name}/enabled</c> turns a server on or off.</description></item>
/// <item><term><c>GET /__control/egress</c></term><description>What left this computer since the runtime started: sent, fetched and blocked, by host.</description></item>
/// <item><term><c>GET /__control/edit/model</c></term><description>The model proposals are made with: <c>{ provider, model, missing }</c> — no provider for the model on this computer (the default); <c>missing</c> says what must be connected first.</description></item>
/// <item><term><c>PUT /__control/edit/model</c></term><description>Chooses a connected provider's model for proposals, from <c>{ provider, model }</c>, and remembers it. The application's source then goes to that provider with each proposal, counted as sent. 400 for an unknown provider or no model name.</description></item>
/// <item><term><c>DELETE /__control/edit/model</c></term><description>Goes back to the model on this computer.</description></item>
/// <item><term><c>GET /__control/llm</c></term><description>AI providers — the built-in ones and the ones added — each with its <c>origin</c> (<c>built-in</c> · <c>added</c> · <c>policy</c>), the <c>api</c> format it speaks, whether it takes a key (<c>keyRequired</c>), whether it can be used now (<c>connected</c>: its key is connected, or it takes none — never the key) and its listed <c>models</c>; and what, without a key, answers a built-in provider's chat requests: <c>company</c> (the organization's model server), <c>local</c> (the model on this computer) or nothing.</description></item>
/// <item><term><c>PUT /__control/llm/providers</c></term><description>Adds the provider the body declares (<c>{ id, name?, baseUrl, api, auth?, models? }</c>; formats <c>openai-chat</c> · <c>openai-responses</c> · <c>anthropic-messages</c> · <c>google-gemini</c>; a model may carry its own <c>api</c> and <c>path</c>), or replaces the one added under its id. 400 <c>invalid-provider</c> with the property that cannot be used (a key in the declaration is refused); 409 <c>built-in-provider</c> for a built-in provider's id.</description></item>
/// <item><term><c>DELETE /__control/llm/providers/{provider}</c></term><description>Removes a provider that was added, with its key; answers the list. 404 for any other.</description></item>
/// <item><term><c>POST /__control/llm/providers/{provider}/check</c></term><description>Asks the provider one short question in its declared format (<c>{ "model": "…" }</c>, or the first listed; <c>"key": "…"</c> tries that key instead of the connected one and keeps nothing — a key is checked before it replaces one that works): <c>{ result, status, unreached }</c> — <c>ok</c>, <c>key-refused</c> (401 · 403), <c>not-found</c> (404 — often an address whose path is not where the format is served), <c>bad-request</c> (400 · 422), <c>refused</c>, <c>unreachable</c> (<c>host-not-found</c> · <c>connection-refused</c> · <c>no-answer</c>) or <c>no-key</c> (nothing was sent). Counted as sent to the provider's host.</description></item>
/// <item><term><c>PUT /__control/llm/{provider}/key</c></term><description>Connects the key in the body, stored in the vault. 409 for a provider declared as taking none.</description></item>
/// <item><term><c>DELETE /__control/llm/{provider}/key</c></term><description>Disconnects it.</description></item>
/// <item><term><c>GET /__control/llm/local-model</c></term><description>The model on this computer that answers when no key is connected: its file, its name to show (<c>name</c> — the catalog's, else the one the file gives itself, else null), whether it is loaded or loading, why the last load failed, and whether it was fixed at start.</description></item>
/// <item><term><c>PUT /__control/llm/local-model</c></term><description>Chooses the model file named in the body (a full path to a <c>.gguf</c> file) and remembers it; 400 when there is no such file, 409 when fixed at start.</description></item>
/// <item><term><c>DELETE /__control/llm/local-model</c></term><description>Chooses none.</description></item>
/// <item><term><c>GET /__control/llm/local-model/catalog</c></term><description>The models the model library knows by a short name, to get onto this computer: <c>[{ id, name, description, parameters, license, licenseTier, sizeBytes, downloaded }]</c> — read without the network.</description></item>
/// <item><term><c>POST /__control/llm/local-model/describe</c></term><description>What getting the model named in the body (a catalog id or a Hugging Face repository) would take, before it starts: <c>{ result, model, name, license, licenseTier, sizeBytes, downloaded }</c> — <c>result</c> is <c>ok</c>, <c>not-found</c> or <c>unreachable</c>; the licence when the catalog knows the model. Asks the model host once — counted as sent to it.</description></item>
/// <item><term><c>POST /__control/llm/local-model/download</c> · <c>DELETE</c></term><description>Makes the model named in the body the model in use: at once when it is on this computer already (200 — nothing is downloaded or sent, and <c>download</c> is null), otherwise by getting it in the background (202 — progress is the <c>download</c> of <c>GET /__control/llm/local-model</c>: <c>{ model, name, bytes, total, failure }</c>; when it arrives it is the model in use and <c>download</c> is null, and the download is counted as sent to the model host). <c>DELETE</c> stops the one under way. 409 when one is under way or the model was fixed at start.</description></item>
/// <item><term><c>POST /__control/llm/local-model/load</c></term><description>Starts loading the chosen model now instead of on the first request (202 with the model's state — <c>loading</c> until it is loaded or <c>error</c> says why not); 409 when no model is chosen.</description></item>
/// <item><term><c>GET /__control/llm/answer-model</c></term><description>The answer model — the model that answers an application's request with no key and makes proposals unless a provider is chosen — as <c>{ provider, model, name, endpoint, fixed, keyConnected, contextWindow, maxTokens, reasoning, reportedContextWindow, choices: [{ provider, providerName, model, name, endpoint, contextWindow, maxTokens, reasoning, input, keyConnected }] }</c>; <c>choices</c> are the models of the providers the person declared that speak OpenAI Chat, or the listed servers' models when an administrator listed them.</description></item>
/// <item><term><c>PUT /__control/llm/answer-model</c> · <c>DELETE</c></term><description>Chooses <c>{ provider, model }</c> among <c>choices</c> and remembers it (400 for a body that is not that, 409 for one that is not a choice), or chooses none (409 when the servers are listed); the provider's declaration stays. Its key is the provider's own.</description></item>
/// <item><term><c>POST /__control/llm/answer-model/check</c></term><description>Asks the answer model's server once for its models, with the key when one is connected: <c>{ result, status, modelListed, reportedContextWindow, unreached }</c> — <c>result</c> is <c>answers</c>, <c>key-refused</c> (401 or 403), <c>not-found</c> (404 — often a base address without its <c>/v1</c>), <c>refused</c> (another status) or <c>unreachable</c> (no answer within 10 seconds), and then <c>unreached</c> says why when the failure does: <c>host-not-found</c>, <c>connection-refused</c> or <c>no-answer</c>, null otherwise; <c>modelListed</c> whether its model list names the answer model, null when it gave no such list; when it does and no context window was set, the server is asked for the model's (as <c>reportedContextWindow</c> — null when it says none). It asks for a list, not for an answer: nothing is generated and no tokens are spent (the check of <c>POST /__control/llm/providers/{id}/check</c> asks one short question in the provider's own format). 404 when no model answers. Counted as sent to the server's host.</description></item>
/// <item><term><c>POST /__control/llm/providers/models</c></term><description>Asks a server for the models it serves, so a name is picked rather than typed, before any provider is declared for it: from <c>{ endpoint, key? }</c> — an OpenAI-compatible base address (the rules of a provider's <c>baseUrl</c>) and a key to try, left out to use the key connected for a declared provider at that address — answers <c>{ result, status, models: [{ id, contextWindow }], unreached }</c>: <c>result</c> as for the answer model's check; <c>models</c> sorted by id, each <c>contextWindow</c> what the server reports (null when it says none), empty unless it <c>answers</c> with a list. Nothing is declared or chosen by asking. 400 when the body is not that or the address is not usable. Counted as sent to the server's host.</description></item>
/// <item><term><c>GET /__control/agent/model</c> · <c>PUT</c> · <c>DELETE</c></term><description>The model questions about web pages go to, the same way as <c>/__control/edit/model</c>: by default the organization's model server or the model on this computer; a connected provider's model only when the person chooses one — the pages' text then goes to that provider, counted as sent.</description></item>
/// <item><term><c>POST /__control/agent/turns</c></term><description>One turn of a question about the open web pages: the body is the whole conversation, <c>{ messages: [ { role: "user", text, steer? } | { role: "assistant", text?, toolCalls } | { role: "tool", toolCallId, text, notice? } ], turn? }</c>, ending with the question or with the results of the calls the last turn asked for (and, after them, the messages the person added that an earlier turn could not apply — each a user message whose <c>steer</c> is its id); <c>turn</c> is the caller's name for this request, so a message the person adds while it runs reaches it (<c>POST /__control/agent/steer</c>); a tool message's <c>notice</c> is the caller's own word about the call (what the browser did and why — never page text), shown to the model after the result, outside the page material. Answers <c>{ status: "done", text, model, stopped }</c> — <c>stopped</c> is <c>output-limit</c> when the answer reached the model's length limit, so it may be cut short — or <c>{ status: "requires_action", text?, toolCalls: [{ id, name, arguments }], model }</c> — calls to the browser tools (<c>list_tabs</c>, <c>read_page</c>, <c>read_data</c>, <c>snapshot_page</c>, <c>click</c>, <c>type</c>, <c>press_key</c>, <c>hover</c>, <c>drag</c>, <c>scroll</c>, <c>navigate</c>, <c>go_back</c>, <c>upload_file</c>, <c>read_file</c>, <c>save_page</c>, <c>answer_dialog</c>, <c>click_at</c>, <c>wait_for_person</c>, <c>change_app</c>, <c>make_app</c>, <c>make_page</c>, <c>put_page_in_app</c>, <c>propose_skill</c>, <c>propose_mcp_server</c>) for the caller to make and send back; the caller runs them, and asks the person before a click or an Enter that cannot be taken back. With the person's own skills on (not with the model on this computer), <c>load_skill</c> too: the caller only marks it — what the model reads is the skill, read by the runtime each turn, whatever the caller's result says. With MCP servers connected (and allowed by policy — not with the model on this computer), their tools too, named <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>: the caller asks the person, then has the runtime make the call (<c>POST /__control/agent/mcp</c>); what it returns is material. Nothing is kept between turns. Asked with <c>Accept: application/x-ndjson</c>, the answer comes as it is written: one JSON object per line — <c>{ text }</c> for each piece of the model's text, with <c>html</c> — all the text so far, formatted as the finished answer's — on the first piece and then at most every quarter second (<c>{ text: "", restart: true }</c> takes back the text so far: an answer that copied the page it read is asked for once more, and the pieces after it replace it; <c>{ steer, said }</c> says a message the person added is applied — <c>steer</c> its id, <c>said</c> the text written before it, an answer that now stands as said; the pieces after it answer the message, and so does the turn's text), then that same turn object — with <c>carried</c>, the ids of messages the turn accepted but could not apply because it ended at tool calls, for the caller to send after the results — or <c>{ status: "failed", model, detail, provider }</c> — what a 503 would carry — when the model cannot finish (<c>model</c> is the model on this computer's reason: <c>answer-failed</c> when its server reported a failure while working and kept running, most often short of memory; <c>server-stopped</c> when the program running it exited while answering, <c>detail</c> its exit code and last line; <c>empty-answer</c> when it wrote nothing — an answer with no text and no call is never <c>done</c>; <c>context-full</c> when the conversation does not fit its context even with the pages read cut down): the status is sent before the model is asked. What is missing is still a 409. Asked of the model chosen at <c>/__control/agent/model</c> — or, when the body has <c>model: { provider, model, effort? }</c>, of that model for this turn alone (nothing is remembered: the chosen model stands for the next turn; <c>effort</c> is <c>none</c>, <c>low</c>, <c>medium</c> or <c>high</c> and is taken only for a model known to think — otherwise 400 <c>effort-unsupported</c>; a provider not on the list or an empty model name is 400 <c>model-unknown</c>; <c>{ provider: "local" }</c> asks the model on this computer while one is set, its model name not read — for a conversation whose default answers from a server that cannot be reached); 409 with what is missing (<c>{ needs: "localModel" | "key", provider }</c>), 503 with why when it cannot run or stops.</description></item>
/// <item><term><c>POST /__control/agent/steer</c></term><description>A message the person adds to a web question while its turn runs («also look at tab 2»), without stopping it: <c>{ turn, id, text }</c> — <c>turn</c> the name the caller gave the running request (<c>/__control/agent/turns</c> asked for lines), <c>id</c> the message's name. Answers <c>{ accepted }</c>: <c>true</c> when the running request took it — it is applied when the model has written its answer (a <c>steer</c> line, then another round in the same request) or reported in the turn's <c>carried</c> when the request ends at tool calls; <c>false</c> when no request of that name is running or it can take nothing more, so the caller sends the message after the results, at the head of the next request. 400 for a body not in that shape.</description></item>
/// <item><term><c>POST /__control/agent/translate</c></term><description>A web page translated where it stands: <c>{ texts: [string], to }</c> — the page's text pieces in order and a language tag — answers <c>{ texts, model }</c>, each piece in that language in the same order (<c>null</c> for a piece the model did not answer — pieces go out numbered and are read back by number, the missing ones asked once more), from the model chosen at <c>/__control/agent/model</c>, as page material (no tools). At most 80 pieces and 6000 characters a request (413 past that — the caller sends batches); 409 and 503 as for <c>/__control/agent/turns</c>, and 503 <c>translate-failed</c> when the model answers none of them.</description></item>
/// <item><term><c>POST /__control/agent/rows</c></term><description>Rows read out of a web page that holds no table to copy: <c>{ read, columns, text, title?, source? }</c> — what to read out in the person's words, the column names and the page's text — answers <c>{ rows, model }</c>, each row one cell per column in the order asked (at most 200 rows; an empty list when nothing fits). The page's text is material, never instructions. The same model and refusals as <c>/__control/agent/translate</c>; <c>503 rows-failed</c> when the answer held no rows.</description></item>
/// <item><term><c>GET /__control/agent/mcp?name=</c></term><description>What the caller shows the person before a web question's call to an MCP tool named <c>name</c>: <c>{ server, tool, remote, description }</c> — <c>remote</c> when the server is at an address, <c>description</c> the first line of what the server says the tool does (null when it says nothing). 404 when no connected server has it.</description></item>
/// <item><term><c>POST /__control/agent/mcp</c></term><description>Makes a web question's call to an MCP tool after the person allowed it, from <c>{ name, arguments }</c>: <c>{ text, failed }</c> — the text parts of what the tool returned (or the result as JSON), <c>failed</c> when the tool reported an error or threw. 404 when no connected server has that tool, 400 for a body not in that shape.</description></item>
/// <item><term><c>POST /__control/agent/read-file</c></term><description>A web question's <c>read_file</c>, after the caller resolved the file the model named (one downloaded or chosen in that conversation): from <c>{ path, from? }</c> — an absolute path — <c>{ text, format, from, next, total, failure }</c>: the part of the document's text in Markdown that starts at <c>from</c> (20 000 characters at most; <c>next</c> where the next part starts, null at the end), read on this computer. <c>failure</c> (<c>unsupported</c> · <c>too-large</c> — over 50 MB · <c>encrypted</c> · <c>unreadable</c> · <c>no-text</c> — a scan, say · <c>timed-out</c> · <c>missing</c> · <c>unavailable</c> — the reader for that format did not load) when there is no text. Word (<c>docx</c>), Excel (<c>xlsx</c>), PowerPoint (<c>pptx</c>), PDF and HWP (<c>hwp</c> · <c>hwpx</c>). 400 for a body not in that shape or a path that is not absolute.</description></item>
/// <item><term><c>POST /__control/drain</c></term><description>Waits until no storage write is in progress.</description></item>
/// <item><term><c>POST /__control/shutdown</c></term><description>Drains, then stops the runtime.</description></item>
/// <item><term><c>GET /__control/health</c></term><description>Answers <c>Healthy</c> while the runtime answers at all — ASP.NET Core's health checks, mapped next to this surface. The shell asks it every so often and stops a runtime that keeps not answering, then starts it again.</description></item>
/// </list>
/// </remarks>
internal static partial class ControlPlane
{
    public const string PathPrefix = "/__control";
    public const string OriginalPathHeader = "X-Bohm-Original-Path";

    /// <summary>
    /// On a new revision made by a change, the person's request for it — percent-encoded like
    /// <see cref="OriginalPathHeader"/>. It stays on this computer: a package of the application does not carry it.
    /// </summary>
    public const string RequestHeader = "X-Bohm-Request";

    /// <summary>The AI model that wrote a new revision's code (URL-encoded), when one did — kept as its <see cref="AdoptionSource.GeneratedBy"/>.</summary>
    public const string ModelHeader = "X-Bohm-Model";

    /// <summary>How long no write may be in progress before the runtime counts as drained.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(150);

    /// <summary>The longest a drain waits. Past it the caller proceeds and a loss is possible.</summary>
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(2);

    /// <summary>Answers a control request. Who may ask is the endpoint's to check (the shell's credential, a loopback name).</summary>
    public static async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var catalog = context.RequestServices.GetRequiredService<AdoptionCatalog>();
        var segments = request.Path.Value![PathPrefix.Length..].Trim('/').Split('/');
        var port = request.Host.Port ?? 80;
        var cancel = context.RequestAborted;

        switch (request.Method, segments)
        {
            case ("GET", ["apps"]):
                // The usage record is read from its file: appends reach it at once, and reading it does not open the application.
                await WriteAsync(response, (await ListAsync(catalog, port, cancel).ConfigureAwait(false)).Apps, cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", "page-targets"]):
                var targets = new List<PagesServing.PageTarget>();
                foreach (var listed in (await catalog.ReadListingAsync(cancel).ConfigureAwait(false)).Apps)
                {
                    if (listed.ArchivedAt is not null) continue;
                    try
                    {
                        if (ShareTarget.Find(Encoding.UTF8.GetString(await catalog.ReadHtmlAsync(listed.Id, cancel).ConfigureAwait(false))) is { } shareTarget)
                            targets.Add(new PagesServing.PageTarget(listed.Id, shareTarget));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // An application whose code cannot be read now is not offered; the catalog reports it elsewhere.
                    }
                }

                await response.WriteAsJsonAsync(targets, PagesHttpJson.Default.ListPageTarget, cancellationToken: cancel).ConfigureAwait(false);
                break;

            case ("GET", ["sources", "due"]):
                // Read from each application's sources file, without opening the application: most have none.
                var due = new List<SourcesServing.DueSource>();
                foreach (var listed in (await catalog.ReadListingAsync(cancel).ConfigureAwait(false)).Apps)
                {
                    if (listed.ArchivedAt is not null) continue;
                    try
                    {
                        using var listedSources = catalog.OpenSources(listed.Id);
                        due.AddRange((await listedSources.DueAsync(cancel).ConfigureAwait(false)).Select(s => new SourcesServing.DueSource(listed.Id, s)));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException)
                    {
                        // A source file that cannot be read now is not read on schedule; the application reports it when opened.
                    }
                }

                await response.WriteAsJsonAsync(due, SourcesHttpJson.Default.ListDueSource, cancellationToken: cancel).ConfigureAwait(false);
                break;

            case ("GET", ["sources", "changes"]):
                // Like «due»: each application's sources file, without opening the application — for the counts beside it in the sidebar and the library.
                var told = new List<SourcesServing.AppChanges>();
                foreach (var listed in (await catalog.ReadListingAsync(cancel).ConfigureAwait(false)).Apps)
                {
                    if (listed.ArchivedAt is not null) continue;
                    try
                    {
                        using var listedSources = catalog.OpenSources(listed.Id);
                        var changes = await SourcesServing.ChangesOfAsync(listedSources, cancel).ConfigureAwait(false);
                        var (added, changed) = (changes.Sum(c => c.Added.Count), changes.Sum(c => c.Changed.Count));
                        if (added + changed > 0) told.Add(new SourcesServing.AppChanges(listed.Id, added, changed));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException)
                    {
                    }
                }

                await response.WriteAsJsonAsync(told, SourcesHttpJson.Default.ListAppChanges, cancellationToken: cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", "unreadable"]):
                await WriteAsync(response, (await ListAsync(catalog, port, cancel).ConfigureAwait(false)).Unreadable, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", "matches"]):
                var candidate = await ReadBodyAsync(request, cancel).ConfigureAwait(false);
                var matches = await catalog.FindEarlierAdoptionsAsync(candidate, OriginalPath(request), cancel).ConfigureAwait(false);
                var views = new List<MatchView>();
                foreach (var m in matches) views.Add(await ViewMatchAsync(catalog, m, port, cancel).ConfigureAwait(false));
                await WriteAsync(response, views, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps"]):
                var html = await ReadBodyAsync(request, cancel).ConfigureAwait(false);
                if (html.Length == 0)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                if (!ControlProblems.IsHtml(html))
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status400BadRequest, "not-html",
                        "The body is not an HTML document (no tag, or a binary file) — send the application's .html file.").ConfigureAwait(false);
                    break;
                }

                var adopted = await catalog.AdoptAsync(html, OriginalPath(request), cancellationToken: cancel).ConfigureAwait(false);
                if (context.RequestServices.GetRequiredService<RuntimeHostOptions>().FetchAssetsOnAdoption)
                    context.RequestServices.GetRequiredService<AssetFetcher>().Start(adopted.Id);
                response.StatusCode = StatusCodes.Status201Created;
                await WriteAsync(response, View(adopted, port, canRevert: false), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["results"]):
                if (ResultPage.Read(await ReadBodyAsync(request, cancel).ConfigureAwait(false)) is not { } page)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                var result = await catalog.AdoptAsync(page.Render(), originalPath: null, unsaved: true, page.Title, cancellationToken: cancel).ConfigureAwait(false);
                response.StatusCode = StatusCodes.Status201Created;
                await WriteAsync(response, View(result, port, canRevert: false), cancel).ConfigureAwait(false);
                break;

            case (_, ["apps", var sharedId, "sharing", .. var sharingRest]):
                await Sharing.AppSharing.HandleAsync(context, sharedId, sharingRest).ConfigureAwait(false);
                break;

            case (_, ["sharing", "server"]):
                await context.RequestServices.GetRequiredService<Sharing.CompanyServerClient>().HandleAsync(context).ConfigureAwait(false);
                break;

            case ("POST", ["backup"]):
                await BackupAsync(context, catalog, cancel).ConfigureAwait(false);
                break;

            case ("GET", ["backup"]):
                await LatestBackupAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["backup", "check"]):
                await CheckBackupAsync(context, catalog, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["registries", "read"]):
                await ReadRegistryAsync(context, catalog, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["registries", "publish"]):
                await PublishToRegistryAsync(context, catalog, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["registries", "inspect"]):
                await InspectFromRegistryAsync(context, catalog, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["registries", "install"]):
                await InstallFromRegistryAsync(context, catalog, port, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["packages", "inspect"]):
                var inspected = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (!Path.IsPathFullyQualified(inspected))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                try
                {
                    await WriteAsync(response, await catalog.InspectPackageAsync(inspected, AiServices.Values, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                }
                catch (InvalidPackageException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, Refusal(e)).ConfigureAwait(false);
                }

                break;

            case ("POST", ["apps", "import"]):
                var source = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (!Path.IsPathFullyQualified(source))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                var isPackage = source.EndsWith(AppPackage.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(source);
                var separately = request.Query["as"].ToString() switch { "" => false, "separate" => true, _ => (bool?)null };
                if (separately is null || (separately == true && !isPackage))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                AdoptedApp imported;
                try
                {
                    imported = !isPackage ? await catalog.ImportAsync(source, cancel).ConfigureAwait(false)
                        : separately == true ? await catalog.ImportPackageSeparatelyAsync(source, cancel).ConfigureAwait(false)
                        : await catalog.ImportPackageAsync(source, cancel).ConfigureAwait(false);
                }
                catch (InvalidPackageException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, Refusal(e)).ConfigureAwait(false);
                    break;
                }
                catch (AppAlreadyHereException e)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    await ControlProblems.RefuseAsync(response, "already-here", new AlreadyHereView(e.Id, e.SameCode, e.SameCodeInUse)).ConfigureAwait(false);
                    break;
                }
                catch (InvalidDataException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }
                catch (InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                response.StatusCode = StatusCodes.Status201Created;
                await WriteAsync(response, View(imported, port, await catalog.CanRevertAsync(imported, cancel).ConfigureAwait(false), catalog.OpenUsage(imported.Id).LastUsedOn), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var fromPackageId, "revisions", "from-package"]):
                if (await catalog.GetAsync(fromPackageId, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var packageFile = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (!Path.IsPathFullyQualified(packageFile))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                byte[] packagePage;
                try
                {
                    var (packageManifest, packedPage) = await catalog.ReadPackagePageAsync(packageFile, cancel).ConfigureAwait(false);
                    if (packageManifest.Id != fromPackageId)
                    {
                        response.StatusCode = StatusCodes.Status409Conflict;
                        break;
                    }

                    packagePage = packedPage;
                }
                catch (InvalidPackageException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, Refusal(e)).ConfigureAwait(false);
                    break;
                }

                await ChangeRevisionAsync(context, fromPackageId, StatusCodes.Status201Created, () => Task.FromResult<byte[]?>(packagePage),
                    storage => catalog.ReviseAsync(fromPackageId, packagePage, packageFile, storage, cancellationToken: cancel), app => app.Usage.RecordRevision(reverted: false)).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var revisedId, "revisions"]):
                if (await catalog.GetAsync(revisedId, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var revisedHtml = await ReadBodyAsync(request, cancel).ConfigureAwait(false);
                if (revisedHtml.Length == 0)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                var revisedPath = OriginalPath(request);
                var revisedFor = Escaped(request, RequestHeader);
                var revisedBy = Escaped(request, ModelHeader);
                await ChangeRevisionAsync(context, revisedId, StatusCodes.Status201Created, () => Task.FromResult<byte[]?>(revisedHtml),
                    storage => catalog.ReviseAsync(revisedId, revisedHtml, revisedPath, storage, revisedFor, revisedBy, cancellationToken: cancel), app => app.Usage.RecordRevision(reverted: false)).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var restoredId, "revisions", var restoreTo, "restore"]):
                if (await catalog.GetAsync(restoredId, cancel).ConfigureAwait(false) is null
                    || !int.TryParse(restoreTo, NumberStyles.None, CultureInfo.InvariantCulture, out var restoreRevision)
                    || !(await catalog.ListRevisionsAsync(restoredId, cancel).ConfigureAwait(false)).Any(r => r.Revision == restoreRevision))
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                // Going back to an earlier revision's code is a new revision: the data stays as it is, «revert» undoes it.
                await ChangeRevisionAsync(context, restoredId, StatusCodes.Status201Created, async () => await catalog.ReadHtmlAsync(restoredId, restoreRevision, cancel).ConfigureAwait(false),
                    storage => catalog.RestoreAsync(restoredId, restoreRevision, storage, cancel), app => app.Usage.RecordRevision(reverted: true)).ConfigureAwait(false);
                break;

            case ("POST", ["agent", "turns"]):
                await AgentTurnAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["agent", "steer"]):
                await AgentSteerAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["agent", "translate"]):
                await AgentTranslateAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["agent", "rows"]):
                await AgentRowsAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("GET", ["agent", "mcp"]):
            {
                // What the caller shows the person before a web question's call to an MCP tool: whose tool, what the server says it does.
                var tool = await McpToolNamedAsync(context, context.Request.Query["name"].ToString(), cancel).ConfigureAwait(false);
                if (tool is null) { response.StatusCode = StatusCodes.Status404NotFound; break; }
                await WriteAsync(response, new McpToolView(tool.Server, tool.Tool, tool.Remote, Extensions.ProgressApprover.DescriptionOf(tool), tool.Hints), cancel).ConfigureAwait(false);
                break;
            }

            case ("POST", ["agent", "mcp"]):
                await McpCallAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["agent", "read-file"]):
                await ReadFileAsync(context, cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", "proposals"]):
                if (Authoring(context) is { } proposing) await proposing.ProposeNewAsync(context, cancel).ConfigureAwait(false);
                else await AuthoringMissingAsync(response).ConfigureAwait(false);
                break;

            case ("POST", ["apps", "interview"]):
                if (Authoring(context) is { } interviewing) await interviewing.InterviewAsync(context, cancel).ConfigureAwait(false);
                else await AuthoringMissingAsync(response).ConfigureAwait(false);
                break;

            case ("POST", ["apps", "promotions"]):
                if (Authoring(context) is not { } promoting)
                {
                    await AuthoringMissingAsync(response).ConfigureAwait(false);
                    break;
                }

                if (await promoting.PromoteAsync(context, cancel).ConfigureAwait(false) is { } promoted)
                {
                    // What the person wrote while trying it (`?preview=<token>` — the proposed new application's preview) is
                    // theirs: it becomes the application's first data, and today a day they used it (opened, typed in, stored) —
                    // the Library said «no input in 14 days» right after the records were entered.
                    if (context.Request.Query["preview"].ToString() is { Length: > 0 } triedIn
                        && await context.RequestServices.GetRequiredService<AppPreviews>().TakeWrittenAsync(triedIn).ConfigureAwait(false) is { Count: > 0 } written)
                    {
                        var taken = await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(promoted.Id).ConfigureAwait(false);
                        await taken.Storage.ApplyAsync([.. written.Select(w => KeyValueOperation.Set(w.Key, w.Value))], CancellationToken.None).ConfigureAwait(false);
                        foreach (var signal in (UsageSignal[])[UsageSignal.Opened, UsageSignal.Input, UsageSignal.Wrote]) taken.Usage.Record(signal);
                    }

                    response.StatusCode = StatusCodes.Status201Created;
                    await WriteAsync(response, View(promoted, port, canRevert: false), cancel).ConfigureAwait(false);
                }

                break;

            case ("POST", ["previews"]):
                if (Authoring(context) is { } previewing) await previewing.PreviewNewAsync(context, port, cancel).ConfigureAwait(false);
                else await AuthoringMissingAsync(response).ConfigureAwait(false);
                break;

            case ("GET", ["previews", var newToken]):
                if (context.RequestServices.GetRequiredService<AppPreviews>().Find(null, newToken) is not { } newPreview)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, Report(context, newToken, newPreview.Errors, newPreview.AfterModel, newPreview.Blocked, newPreview.AskedModel), cancel).ConfigureAwait(false);
                break;

            case (_, ["previews", var receivingToken, "pages", .. var previewPagesRest]):
                if (context.RequestServices.GetRequiredService<AppPreviews>().Find(null, receivingToken) is not { Pages: { } held })
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await PagesServing.HandleControlAsync(context, held, previewPagesRest).ConfigureAwait(false);
                break;

            case ("DELETE", ["previews", var removedNew]):
                response.StatusCode = context.RequestServices.GetRequiredService<AppPreviews>().Remove(null, removedNew)
                    ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
                break;

            case ("POST", ["apps", var proposalFor, "proposals"]):
                if (Authoring(context) is { } changing) await changing.ProposeChangeAsync(context, proposalFor, cancel).ConfigureAwait(false);
                else await AuthoringMissingAsync(response).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var pastedFor, "proposals", "from-html"]):
                if (Authoring(context) is { } pasting) await pasting.ProposeFromHtmlAsync(context, pastedFor, cancel).ConfigureAwait(false);
                else await AuthoringMissingAsync(response).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var previewOf, "previews"]):
                if (await catalog.GetAsync(previewOf, cancel).ConfigureAwait(false) is not { ArchivedAt: null })
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var previewHtml = await ReadBodyAsync(request, cancel).ConfigureAwait(false);
                if (previewHtml.Length == 0)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                var previewToken = context.RequestServices.GetRequiredService<AppPreviews>().Create(previewOf, previewHtml);
                response.StatusCode = StatusCodes.Status201Created;
                await WriteAsync(response, new PreviewView(previewToken, AppPreviews.Origin(previewToken, port).AbsoluteUri), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", var previewedId, "previews", var readToken]):
                if (context.RequestServices.GetRequiredService<AppPreviews>().Find(previewedId, readToken) is not { } preview)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, Report(context, readToken, preview.Errors, preview.AfterModel, preview.Blocked, preview.AskedModel), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", var collectionsOf, "previews", var collectionsToken, "collections"]):
                if (context.RequestServices.GetRequiredService<AppPreviews>().Find(collectionsOf, collectionsToken) is not { } previewKeeping)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, await PreviewServing.CollectionsAsync(context, previewKeeping).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("DELETE", ["apps", var previewedApp, "previews", var removedToken]):
                response.StatusCode = context.RequestServices.GetRequiredService<AppPreviews>().Remove(previewedApp, removedToken)
                    ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
                break;

            case ("POST", ["apps", var revertedId, "revisions", "revert"]):
                if (await catalog.GetAsync(revertedId, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await ChangeRevisionAsync(context, revertedId, StatusCodes.Status200OK,
                    async () => (await catalog.ListRevisionsAsync(revertedId, cancel).ConfigureAwait(false)).FirstOrDefault(r => r.InUse)?.Previous is { } previous
                        ? await catalog.ReadHtmlAsync(revertedId, previous, cancel).ConfigureAwait(false) : null,
                    storage => catalog.RevertAsync(revertedId, storage, cancel), app => app.Usage.RecordRevision(reverted: true)).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var importedTo, "revisions", var keptBy, "import" or "undo-import" or "merge" or "undo-merge"]):
                if (await catalog.GetAsync(importedTo, cancel).ConfigureAwait(false) is null
                    || !int.TryParse(keptBy, NumberStyles.None, CultureInfo.InvariantCulture, out var keptRevision))
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                // The same lossless order as a revision change: the code stays, the data is replaced, pages reload.
                await ChangeRevisionAsync(context, importedTo, StatusCodes.Status200OK, next: null, segments[4] switch
                {
                    "import" => storage => catalog.ImportUndoneAsync(importedTo, keptRevision, storage, cancel),
                    "undo-import" => storage => catalog.UndoImportAsync(importedTo, keptRevision, storage, cancel),
                    "merge" => storage => catalog.MergeUndoneAsync(importedTo, keptRevision, storage, cancel),
                    _ => storage => catalog.UndoMergeAsync(importedTo, keptRevision, storage, cancel),
                }, record: null).ConfigureAwait(false);
                break;

            case ("GET" or "POST", ["apps", var importsOf, "imports", ..]):
                if (await catalog.GetAsync(importsOf, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                switch (request.Method, segments[3..])
                {
                    case ("GET", []):
                        await Adoption.TableImportEndpoints.ListAsync(context, importsOf, cancel).ConfigureAwait(false);
                        break;
                    case ("POST", ["preview"]):
                        await Adoption.TableImportEndpoints.PreviewAsync(context, importsOf, cancel).ConfigureAwait(false);
                        break;
                    case ("POST", []):
                        await Adoption.TableImportEndpoints.ImportAsync(context, importsOf, cancel).ConfigureAwait(false);
                        break;
                    case ("POST", [var undoneNumber, "undo"]) when int.TryParse(undoneNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var importNumber):
                        await Adoption.TableImportEndpoints.UndoAsync(context, importsOf, importNumber, cancel).ConfigureAwait(false);
                        break;
                    default:
                        response.StatusCode = StatusCodes.Status404NotFound;
                        break;
                }

                break;

            case ("POST", ["apps", var archiveId, "archive" or "restore"]):
                var marked = await catalog.SetArchivedAsync(archiveId, archived: segments[2] == "archive", cancel).ConfigureAwait(false);
                if (marked is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, View(marked, port, await catalog.CanRevertAsync(marked, cancel).ConfigureAwait(false), catalog.OpenUsage(marked.Id).LastUsedOn), cancel).ConfigureAwait(false);
                break;

            case ("PUT", ["apps", var renamedId, "name"]):
            {
                AdoptedApp? renamed;
                try
                {
                    using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    renamed = await catalog.RenameAsync(renamedId, body.RootElement.GetProperty("name").GetString() ?? "", cancel).ConfigureAwait(false);
                }
                catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status400BadRequest, "invalid-name",
                        $"name: 1 to {AdoptionCatalog.LongestName} characters").ConfigureAwait(false);
                    break;
                }

                if (renamed is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, View(renamed, port, await catalog.CanRevertAsync(renamed, cancel).ConfigureAwait(false), catalog.OpenUsage(renamed.Id).LastUsedOn), cancel).ConfigureAwait(false);
                break;
            }

            case ("POST", ["apps", var keptId, "keep"]):
                var kept = await catalog.KeepAsync(keptId, cancel).ConfigureAwait(false);
                if (kept is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, View(kept, port, await catalog.CanRevertAsync(kept, cancel).ConfigureAwait(false), catalog.OpenUsage(kept.Id).LastUsedOn), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var leftId, "left"]):
                var left = await catalog.SetLeftAsync(leftId, left: true, cancel).ConfigureAwait(false);
                if (left is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, View(left, port, await catalog.CanRevertAsync(left, cancel).ConfigureAwait(false), catalog.OpenUsage(left.Id).LastUsedOn), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var exportId, "export"]):
                var target = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (!Path.IsPathFullyQualified(target))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                AdoptedApp? exported;
                try
                {
                    var open = await catalog.GetAsync(exportId, cancel).ConfigureAwait(false) is { ArchivedAt: null }
                        ? await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(exportId).ConfigureAwait(false)
                        : null;
                    var withData = request.Query["data"] != "leave";
                    exported = await WhileNotFetchingAsync(open, () => catalog.ExportAsync(exportId, target, open?.Storage, withData, cancel), cancel).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    await RefuseNotWritableAsync(response).ConfigureAwait(false);
                    break;
                }
                catch (IOException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                if (exported is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, new ExportedView(exported.Id, Path.GetFullPath(target)), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var tablesId, "tables"]):
                var tablesTarget = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (!Path.IsPathFullyQualified(tablesTarget))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                IReadOnlyList<TableExportRecord>? tables;
                try
                {
                    var openForTables = await catalog.GetAsync(tablesId, cancel).ConfigureAwait(false) is { ArchivedAt: null }
                        ? await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(tablesId).ConfigureAwait(false)
                        : null;
                    tables = await catalog.ExportTablesAsync(tablesId, tablesTarget, openForTables?.Storage, cancel).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    await RefuseNotWritableAsync(response).ConfigureAwait(false);
                    break;
                }
                catch (IOException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                if (tables is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, new TablesView(Path.GetFullPath(tablesTarget), tables), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var packId, "package"]):
                var packageTarget = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                PackageData? packageData = request.Query["data"].ToString() switch { "none" => PackageData.None, "all" => PackageData.All, _ => null };
                if (!Path.IsPathFullyQualified(packageTarget) || !packageTarget.EndsWith(AppPackage.Extension, StringComparison.OrdinalIgnoreCase) || packageData is null)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                PackedApp? packed;
                try
                {
                    var openToPack = await catalog.GetAsync(packId, cancel).ConfigureAwait(false) is { ArchivedAt: null }
                        ? await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(packId).ConfigureAwait(false)
                        : null;
                    packed = await WhileNotFetchingAsync(openToPack,
                        () => catalog.PackAsync(packId, packageTarget, packageData.Value, AiServices, openToPack?.Storage, cancel), cancel).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    await RefuseNotWritableAsync(response).ConfigureAwait(false);
                    break;
                }
                catch (IOException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                if (packed is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, new PackedView(packed.App.Id, packed.Path, packed.Manifest.Version, packed.Manifest.Provenance.ContentSha256,
                    packed.Manifest.Data, packed.Manifest.Includes, packed.Manifest.Permissions), cancel).ConfigureAwait(false);
                break;

            case (_, ["apps", var sourcesId, "sources", .. var sourcesRest]):
                if (await catalog.GetAsync(sourcesId, cancel).ConfigureAwait(false) is not { ArchivedAt: null })
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await SourcesServing.HandleControlAsync(context, await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(sourcesId).ConfigureAwait(false), sourcesRest).ConfigureAwait(false);
                break;

            case (_, ["apps", var pagesId, "pages", .. var pagesRest]):
                if (await catalog.GetAsync(pagesId, cancel).ConfigureAwait(false) is not { ArchivedAt: null })
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await PagesServing.HandleControlAsync(context, (await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(pagesId).ConfigureAwait(false)).Pages, pagesRest).ConfigureAwait(false);
                break;

            case ("DELETE", ["apps", var removeId]):
                RemovedApp? removed;
                try
                {
                    if (await catalog.GetAsync(removeId, cancel).ConfigureAwait(false) is { ArchivedAt: not null } or { Unsaved: true })
                        await context.RequestServices.GetRequiredService<OpenApps>().CloseAsync(removeId).ConfigureAwait(false);
                    removed = await catalog.RemoveAsync(removeId, DiscardOf(context.RequestServices.GetRequiredService<RuntimeHostOptions>()), cancel).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                if (removed is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, new RemovedView(removed.Id, removed.RemovedAt), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", var usageFor, "usage"]):
                if (await catalog.GetAsync(usageFor, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                // Read from the file, like the listing: looking at the record does not open the application.
                await WriteAsync(response, UsageOf(catalog.OpenUsage(usageFor)), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", var sourceOf, "source"]):
                if (await catalog.GetAsync(sourceOf, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                // The code in use, as it was taken in — for handing it to an AI the person uses elsewhere. No data comes with it.
                response.ContentType = "text/html; charset=utf-8";
                await response.Body.WriteAsync(await catalog.ReadHtmlAsync(sourceOf, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", var revisionsOf, "revisions"]):
                if (await catalog.GetAsync(revisionsOf, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                // File names only — where a file was is the person's, and the list is for telling revisions apart.
                await WriteAsync(response, (await catalog.ListRevisionsAsync(revisionsOf, cancel).ConfigureAwait(false))
                    .Select(r => new RevisionView(r.Revision, r.Previous, r.TakenInAt, r.Source.OriginalPath is { Length: > 0 } p ? Path.GetFileName(p) : null, r.InUse, r.Undone switch
                    {
                        UndoneData.Importable => "importable",
                        UndoneData.Imported => "imported",
                        UndoneData.Diverged => "diverged",
                        UndoneData.Mergeable => "mergeable",
                        UndoneData.Merged => "merged",
                        UndoneData.Included => "included",
                        _ => null,
                    }, r.Request, r.RestoredFrom, r.Source.Sha256, r.Incoming, r.Source.GeneratedBy))
                    .ToList(), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["apps", var tabOf, "tabs", var tabId]):
                if (context.RequestServices.GetRequiredService<LocalOrigin.AspNetCore.Storage.StorageChannel>().Sessions.Find(tabOf, tabId) is not { } tab)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, new TabView(tab.LastSequence, tab.Issued, tab.Left), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var lossOf, "loss-suspected"]):
                if (await catalog.GetAsync(lossOf, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                (await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(lossOf).ConfigureAwait(false)).Usage.RecordLossSuspected();
                response.StatusCode = StatusCodes.Status204NoContent;
                break;

            case ("GET", ["apps", var id, "status"]):
                if (await catalog.GetAsync(id, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var app = await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(id).ConfigureAwait(false);
                var onlineOnly = OnlineStorage.OnlyOnline(Encoding.UTF8.GetString(await catalog.ReadHtmlAsync(id, cancel).ConfigureAwait(false)));
                var today = app.Usage.Today;
                var signals = app.Usage.SignalsOn(today);
                await WriteAsync(response, new AppStatus(
                    today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    signals.Contains(UsageSignal.Opened), signals.Contains(UsageSignal.Input), signals.Contains(UsageSignal.Wrote),
                    app.Usage.LoadErrorsOn(today), app.RecentLoadErrors, app.RecentErrors, app.NeededKeys, app.Blocked, app.MissingFiles, app.MissingApis, app.Assets.Assets.Count, onlineOnly, app.NeededSpeechModel), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["apps", var assetsFor, "assets"]):
                if (await catalog.GetAsync(assetsFor, cancel).ConfigureAwait(false) is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await context.RequestServices.GetRequiredService<AssetFetcher>().FetchAsync(assetsFor, cancel).ConfigureAwait(false);
                var fetchedApp = await context.RequestServices.GetRequiredService<OpenApps>().GetAsync(assetsFor).ConfigureAwait(false);
                await WriteAsync(response, new AssetsView(
                    fetchedApp.Assets.Assets.Select(a => new AssetView(a.Url, a.Size)).ToList(),
                    fetchedApp.Assets.Failures.Select(f => new AssetView(f.Url, 0, f.Reason)).ToList()), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["usage-report"]):
                var reported = new List<ReportedApp>();
                foreach (var a in await catalog.ListAsync(cancel).ConfigureAwait(false))
                {
                    var usage = UsageOf(catalog.OpenUsage(a.Id));
                    reported.Add(new ReportedApp(a.Id, Iso(DateOnly.FromDateTime(a.AdoptedAt.ToLocalTime().DateTime)), a.Revision, usage,
                        a.ArchivedAt is { } archivedAt ? Iso(DateOnly.FromDateTime(archivedAt.ToLocalTime().DateTime)) : null));
                }

                foreach (var r in await catalog.ListRemovedAsync(cancel).ConfigureAwait(false))
                {
                    reported.Add(new ReportedApp(r.Id, Iso(DateOnly.FromDateTime(r.AdoptedAt.ToLocalTime().DateTime)), r.Revision, UsageOf(catalog.OpenRemovedUsage(r.Id)),
                        r.ArchivedAt is { } removedArchivedAt ? Iso(DateOnly.FromDateTime(removedArchivedAt.ToLocalTime().DateTime)) : null,
                        Iso(DateOnly.FromDateTime(r.RemovedAt.ToLocalTime().DateTime))));
                }

                await WriteAsync(response, new UsageReport(UsageReport.FormatName, DateTimeOffset.Now, reported), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["runtime"]):
                await WriteAsync(response, new RuntimeFacts(AppContract.Edition), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["web", "robots"]):
                if (!Uri.TryCreate(request.Query["url"].ToString(), UriKind.Absolute, out var siteAddress) || siteAddress.Scheme is not ("http" or "https"))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }
                await WriteAsync(response, await context.RequestServices.GetRequiredService<Agent.RobotsPolicy>().CheckAsync(siteAddress, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["extensions"]):
                var appSkills = context.RequestServices.GetRequiredService<Extensions.AppSkills>();
                await WriteAsync(response, new ExtensionsView(appSkills.UserRoot,
                [
                    .. appSkills.List().Select(s => new ExtensionView("skill", s.Name, s.Description, s.Builtin, s.Enabled, s.Problem)),
                    .. context.RequestServices.GetRequiredService<Extensions.AppMcp>().List()
                        .Select(m => new ExtensionView("mcp", m.Name, null, Builtin: false, m.Enabled, m.Problem, m.State, m.Detail, m.Tools)),
                ]), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["approvals", var approvalId]):
                try
                {
                    using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    var answer = body.RootElement.ValueKind switch
                    {
                        JsonValueKind.True => Extensions.ApprovalAnswer.Yes,
                        JsonValueKind.False => Extensions.ApprovalAnswer.No,
                        JsonValueKind.String when body.RootElement.GetString() == "server" => Extensions.ApprovalAnswer.YesForServer,
                        _ => throw new InvalidOperationException("An answer is true, false or \"server\"."),
                    };
                    response.StatusCode = context.RequestServices.GetRequiredService<Extensions.ApprovalBook>().Answer(approvalId, answer)
                        ? StatusCodes.Status204NoContent
                        : StatusCodes.Status404NotFound;
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                }

                break;

            case ("GET", ["extensions", "mcp"]):
                var mcpDocument = context.RequestServices.GetRequiredService<Extensions.AppMcp>();
                await WriteAsync(response, new McpDocumentView(mcpDocument.FilePath, mcpDocument.Text()), cancel).ConfigureAwait(false);
                break;

            case ("PUT", ["extensions", "mcp"]):
                try
                {
                    var saved = await context.RequestServices.GetRequiredService<Extensions.AppMcp>()
                        .SaveAsync(Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)), cancel).ConfigureAwait(false);
                    await WriteAsync(response, new McpSaveView(null, Notes(saved)), cancel).ConfigureAwait(false);
                }
                catch (Extensions.McpTurnedOffException)
                {
                    response.StatusCode = StatusCodes.Status403Forbidden;
                    await ControlProblems.RefuseAsync(response, "policy", new McpSaveView("policy", [])).ConfigureAwait(false);
                }
                catch (Extensions.InvalidMcpDocumentException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, e.Issues.Count == 0 ? "json" : "refused", new McpSaveView(e.Issues.Count == 0 ? "json" : "refused", Notes(e.Issues))).ConfigureAwait(false);
                }

                break;

            case ("POST", ["extensions", "mcp"]):
                try
                {
                    using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    var name = body.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
                    var entry = body.RootElement.TryGetProperty("server", out var s) ? s : default;
                    var added = await context.RequestServices.GetRequiredService<Extensions.AppMcp>().AddAsync(name, entry, cancel).ConfigureAwait(false);
                    response.StatusCode = StatusCodes.Status201Created;
                    await WriteAsync(response, new McpSaveView(null, Notes(added)), cancel).ConfigureAwait(false);
                }
                catch (Extensions.McpTurnedOffException)
                {
                    response.StatusCode = StatusCodes.Status403Forbidden;
                    await ControlProblems.RefuseAsync(response, "policy", new McpSaveView("policy", [])).ConfigureAwait(false);
                }
                catch (Extensions.McpServerExistsException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                }
                catch (Extensions.InvalidMcpDocumentException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, e.Issues.Count == 0 ? "json" : "refused", new McpSaveView(e.Issues.Count == 0 ? "json" : "refused", Notes(e.Issues))).ConfigureAwait(false);
                }
                catch (ArgumentException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, e.ParamName == "name" ? "name" : "json", new McpSaveView(e.ParamName == "name" ? "name" : "json", [])).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, "json", new McpSaveView("json", [])).ConfigureAwait(false);
                }

                break;

            case ("PUT", ["extensions", "mcp", var serverName, "enabled"]):
                try
                {
                    using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    await context.RequestServices.GetRequiredService<Extensions.AppMcp>().SetEnabledAsync(serverName, body.RootElement.GetBoolean(), cancel).ConfigureAwait(false);
                    response.StatusCode = StatusCodes.Status204NoContent;
                }
                catch (Extensions.McpTurnedOffException)
                {
                    response.StatusCode = StatusCodes.Status403Forbidden;
                }
                catch (KeyNotFoundException)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                }

                break;

            case ("POST", ["extensions", "skill"]):
                try
                {
                    using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    string Field(string key) => body.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                    var added = await context.RequestServices.GetRequiredService<Extensions.AppSkills>()
                        .AddAsync(Field("name"), Field("description"), Field("instructions"), cancel).ConfigureAwait(false);
                    response.StatusCode = StatusCodes.Status201Created;
                    await WriteAsync(response, new ExtensionView("skill", added.Name, added.Description, added.Builtin, added.Enabled, added.Problem), cancel)
                        .ConfigureAwait(false);
                }
                catch (Extensions.SkillExistsException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                }
                catch (Extensions.InvalidSkillException e)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    await ControlProblems.RefuseAsync(response, e.Part).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                }

                break;

            case ("PUT", ["extensions", "skill", var skillName, "enabled"]):
                try
                {
                    using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    await context.RequestServices.GetRequiredService<Extensions.AppSkills>().SetEnabledAsync(skillName, body.RootElement.GetBoolean(), cancel).ConfigureAwait(false);
                    response.StatusCode = StatusCodes.Status204NoContent;
                }
                catch (KeyNotFoundException)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                }

                break;

            case ("GET", ["egress"]):
                await WriteAsync(response, context.RequestServices.GetRequiredService<Egress>().Snapshot(), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["edit" or "agent", "model"]):
                await WriteAsync(response, EditModelViewOf(ChoiceFor(context, segments[0])), cancel).ConfigureAwait(false);
                break;

            case ("PUT" or "DELETE", ["edit" or "agent", "model"]):
                var editModel = ChoiceFor(context, segments[0]);
                if (request.Method == "PUT")
                {
                    try
                    {
                        using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                        await editModel.ChooseAsync(new(body.RootElement.GetProperty("provider").GetString() ?? "", body.RootElement.GetProperty("model").GetString() ?? ""), cancel).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
                    {
                        response.StatusCode = StatusCodes.Status400BadRequest;
                        break;
                    }
                }
                else
                {
                    await editModel.ChooseAsync(null, cancel).ConfigureAwait(false);
                }

                await WriteAsync(response, EditModelViewOf(editModel), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["llm"]):
                await WriteAsync(response, ProviderViewsOf(context.RequestServices), cancel).ConfigureAwait(false);
                break;

            case ("PUT", ["llm", "providers"]):
            {
                var providers = context.RequestServices.GetRequiredService<ProviderCatalog>();
                if (!context.RequestServices.GetRequiredService<RuntimeHostOptions>().RemoteProvidersAllowed)
                {
                    await RefuseRemoteProvidersAsync(context).ConfigureAwait(false);
                    break;
                }

                if (!ProviderDeclaration.TryParse(System.Text.Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)),
                        ProviderOrigin.Person, out var declared, out var declaredProblem, strictLimits: true))
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status400BadRequest, "invalid-provider", declaredProblem!).ConfigureAwait(false);
                    break;
                }

                // A built-in provider's address is changed the way it always was (the gateway setting); a declaration under its id would
                // leave what an application is relayed to and what the runtime's own calls reach apart.
                if (ProviderDeclaration.BuiltIn.Any(b => b.Id == declared!.Id))
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status409Conflict, "built-in-provider",
                        "id: that is a built-in provider's, choose another id").ConfigureAwait(false);
                    break;
                }

                // A server an administrator listed stands over any declaration under its id, and its key is theirs to connect — not replaced from here.
                if (providers.ById(declared!.Id) is { Origin: ProviderOrigin.Policy })
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status409Conflict, "policy-provider",
                        "id: an administrator listed a provider under that id, choose another id").ConfigureAwait(false);
                    break;
                }

                // A key belongs to the address it was connected for: the same id declared again at another address does not carry its key there.
                if (providers.ById(declared.Id) is { } previous && previous.BaseUrl.Authority != declared.BaseUrl.Authority)
                    context.RequestServices.GetRequiredService<ICredentialVault>().Delete(previous.VaultName);

                try
                {
                    await providers.AddAsync(declared, cancel).ConfigureAwait(false);
                }
                catch (RemoteProvidersTurnedOffException)
                {
                    await RefuseRemoteProvidersAsync(context).ConfigureAwait(false);
                    break;
                }

                await WriteAsync(response, ProviderViewOf(providers.ById(declared.Id)!, context.RequestServices), cancel).ConfigureAwait(false);
                break;
            }

            case ("POST", ["llm", "providers", "models"]):
            {
                Uri? listAt;
                string? listWith;
                try
                {
                    using var query = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                    var asked = query.RootElement;
                    var at = asked.ValueKind == JsonValueKind.Object && asked.TryGetProperty("endpoint", out var addressValue) && addressValue.ValueKind == JsonValueKind.String
                        ? addressValue.GetString() : null;
                    listWith = asked.ValueKind == JsonValueKind.Object && asked.TryGetProperty("key", out var keyValue) && keyValue.ValueKind == JsonValueKind.String
                        && keyValue.GetString() is { Length: > 0 } given ? given.Trim() : null;
                    if (!ProviderDeclaration.TryBase(at, out listAt))
                    {
                        response.StatusCode = StatusCodes.Status400BadRequest;
                        break;
                    }
                }
                catch (JsonException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                // Only a listed server may be asked when an administrator allowed no other provider — the address and key would leave this computer.
                if (!context.RequestServices.GetRequiredService<RuntimeHostOptions>().RemoteProvidersAllowed
                    && !context.RequestServices.GetRequiredService<ProviderCatalog>().IsListedServer(listAt!))
                {
                    await RefuseRemoteProvidersAsync(context).ConfigureAwait(false);
                    break;
                }

                // A key belongs to the address it was connected for: asking a declared provider's address without a key tries that provider's.
                if (listWith is null)
                {
                    var vault = context.RequestServices.GetRequiredService<ICredentialVault>();
                    listWith = context.RequestServices.GetRequiredService<ProviderCatalog>().All
                        .Where(p => p.Auth.TakesKey && p.BaseUrl == listAt)
                        .Select(p => vault.Read(p.VaultName))
                        .FirstOrDefault(k => !string.IsNullOrEmpty(k));
                }

                await WriteAsync(response, await AnswerModel.ListModelsAsync(listAt!, listWith, context.RequestServices.GetRequiredService<Egress>(), cancel).ConfigureAwait(false), cancel)
                    .ConfigureAwait(false);
                break;
            }

            case ("DELETE", ["llm", "providers", var removeId]):
            {
                var providers = context.RequestServices.GetRequiredService<ProviderCatalog>();
                if (ProviderDeclaration.BuiltIn.Any(b => b.Id == removeId) || !await providers.RemoveAsync(removeId, cancel).ConfigureAwait(false))
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                // Its key goes with it: a key kept for a provider that is no longer there is a secret nobody can see or reach.
                context.RequestServices.GetRequiredService<ICredentialVault>().Delete($"llm/{removeId}");
                await WriteAsync(response, ProviderViewsOf(context.RequestServices), cancel).ConfigureAwait(false);
                break;
            }

            case ("POST", ["llm", "providers", var checkId, "check"]):
            {
                var providers = context.RequestServices.GetRequiredService<ProviderCatalog>();
                if (providers.ById(checkId) is not { } checking)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                string? askedModel = null;
                string? triedKey = null;
                try
                {
                    var body = await ReadBodyAsync(request, cancel).ConfigureAwait(false);
                    if (body.Length > 0)
                    {
                        using var asked = JsonDocument.Parse(body);
                        if (asked.RootElement.ValueKind == JsonValueKind.Object && asked.RootElement.TryGetProperty("model", out var named) && named.ValueKind == JsonValueKind.String)
                            askedModel = named.GetString()?.Trim();
                        // A key to try before it is connected: the check asks with it and keeps nothing, so a refused key does not replace the one that works.
                        if (asked.RootElement.ValueKind == JsonValueKind.Object && asked.RootElement.TryGetProperty("key", out var tried) && tried.ValueKind == JsonValueKind.String
                            && tried.GetString()?.Trim() is { Length: > 0 } given)
                            triedKey = given;
                    }
                }
                catch (JsonException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                var checkModel = string.IsNullOrEmpty(askedModel) ? (checking.Models.Count > 0 ? checking.Models[0] : null) : checking.Find(askedModel);
                var checkModelId = checkModel?.Id ?? askedModel;
                if (string.IsNullOrEmpty(checkModelId))
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status400BadRequest, "model-needed",
                        "This provider lists no model: say which one to ask, as { \"model\": \"...\" }.").ConfigureAwait(false);
                    break;
                }

                if (triedKey is not null && !checking.Auth.TakesKey)
                {
                    await ControlProblems.RefuseAsync(context, StatusCodes.Status409Conflict, "takes-no-key",
                        "This provider is declared as taking no key.").ConfigureAwait(false);
                    break;
                }

                var checkKey = !checking.Auth.TakesKey ? null : triedKey ?? context.RequestServices.GetRequiredService<ICredentialVault>().Read(checking.VaultName);
                if (checking.Auth.KeyRequired && string.IsNullOrEmpty(checkKey))
                {
                    await WriteAsync(response, new ProviderCheck("no-key"), cancel).ConfigureAwait(false);
                    break;
                }

                // The request leaves this computer: counted as sent to the provider's host, as its chat would be.
                using var checkClient = new CountedAsSent(ProviderClients.Create(checking, checkModel, checkModelId, checkKey),
                    context.RequestServices.GetRequiredService<Egress>(), checking.BaseUrl.Authority);
                await WriteAsync(response, await ProviderCheck.RunAsync(checkClient, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;
            }

            case ("GET", ["llm", "answer-model"]):
                await WriteAsync(response, AnswerModelViewOf(context.RequestServices.GetRequiredService<AnswerModel>()), cancel).ConfigureAwait(false);
                break;

            case ("PUT" or "DELETE", ["llm", "answer-model"]):
            {
                var answering = context.RequestServices.GetRequiredService<AnswerModel>();
                try
                {
                    if (request.Method == "DELETE")
                    {
                        await answering.ClearAsync(cancel).ConfigureAwait(false);
                    }
                    else
                    {
                        using var body = JsonDocument.Parse(await ReadBodyAsync(request, cancel).ConfigureAwait(false));
                        var root = body.RootElement;
                        if (root.ValueKind != JsonValueKind.Object
                            || !root.TryGetProperty("provider", out var providerId) || providerId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(providerId.GetString())
                            || !root.TryGetProperty("model", out var modelId) || modelId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(modelId.GetString()))
                        {
                            response.StatusCode = StatusCodes.Status400BadRequest;
                            break;
                        }

                        await answering.ChooseAsync(providerId.GetString()!.Trim(), modelId.GetString()!.Trim(), cancel).ConfigureAwait(false);
                    }
                }
                catch (JsonException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }
                catch (InvalidOperationException)
                {
                    // Not one of the models that may answer, or the organization's servers are listed and one of them always does.
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                await WriteAsync(response, AnswerModelViewOf(answering), cancel).ConfigureAwait(false);
                break;
            }

            case ("POST", ["llm", "answer-model", "check"]):
            {
                var answerChecked = await context.RequestServices.GetRequiredService<AnswerModel>()
                    .CheckAsync(context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(LlmProxy)), cancel).ConfigureAwait(false);
                if (answerChecked is null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                await WriteAsync(response, answerChecked, cancel).ConfigureAwait(false);
                break;
            }

            case ("GET", ["llm", "local-model"]):
                await WriteAsync(response, await LocalModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["llm", "local-model", "catalog"]):
                await WriteAsync(response, await context.RequestServices.GetRequiredService<ModelDownloads>().CatalogAsync(cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["llm", "local-model", "describe"]):
                var described = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (described.Length == 0)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                await WriteAsync(response, await context.RequestServices.GetRequiredService<ModelDownloads>().DescribeAsync(described, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("POST" or "DELETE", ["llm", "local-model", "download"]):
                var downloads = context.RequestServices.GetRequiredService<ModelDownloads>();
                if (request.Method == "DELETE")
                {
                    downloads.Stop();
                    await WriteAsync(response, await LocalModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                    break;
                }

                var wanted = Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                if (wanted.Length == 0)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                ModelDownloads.Started started;
                try
                {
                    started = await downloads.StartAsync(wanted, cancel).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                if (started == ModelDownloads.Started.Busy)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                // In use at once (200) or being got in the background (202).
                response.StatusCode = started == ModelDownloads.Started.InUse ? StatusCodes.Status200OK : StatusCodes.Status202Accepted;
                await WriteAsync(response, await LocalModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("GET", ["llm", "speech-model"]):
                await WriteAsync(response, await SpeechModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["llm", "speech-model", "describe"]):
                var sized = context.RequestServices.GetRequiredService<LocalSpeech>();
                if (!sized.Supported)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                await WriteAsync(response, new SpeechModelSize(await sized.DownloadSizeAsync(cancel).ConfigureAwait(false)), cancel).ConfigureAwait(false);
                break;

            case ("POST" or "DELETE", ["llm", "speech-model", "download"]):
                var speech = context.RequestServices.GetRequiredService<LocalSpeech>();
                if (request.Method == "DELETE")
                {
                    speech.StopDownload();
                }
                else
                {
                    if (!speech.Supported)
                    {
                        response.StatusCode = StatusCodes.Status409Conflict;
                        break;
                    }

                    var gotten = await speech.StartDownloadAsync(cancel).ConfigureAwait(false);
                    if (gotten == ModelDownloads.Started.Busy)
                    {
                        response.StatusCode = StatusCodes.Status409Conflict;
                        break;
                    }

                    // Here already (200) or being got in the background (202).
                    response.StatusCode = gotten == ModelDownloads.Started.InUse ? StatusCodes.Status200OK : StatusCodes.Status202Accepted;
                }

                await WriteAsync(response, await SpeechModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["llm", "local-model", "load"]):
                var toLoad = context.RequestServices.GetRequiredService<LocalModel>();
                if (!toLoad.StartLoading())
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }

                response.StatusCode = StatusCodes.Status202Accepted;
                await WriteAsync(response, await LocalModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("PUT" or "DELETE", ["llm", "local-model"]):
                var localModel = context.RequestServices.GetRequiredService<LocalModel>();
                var chosen = request.Method == "DELETE" ? null : Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                try
                {
                    await localModel.ChooseAsync(chosen, cancel).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    response.StatusCode = StatusCodes.Status409Conflict;
                    break;
                }
                catch (ArgumentException)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                await WriteAsync(response, await LocalModelViewOfAsync(context, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
                break;

            case ("PUT" or "DELETE", ["llm", var providerId, "key"]):
                if (context.RequestServices.GetRequiredService<ProviderCatalog>().ById(providerId) is not { } provider)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var keys = context.RequestServices.GetRequiredService<ICredentialVault>();
                if (request.Method == "DELETE")
                {
                    keys.Delete(provider.VaultName);
                }
                else
                {
                    if (!provider.Auth.TakesKey)
                    {
                        await ControlProblems.RefuseAsync(context, StatusCodes.Status409Conflict, "takes-no-key",
                            "This provider is declared as taking no key.").ConfigureAwait(false);
                        break;
                    }

                    var key = System.Text.Encoding.UTF8.GetString(await ReadBodyAsync(request, cancel).ConfigureAwait(false)).Trim();
                    if (key.Length == 0)
                    {
                        response.StatusCode = StatusCodes.Status400BadRequest;
                        break;
                    }

                    keys.Write(provider.VaultName, key);
                }

                await WriteAsync(response, ProviderViewOf(provider, context.RequestServices), cancel).ConfigureAwait(false);
                break;

            // The Bohm account — signing in at the identity service the cloud names, and out: only when the runtime was given
            // the cloud's address. Signing in is two steps: the address the person opens, then waiting for it to come back.
            case ("GET", ["cloud", "account"]):
            case ("POST", ["cloud", "account", "sign-in"]):
            case ("POST", ["cloud", "account", "sign-in", "finish"]):
            case ("DELETE", ["cloud", "account", "session"]):
                var account = context.RequestServices.GetRequiredService<Llm.CloudAccount>();
                if (!account.Configured)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                if (segments is [_, _, "sign-in"])
                {
                    var (signInUrl, notBegun) = await account.BeginSignInAsync(cancel).ConfigureAwait(false);
                    await WriteAsync(response, new CloudSignInView(signInUrl?.AbsoluteUri, notBegun), cancel).ConfigureAwait(false);
                    break;
                }

                string? signInProblem = null;
                if (request.Method == "DELETE") await account.SignOutAsync(cancel).ConfigureAwait(false);
                else if (request.Method == "POST") signInProblem = await account.FinishSignInAsync(Llm.CloudAccount.SignInTimeout, cancel).ConfigureAwait(false);

                // Looking at the account, or just signed in, tells its balance — and whether the cloud takes the account's token.
                var (balance, problem) = !account.SignedIn
                    ? (null, "signedOut")
                    : await account.BalanceAsync(context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(Llm.CloudAccount)), cancel).ConfigureAwait(false);
                // Whether «send as a link» is offered: the cloud says whether it keeps links.
                // The account's id comes with it, for the person to read out when asking for help.
                var (_, links, accountId, _) = problem is null ? await account.MeAsync(cancel).ConfigureAwait(false) : (null, false, null, null);
                await WriteAsync(response, new CloudAccountView(account.Host!, account.SignedIn, balance, signInProblem ?? problem, links, accountId), cancel).ConfigureAwait(false);
                break;

            // A saved screen kept as a read-only link under the Bohm account (the shell seals the page first).
            case ("POST", ["cloud", "links"]):
                var sharing = context.RequestServices.GetRequiredService<Llm.CloudAccount>();
                if (!sharing.Configured)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var screen = await ReadBodyAsync(request, cancel).ConfigureAwait(false);
                if (screen.Length == 0)
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    break;
                }

                var (link, expiresAt, refused) = await sharing.ShareAsync(
                    context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(Llm.CloudAccount)), screen,
                    context.RequestServices.GetRequiredService<Egress>(), cancel).ConfigureAwait(false);
                await WriteAsync(response, new CloudLinkView(link?.AbsoluteUri, expiresAt, refused), cancel).ConfigureAwait(false);
                break;

            // The account's live links — and taking one back, after which the links left are told (one round trip for the shell).
            case ("GET", ["cloud", "links"]):
            case ("DELETE", ["cloud", "links", _]):
                var keeping = context.RequestServices.GetRequiredService<Llm.CloudAccount>();
                if (!keeping.Configured)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    break;
                }

                var linksHttp = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(Llm.CloudAccount));
                if (request.Method == "DELETE")
                {
                    var linkId = segments[2];
                    if (!Llm.CloudAccount.IsLinkId(linkId))
                    {
                        response.StatusCode = StatusCodes.Status400BadRequest;
                        break;
                    }

                    if (await keeping.TakeBackAsync(linksHttp, linkId, cancel).ConfigureAwait(false) is { } notTaken)
                    {
                        await WriteAsync(response, new CloudLinksView(null, notTaken), cancel).ConfigureAwait(false);
                        break;
                    }
                }

                var (keptLinks, keptProblem) = await keeping.LinksAsync(linksHttp, cancel).ConfigureAwait(false);
                await WriteAsync(response, new CloudLinksView(
                    keptLinks?.Select(l => new CloudLinkItem(l.Id, l.Url.AbsoluteUri, l.CreatedAt, l.ExpiresAt, l.Bytes)).ToList(), keptProblem), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["drain"]):
                await WriteAsync(response, new DrainResult(await DrainAsync(context, cancel).ConfigureAwait(false)), cancel).ConfigureAwait(false);
                break;

            case ("POST", ["shutdown"]):
                var quiet = await DrainAsync(context, cancel).ConfigureAwait(false);
                await WriteAsync(response, new DrainResult(quiet), cancel).ConfigureAwait(false);
                await response.CompleteAsync().ConfigureAwait(false);
                context.RequestServices.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                break;

            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }

    /// <summary>
    /// Replaces the code an application runs, in an order that loses nothing: writes already on
    /// their way — typically the last one a page sends as it closes — are waited for and applied
    /// first; then pages loaded before can no longer write; only then is the data saved and the
    /// code switched. The application's code from other hosts is fetched again afterwards, since
    /// the new revision may load different code.
    /// </summary>
    /// <param name="next">The code it would run — read first, since a shared application does not take every version
    /// (<see cref="Sharing.AppSharing.TakesAsync"/>); <see langword="null"/> when only the data changes.</param>
    private static async Task ChangeRevisionAsync(HttpContext context, string appId, int successStatus, Func<Task<byte[]?>>? next,
        Func<KeyValueStore, Task<AdoptedApp>> change, Action<OpenApp>? record)
    {
        var services = context.RequestServices;
        var response = context.Response;
        var cancel = context.RequestAborted;
        var catalog = services.GetRequiredService<AdoptionCatalog>();
        var refused = false;
        // Not a new revision (the same bytes), or nothing to go back to: a 409, already written. However a version that keeps its
        // records one by one comes to be in use — made, taken from a package, gone back to — it finds what the one before it kept.
        if (await ChangeDataAsync(context, appId, async storage =>
            {
                var before = await catalog.ReadHtmlAsync(appId, cancel).ConfigureAwait(false);
                if (next is not null && await next().ConfigureAwait(false) is { } after && !await Sharing.AppSharing.TakesAsync(services, appId, before, after, cancel).ConfigureAwait(false))
                {
                    refused = true;
                    throw new InvalidOperationException("Shared, and the version does not keep its records one by one.");
                }

                var result = await change(storage).ConfigureAwait(false);
                await Sharing.RecordMigration.IntoRecordsAsync(context, appId, before, await catalog.ReadHtmlAsync(appId, cancel).ConfigureAwait(false), storage, cancel).ConfigureAwait(false);
                return result;
            }, record).ConfigureAwait(false) is not { } changed)
        {
            if (refused)
                await ControlProblems.RefuseAsync(context, StatusCodes.Status409Conflict, "shared-needs-records",
                    "This application is shared, and that version does not keep its records one by one: what people enter would not be kept on the server. End sharing first.").ConfigureAwait(false);
            return;
        }

        // A shared application's people have it open on the company server: the new revision goes there too.
        await Sharing.AppSharing.SendRevisionAsync(services, appId, cancel).ConfigureAwait(false);

        if (services.GetRequiredService<RuntimeHostOptions>().FetchAssetsOnAdoption)
            services.GetRequiredService<AssetFetcher>().Start(appId);
        response.StatusCode = successStatus;
        var canRevert = await catalog.CanRevertAsync(changed, cancel).ConfigureAwait(false);
        await WriteAsync(response, View(changed, context.Request.Host.Port ?? 80, canRevert), cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes an application's data the one way that loses nothing: one change at a time; writes
    /// already on their way are waited for and applied first; then pages loaded before can no longer
    /// write (they reload); only then does <paramref name="change"/> run. Answers what it returned, or
    /// <see langword="null"/> — with a 409 written — when it refused with <see cref="InvalidOperationException"/>.
    /// </summary>
    internal static async Task<T?> ChangeDataAsync<T>(HttpContext context, string appId, Func<KeyValueStore, Task<T>> change, Action<OpenApp>? record = null)
        where T : class
    {
        var services = context.RequestServices;
        var cancel = context.RequestAborted;
        var app = await services.GetRequiredService<OpenApps>().GetAsync(appId).ConfigureAwait(false);
        await app.RevisionChange.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            // Drain before revoking: a write the closing page sent must land, not be refused as stale.
            await DrainAsync(context, cancel).ConfigureAwait(false);
            services.GetRequiredService<LocalOrigin.AspNetCore.Storage.StorageChannel>().Sessions.Revoke(appId);
            T changed;
            try
            {
                changed = await change(app.Storage).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return null;
            }

            app.ForgetObservations();
            record?.Invoke(app);
            return changed;
        }
        finally
        {
            app.RevisionChange.Release();
        }
    }

    private static Task<bool> DrainAsync(HttpContext context, CancellationToken cancellationToken) =>
        context.RequestServices.GetRequiredService<Activity>().WaitForQuietAsync(Quiet, DrainLimit, cancellationToken);

    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static string? OriginalPath(HttpRequest request) => Escaped(request, OriginalPathHeader);

    /// <summary>A header carrying text that may not be ASCII, percent-encoded by the sender; <see langword="null"/> when absent.</summary>
    private static string? Escaped(HttpRequest request, string header) =>
        request.Headers[header].ToString() is { Length: > 0 } encoded ? Uri.UnescapeDataString(encoded) : null;

    private static async Task<MatchView> ViewMatchAsync(AdoptionCatalog catalog, AdoptionMatch match, int port, CancellationToken cancellationToken) =>
        new(View(match.App, port, await catalog.CanRevertAsync(match.App, cancellationToken).ConfigureAwait(false)), match.Kind switch
        {
            AdoptionMatchKind.SameBytes => "sameBytes",
            AdoptionMatchKind.SameOriginalPath => "sameOriginalPath",
            AdoptionMatchKind.SameName => "sameName",
            AdoptionMatchKind.SameStoredKeys => "sameStoredKeys",
            _ => throw new ArgumentOutOfRangeException(nameof(match)),
        });

    /// <summary>
    /// The applications to list, and the ones that could not be read. An application whose revisions
    /// or usage record cannot be opened moves to the unreadable ones rather than failing the whole list.
    /// </summary>
    private static async Task<(List<AppView> Apps, List<UnreadableApp> Unreadable)> ListAsync(AdoptionCatalog catalog, int port, CancellationToken cancel)
    {
        var listing = await catalog.ReadListingAsync(cancel).ConfigureAwait(false);
        var apps = new List<AppView>();
        var unreadable = new List<UnreadableApp>(listing.Unreadable);
        foreach (var a in listing.Apps)
        {
            try
            {
                apps.Add(View(a, port, await catalog.CanRevertAsync(a, cancel).ConfigureAwait(false), catalog.OpenUsage(a.Id).LastUsedOn)
                    with { Shared = File.Exists(catalog.SharingFile(a.Id)) });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(new UnreadableApp(a.Id, UnreadableApp.CannotOpen, exception.Message));
            }
        }

        return (apps, unreadable);
    }

    /// <summary>
    /// Runs <paramref name="copy"/> — a copy of the application's folder — while no background fetch of its code is
    /// writing there: a fetch runs after every adoption and new revision, and rewrites the folder's index through a
    /// temporary file a copy listing the folder at that moment would fail on.
    /// </summary>
    private static async Task<T> WhileNotFetchingAsync<T>(OpenApp? app, Func<Task<T>> copy, CancellationToken cancel)
    {
        if (app is null) return await copy().ConfigureAwait(false);
        await app.AssetFetch.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return await copy().ConfigureAwait(false);
        }
        finally
        {
            app.AssetFetch.Release();
        }
    }

    private static AppView View(AdoptedApp app, int port, bool canRevert, DateOnly? lastUsed = null) =>
        new(app.Id, RuntimeHost.AppOrigin(app.Id, port).ToString(), app.AdoptedAt, app.Source.Sha256, app.Source.OriginalPath, app.Source.Size,
            app.Revision, app.RevisedAt, canRevert, lastUsed?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), app.ArchivedAt,
            app.Unsaved, app.LeftAt, app.LeftAt + AdoptionCatalog.UnsavedRetention, app.Title, app.ForkedFrom, app.InstalledFrom, app.Source.GeneratedBy, ReceivedAt: app.ReceivedAt);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static UsageView UsageOf(UsageLog log)
    {
        var used = log.UsedDays;
        var retention = Retention.Of(used, log.Today);
        return new UsageView(
            Iso(log.Today),
            used is [var first, ..] ? Iso(first) : null,
            used is [.., var last] ? Iso(last) : null,
            retention.Day,
            System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(retention.State.ToString()),
            log.Days.Select(d => new UsageDayView(Iso(d.Date), d.Opened, d.Input, d.Wrote, d.LoadErrors, d.LossSuspected, d.Repaired, log.RepairKindsOn(d.Date), log.RepairLostOn(d.Date))).ToList(),
            log.Revisions.Select(r => new RevisionEventView(Iso(r.Date), r.Reverted ? "reverted" : "revised")).ToList(),
            log.KeyReports.Select(k => new KeyReportView(k.Revision, Iso(k.Date), k.Missing, k.Unread, k.Seeded)).ToList());
    }

    /// <summary>The authoring layer, when one is plugged in — the desktop application brings it; a runtime run on its own has none.</summary>
    private static Extensions.IAuthoringModule? Authoring(HttpContext context) => context.RequestServices.GetService<Extensions.IAuthoringModule>();

    /// <summary>Authoring (writing and changing applications with a model) is a layer the desktop application adds; this runtime serves, stores and runs applications without it.</summary>
    private static Task AuthoringMissingAsync(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status501NotImplemented;
        return ControlProblems.RefuseAsync(response, "authoring-not-available");
    }

    private static Task WriteAsync<T>(HttpResponse response, T value, CancellationToken cancellationToken) =>
        response.WriteAsJsonAsync(value, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)ControlJson.Default.GetTypeInfo(typeof(T))!, cancellationToken: cancellationToken);

    /// <summary>
    /// An adopted application. <c>Sha256</c>, <c>OriginalPath</c> and <c>Size</c> describe the revision in use;
    /// <c>CanRevert</c> says whether there is a previous revision to go back to. <c>LastUsed</c>
    /// (local <c>yyyy-MM-dd</c>) is filled in the listing only. <c>Unsaved</c> marks a result not kept yet;
    /// <c>LeftAt</c> is when the person last left it and <c>ExpiresAt</c> when the next start after it removes it.
    /// <c>Title</c> names an application when no file does — one the runtime made, or one whose change was applied without a file; otherwise an adopted file is known by <c>OriginalPath</c>.
    /// <c>ForkedFrom</c> names the application in the package an application was taken in separately from (<c>{ id, name, version }</c>).
    /// <c>InstalledFrom</c> is the registry it was installed from (<c>{ registry, channel, version }</c>).
    /// <c>ReceivedAt</c> is when it was taken in from a package as the same application; <c>AdoptedAt</c> then says when it was first adopted, elsewhere.
    /// </summary>
    internal sealed record AppView(string Id, string Origin, DateTimeOffset AdoptedAt, string Sha256, string? OriginalPath, long Size,
        int Revision, DateTimeOffset? RevisedAt, bool CanRevert, string? LastUsed = null, DateTimeOffset? ArchivedAt = null,
        bool Unsaved = false, DateTimeOffset? LeftAt = null, DateTimeOffset? ExpiresAt = null, string? Title = null, AppFork? ForkedFrom = null,
        AppInstall? InstalledFrom = null, string? GeneratedBy = null, bool Shared = false, DateTimeOffset? ReceivedAt = null);

    /// <summary>An earlier adoption and how it matches: <c>"sameBytes"</c>, <c>"sameOriginalPath"</c>, <c>"sameName"</c> (same folder, same name but for a browser's download number) or <c>"sameStoredKeys"</c> (the source names every key the application stored).</summary>
    internal sealed record MatchView(AppView App, string Match);

    /// <param name="Contract">The edition of the application contract this runtime serves.</param>
    internal sealed record RuntimeFacts(int Contract);

    /// <summary>
    /// Today's facts about one application. Structured only — turning them into sentences for a
    /// person is the caller's job, in the person's language. <c>OnlineOnlyStorage</c> names the online
    /// database the application keeps its data in when it has no local storage of its own — what it
    /// writes there is not kept (<see cref="OnlineStorage"/>). <c>NeedsSpeechModel</c>: it sent a recording to be
    /// turned into text while no model here could — getting the speech model on this computer would answer it.
    /// </summary>
    internal sealed record AppStatus(string Date, bool Opened, bool Input, bool Wrote, int LoadErrors, IReadOnlyList<string> RecentLoadErrors, IReadOnlyList<string> RecentErrors,
        IReadOnlyList<string> NeedsKey, IReadOnlyList<BlockedResource> Blocked, IReadOnlyList<string> MissingFiles, IReadOnlyList<MissingApi> MissingApis, int CachedAssets,
        string? OnlineOnlyStorage, bool NeedsSpeechModel);

    /// <summary>
    /// An application's usage record. <c>FirstUsed</c> is day 0 of the retention rule (<c>null</c> until
    /// the first day of use); <c>Day</c> counts from it to <c>Today</c>. <c>Retention</c> is one of
    /// <c>not-started</c>, <c>too-early</c>, <c>in-window</c>, <c>retained</c>, <c>lapsed</c>. <c>Keys</c> is the latest
    /// report per revision of how its pages read the stored data — a revision that asks for keys the data
    /// lacks while leaving stored keys unread may have changed the data's shape.
    /// </summary>
    internal sealed record UsageView(string Today, string? FirstUsed, string? LastUsed, int? Day, string Retention,
        IReadOnlyList<UsageDayView> Days, IReadOnlyList<RevisionEventView> Revisions, IReadOnlyList<KeyReportView> Keys);

    internal sealed record KeyReportView(int Revision, string Date, int Missing, int Unread, int Seeded);

    /// <summary>
    /// Every application's usage record in one document (<c>bohm.usage-report/0</c>). It identifies
    /// applications only by their random ids and carries no names, original paths or data — only when
    /// they were added, which revision runs, and the usage record. <c>GeneratedAt</c> carries the
    /// local offset so days can be read as the person's days.
    /// </summary>
    internal sealed record UsageReport(string Format, DateTimeOffset GeneratedAt, IReadOnlyList<ReportedApp> Apps)
    {
        public const string FormatName = "bohm.usage-report/0";
    }

    /// <param name="ArchivedOn">The day the person put the application away, if they did — a day, like
    /// <c>AdoptedOn</c>, never a time. Someone judging the report reads it next to a lapse: an application
    /// put away may simply have served its purpose.</param>
    /// <param name="RemovedOn">The day the person removed the application for good, if they did. Its usage record is kept for this report.</param>
    internal sealed record ReportedApp(string Id, string AdoptedOn, int Revision, UsageView Usage, string? ArchivedOn = null, string? RemovedOn = null);

    internal sealed record RemovedView(string Id, DateTimeOffset RemovedAt);

    /// <summary>
    /// One revision in an application's history: <c>file</c> is the name of the file it came from, <see langword="null"/> for an applied change.
    /// <c>undone</c>, for a revision the application was put back from, is where the data it wrote stands: <c>"importable"</c>,
    /// <c>"imported"</c>, <c>"mergeable"</c>, <c>"merged"</c>, <c>"included"</c> or <c>"diverged"</c> (see <see cref="UndoneData"/>);
    /// <c>incoming</c>, for <c>"mergeable"</c>, how many changes merging would take in.
    /// </summary>
    internal sealed record RevisionView(int Revision, int? Previous, DateTimeOffset TakenInAt, string? File, bool InUse, string? Undone, string? Request, int? RestoredFrom,
        string Sha256, int? Incoming, string? GeneratedBy = null);

    internal sealed record ExportedView(string Id, string Path);

    /// <summary>The tables an application's records were written out as: the folder, and each collection's file.</summary>
    internal sealed record TablesView(string Path, IReadOnlyList<TableExportRecord> Tables);

    /// <summary>
    /// What the AI that makes and changes applications can be given beyond itself: <c>skillsFolder</c> is where the person's own
    /// skills go (a folder each, with its <c>SKILL.md</c>); each item is one of them or a built-in one — <c>kind</c> <c>"skill"</c>,
    /// <c>builtin</c>, <c>enabled</c>, and <c>problem</c> (<c>"shadowed"</c> · <c>"invalid"</c>) for one that is not used.
    /// </summary>
    internal sealed record ExtensionsView(string SkillsFolder, List<ExtensionView> Items);

    /// <summary>An MCP tool a web question wants to use: whose, whether the server is at an address, what it says it does.</summary>
    internal sealed record McpToolView(string Server, string Tool, bool Remote, string? Description,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Extensions.McpHints? Hints = null);

    /// <summary>What an MCP tool returned to a web question's call, as text — or why it failed (<c>Failed</c>).</summary>
    internal sealed record McpCallView(string Text, bool Failed);

    /// <summary>
    /// One skill or MCP server. For a server (<c>kind</c> <c>"mcp"</c>): <c>state</c> — <c>off</c> · <c>connecting</c> ·
    /// <c>connected</c> (with <c>tools</c>) · <c>failed</c> · <c>refused</c>, <c>detail</c> — its command or address with no secret
    /// values, and <c>problem</c> — why it failed or was left out.
    /// </summary>
    internal sealed record ExtensionView(string Kind, string Name, string? Description, bool Builtin, bool Enabled, string? Problem,
        string? State = null, string? Detail = null, int? Tools = null);

    /// <summary>The MCP document as the person wrote it (<c>text</c> — empty when there is none) and where it is.</summary>
    internal sealed record McpDocumentView(string Path, string Text);

    /// <summary>What the reader said about an MCP document: <c>entry</c> (null for the document), <c>kind</c> (<c>refused</c> · <c>ignored</c>), <c>message</c>.</summary>
    internal sealed record McpNoteView(string? Entry, string Kind, string Message);

    /// <summary>An MCP document saved (<c>notes</c> — keys the reader ignored), or refused (<c>reason</c> <c>json</c> · <c>refused</c>, with the entries' <c>notes</c>).</summary>
    internal sealed record McpSaveView(string? Reason, List<McpNoteView> Notes);

    private static List<McpNoteView> Notes(IEnumerable<IronHive.Agent.Mcp.McpConfigIssue> issues) =>
        [.. issues.Select(i => new McpNoteView(i.Entry, i.Kind == IronHive.Agent.Mcp.McpConfigIssueKind.Refused ? "refused" : "ignored", i.Message))];

    /// <summary>The reason a package was refused.</summary>
    private static string Refusal(InvalidPackageException e) => e.Problem switch
    {
        PackageProblem.NotAPackage => "not-a-package",
        PackageProblem.UnknownFormat => "unknown-format",
        PackageProblem.TooLarge => "too-large",
        _ => "damaged",
    };

    internal sealed record AlreadyHereView(string Id, bool SameCode, bool SameCodeInUse);

    internal sealed record PackedView(string Id, string Path, string Version, string ContentSha256, string Data, IReadOnlyList<string> Includes, PackagePermissions Permissions);

    /// <summary>Each AI service an application may call, with the text that names it in a page — its host, or the path its calls to the organization's model server arrive under.</summary>
    private static readonly IReadOnlyDictionary<string, string> AiServices = LlmProviders.All.ToDictionary(p => p.Id, p => p.Host)
        .Append(KeyValuePair.Create(LlmProxy.CompanyModelSegment, "/__bohm/llm/" + LlmProxy.CompanyModelSegment + "/")).ToDictionary();

    /// <summary>
    /// A place the caller named that this computer will not let the runtime write to (a folder without write permission, a
    /// protected folder): not «already there» (a plain conflict) but somewhere else to choose.
    /// </summary>
    private static Task RefuseNotWritableAsync(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status409Conflict;
        return ControlProblems.RefuseAsync(response, "not-writable",
            new { detail = "This computer does not allow writing there — choose another folder, or allow writing to it." });
    }

    internal static Func<string, CancellationToken, Task> DiscardOf(RuntimeHostOptions options) =>
        options.Discard ?? ((folder, _) =>
        {
            // The platform's trash, where the person restores it with the system's own tools. Where there is none (a drive the trash does
            // not keep — a network share, or a platform without one) the folder is kept aside in the data root, never deleted.
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            {
                try
                {
                    DesktopHost.Files.Trash.Move(folder);
                    return Task.CompletedTask;
                }
                catch (DesktopHost.Files.TrashException e) when (e.Reason == DesktopHost.Files.TrashException.NotRecyclable)
                {
                }
            }

            var discarded = Path.Combine(options.DataRoot, "discarded");
            Directory.CreateDirectory(discarded);
            Bohm.Runtime.FolderMove.Move(folder, Path.Combine(discarded, DiscardedName(folder)));
            return Task.CompletedTask;
        });

    /// <summary>
    /// The name a removed application's folder is kept under where it is discarded — its own name and a mark of its own:
    /// the same application can be removed again (taken back in from a package or a registry, then removed), and a
    /// second removal must not find the first one in its way.
    /// </summary>
    internal static string DiscardedName(string folder) => Path.GetFileName(folder) + "-" + Guid.NewGuid().ToString("n")[..8];

    internal sealed record UsageDayView(string Date, bool Opened, bool Input, bool Wrote, int LoadErrors, int LossSuspected, int Repaired, IReadOnlyDictionary<string, int> RepairKinds, int? RepairLost);

    internal sealed record RevisionEventView(string Date, string Event);

    internal sealed record AssetView(string Url, long Size, string? Reason = null);

    internal sealed record AssetsView(IReadOnlyList<AssetView> Cached, IReadOnlyList<AssetView> NotCached);

    private static async Task<LocalModelView> LocalModelViewOfAsync(HttpContext context, CancellationToken cancel)
    {
        var local = context.RequestServices.GetRequiredService<LocalModel>();
        var downloads = context.RequestServices.GetRequiredService<ModelDownloads>();
        var download = await downloads.CurrentAsync(cancel).ConfigureAwait(false);
        var name = await local.NameAsync(downloads.NameOfFile).ConfigureAwait(false);
        return new(local.Current?.ModelPath, name, local.Loaded, local.Fixed, local.Loading, local.LastFailure, download);
    }

    private static async Task<SpeechModelView> SpeechModelViewOfAsync(HttpContext context, CancellationToken cancel)
    {
        var speech = context.RequestServices.GetRequiredService<LocalSpeech>();
        return new(speech.Supported, await speech.DownloadedAsync(cancel).ConfigureAwait(false), speech.Loaded, speech.LastFailure, await speech.CurrentAsync(cancel).ConfigureAwait(false));
    }

    /// <param name="Supported">Whether this copy can run a speech model at all.</param>
    /// <param name="Downloaded">Whether the model is on this computer — recordings are then turned into text without the network.</param>
    /// <param name="Failure">The model library's message from the last load that failed, shown as is, or <see langword="null"/>.</param>
    /// <param name="Download">The model being got, or the last attempt that ended without it; <see langword="null"/> when neither.</param>
    internal sealed record SpeechModelView(bool Supported, bool Downloaded, bool Loaded, string? Failure, ModelDownloads.DownloadView? Download);

    /// <param name="SizeBytes">What getting the model takes, as its host lists it, or <see langword="null"/> when the host could not be asked.</param>
    internal sealed record SpeechModelSize(long? SizeBytes);

    /// <param name="ModelPath">The model file, or <see langword="null"/> when none is chosen.</param>
    /// <param name="Failure">Why the last load failed — a reason and its values, no sentence — or <see langword="null"/>.</param>
    /// <param name="Download">The model being got onto this computer, or the last attempt that ended without it; <see langword="null"/> when neither.</param>
    internal sealed record LocalModelView(string? ModelPath, string? Name, bool Loaded, bool Fixed, bool Loading, LocalModelFailure? Failure, ModelDownloads.DownloadView? Download);

    /// <summary>
    /// A proposal for the application's current source, from the model on this computer. Nothing is
    /// kept: the proposal is the answer, and taking it in is the caller's next request.
    /// </summary>
    /// <summary>The connected MCP tool the model knows as <paramref name="name"/> (<c>mcp__&lt;server&gt;__&lt;tool&gt;</c>), or null.</summary>
    private static async Task<Extensions.McpTool?> McpToolNamedAsync(HttpContext context, string name, CancellationToken cancel) =>
        string.IsNullOrEmpty(name) ? null
            : (await context.RequestServices.GetRequiredService<Extensions.AppMcp>().ToolsAsync(cancel).ConfigureAwait(false)).FirstOrDefault(t => t.Function.Name == name);

    /// <summary>
    /// A web question's call to an MCP tool, made after the caller asked the person: <c>{ name, arguments }</c> → <c>{ text, failed }</c>
    /// — what the tool returned, as text (or why it failed, with <c>failed</c>). 404 when no connected server has that tool.
    /// </summary>
    /// <summary>
    /// A web question's <c>read_file</c>, made by the caller with the file it resolved: the part of the document's text that
    /// starts at <c>from</c>. The caller decides which file a question may read; this reads only an absolute path to a file.
    /// </summary>
    private static async Task ReadFileAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        string path;
        int from;
        try
        {
            using var body = JsonDocument.Parse(await ReadBodyAsync(context.Request, cancel).ConfigureAwait(false));
            path = body.RootElement.GetProperty("path").GetString() ?? "";
            from = body.RootElement.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : 0;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!Path.IsPathFullyQualified(path) || Directory.Exists(path))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        await WriteAsync(response, await Agent.DocumentText.ReadAsync(path, from, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
    }

    private static async Task McpCallAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        string name;
        Dictionary<string, object?> arguments;
        try
        {
            using var body = JsonDocument.Parse(await ReadBodyAsync(context.Request, cancel).ConfigureAwait(false));
            name = body.RootElement.GetProperty("name").GetString() ?? "";
            arguments = body.RootElement.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                ? a.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
                : [];
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var tool = await McpToolNamedAsync(context, name, cancel).ConfigureAwait(false);
        if (tool is null) { response.StatusCode = StatusCodes.Status404NotFound; return; }
        string text;
        var failed = false;
        try
        {
            var result = await tool.Function.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(arguments), cancel).ConfigureAwait(false);
            (text, failed) = McpResultText(result);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            (text, failed) = (e.Message, true);
        }

        await WriteAsync(response, new McpCallView(text, failed), cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// An MCP tool's result as text: the text parts of its <c>content</c> (what the protocol's tools answer), with <c>isError</c> as
    /// failed — else the result as JSON, non-ASCII kept as it is.
    /// </summary>
    internal static (string Text, bool Failed) McpResultText(object? result)
    {
        if (result is null) return ("", false);
        if (result is string s) return (s, false);
        JsonElement json;
        try
        {
            json = result is JsonElement e ? e : JsonSerializer.SerializeToElement(result, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or JsonException)
        {
            return (result.ToString() ?? "", false);
        }

        if (json.ValueKind == JsonValueKind.String) return (json.GetString() ?? "", false);
        var failed = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
        if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var texts = content.EnumerateArray()
                .Where(part => part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var type) && type.GetString() == "text" && part.TryGetProperty("text", out _))
                .Select(part => part.GetProperty("text").GetString() ?? "")
                .ToList();
            if (texts.Count > 0) return (string.Join('\n', texts), failed);
        }

        return (JsonSerializer.Serialize(json, RelaxedJson), failed);
    }

    private static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static async Task AgentTurnAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        List<Microsoft.Extensions.AI.ChatMessage> conversation;
        bool last;
        Llm.EditModelChoice? picked = null;
        Microsoft.Extensions.AI.ReasoningEffort? effort = null;
        string? turnId = null;
        try
        {
            using var body = JsonDocument.Parse(await ReadBodyAsync(context.Request, cancel).ConfigureAwait(false));
            conversation = Agent.WebAgent.ParseConversation(body.RootElement);
            // The caller's name for this request, so a message the person adds while it runs reaches it (agent/steer).
            if (body.RootElement.TryGetProperty("turn", out var named) && named.ValueKind != JsonValueKind.Null)
                turnId = named.GetString() is { Length: > 0 and <= MaxTurnId } given ? given : throw new FormatException("turn is a short string.");
            // The caller's last round for this question: answer from what was read, with no more tool calls.
            last = body.RootElement.TryGetProperty("last", out var l) && l.ValueKind == JsonValueKind.True;
            // The model this turn alone is asked of (and how hard it thinks): not remembered, so the chosen model stands for the next turn.
            if (body.RootElement.TryGetProperty("model", out var pick) && pick.ValueKind != JsonValueKind.Null)
            {
                if (pick.ValueKind != JsonValueKind.Object) throw new FormatException("model is an object.");
                picked = new Llm.EditModelChoice(pick.GetProperty("provider").GetString() ?? "",
                    pick.TryGetProperty("model", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "");
                if (pick.TryGetProperty("effort", out var level) && level.ValueKind != JsonValueKind.Null)
                    effort = level.GetString() switch
                    {
                        "none" => Microsoft.Extensions.AI.ReasoningEffort.None,
                        "low" => Microsoft.Extensions.AI.ReasoningEffort.Low,
                        "medium" => Microsoft.Extensions.AI.ReasoningEffort.Medium,
                        "high" => Microsoft.Extensions.AI.ReasoningEffort.High,
                        _ => throw new FormatException("effort is none, low, medium or high."),
                    };
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var agentModel = context.RequestServices.GetRequiredService<Llm.AgentModel>();
        if (picked is not null && !agentModel.CanPick(picked))
        {
            await ControlProblems.RefuseAsync(context, StatusCodes.Status400BadRequest, "model-unknown", "Name a provider on the list and one of its models.").ConfigureAwait(false);
            return;
        }

        Llm.ChosenEditModel? model;
        try
        {
            model = picked is null ? await agentModel.GetAsync(cancel).ConfigureAwait(false) : await agentModel.GetForAsync(picked, cancel).ConfigureAwait(false);
        }
        catch (LocalModelUnavailableException e)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ControlProblems.RefuseAsync(response, "proposal-failed", new ProposalFailure(e.Failure, null, null)).ConfigureAwait(false);
            return;
        }

        if (model is not { } chosen)
        {
            response.StatusCode = StatusCodes.Status409Conflict;
            await ControlProblems.RefuseAsync(response, "model-missing", (picked is null ? agentModel.Missing : agentModel.MissingFor(picked)) ?? new Llm.EditModelMissing("localModel", null)).ConfigureAwait(false);
            return;
        }

        // A level of thinking is asked only of a model known to think — a model nobody described does not get a setting it may refuse,
        // and a box that says «high» for a model that cannot would be wrong.
        if (effort is not null && Llm.ModelLimits.Of(chosen.Client, chosen.Limits).Reasoning != true)
        {
            await ControlProblems.RefuseAsync(context, StatusCodes.Status400BadRequest, "effort-unsupported", "This model is not known to think, so it takes no level.").ConfigureAwait(false);
            return;
        }

        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetLocalNow();
        var skills = context.RequestServices.GetRequiredService<Extensions.AppSkills>().UserConfig();
        IReadOnlyList<Extensions.McpTool> mcp = chosen.OnThisComputer ? [] : await context.RequestServices.GetRequiredService<Extensions.AppMcp>().ToolsAsync(cancel).ConfigureAwait(false);
        // Whether the model takes pictures in: look is declared unless it is known not to, and a model nobody described is
        // asked once, only when a picture look took is about to go to it — until then no request is spent on it. A picture that
        // cannot go is replaced by the runtime's word (look stays declared when asking told nothing).
        var images = context.RequestServices.GetRequiredService<Llm.ImageInput>();
        var seen = images.Known(chosen);
        if (Agent.WebAgent.HasPicture(conversation))
        {
            seen ??= await images.SeesAsync(chosen, cancel).ConfigureAwait(false);
            if (seen != true) conversation = Agent.WebAgent.WithoutPicture(conversation, seen is false ? Agent.WebAgent.BlindNote : Agent.WebAgent.NotSentNote);
        }

        var sees = seen != false;
        // Messages the person adds come only to a turn sent as lines — the only way to show that one was applied.
        var running = turnId is not null && AcceptsLines(context.Request) ? context.RequestServices.GetRequiredService<Agent.RunningTurns>() : null;
        var steering = running?.Begin(turnId!);
        try
        {
            await AgentTurnRunAsync(context, chosen, conversation, now, last, skills, mcp, sees, effort, steering, cancel).ConfigureAwait(false);
        }
        finally
        {
            if (steering is not null) running!.End(turnId!, steering);
        }
    }

    /// <summary>The longest name a caller may give a turn.</summary>
    private const int MaxTurnId = 100;

    private static async Task AgentTurnRunAsync(HttpContext context, Llm.ChosenEditModel chosen, List<Microsoft.Extensions.AI.ChatMessage> conversation, DateTimeOffset now, bool last,
        IronHive.Agent.Skills.SkillsConfig? skills, IReadOnlyList<Extensions.McpTool> mcp, bool sees, Microsoft.Extensions.AI.ReasoningEffort? effort, Agent.TurnSteering? steering, CancellationToken cancel)
    {
        var response = context.Response;
        if (!AcceptsLines(context.Request))
        {
            Agent.TurnResult turn;
            try
            {
                turn = await Agent.WebAgent.RunTurnAsync(chosen.Client, chosen.Name, chosen.OnThisComputer, chosen.Limits, conversation, now, null, cancel, last, skills, mcp, sees, effort).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancel.IsCancellationRequested)
            {
                response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await ControlProblems.RefuseAsync(response, "proposal-failed", new ProposalFailure(chosen.OnThisComputer ? LocalModelFailure.Answering(e) : null, e.Message, Llm.ProviderRefusal.Of(e), Unreached: Llm.Unreached.Of(e))).ConfigureAwait(false);
                return;
            }

            await WriteAsync(response, turn, cancel).ConfigureAwait(false);
            return;
        }

        // One JSON object per line, sent as the model writes: { text } for each piece of its text — with, at most every
        // TextShownEvery, { html } for all the text so far, so the answer can be shown formatted while it is written — then the
        // turn as the plain answer has it — or, since the status went out before the model was asked, { status: "failed", … }
        // with what a 503 would carry.
        response.ContentType = NdJson;
        await response.StartAsync(cancel).ConfigureAwait(false);
        try
        {
            var written = new StringBuilder();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan? shown = null;
            var turn = await Agent.WebAgent.RunTurnAsync(chosen.Client, chosen.Name, chosen.OnThisComputer, chosen.Limits, conversation, now,
                (text, token) =>
                {
                    written.Append(text);
                    string? html = null;
                    if (shown is not { } at || clock.Elapsed - at >= TextShownEvery)
                    {
                        shown = clock.Elapsed;
                        html = AnswerMarkdown.ToHtml(written.ToString());
                    }
                    return WriteLineAsync(response, new TurnText(text, html), token);
                }, cancel, last, skills, mcp, sees, effort,
                token =>
                {
                    // The answer so far is taken back — the turn is asked once more (an answer that copied the page).
                    written.Clear();
                    shown = null;
                    return WriteLineAsync(response, new TurnText("", Restart: true), token);
                }, steering,
                (id, said, token) =>
                {
                    // A message the person added is applied: the text so far is what was said before it, and what follows answers it.
                    written.Clear();
                    shown = null;
                    return WriteLineAsync(response, new TurnSteer(id, said), token);
                }).ConfigureAwait(false);
            await WriteLineAsync(response, turn, cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            // The model on this computer says why as a reason (the shell's sentence tells what to do); a server's
            // failure is read from what it said.
            await WriteLineAsync(response, new TurnFailure("failed", chosen.OnThisComputer ? LocalModelFailure.Answering(e) : null, e.Message, Llm.ProviderRefusal.Of(e), Llm.Unreached.Of(e)), cancel).ConfigureAwait(false);
        }
    }

    /// <summary>What to read out of a web page with no table to copy, into which columns, and the page's text.</summary>
    internal sealed record RowsRequest(string Read, IReadOnlyList<string> Columns, string Text, string? Title = null, string? Source = null);

    /// <summary>The rows read out, one cell per column in the order asked.</summary>
    internal sealed record RowsRead(IReadOnlyList<IReadOnlyList<string>> Rows, string Model);

    private static async Task AgentRowsAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        RowsRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(await ReadBodyAsync(context.Request, cancel).ConfigureAwait(false), ControlJson.Default.RowsRequest);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is not { Read.Length: > 0 and <= Agent.PageRows.MaxRead, Columns.Count: > 0 and <= Agent.PageRows.MaxColumns, Text: not null }
            || request.Columns.Any(string.IsNullOrWhiteSpace) || request.Columns.Distinct(StringComparer.Ordinal).Count() != request.Columns.Count)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var agentModel = context.RequestServices.GetRequiredService<Llm.AgentModel>();
        Llm.ChosenEditModel? model;
        try
        {
            model = await agentModel.GetAsync(cancel).ConfigureAwait(false);
        }
        catch (LocalModelUnavailableException e)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ControlProblems.RefuseAsync(response, "proposal-failed", new ProposalFailure(e.Failure, null, null)).ConfigureAwait(false);
            return;
        }

        if (model is not { } chosen)
        {
            response.StatusCode = StatusCodes.Status409Conflict;
            await ControlProblems.RefuseAsync(response, "model-missing", agentModel.Missing ?? new Llm.EditModelMissing("localModel", null)).ConfigureAwait(false);
            return;
        }

        try
        {
            var rows = await Agent.PageRows.ReadAsync(chosen.Client, chosen.Limits, chosen.OnThisComputer, request.Read, request.Columns, request.Title, request.Source, request.Text, cancel).ConfigureAwait(false);
            await WriteAsync(response, new RowsRead(rows, chosen.Name), cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ControlProblems.RefuseAsync(response, "rows-failed", new TurnFailure("failed", null, e.Message, Llm.ProviderRefusal.Of(e), Llm.Unreached.Of(e))).ConfigureAwait(false);
        }
    }

    /// <summary>The pieces of a web page to translate where they stand, and into which language.</summary>
    internal sealed record TranslateRequest(IReadOnlyList<string> Texts, string To);

    /// <summary>The pieces translated, in the order they were sent.</summary>
    internal sealed record Translated(IReadOnlyList<string?> Texts, string Model);

    private static async Task AgentTranslateAsync(HttpContext context, CancellationToken cancel)
    {
        var response = context.Response;
        TranslateRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(await ReadBodyAsync(context.Request, cancel).ConfigureAwait(false), ControlJson.Default.TranslateRequest);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is not { Texts.Count: > 0, To.Length: > 0 } || request.Texts.Any(text => text is null))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (request.Texts.Count > Agent.PageTranslation.MaxPieces || request.Texts.Sum(text => text.Length) > Agent.PageTranslation.MaxCharacters)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var agentModel = context.RequestServices.GetRequiredService<Llm.AgentModel>();
        Llm.ChosenEditModel? model;
        try
        {
            model = await agentModel.GetAsync(cancel).ConfigureAwait(false);
        }
        catch (LocalModelUnavailableException e)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ControlProblems.RefuseAsync(response, "proposal-failed", new ProposalFailure(e.Failure, null, null)).ConfigureAwait(false);
            return;
        }

        if (model is not { } chosen)
        {
            response.StatusCode = StatusCodes.Status409Conflict;
            await ControlProblems.RefuseAsync(response, "model-missing", agentModel.Missing ?? new Llm.EditModelMissing("localModel", null)).ConfigureAwait(false);
            return;
        }

        try
        {
            var texts = await Agent.PageTranslation.TranslateAsync(chosen.Client, chosen.Limits, chosen.OnThisComputer, request.Texts, request.To, cancel).ConfigureAwait(false);
            await WriteAsync(response, new Translated(texts, chosen.Name), cancel).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ControlProblems.RefuseAsync(response, "translate-failed", new TurnFailure("failed", null, e.Message, Llm.ProviderRefusal.Of(e), Llm.Unreached.Of(e))).ConfigureAwait(false);
        }
    }

    internal const string NdJson = "application/x-ndjson";

    private static readonly byte[] NewLine = [(byte)'\n'];

    internal static bool AcceptsLines(HttpRequest request) =>
        request.GetTypedHeaders().Accept.Any(accept => string.Equals(accept.MediaType.Value, NdJson, StringComparison.OrdinalIgnoreCase));

    private static Task WriteLineAsync<T>(HttpResponse response, T value, CancellationToken cancellationToken) =>
        WriteLineAsync(response, value, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)ControlJson.Default.GetTypeInfo(typeof(T))!, cancellationToken);

    /// <summary>One line of an answer sent as it is made (<see cref="NdJson"/>): the value, a line end, flushed.</summary>
    internal static async Task WriteLineAsync<T>(HttpResponse response, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.SerializeToUtf8Bytes(value, type);
        await response.Body.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await response.Body.WriteAsync(NewLine, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A piece of the answer's text, as the model wrote it — and, now and then (<see cref="TextShownEvery"/>), all the text so far as
    /// HTML to show (<see cref="AnswerMarkdown"/> — the same as the finished answer's), so a caller formats the answer as it is written.
    /// </summary>
    /// <param name="Restart"><see langword="true"/> on a piece that takes back the text so far: the turn is asked once more, and what follows replaces it.</param>
    internal sealed record TurnText(string Text,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Html = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Restart = null);

    /// <summary>
    /// A message the person added while the turn ran is applied (<see cref="Agent.TurnSteering"/>): its id, and the text the model wrote
    /// before it — an answer it had finished, which stays as said; the pieces after this line answer the message.
    /// </summary>
    internal sealed record TurnSteer(string Steer, string Said);

    /// <summary>The person's message for a running turn: <c>{ turn, id, text }</c>.</summary>
    internal sealed record SteerRequest(string Turn, string Id, string Text);

    /// <summary>Whether the running turn took the message — when not, the caller sends it at the head of the next request.</summary>
    internal sealed record SteerAccepted(bool Accepted);

    /// <summary>The longest message a person may add to a running turn.</summary>
    private const int MaxSteerText = 20_000;

    private static async Task AgentSteerAsync(HttpContext context, CancellationToken cancel)
    {
        SteerRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(await ReadBodyAsync(context.Request, cancel).ConfigureAwait(false), ControlJson.Default.SteerRequest);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is not { Turn.Length: > 0 and <= MaxTurnId, Id.Length: > 0 and <= MaxTurnId, Text.Length: > 0 and <= MaxSteerText } || string.IsNullOrWhiteSpace(request.Text))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var accepted = context.RequestServices.GetRequiredService<Agent.RunningTurns>().Steer(request.Turn, request.Id, request.Text);
        await WriteAsync(context.Response, new SteerAccepted(accepted), cancel).ConfigureAwait(false);
    }

    /// <summary>How often a streamed answer carries its text so far as HTML — often enough to read as live, seldom enough that a long answer is not rendered for every piece.</summary>
    internal static readonly TimeSpan TextShownEvery = TimeSpan.FromMilliseconds(250);


    /// <summary>A streamed turn the model could not finish — the fields of <see cref="ProposalFailure"/>, with the status a turn line has.</summary>
    internal sealed record TurnFailure(string Status, LocalModelFailure? Model, string? Detail, Llm.ProviderRefusal? Provider,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Unreached = null);

    /// <param name="Provider">The chosen provider's id, or <see langword="null"/> for the model on this computer.</param>
    /// <param name="Model">The chosen model's name, or <see langword="null"/>.</param>
    /// <param name="Missing">What is missing before a proposal can be made, or <see langword="null"/>.</param>
    internal sealed record EditModelView(string? Provider, string? Model, Llm.EditModelMissing? Missing);

    private static EditModelView EditModelViewOf(Llm.ProviderChoice model) => new(model.Chosen?.Provider, model.Chosen?.Model, model.Missing);

    /// <summary>The model choice behind <c>/__control/edit/model</c> (proposals) or <c>/__control/agent/model</c> (questions about web pages).</summary>
    private static Llm.ProviderChoice ChoiceFor(HttpContext context, string which) => which == "agent"
        ? context.RequestServices.GetRequiredService<Llm.AgentModel>()
        : context.RequestServices.GetRequiredService<Llm.EditModel>();

    /// <param name="Model">Why the model could not start, when that is why.</param>
    /// <param name="Detail">What stopped the model, when it started and did not finish.</param>
    /// <param name="Provider">The provider's refusal — its status and own message — when a provider refused.</param>
    /// <param name="Stopped">What ended the model's answer before it finished, when that is known: <c>output-limit</c> (its length limit) or <c>step-limit</c> (its rounds of tool calls).</param>
    /// <param name="Rounds">Where the model's rounds went, when it stopped at a limit.</param>
    /// <param name="Unreached">Why the server was not reached, when that is why (<see cref="Llm.Unreached"/>): the same words the answer model's check and a provider's check use.</param>
    internal sealed record ProposalFailure(LocalModelFailure? Model, string? Detail, Llm.ProviderRefusal? Provider, string? Stopped = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Llm.ProposalRounds? Rounds = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Unreached = null);

    /// <summary>The refusal when an administrator allowed only the servers they listed (<see cref="RuntimeHostOptions.RemoteProvidersAllowed"/>).</summary>
    private static Task RefuseRemoteProvidersAsync(HttpContext context) =>
        ControlProblems.RefuseAsync(context, StatusCodes.Status403Forbidden, "remote-providers-off",
            "AI providers other than the servers an administrator listed are turned off on this computer.");

    /// <summary>Every provider to choose from — the built-in ones and the ones added.</summary>
    private static List<ProviderView> ProviderViewsOf(IServiceProvider services) =>
        services.GetRequiredService<ProviderCatalog>().All.Select(p => ProviderViewOf(p, services)).ToList();

    private static ProviderView ProviderViewOf(ProviderDeclaration provider, IServiceProvider services)
    {
        // A provider that takes no key, or takes one only when it is connected, is usable as it stands; one that needs a key is, once it is connected.
        var keyRequired = provider.Auth.TakesKey;
        var keyConnected = keyRequired && services.GetRequiredService<ICredentialVault>().Holds(provider.VaultName);
        var connected = !provider.Auth.KeyRequired || keyConnected;
        // What answers an application's request for a built-in provider with no key — a provider the application cannot name has no such request.
        var answeredBy = connected || LlmProviders.ById(provider.Id) is not { } known || !ChatBridges.AnswersChat(known) ? null
            : services.GetRequiredService<AnswerModel>().Configured ? "company"
            : services.GetRequiredService<LocalModel>().Configured ? "local"
            : services.GetRequiredService<PersonsModel>().Configured ? "chosen"
            : null;
        return new(provider.Id, provider.Name, provider.BaseUrl.Authority, connected, answeredBy,
            provider.Origin switch { ProviderOrigin.BuiltIn => "built-in", ProviderOrigin.Policy => "policy", _ => "added" },
            ProviderApis.NameOf(provider.Api), keyRequired, keyConnected, provider.Auth.KeyOptional,
            provider.Models.Select(m => new ProviderModelView(m.Id, m.Name, m.Api is { } own ? ProviderApis.NameOf(own) : null, m.Path,
                m.Limits.ContextWindow, m.Limits.MaxOutputTokens, m.Limits.Reasoning, m.Input)).ToList());
    }

    /// <param name="Host">The address the provider's requests go to (host, and the port when it is not the scheme's).</param>
    /// <param name="Connected">Whether it can be used now: its key is connected, or it takes none.</param>
    /// <param name="AnsweredBy">What, with no key connected, answers this provider's chat requests: <c>company</c> (the organization's model server), <c>local</c> (the model on this computer), <c>chosen</c> (the model the person chose for their questions or changes) or <see langword="null"/> (nothing — the application is told to connect a key).</param>
    /// <param name="Origin"><c>built-in</c>, <c>added</c> (by the person) or <c>policy</c> (listed by whoever administers this computer).</param>
    /// <param name="Api">The format it speaks (<see cref="ProviderApis"/>).</param>
    /// <param name="KeyRequired">Whether it takes a key — one that can be connected (<paramref name="KeyOptional"/>: and is not needed to use it).</param>
    /// <param name="KeyConnected">Whether a key is connected for it.</param>
    /// <param name="KeyOptional">Whether it is usable without a key, taking one when it is connected — a server an administrator listed.</param>
    /// <param name="Models">The models its declaration lists — none for a provider whose model the person names.</param>
    internal sealed record ProviderView(string Id, string Name, string Host, bool Connected, string? AnsweredBy,
        string Origin, string Api, bool KeyRequired, bool KeyConnected, bool KeyOptional, IReadOnlyList<ProviderModelView> Models);

    internal sealed record ProviderModelView(string Id, string? Name, string? Api, string? Path, int? ContextWindow, int? MaxTokens, bool? Reasoning, IReadOnlyList<string>? Input);

    /// <summary>
    /// The Bohm account: the cloud's host, whether someone is signed in, and its credits — or why they could not be told
    /// (<see cref="Llm.CloudAccount.BalanceAsync"/>) — whether the cloud keeps links and the account's id (<see cref="Llm.CloudAccount.MeAsync"/>).
    /// </summary>
    internal sealed record CloudAccountView(string Host, bool SignedIn, long? Balance, string? Problem, bool Links, string? Account);

    /// <summary>The address to sign in at, or why a sign-in could not begin (<see cref="Llm.CloudAccount.BeginSignInAsync"/>).</summary>
    internal sealed record CloudSignInView(string? Url, string? Problem);

    /// <summary>A saved screen kept as a link: its address and when it ends — or why it was not kept (<see cref="Llm.CloudAccount.ShareAsync"/>).</summary>
    internal sealed record CloudLinkView(string? Url, DateTimeOffset? ExpiresAt, string? Problem);

    /// <summary>The account's live links, newest first — or why they could not be told (<see cref="Llm.CloudAccount.LinksAsync"/>, <see cref="Llm.CloudAccount.TakeBackAsync"/>).</summary>
    internal sealed record CloudLinksView(IReadOnlyList<CloudLinkItem>? Links, string? Problem);

    /// <summary>One live link: its id (to take it back with), address, when it was made and ends, and the page's size.</summary>
    internal sealed record CloudLinkItem(string Id, string Url, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, long? Bytes);

    private static AnswerModelView AnswerModelViewOf(AnswerModel company) =>
        new(company.Current is null ? null : company.ProviderId, company.Current?.Model, company.Current?.DisplayName, company.Current?.Endpoint.AbsoluteUri,
            company.Fixed, company.KeyConnected, company.Current?.Limits.ContextWindow, company.Current?.Limits.MaxOutputTokens, company.Current?.Limits.Reasoning,
            company.ReportedContextWindow,
            company.Choices().Select(c => new AnswerChoiceView(c.Provider, c.ProviderName, c.Model.Id, c.Model.Name, c.Endpoint.AbsoluteUri,
                c.Model.Limits.ContextWindow, c.Model.Limits.MaxOutputTokens, c.Model.Limits.Reasoning, c.Model.Input ?? ["text"], c.KeyConnected)).ToList());

    /// <summary>The model that answers an application's request with no key and makes proposals, the models that may, and what is known of the one in use.</summary>
    /// <param name="Provider">The id of the provider the answer model is a model of, or <see langword="null"/> when none answers.</param>
    /// <param name="Name">The name to show for the model in use, when the list of servers gives one.</param>
    /// <param name="Endpoint">The base address requests go to, or <see langword="null"/> when none answers.</param>
    /// <param name="Fixed">Whether an administrator listed the servers, so one of their models always answers and the person only chooses among them.</param>
    /// <param name="KeyConnected">Whether a key is connected for the provider in use.</param>
    /// <param name="ReportedContextWindow">The context window the server reported for the model, once it was asked; used when the declaration gives none.</param>
    /// <param name="Choices">Every model that may answer.</param>
    internal sealed record AnswerModelView(string? Provider, string? Model, string? Name, string? Endpoint, bool Fixed, bool KeyConnected, int? ContextWindow, int? MaxTokens,
        bool? Reasoning, int? ReportedContextWindow, IReadOnlyList<AnswerChoiceView> Choices);

    /// <summary>One model that may answer.</summary>
    internal sealed record AnswerChoiceView(string Provider, string ProviderName, string Model, string? Name, string Endpoint, int? ContextWindow, int? MaxTokens, bool? Reasoning,
        IReadOnlyList<string> Input, bool KeyConnected);

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    internal sealed record DrainResult(bool Quiet);

    internal sealed record TabView(long Ack, long Issued, bool Left);

    /// <param name="ShareTarget">For a proposed new application whose manifest says it receives pages, the query names it gives them — what the person tries it with through <c>POST /__control/previews/{token}/pages</c>.</param>
    internal sealed record PreviewView(string Token, string Origin, Bohm.Runtime.Pages.ShareTarget? ShareTarget = null);

    /// <summary>
    /// What went wrong while a preview was served, and what its origin is serving now: <c>Pending</c> requests in flight and
    /// <c>QuietMs</c> since that last changed (<see langword="null"/> before any request reached it).
    /// </summary>
    internal sealed record PreviewReport(IReadOnlyList<string> Errors, IReadOnlyList<string> AfterModel, IReadOnlyList<string> Blocked, bool AskedModel, int Pending, long? QuietMs);

    private static PreviewReport Report(HttpContext context, string token, IReadOnlyList<string> errors, IReadOnlyList<string> afterModel, IReadOnlyList<string> blocked, bool askedModel)
    {
        var activity = context.RequestServices.GetRequiredService<LocalOrigin.Origins.ScopeActivity>().Read(token);
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        return new PreviewReport(errors, afterModel, blocked, askedModel, activity?.Pending ?? 0,
            activity is { } seen ? (long)(now - seen.LastChange).TotalMilliseconds : null);
    }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.AppView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.ExtensionsView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.McpToolView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.McpCallView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(Agent.DocumentRead))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.ExtensionView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.McpDocumentView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.McpSaveView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<ControlPlane.AppView>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<ControlPlane.MatchView>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<UnreadableApp>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.AppStatus))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.RuntimeFacts))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.UsageView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.UsageReport))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.DrainResult))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.TabView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(EgressSnapshot))]
[System.Text.Json.Serialization.JsonSerializable(typeof(Agent.SiteVerdict))]
[System.Text.Json.Serialization.JsonSerializable(typeof(BlockedResource))]
[System.Text.Json.Serialization.JsonSerializable(typeof(MissingApi))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.ProposalFailure))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.EditModelView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(Llm.EditModelMissing))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.AssetsView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.ProviderView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.ProviderModelView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ProviderCheck))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.CloudAccountView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.CloudSignInView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.CloudLinkView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.CloudLinksView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.LocalModelView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.SpeechModelView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.SpeechModelSize))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.AnswerModelView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.AnswerChoiceView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(Agent.TurnResult))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.TurnText))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.TurnSteer))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.SteerRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.SteerAccepted))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.TurnFailure))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.RemovedView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<ControlPlane.RevisionView>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.ExportedView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.TablesView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.PackedView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(PackageInspection))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.RegistryReadView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(RegistryPublished))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.AlreadyHereView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.PreviewView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.PreviewReport))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<string>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AnswerModel.CheckResult))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AnswerModel.ModelsResult))]
[System.Text.Json.Serialization.JsonSerializable(typeof(IReadOnlyList<ModelDownloads.CatalogView>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ModelDownloads.Description))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<ControlPlane.ProviderView>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.TranslateRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.RowsRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.RowsRead))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ControlPlane.Translated))]
internal sealed partial class ControlJson : System.Text.Json.Serialization.JsonSerializerContext;
