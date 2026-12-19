// speechwarp.pebnum.com: where the Libation phone app sends its logs, files and crash reports, and asks for commands.
//
// Devices authenticate with DEVICE_KEY and a device id; they can only add logs and files, and fetch their own
// commands. Reading anything, and queueing commands, needs ADMIN_KEY. Both are Worker secrets.

const MAX_LINES = 2000;           // per log request
const MAX_LINE = 8000;            // characters kept of one line
const MAX_FILE = 20 * 1024 * 1024;
const KEEP_DAYS = 60;             // older log lines are deleted by the daily clean-up

export default {
  async fetch(request, env) {
    try {
      return await route(request, env);
    } catch (error) {
      console.error(error);
      return new Response("Server error", { status: 500 });
    }
  },

  // Daily: drop old log lines, so the database stays small.
  async scheduled(_event, env) {
    await env.DB.prepare("DELETE FROM logs WHERE received < ?").bind(Date.now() - KEEP_DAYS * 86400000).run();
  },
};

async function route(request, env) {
  const url = new URL(request.url);
  const path = url.pathname.replace(/\/+$/, "");
  const method = request.method;

  // Anyone without a key sees only a plain sign-in page that never lets them in, and "Not found" elsewhere: nothing
  // says what this is.
  if (path === "" || path === "/" || path === "/login")
    return method === "POST" ? loginPage(true) : loginPage(false);

  // iOS's installer fetches the manifest and the app itself without our headers: the secret is in the path instead.
  // The same secret path also has a page to install the app the first time, before it can update itself.
  const ota = path.match(/^\/ota\/([A-Za-z0-9]+)(?:\/((?:manifest|app)(?:-\d+)?\.(?:plist|ipa|apk)))?$/);
  if (ota && (method === "GET" || method === "HEAD")) {
    if (!sameSecret(ota[1], env.OTA_TOKEN)) return notFound();
    // What the phone's installer asks for, kept with the logs: an install that fails says nothing on the phone.
    await env.DB.prepare("INSERT OR IGNORE INTO logs (device, at, received, kind, text) VALUES (?, ?, ?, ?, ?)")
      .bind("ota", Date.now(), Date.now(), "install", `${method} ${ota[2] ?? "page"} range=${request.headers.get("range") ?? "-"} ua=${request.headers.get("user-agent") ?? "-"}`).run();
    return otaFile(env, url, ota[2] ?? "", request);
  }

  if (path.startsWith("/api/v1/")) {
    const device = deviceFrom(request, env);
    if (!device) return notFound();
    await seen(env, device, request);

    if (method === "POST" && path === "/api/v1/logs") return addLogs(env, device, await request.json());
    if (method === "PUT" && path.startsWith("/api/v1/files/")) return putFile(env, device, path.slice("/api/v1/files/".length), request);
    if (method === "GET" && path === "/api/v1/commands") return deviceCommands(env, device);
    if (method === "GET" && path === "/api/v1/update") return updateInfo(env, url);
    if ((method === "GET" || method === "HEAD") && path === "/api/v1/update/android.apk") return releaseFile(env, "android", request);
    const done = path.match(/^\/api\/v1\/commands\/(\d+)\/done$/);
    if (method === "POST" && done) return commandDone(env, device, Number(done[1]), await request.text());
    return json({ error: "not found" }, 404);
  }

  if (path.startsWith("/admin/")) {
    if (!sameSecret(bearer(request), env.ADMIN_KEY)) return notFound();
    if (method === "GET" && path === "/admin/devices")
      return json((await env.DB.prepare("SELECT * FROM devices ORDER BY last_seen DESC").all()).results);
    if (method === "GET" && path === "/admin/logs") return readLogs(env, url.searchParams);
    if (method === "GET" && path === "/admin/files") return listFiles(env, url.searchParams);
    if (method === "GET" && path.startsWith("/admin/files/")) return getFile(env, decodeURIComponent(path.slice("/admin/files/".length)));
    if (method === "POST" && path === "/admin/commands") return queueCommand(env, await request.json());
    const release = path.match(/^\/admin\/releases\/(ios|android)$/);
    if (method === "PUT" && release) return putRelease(env, release[1], request);
    if (method === "GET" && path === "/admin/install-link") return json({ url: `${url.origin}/ota/${env.OTA_TOKEN}` });
    if (method === "GET" && path === "/admin/releases") return json(await listReleases(env, url.searchParams.get("platform") || "ios"));
    if ((method === "PUT" || method === "DELETE") && path === "/admin/golden") return setGolden(env, url, method === "DELETE");
    if (method === "PUT" && path === "/admin/release-info") return setReleaseInfo(env, url);
    const cancel = path.match(/^\/admin\/commands\/(\d+)\/cancel$/);
    if (method === "POST" && cancel) {
      // Marks a command done without running it, so devices stop being handed it (a long job that never finishes
      // would otherwise start again at every launch).
      const changed = await env.DB.prepare("UPDATE commands SET done = ?, result = 'cancelled by admin' WHERE id = ? AND done IS NULL").bind(Date.now(), Number(cancel[1])).run();
      return json({ cancelled: changed.meta.changes });
    }
    if (method === "GET" && path === "/admin/commands")
      return json((await env.DB.prepare("SELECT * FROM commands ORDER BY id DESC LIMIT 100").all()).results);
    return json({ error: "not found" }, 404);
  }

  return notFound();
}

