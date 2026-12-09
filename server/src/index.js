// Pulse community stats: a tiny Cloudflare Worker in front of a D1 (SQLite) database.
//
//   POST /v1/report   one anonymous game-session summary (opt-in in the app)
//   GET  /v1/stats    how a game runs on PCs like yours
//   POST /v1/delete   removes everything sent by one install
//   POST /v1/feedback feedback and ideas from the Feedback button (read them with: npm run feedback)
//
// Privacy: the IP address is never read or stored, results only cover groups of at
// least MIN_GROUP different PCs, and the app only sends after the user says yes.

const MIN_GROUP = 3;
const VERDICTS = new Set(["smooth", "cpu", "gpu", "ram", "thermal", "network"]);

const json = (data, status = 200) =>
  new Response(JSON.stringify(data), {
    status,
    headers: { "content-type": "application/json", "cache-control": status === 200 ? "public, max-age=300" : "no-store" },
  });

const str = (v, max) => (typeof v === "string" ? v.trim().slice(0, max) : null);
const num = (v, lo, hi) => (typeof v === "number" && Number.isFinite(v) ? Math.min(hi, Math.max(lo, v)) : null);

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    try {
      if (request.method === "POST" && url.pathname === "/v1/report") return await report(request, env);
      if (request.method === "GET" && url.pathname === "/v1/stats") return await stats(url, env);
      if (request.method === "POST" && url.pathname === "/v1/delete") return await remove(request, env);
      if (request.method === "POST" && url.pathname === "/v1/feedback") return await feedback(request, env);
      if (url.pathname === "/") return json({ service: "pulse-community", ok: true });
      return json({ error: "not found" }, 404);
    } catch (e) {
      return json({ error: "server error" }, 500);
    }
  },
};

async function report(request, env) {
  if ((request.headers.get("content-length") ?? "0") > 4096) return json({ error: "too big" }, 413);
  let b;
  try { b = await request.json(); } catch { return json({ error: "bad json" }, 400); }

  const install = str(b.install_id, 64);
  const game = str(b.game, 120);
  if (!install || !/^[0-9a-f-]{16,64}$/i.test(install) || !game) return json({ error: "missing fields" }, 400);
  const minutes = num(b.minutes, 0, 1440);
  if (minutes === null || minutes < 3) return json({ error: "session too short" }, 400);
  const verdict = VERDICTS.has(b.verdict) ? b.verdict : null;
  // A game that used almost no CPU or GPU the whole time wasn't being played (e.g. Roblox's hidden tray copy).
  const cpuAvg = num(b.cpu_avg, 0, 100), gpuAvg = num(b.gpu_avg, 0, 100);
  if (cpuAvg !== null && gpuAvg !== null && cpuAvg < 2 && gpuAvg < 2) return new Response(null, { status: 204 });

  await env.DB.prepare(
    `INSERT INTO reports (install_id, day, os, cpu, gpu, ram_gb, vram_gb, game, game_name, minutes,
                          cpu_avg, gpu_avg, ram_peak, swap_avg, ping_avg, verdict, app_version)
     VALUES (?1, date('now'), ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16)
     ON CONFLICT (install_id, day, game) DO UPDATE SET
       minutes = minutes + excluded.minutes, cpu_avg = excluded.cpu_avg, gpu_avg = excluded.gpu_avg,
       ram_peak = max(ram_peak, excluded.ram_peak), swap_avg = excluded.swap_avg, ping_avg = excluded.ping_avg,
       verdict = excluded.verdict, app_version = excluded.app_version`
  ).bind(
    install, str(b.os, 80), str(b.cpu, 120), str(b.gpu, 120), num(b.ram_gb, 0, 4096), num(b.vram_gb, 0, 512),
    game, str(b.game_name, 120), minutes, num(b.cpu_avg, 0, 100), num(b.gpu_avg, 0, 100), num(b.ram_peak, 0, 100),
    num(b.swap_avg, 0, 1e6), num(b.ping_avg, 0, 10000), verdict, str(b.app_version, 20)
  ).run();
  return new Response(null, { status: 204 });
}

