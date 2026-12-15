// Zeus Proxy license server (Cloudflare Worker + D1).
//
// Records: the D1 table `codes` (schema.sql): one row per activation code, with the user name and
// the PC (hashed id) it is bound to once activated.
//
// Every answer to the app is signed (ECDSA P-256 / SHA-256) over "ok|username|machine|nonce|time",
// so a fake server cannot unlock the app. The private key is the SIGNING_KEY secret (JWK); the app
// carries only the public key. Admin calls need the ADMIN_TOKEN secret.

import ADMIN_PAGE from "./admin.html";

const CODE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I
const CODE_PATTERN = /^ZEUS(-[A-Z2-9]{4}){4}$/;
const NAME_PATTERN = /^[A-Za-z0-9_]{3,16}$/;
const MACHINE_PATTERN = /^[a-f0-9]{64}$/;
const NONCE_PATTERN = /^[A-Za-z0-9]{16,64}$/;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    try {
      if (request.method === "GET" && (url.pathname === "/" || url.pathname === "/admin")) {
        return new Response(ADMIN_PAGE, { headers: { "content-type": "text/html; charset=utf-8", "cache-control": "no-store" } });
      }
      if (request.method === "GET" && url.pathname === "/health") return json({ ok: true });
      if (request.method !== "POST") return json({ ok: false, error: "not_found" }, 404);
      const body = await readBody(request, url.pathname === "/api/vends/upload" ? 262144 : 4096);
      switch (url.pathname) {
        case "/api/vends/upload": return json(await uploadVends(env, body));
        case "/api/vends/find": return json(await findVends(env, body));
        case "/api/activate": return await signed(env, body, await activate(env, body));
        case "/api/login": return await signed(env, body, await login(env, body));
        case "/api/admin/create": return await admin(env, request, () => createCodes(env, body));
        case "/api/admin/list": return await admin(env, request, () => listCodes(env));
        case "/api/admin/revoke": return await admin(env, request, () => setRevoked(env, body, true));
        case "/api/admin/restore": return await admin(env, request, () => setRevoked(env, body, false));
        case "/api/admin/reset": return await admin(env, request, () => resetCode(env, body));
        case "/api/admin/delete": return await admin(env, request, () => deleteCode(env, body));
        case "/api/admin/note": return await admin(env, request, () => setNote(env, body));
        default: return json({ ok: false, error: "not_found" }, 404);
      }
    } catch (error) {
      return json({ ok: false, error: "server_error" }, 500);
    }
  },
};

// ------------------------------------------------------------------ app calls

async function activate(env, body) {
  const code = String(body.code || "").trim().toUpperCase();
  const username = String(body.username || "").trim();
  const machine = String(body.machine || "");
  if (!CODE_PATTERN.test(code)) return { ok: false, error: "invalid_code" };
  if (!NAME_PATTERN.test(username)) return { ok: false, error: "invalid_username" };
  if (!MACHINE_PATTERN.test(machine)) return { ok: false, error: "invalid_request" };
  const record = await findCode(env, code);
  if (!record) return { ok: false, error: "invalid_code" };
  if (record.revoked) return { ok: false, error: "revoked" };
  if (record.machine) {
    // The same PC activating again with the same name is harmless (e.g. a reinstalled app).
    if (record.machine === machine && record.username.toLowerCase() === username.toLowerCase())
      return { ok: true, username: record.username, machine };
    return { ok: false, error: record.machine === machine ? "code_used" : "machine_mismatch" };
  }
  const now = new Date().toISOString();
  let changes;
  try {
    // Only an unused code is taken; of two PCs racing for one code, exactly one wins.
    const result = await env.DB.prepare("UPDATE codes SET username = ?1, machine = ?2, activated_at = ?3, last_login_at = ?3 WHERE code = ?4 AND machine = '' AND revoked = 0")
      .bind(username, machine, now, code).run();
    changes = result.meta.changes;
  } catch (error) {
    if (String(error).includes("UNIQUE")) return { ok: false, error: "username_taken" };
    throw error;
  }
  if (changes !== 1) return { ok: false, error: "code_used" };
  return { ok: true, username, machine };
}