function notFound() {
  return new Response("Not found", { status: 404, headers: { "content-type": "text/plain" } });
}

/** A sign-in form like any other. Every attempt is refused after a pause, as a real one would. */
async function loginPage(failed) {
  if (failed) await new Promise((resolve) => setTimeout(resolve, 900 + Math.random() * 600));
  const html = `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex, nofollow"><title>Sign in</title>
<style>
  :root { color-scheme: light dark; --bg: #f4f5f7; --card: #fff; --text: #1d2129; --muted: #6b7280; --line: #d6d9de; --accent: #2f6fde; --error: #c0392b; }
  @media (prefers-color-scheme: dark) { :root { --bg: #15171a; --card: #1f2226; --text: #e6e8eb; --muted: #9aa1ab; --line: #343941; --accent: #5b8def; --error: #ef6f61; } }
  * { box-sizing: border-box; }
  body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: var(--bg); color: var(--text); font: 15px/1.4 system-ui, -apple-system, "Segoe UI", sans-serif; padding: 16px; }
  form { width: 100%; max-width: 340px; background: var(--card); border: 1px solid var(--line); border-radius: 10px; padding: 28px 24px; }
  h1 { font-size: 20px; font-weight: 600; margin: 0 0 20px; }
  label { display: block; font-size: 13px; color: var(--muted); margin: 14px 0 6px; }
  input { width: 100%; padding: 10px 12px; border: 1px solid var(--line); border-radius: 6px; background: transparent; color: inherit; font: inherit; }
  input:focus { outline: 2px solid var(--accent); outline-offset: -1px; border-color: transparent; }
  button { width: 100%; margin-top: 22px; padding: 10px; border: 0; border-radius: 6px; background: var(--accent); color: #fff; font: inherit; font-weight: 600; cursor: pointer; }
  .error { color: var(--error); font-size: 13px; margin: 0 0 4px; }
</style></head>
<body><form method="post" action="/login" autocomplete="on">
<h1>Sign in</h1>
${failed ? '<p class="error">Incorrect username or password.</p>' : ""}
<label for="u">Username</label><input id="u" name="username" autocomplete="username" required>
<label for="p">Password</label><input id="p" name="password" type="password" autocomplete="current-password" required>
<button type="submit">Sign in</button>
</form></body></html>`;
  return new Response(html, { status: failed ? 401 : 200, headers: { "content-type": "text/html; charset=utf-8", "x-robots-tag": "noindex" } });
}

// ---- Devices

/** The device id, if the request carries the device key; null otherwise. */
function deviceFrom(request, env) {
  if (!sameSecret(bearer(request), env.DEVICE_KEY)) return null;
  const id = request.headers.get("x-device-id") ?? "";
  return /^[A-Za-z0-9._-]{4,64}$/.test(id) ? id : null;
}

async function seen(env, device, request) {
  const now = Date.now();
  await env.DB.prepare(
    `INSERT INTO devices (id, name, platform, app_version, first_seen, last_seen) VALUES (?1, ?2, ?3, ?4, ?5, ?5)
     ON CONFLICT(id) DO UPDATE SET last_seen = ?5,
       name = COALESCE(?2, name), platform = COALESCE(?3, platform), app_version = COALESCE(?4, app_version)`)
    .bind(device, header(request, "x-device-name"), header(request, "x-device-platform"), header(request, "x-app-version"), now)
    .run();
}