// Summary for one group of reports, or null if fewer than MIN_GROUP different PCs (privacy).
async function group(env, where, args) {
  const row = await env.DB.prepare(
    `SELECT COUNT(DISTINCT install_id) AS pcs, COUNT(*) AS sessions,
            ROUND(100.0 * SUM(verdict = 'smooth') / COUNT(*)) AS smooth_pct,
            ROUND(AVG(gpu_avg)) AS gpu_avg, ROUND(AVG(cpu_avg)) AS cpu_avg, ROUND(AVG(ping_avg)) AS ping_avg
     FROM reports WHERE ${where} AND day >= date('now', '-180 days')`
  ).bind(...args).first();
  if (!row || row.pcs < MIN_GROUP) return null;
  const issue = await env.DB.prepare(
    `SELECT verdict, COUNT(*) AS n FROM reports
     WHERE ${where} AND verdict IS NOT NULL AND verdict <> 'smooth' AND day >= date('now', '-180 days')
     GROUP BY verdict ORDER BY n DESC LIMIT 1`
  ).bind(...args).first();
  return { ...row, top_issue: issue?.verdict ?? null };
}

async function stats(url, env) {
  const game = str(url.searchParams.get("game"), 120);
  if (!game) return json({ error: "game required" }, 400);
  const gpu = str(url.searchParams.get("gpu"), 120);
  const ram = Number(url.searchParams.get("ram") ?? "0");
  const [sameGpu, sameRam, everyone] = await Promise.all([
    gpu ? group(env, "game = ?1 AND gpu = ?2", [game, gpu]) : null,
    ram > 0 ? group(env, "game = ?1 AND ram_gb BETWEEN ?2 AND ?3", [game, Math.floor(ram * 0.75), Math.ceil(ram * 1.25)]) : null,
    group(env, "game = ?1", [game]),
  ]);
  // Only a count, no data: lets the app say "1 of the 3 PCs needed" instead of a vague "not enough yet".
  const reported = await env.DB.prepare("SELECT COUNT(DISTINCT install_id) AS n FROM reports WHERE game = ?1 AND day >= date('now', '-180 days')")
    .bind(game).first();
  return json({ game, same_gpu: sameGpu, same_ram: sameRam, everyone, reported_pcs: reported?.n ?? 0, min_group: MIN_GROUP });
}

async function remove(request, env) {
  let b;
  try { b = await request.json(); } catch { return json({ error: "bad json" }, 400); }
  const install = str(b.install_id, 64);
  if (!install) return json({ error: "missing install_id" }, 400);
  const r = await env.DB.prepare("DELETE FROM reports WHERE install_id = ?1").bind(install).run();
  return json({ deleted: r.meta?.changes ?? 0 }, 200);
}

const KINDS = new Set(["idea", "bug", "other"]);

async function feedback(request, env) {
  if ((request.headers.get("content-length") ?? "0") > 8192) return json({ error: "too big" }, 413);
  let b;
  try { b = await request.json(); } catch { return json({ error: "bad json" }, 400); }
  const text = str(b.text, 2000);
  if (!text || text.length < 3) return json({ error: "empty" }, 400);
  const install = str(b.install_id, 64);
  const id = install && /^[0-9a-f-]{16,64}$/i.test(install) ? install : null;
  // simple flood guard: at most 10 messages per install per day
  if (id) {
    const n = await env.DB.prepare("SELECT COUNT(*) AS n FROM feedback WHERE install_id = ?1 AND day = date('now')").bind(id).first();
    if ((n?.n ?? 0) >= 10) return json({ error: "too many" }, 429);
  }
  await env.DB.prepare(
    "INSERT INTO feedback (day, kind, text, contact, os, app_version, install_id) VALUES (date('now'), ?1, ?2, ?3, ?4, ?5, ?6)"
  ).bind(KINDS.has(b.kind) ? b.kind : "other", text, str(b.contact, 120) || null, str(b.os, 80), str(b.app_version, 20), id).run();
  return new Response(null, { status: 204 });
}