async function login(env, body) {
  const username = String(body.username || "").trim();
  const machine = String(body.machine || "");
  if (!NAME_PATTERN.test(username)) return { ok: false, error: "unknown_user" };
  if (!MACHINE_PATTERN.test(machine)) return { ok: false, error: "invalid_request" };
  const record = await env.DB.prepare("SELECT * FROM codes WHERE username = ?1").bind(username).first();
  if (!record || !record.machine) return { ok: false, error: "unknown_user" };
  if (record.revoked) return { ok: false, error: "revoked" };
  if (record.machine !== machine) return { ok: false, error: "machine_mismatch" };
  await env.DB.prepare("UPDATE codes SET last_login_at = ?1 WHERE code = ?2").bind(new Date().toISOString(), record.code).run();
  return { ok: true, username: record.username, machine };
}

async function signed(env, body, result) {
  const nonce = String(body.nonce || "");
  if (!NONCE_PATTERN.test(nonce)) return json({ ok: false, error: "invalid_request" }, 400);
  const time = Math.floor(Date.now() / 1000);
  const answer = { ok: !!result.ok, error: result.error || "", username: result.username || "", machine: result.machine || "", nonce, time };
  if (answer.ok) {
    const key = await signingKey(env);
    const message = new TextEncoder().encode(["ok", answer.username, answer.machine, nonce, time].join("|"));
    const signature = await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key, message);
    answer.sig = base64(new Uint8Array(signature));
  }
  return json(answer);
}

let cachedKey = null;
async function signingKey(env) {
  if (!cachedKey) cachedKey = await crypto.subtle.importKey("jwk", JSON.parse(env.SIGNING_KEY), { name: "ECDSA", namedCurve: "P-256" }, false, ["sign"]);
  return cachedKey;
}

// ------------------------------------------------------------------ vend network (/find)

const WORLD_PATTERN = /^[A-Z0-9]{1,24}$/;
const VEND_MAX_AGE = 14 * 24 * 3600; // older reports are not shown (seconds)

/** True for an activated, not revoked license on this PC: only Zeus users can report or search. */
async function licensed(env, body) {
  const username = String(body.username || "").trim(), machine = String(body.machine || "");
  if (!NAME_PATTERN.test(username) || !MACHINE_PATTERN.test(machine)) return null;
  const row = await env.DB.prepare("SELECT username FROM codes WHERE username = ?1 AND machine = ?2 AND revoked = 0").bind(username, machine).first();
  return row ? row.username : null;
}

/** The vends of one world as a user just saw it: the world's old rows are replaced. */
async function uploadVends(env, body) {
  const user = await licensed(env, body);
  if (!user) return { ok: false, error: "unauthorized" };
  const world = String(body.world || "").toUpperCase();
  if (!WORLD_PATTERN.test(world) || !Array.isArray(body.vends) || body.vends.length > 3000) return { ok: false, error: "invalid_request" };
  const now = Math.floor(Date.now() / 1000);
  const rows = [];
  for (const v of body.vends) {
    if (!Array.isArray(v) || v.length !== 4) return { ok: false, error: "invalid_request" };
    const [x, y, item, price] = v.map(n => Number(n));
    if (![x, y, item, price].every(Number.isInteger) || x < 0 || y < 0 || x > 1000 || y > 1000 || item <= 0 || item > 100000 || price === 0 || Math.abs(price) > 1000000)
      return { ok: false, error: "invalid_request" };
    rows.push(env.DB.prepare("INSERT OR REPLACE INTO vends (world, x, y, item, price, seen, by) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)").bind(world, x, y, item, price, now, user));
  }
  await env.DB.batch([env.DB.prepare("DELETE FROM vends WHERE world = ?1").bind(world), ...rows]);
  return { ok: true, count: rows.length };
}

/** Where an item is sold, cheapest first (price > 0: World Locks each; price < 0: that many per World Lock). */
async function findVends(env, body) {
  if (!(await licensed(env, body))) return { ok: false, error: "unauthorized" };
  const item = Number(body.item);
  if (!Number.isInteger(item) || item <= 0 || item > 100000) return { ok: false, error: "invalid_request" };
  const since = Math.floor(Date.now() / 1000) - VEND_MAX_AGE;
  // cheap (default): lowest price per item first; expensive: highest first; recent: newest reports first.
  const cost = "CASE WHEN price > 0 THEN price * 1.0 ELSE 1.0 / -price END";
  const order = body.sort === "recent" ? `seen DESC, ${cost} ASC` : body.sort === "expensive" ? `${cost} DESC, seen DESC` : `${cost} ASC, seen DESC`;
  const { results } = await env.DB.prepare(
    `SELECT world, x, y, price, seen FROM vends WHERE item = ?1 AND seen >= ?2 ORDER BY ${order} LIMIT 200`).bind(item, since).all();
  return { ok: true, vends: results.map(r => [r.world, r.x, r.y, r.price, r.seen]) };
}