// ---- Logs

/** Body: { lines: [{ at: ms, kind: "console", text: "..." }] }. */
async function addLogs(env, device, body) {
  const lines = Array.isArray(body?.lines) ? body.lines.slice(0, MAX_LINES) : [];
  const received = Date.now();
  const insert = env.DB.prepare("INSERT OR IGNORE INTO logs (device, at, received, kind, text) VALUES (?, ?, ?, ?, ?)");
  const batch = lines
    .filter((l) => typeof l?.text === "string")
    .map((l) => insert.bind(device, Number.isFinite(l.at) ? l.at : received, received, String(l.kind ?? "console").slice(0, 20), l.text.slice(0, MAX_LINE)));
  // D1 takes a batch in one round trip; very large ones are split.
  for (let i = 0; i < batch.length; i += 500) await env.DB.batch(batch.slice(i, i + 500));
  return json({ stored: batch.length });
}

/** ?device=&kind=&since=(ms or ISO)&until=&q=(text contains)&limit= ; newest last. */
async function readLogs(env, params) {
  const where = [];
  const values = [];
  const add = (sql, value) => { where.push(sql); values.push(value); };
  if (params.get("device")) add("device = ?", params.get("device"));
  if (params.get("kind")) add("kind = ?", params.get("kind"));
  if (params.get("since")) add("at >= ?", time(params.get("since")));
  if (params.get("until")) add("at <= ?", time(params.get("until")));
  if (params.get("q")) add("text LIKE ?", `%${params.get("q")}%`);
  const limit = Math.min(Number(params.get("limit")) || 500, 5000);
  const sql = `SELECT * FROM (SELECT * FROM logs ${where.length ? "WHERE " + where.join(" AND ") : ""} ORDER BY at DESC, id DESC LIMIT ${limit}) ORDER BY at, id`;
  return json((await env.DB.prepare(sql).bind(...values).all()).results);
}

function time(value) {
  return /^\d+$/.test(value) ? Number(value) : Date.parse(value);
}

// ---- Files: whole log files, crash reports

async function putFile(env, device, name, request) {
  if (!/^[A-Za-z0-9._-]{1,120}$/.test(name)) return json({ error: "bad file name" }, 400);
  const length = Number(request.headers.get("content-length") ?? 0);
  if (length > MAX_FILE) return json({ error: "too large" }, 413);
  const key = `${device}/${new Date().toISOString().replace(/[:.]/g, "-")}-${name}`;
  await env.FILES.put(key, request.body, { httpMetadata: { contentType: request.headers.get("content-type") ?? "application/octet-stream" } });
  return json({ stored: key });
}

async function listFiles(env, params) {
  const listed = await env.FILES.list({ prefix: params.get("device") ? params.get("device") + "/" : undefined, limit: 1000 });
  return json(listed.objects.map((o) => ({ key: o.key, size: o.size, uploaded: o.uploaded })).sort((a, b) => (a.uploaded < b.uploaded ? 1 : -1)));
}

async function getFile(env, key) {
  const object = await env.FILES.get(key);
  if (!object) return json({ error: "not found" }, 404);
  return new Response(object.body, { headers: { "content-type": object.httpMetadata?.contentType ?? "application/octet-stream" } });
}

// ---- Updates: the newest build of each app, which the app offers to install

/** Upload a build. Headers: x-build (a number that goes up with every build), x-version, x-notes. */
async function putRelease(env, platform, request) {
  const build = Number(request.headers.get("x-build"));
  if (!Number.isInteger(build) || build <= 0) return json({ error: "x-build needed" }, 400);
  const key = `releases/${platform}/${build}.${platform === "ios" ? "ipa" : "apk"}`;
  await env.FILES.put(key, request.body, { httpMetadata: { contentType: platform === "ios" ? "application/octet-stream" : "application/vnd.android.package-archive" } });
  const info = { build, hash: request.headers.get("x-hash") ?? "", version: request.headers.get("x-version") ?? "", notes: request.headers.get("x-notes") ?? "", key, uploaded: new Date().toISOString(),
    bundleId: request.headers.get("x-bundle-id") ?? "", title: request.headers.get("x-title") ?? "Libation" };
  await env.FILES.put(`releases/${platform}/${build}.json`, JSON.stringify(info), { httpMetadata: { contentType: "application/json" } });
  await env.FILES.put(`releases/${platform}.json`, JSON.stringify(info), { httpMetadata: { contentType: "application/json" } });
  return json(info);
}