// ------------------------------------------------------------------ admin calls

async function admin(env, request, action) {
  const token = (request.headers.get("authorization") || "").replace(/^Bearer\s+/i, "");
  if (!env.ADMIN_TOKEN || !(await sameText(token, env.ADMIN_TOKEN))) return json({ ok: false, error: "unauthorized" }, 401);
  return json(await action());
}

async function createCodes(env, body) {
  const count = Math.min(Math.max(parseInt(body.count, 10) || 1, 1), 50);
  const note = String(body.note || "").slice(0, 60);
  const codes = [];
  while (codes.length < count) {
    const code = newCode();
    const result = await env.DB.prepare("INSERT OR IGNORE INTO codes (code, note, created_at) VALUES (?1, ?2, ?3)").bind(code, note, new Date().toISOString()).run();
    if (result.meta.changes === 1) codes.push(code);
  }
  return { ok: true, codes };
}

async function listCodes(env) {
  const { results } = await env.DB.prepare("SELECT * FROM codes ORDER BY created_at DESC").all();
  return { ok: true, codes: results.map(r => ({ ...view(r), machine: r.machine ? r.machine.slice(0, 8) : "" })) };
}

async function setRevoked(env, body, revoked) {
  const result = await env.DB.prepare("UPDATE codes SET revoked = ?1 WHERE code = ?2").bind(revoked ? 1 : 0, String(body.code || "").toUpperCase()).run();
  return result.meta.changes === 1 ? { ok: true } : { ok: false, error: "invalid_code" };
}

/** Frees the code from its PC and user name: it can be activated again (e.g. a friend's new PC). */
async function resetCode(env, body) {
  const result = await env.DB.prepare("UPDATE codes SET username = NULL, machine = '', activated_at = '', last_login_at = '' WHERE code = ?1")
    .bind(String(body.code || "").toUpperCase()).run();
  return result.meta.changes === 1 ? { ok: true } : { ok: false, error: "invalid_code" };
}

async function deleteCode(env, body) {
  const result = await env.DB.prepare("DELETE FROM codes WHERE code = ?1").bind(String(body.code || "").toUpperCase()).run();
  return result.meta.changes === 1 ? { ok: true } : { ok: false, error: "invalid_code" };
}

async function setNote(env, body) {
  const result = await env.DB.prepare("UPDATE codes SET note = ?1 WHERE code = ?2").bind(String(body.note || "").slice(0, 60), String(body.code || "").toUpperCase()).run();
  return result.meta.changes === 1 ? { ok: true } : { ok: false, error: "invalid_code" };
}

async function findCode(env, code) {
  const row = await env.DB.prepare("SELECT * FROM codes WHERE code = ?1").bind(code).first();
  return row ? view(row) : null;
}

function view(row) {
  return { code: row.code, note: row.note, createdAt: row.created_at, username: row.username || "", machine: row.machine || "",
    activatedAt: row.activated_at, lastLoginAt: row.last_login_at, revoked: !!row.revoked };
}

// ------------------------------------------------------------------ helpers

function newCode() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  let text = "ZEUS";
  for (let i = 0; i < 16; i++) {
    if (i % 4 === 0) text += "-";
    text += CODE_ALPHABET[bytes[i] % CODE_ALPHABET.length];
  }
  return text;
}

async function readBody(request, limit = 4096) {
  const text = await request.text();
  if (text.length > limit) return {};
  try { return JSON.parse(text) || {}; } catch { return {}; }
}

async function sameText(a, b) {
  const [x, y] = await Promise.all([a, b].map(v => crypto.subtle.digest("SHA-256", new TextEncoder().encode(v))));
  const p = new Uint8Array(x), q = new Uint8Array(y);
  let diff = 0;
  for (let i = 0; i < p.length; i++) diff |= p[i] ^ q[i];
  return diff === 0;
}

function base64(bytes) {
  let text = "";
  for (const b of bytes) text += String.fromCharCode(b);
  return btoa(text);
}

function json(value, status = 200) {
  return new Response(JSON.stringify(value), { status, headers: { "content-type": "application/json; charset=utf-8", "cache-control": "no-store" } });
}