// ---- Every build is kept, so a phone can go back to any of them; golden ones are known to work.

/** One build's details: what was saved when it was uploaded, or (builds from before that) what the file says. */
async function releaseInfo(env, platform, build) {
  const saved = await env.FILES.get(`releases/${platform}/${build}.json`);
  if (saved) return JSON.parse(await saved.text());
  const key = `releases/${platform}/${build}.${platform === "ios" ? "ipa" : "apk"}`;
  const head = await env.FILES.head(key);
  if (!head) return null;
  const newest = await latest(env, platform);
  return { build, hash: "", version: "", notes: "", key, uploaded: head.uploaded.toISOString(), bundleId: newest?.bundleId ?? "", title: newest?.title ?? "Libation" };
}

async function golden(env) {
  const object = await env.FILES.get("releases/golden.json");
  return object ? JSON.parse(await object.text()) : { ios: {}, android: {} };
}

/** Every kept build of a platform, newest first, with its golden note if it has one. */
async function listReleases(env, platform) {
  const listed = await env.FILES.list({ prefix: `releases/${platform}/`, limit: 1000 });
  const builds = listed.objects.map((o) => o.key.match(/\/(\d+)\.(ipa|apk)$/)).filter(Boolean).map((m) => Number(m[1])).sort((a, b) => b - a);
  const marks = (await golden(env))[platform] ?? {};
  const infos = await Promise.all(builds.map((b) => releaseInfo(env, platform, b)));
  return infos.filter(Boolean).map((info) => ({ ...info, golden: marks[info.build] ?? null }));
}

/** PUT /admin/golden?platform=ios&build=N&note=...  (DELETE to unmark). */
async function setGolden(env, url, remove) {
  const platform = url.searchParams.get("platform"), build = Number(url.searchParams.get("build"));
  if ((platform !== "ios" && platform !== "android") || !build) return json({ error: "platform and build needed" }, 400);
  if (!remove && !(await releaseInfo(env, platform, build))) return json({ error: "no such build" }, 404);
  const marks = await golden(env);
  marks[platform] ??= {};
  if (remove) delete marks[platform][build];
  else marks[platform][build] = url.searchParams.get("note") || "known good";
  await env.FILES.put("releases/golden.json", JSON.stringify(marks), { httpMetadata: { contentType: "application/json" } });
  return json(marks[platform]);
}

/** PUT /admin/release-info?platform=ios&build=N&hash=...&notes=...: fill in details of a build uploaded before they were kept. */
async function setReleaseInfo(env, url) {
  const platform = url.searchParams.get("platform"), build = Number(url.searchParams.get("build"));
  const info = (platform === "ios" || platform === "android") && build ? await releaseInfo(env, platform, build) : null;
  if (!info) return json({ error: "no such build" }, 404);
  for (const field of ["hash", "notes"]) if (url.searchParams.has(field)) info[field] = url.searchParams.get(field);
  await env.FILES.put(`releases/${platform}/${build}.json`, JSON.stringify(info), { httpMetadata: { contentType: "application/json" } });
  return json(info);
}

async function latest(env, platform) {
  const object = await env.FILES.get(`releases/${platform}.json`);
  return object ? JSON.parse(await object.text()) : null;
}

/** ?platform=ios|android&build=N: whether a newer build is waiting, and where to install it from. */
async function updateInfo(env, url) {
  const platform = url.searchParams.get("platform");
  if (platform !== "ios" && platform !== "android") return json({ error: "platform needed" }, 400);
  const info = await latest(env, platform);
  const current = Number(url.searchParams.get("build")) || 0;
  if (!info || info.build <= current) return json({ available: false });
  const installUrl = platform === "ios"
    ? `itms-services://?action=download-manifest&url=${encodeURIComponent(`${url.origin}/ota/${env.OTA_TOKEN}/manifest.plist`)}`
    : `${url.origin}/api/v1/update/android.apk`;
  return json({ available: true, build: info.build, hash: info.hash || null, version: info.version, notes: info.notes, installUrl });
}

/**
 * The newest build's file. Answers HEAD, and byte ranges (206), as iOS's installer and Android's download manager
 * fetch in parts and give up on a server that sends the whole file each time.
 */
async function releaseFile(env, platform, request, build = null) {
  const info = build ? await releaseInfo(env, platform, build) : await latest(env, platform);
  const head = info && await env.FILES.head(info.key);
  if (!head) return notFound();
  const type = head.httpMetadata?.contentType ?? "application/octet-stream";
  const size = head.size;
  const base = { "content-type": type, "accept-ranges": "bytes", "etag": head.httpEtag, "cache-control": "no-store" };
  if (request.method === "HEAD") return new Response(null, { headers: { ...base, "content-length": String(size) } });

  const wanted = (request.headers.get("range") ?? "").match(/^bytes=(\d*)-(\d*)$/);
  if (wanted && (wanted[1] || wanted[2])) {
    let start, end;
    if (wanted[1]) { start = Number(wanted[1]); end = wanted[2] ? Math.min(Number(wanted[2]), size - 1) : size - 1; }
    else { start = Math.max(0, size - Number(wanted[2])); end = size - 1; }
    if (start > end || start >= size)
      return new Response(null, { status: 416, headers: { ...base, "content-range": `bytes */${size}` } });
    const part = await env.FILES.get(info.key, { range: { offset: start, length: end - start + 1 } });
    return new Response(part.body, { status: 206, headers: { ...base, "content-length": String(end - start + 1), "content-range": `bytes ${start}-${end}/${size}` } });
  }
  const object = await env.FILES.get(info.key);
  return new Response(object.body, { headers: { ...base, "content-length": String(size) } });
}

/** What iOS reads to install the app over the air: where the .ipa is, and what it is. */
async function otaFile(env, url, name, request) {
  const parts = name.match(/^(manifest|app)(?:-(\d+))?\.(plist|ipa|apk)$/);
  const build = parts?.[2] ? Number(parts[2]) : null;
  if (parts?.[3] === "ipa") return releaseFile(env, "ios", request, build);
  if (parts?.[3] === "apk") return releaseFile(env, "android", request, build);
  if (name === "") return installPage(env, url);
  const info = build ? await releaseInfo(env, "ios", build) : await latest(env, "ios");
  if (!info) return notFound();
  const escape = (text) => String(text).replace(/&/g, "&amp;").replace(/</g, "&lt;");
  const plist = `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>items</key><array><dict>
<key>assets</key><array><dict><key>kind</key><string>software-package</string>
<key>url</key><string>${escape(`${url.origin}/ota/${env.OTA_TOKEN}/app-${info.build}.ipa`)}</string></dict></array>
<key>metadata</key><dict><key>bundle-identifier</key><string>${escape(info.bundleId)}</string>
<key>bundle-version</key><string>${escape(String(info.build))}</string><key>kind</key><string>software</string>
<key>title</key><string>${escape(info.title)}</string></dict>
</dict></array></dict></plist>`;
  return new Response(plist, { headers: { "content-type": "text/xml" } });
}

/**
 * Links to install the newest build, the golden ones (known to work) and the last few, so a phone can go back if a
 * build does not work: iOS through Apple's installer, Android as a download. Works in Safari when the app will not.
 */
async function installPage(env, url) {
  const base = `${url.origin}/ota/${env.OTA_TOKEN}`;
  const escape = (text) => String(text).replace(/&/g, "&amp;").replace(/</g, "&lt;");
  const link = (platform, build) => platform === "ios"
    ? `itms-services://?action=download-manifest&url=${encodeURIComponent(`${base}/manifest-${build}.plist`)}`
    : `${base}/app-${build}.apk`;
  const row = (platform, info, big) => `<p><a class="${big ? "big" : ""}" href="${link(platform, info.build)}">${big ? (platform === "ios" ? "Install newest on iPhone" : "Download newest for Android") : "Install " + escape(info.hash || "build " + info.build)}</a>`
    + `<br><small>${escape(info.hash || "build " + info.build)} · build ${info.build} · ${info.uploaded.slice(0, 16).replace("T", " ")} UTC${info.golden ? ` · <b>golden</b>: ${escape(info.golden)}` : ""}${info.notes ? " · " + escape(info.notes) : ""}</small></p>`;
  const section = async (platform, title) => {
    const all = await listReleases(env, platform);
    if (all.length === 0) return `<h2>${title}</h2><p>nothing published</p>`;
    const goldens = all.filter((r) => r.golden);
    const recent = all.slice(1, 6);
    return `<h2>${title}</h2>${row(platform, all[0], true)}`
      + (goldens.length ? `<h3>Golden (known to work)</h3>${goldens.map((r) => row(platform, r)).join("")}` : "")
      + (recent.length ? `<h3>Earlier builds</h3>${recent.map((r) => row(platform, r)).join("")}` : "");
  };
  const html = `<!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="robots" content="noindex"><title>Install</title>
<style>body{font:17px system-ui;margin:32px 16px;max-width:460px}a{display:inline-block;padding:8px 14px;border-radius:9px;background:#444;color:#fff;text-decoration:none}a.big{padding:12px 18px;background:#222}small{color:#777}h3{margin:22px 0 4px;font-size:15px;color:#555}</style>
${await section("ios", "iPhone")}${await section("android", "Android")}`;
  return new Response(html, { headers: { "content-type": "text/html; charset=utf-8", "cache-control": "no-store" } });
}

// ---- Commands

/** Body: { device: "id" or "*", command: "upload-files", args: {...} }. */
async function queueCommand(env, body) {
  if (typeof body?.device !== "string" || typeof body?.command !== "string") return json({ error: "device and command needed" }, 400);
  const result = await env.DB.prepare("INSERT INTO commands (device, command, args, created) VALUES (?, ?, ?, ?)")
    .bind(body.device, body.command, body.args === undefined ? null : JSON.stringify(body.args), Date.now()).run();
  return json({ id: result.meta.last_row_id });
}

/** Commands not yet done for this device. A command for every device ("*") is done once per device. */
async function deviceCommands(env, device) {
  const own = (await env.DB.prepare("SELECT id, command, args FROM commands WHERE device = ? AND done IS NULL ORDER BY id").bind(device).all()).results;
  const everyone = (await env.DB.prepare(
    `SELECT id, command, args FROM commands c WHERE device = '*' AND created > ?
       AND NOT EXISTS (SELECT 1 FROM logs WHERE device = ? AND kind = 'command-done' AND text = 'command ' || c.id)
     ORDER BY id`).bind(Date.now() - 7 * 86400000, device).all()).results;
  return json([...own, ...everyone].map((c) => ({ id: c.id, command: c.command, args: c.args ? JSON.parse(c.args) : null })));
}

async function commandDone(env, device, id, result) {
  const command = await env.DB.prepare("SELECT device FROM commands WHERE id = ?").bind(id).first();
  if (!command) return json({ error: "not found" }, 404);
  if (command.device === device)
    await env.DB.prepare("UPDATE commands SET done = ?, result = ? WHERE id = ?").bind(Date.now(), result.slice(0, MAX_LINE), id).run();
  else if (command.device === "*")
    await env.DB.prepare("INSERT INTO logs (device, at, received, kind, text) VALUES (?, ?, ?, 'command-done', ?)").bind(device, Date.now(), Date.now(), `command ${id}`).run();
  else return json({ error: "not yours" }, 403);
  return json({ ok: true });
}

// ---- Helpers

function bearer(request) {
  const value = request.headers.get("authorization") ?? "";
  return value.startsWith("Bearer ") ? value.slice(7) : "";
}

function header(request, name) {
  const value = request.headers.get(name);
  return value ? value.slice(0, 100) : null;
}

/** Compared in time that does not depend on where they differ. */
function sameSecret(given, expected) {
  if (!expected || typeof given !== "string" || given.length !== expected.length) return false;
  let difference = 0;
  for (let i = 0; i < given.length; i++) difference |= given.charCodeAt(i) ^ expected.charCodeAt(i);
  return difference === 0;
}

function json(value, status = 200) {
  return new Response(JSON.stringify(value), { status, headers: { "content-type": "application/json" } });
}
