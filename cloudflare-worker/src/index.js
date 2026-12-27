import { DurableObject } from "cloudflare:workers";

const STALE_FINISHED_TTL_MS = 7 * 24 * 60 * 60 * 1000; // Clean unpurged printed/failed metadata after 7 days
const MAX_LONG_POLL_MS = 25000;

function jsonResponse(body, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "Content-Type": "application/json; charset=utf-8",
      "Cache-Control": "no-store",
      ...extraHeaders,
    },
  });
}

function sanitizeFilename(raw) {
  if (!raw) return "unnamed";
  // Strip any directory components and Windows-forbidden filename characters
  const base = raw.replace(/\\/g, "/").split("/").pop() || "unnamed";
  const cleaned = base.replace(/[<>:"/\\|?*\x00-\x1F]/g, "_").trim();
  return cleaned || "unnamed";
}

function decodeHeaderValue(val, fallback = "") {
  if (!val) return fallback;
  try {
    return decodeURIComponent(val);
  } catch {
    return val;
  }
}

async function verifyBearerToken(request, expectedToken) {
  if (!expectedToken || typeof expectedToken !== "string" || expectedToken.length < 8) {
    return { ok: false, status: 500, error: "Server API_TOKEN secret is not configured (minimum 8 chars)." };
  }

  const auth = request.headers.get("Authorization") || "";
  const prefix = "Bearer ";
  if (!auth.startsWith(prefix)) {
    return { ok: false, status: 401, error: "Missing Bearer token." };
  }

  const provided = auth.slice(prefix.length).trim();
  const encoder = new TextEncoder();
  const [providedHash, expectedHash] = await Promise.all([
    crypto.subtle.digest("SHA-256", encoder.encode(provided)),
    crypto.subtle.digest("SHA-256", encoder.encode(expectedToken.trim())),
  ]);

  const match = crypto.subtle.timingSafeEqual(providedHash, expectedHash);
  if (!match) {
    return { ok: false, status: 403, error: "Invalid Bearer token." };
  }
  return { ok: true };
}

function getQueueStub(env) {
  const id = env.PRINT_QUEUE.idFromName("global-print-queue");
  return env.PRINT_QUEUE.get(id);
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const path = url.pathname;

    // Neutral root endpoint (no sensitive info exposed)
    if (path === "/" && request.method === "GET") {
      return jsonResponse({ ok: true, service: "print-sync-relay" });
    }

    // All /api/* routes require valid Bearer token
    if (!path.startsWith("/api/")) {
      return jsonResponse({ ok: false, error: "Not found" }, 404);
    }

    const authCheck = await verifyBearerToken(request, env.API_TOKEN);
    if (!authCheck.ok) {
      return jsonResponse({ ok: false, error: authCheck.error }, authCheck.status);
    }

    const stub = getQueueStub(env);

    // 1. Health / Connection Check
    if (path === "/api/health" && request.method === "GET") {
      return stub.fetch("https://do/health");
    }

    // 2. Real-time Outbound WebSocket: GET /api/ws?role=pc|usarm
    if (path === "/api/ws" && request.method === "GET") {
      if ((request.headers.get("Upgrade") || "").toLowerCase() !== "websocket") {
        return jsonResponse({ ok: false, error: "Expected Upgrade: websocket" }, 426);
      }
      return stub.fetch(request);
    }

    // 3. Corporate-Proxy-Safe HTTPS Long-Poll: GET /api/poll?role=pc|usarm&timeout=25&exclude=id1,id2
    if (path === "/api/poll" && request.method === "GET") {
      return stub.fetch(request);
    }

    // 4. List Jobs: GET /api/jobs?status=pending
    if (path === "/api/jobs" && request.method === "GET") {
      return stub.fetch(request);
    }

    // 5. Upload New File from USARM -> R2 + Notify Windows PC: POST /api/jobs
    if (path === "/api/jobs" && request.method === "POST") {
      const rawName = decodeHeaderValue(request.headers.get("X-File-Name"), "document.pdf");
      const filename = sanitizeFilename(rawName);
      const relPath = decodeHeaderValue(request.headers.get("X-Rel-Path"), filename);
      const sha256 = (request.headers.get("X-File-Sha256") || "").trim().toLowerCase();
      const clientJobId = (request.headers.get("X-Job-Id") || "").trim();

      if (!/^[a-f0-9]{64}$/.test(sha256)) {
        return jsonResponse({ ok: false, error: "Missing or invalid X-File-Sha256 header." }, 400);
      }
      if (!request.body) {
        return jsonResponse({ ok: false, error: "Empty request body." }, 400);
      }

      const jobId = clientJobId && /^[a-zA-Z0-9_-]{8,80}$/.test(clientJobId)
        ? clientJobId
        : crypto.randomUUID();
      const r2Key = `jobs/${jobId}/${filename}`;

      const r2Obj = await env.PRINT_BUCKET.put(r2Key, request.body, {
        httpMetadata: { contentType: "application/octet-stream" },
        customMetadata: { filename, relPath, sha256, jobId },
      });

      if (!r2Obj || r2Obj.size === 0) {
        await env.PRINT_BUCKET.delete(r2Key);
        return jsonResponse({ ok: false, error: "Uploaded file is empty (0 bytes)." }, 400);
      }

      const registerRes = await stub.fetch("https://do/jobs", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          id: jobId,
          filename,
          rel_path: relPath,
          size: r2Obj.size,
          sha256,
          r2_key: r2Key,
        }),
      });

      const regData = await registerRes.json();
      if (regData.previous_r2_key && regData.previous_r2_key !== r2Key) {
        await env.PRINT_BUCKET.delete(regData.previous_r2_key);
      }
      return jsonResponse({ ok: true, job: regData.job }, 201);
    }

    // Match /api/jobs/:id, /api/jobs/:id/download, /api/jobs/:id/ack
    const jobMatch = path.match(/^\/api\/jobs\/([a-zA-Z0-9_-]{8,80})(?:\/(download|ack))?$/);
    if (jobMatch) {
      const jobId = jobMatch[1];
      const action = jobMatch[2] || "";

      // 6. Download File from R2 to Windows PC: GET /api/jobs/:id/download
      if (action === "download" && request.method === "GET") {
        const metaRes = await stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}`);
        if (!metaRes.ok) {
          return metaRes;
        }
        const { job } = await metaRes.json();
        const obj = await env.PRINT_BUCKET.get(job.r2_key);
        if (!obj) {
          return jsonResponse({ ok: false, error: "File payload not found in R2." }, 404);
        }

        const headers = new Headers();
        headers.set("Content-Type", "application/octet-stream");
        headers.set("Content-Length", String(obj.size));
        headers.set("X-File-Sha256", job.sha256);
        headers.set("X-File-Name", encodeURIComponent(job.filename));
        headers.set("X-Job-Id", job.id);
        headers.set("Cache-Control", "no-store");
        return new Response(obj.body, { status: 200, headers });
      }

      // 7. Windows PC Post-Print ACK -> Auto-delete from R2 + Notify USARM: POST /api/jobs/:id/ack
      if (action === "ack" && request.method === "POST") {
        let payload = {};
        try {
          payload = await request.json();
        } catch {
          return jsonResponse({ ok: false, error: "Invalid JSON body." }, 400);
        }

        const status = payload.status;
        if (status !== "printed" && status !== "failed") {
          return jsonResponse({ ok: false, error: "status must be 'printed' or 'failed'." }, 400);
        }

        const ackRes = await stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}/ack`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            status,
            error: typeof payload.error === "string" ? payload.error.slice(0, 500) : "",
          }),
        });
        if (!ackRes.ok) {
          return ackRes;
        }

        const ackData = await ackRes.json();
        if (ackData.job && ackData.job.r2_key) {
          await env.PRINT_BUCKET.delete(ackData.job.r2_key);
        }
        return jsonResponse({ ok: true, r2_deleted: true, job: ackData.job });
      }

      // 8. USARM Final Purge after deleting local Syncthing file: DELETE /api/jobs/:id
      if (action === "" && request.method === "DELETE") {
        const delRes = await stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}`, {
          method: "DELETE",
        });
        if (!delRes.ok) {
          return delRes;
        }
        const delData = await delRes.json();
        if (delData.job && delData.job.r2_key) {
          await env.PRINT_BUCKET.delete(delData.job.r2_key);
        }
        return jsonResponse({ ok: true, deleted: true, id: jobId });
      }

      // 9. Get single job metadata: GET /api/jobs/:id
      if (action === "" && request.method === "GET") {
        return stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}`);
      }
    }

    return jsonResponse({ ok: false, error: "Route not found." }, 404);
  },
};

export class PrintQueueDO extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;
    this.pollWaiters = new Set();

    this.ctx.blockConcurrencyWhile(async () => {
      this.sql.exec(`
        CREATE TABLE IF NOT EXISTS jobs (
          id TEXT PRIMARY KEY,
          filename TEXT NOT NULL,
          rel_path TEXT NOT NULL,
          size INTEGER NOT NULL,
          sha256 TEXT NOT NULL,
          r2_key TEXT NOT NULL,
          status TEXT NOT NULL,
          error TEXT NOT NULL DEFAULT '',
          r2_deleted INTEGER NOT NULL DEFAULT 0,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_jobs_status_created
          ON jobs(status, created_at);
      `);
    });
  }

  _cleanupStaleFinished() {
    const cutoff = Date.now() - STALE_FINISHED_TTL_MS;
    this.sql.exec(
      `DELETE FROM jobs WHERE status IN ('printed', 'failed') AND updated_at < ?`,
      cutoff
    );
  }

  _rowToJob(row) {
    if (!row) return null;
    return {
      id: row.id,
      filename: row.filename,
      rel_path: row.rel_path,
      size: Number(row.size),
      sha256: row.sha256,
      r2_key: row.r2_key,
      status: row.status,
      error: row.error || "",
      r2_deleted: Boolean(row.r2_deleted),
      created_at: Number(row.created_at),
      updated_at: Number(row.updated_at),
    };
  }

  _queryJobsByStatuses(statuses) {
    if (!statuses || statuses.length === 0 || statuses.includes("all")) {
      const rows = this.sql.exec(`SELECT * FROM jobs ORDER BY created_at ASC`).toArray();
      return rows.map((r) => this._rowToJob(r));
    }
    const placeholders = statuses.map(() => "?").join(", ");
    const rows = this.sql
      .exec(`SELECT * FROM jobs WHERE status IN (${placeholders}) ORDER BY created_at ASC`, ...statuses)
      .toArray();
    return rows.map((r) => this._rowToJob(r));
  }

  _getJob(id) {
    const rows = this.sql.exec(`SELECT * FROM jobs WHERE id = ? LIMIT 1`, id).toArray();
    return rows.length > 0 ? this._rowToJob(rows[0]) : null;
  }

  _notifyRole(role, payload) {
    const message = JSON.stringify(payload);
    for (const ws of this.ctx.getWebSockets(role)) {
      try {
        ws.send(message);
      } catch {
        try {
          ws.close(1011, "Send failed");
        } catch {}
      }
    }

    for (const waiter of Array.from(this.pollWaiters)) {
      if (waiter.role === role) {
        waiter.wake();
      }
    }
  }

  _getActionableJobsForRole(role, excludeSet) {
    const targetStatuses = role === "usarm" ? ["printed", "failed"] : ["pending"];
    return this._queryJobsByStatuses(targetStatuses).filter((j) => !excludeSet.has(j.id));
  }

  async fetch(request) {
    const url = new URL(request.url);
    const path = url.pathname;

    this._cleanupStaleFinished();

    // WebSocket Upgrade
    if (path === "/api/ws") {
      const role = url.searchParams.get("role") === "usarm" ? "usarm" : "pc";
      const pair = new WebSocketPair();
      const [client, server] = Object.values(pair);
      this.ctx.acceptWebSocket(server, [role]);
      server.send(JSON.stringify({ type: "connected", role, ts: Date.now() }));
      return new Response(null, { status: 101, webSocket: client });
    }

    // HTTPS Long-Poll Fallback
    if (path === "/api/poll") {
      const role = url.searchParams.get("role") === "usarm" ? "usarm" : "pc";
      const rawTimeout = parseInt(url.searchParams.get("timeout") || "25", 10);
      const timeoutMs = Math.min(Math.max((isNaN(rawTimeout) ? 25 : rawTimeout) * 1000, 1000), MAX_LONG_POLL_MS);
      const excludeParam = url.searchParams.get("exclude") || "";
      const excludeSet = new Set(excludeParam.split(",").map((s) => s.trim()).filter(Boolean));

      const immediate = this._getActionableJobsForRole(role, excludeSet);
      if (immediate.length > 0) {
        return jsonResponse({ ok: true, jobs: immediate });
      }

      await new Promise((resolve) => {
        const waiter = {
          role,
          wake: () => {
            clearTimeout(timer);
            this.pollWaiters.delete(waiter);
            resolve();
          },
        };
        const timer = setTimeout(() => {
          this.pollWaiters.delete(waiter);
          resolve();
        }, timeoutMs);
        this.pollWaiters.add(waiter);
      });

      const jobs = this._getActionableJobsForRole(role, excludeSet);
      return jsonResponse({ ok: true, jobs });
    }

    // Health summary
    if (path === "/health") {
      const rows = this.sql
        .exec(`SELECT status, COUNT(*) AS cnt FROM jobs GROUP BY status`)
        .toArray();
      const counts = { pending: 0, printed: 0, failed: 0 };
      for (const r of rows) {
        counts[r.status] = Number(r.cnt);
      }
      return jsonResponse({
        ok: true,
        service: "win-auto-printer-sync",
        counts,
        connected_pc_sockets: this.ctx.getWebSockets("pc").length,
        connected_usarm_sockets: this.ctx.getWebSockets("usarm").length,
      });
    }

    // List jobs
    if (path === "/api/jobs" && request.method === "GET") {
      const statusParam = (url.searchParams.get("status") || "pending").trim();
      const statuses = statusParam
        .split(",")
        .map((s) => s.trim())
        .filter(Boolean);
      const jobs = this._queryJobsByStatuses(statuses);
      return jsonResponse({ ok: true, jobs });
    }

    // Create / upsert job
    if (path === "/jobs" && request.method === "POST") {
      const body = await request.json();
      const existing = this._getJob(body.id);
      const now = Date.now();

      this.sql.exec(
        `INSERT INTO jobs (id, filename, rel_path, size, sha256, r2_key, status, error, r2_deleted, created_at, updated_at)
         VALUES (?, ?, ?, ?, ?, ?, 'pending', '', 0, ?, ?)
         ON CONFLICT(id) DO UPDATE SET
           filename = excluded.filename,
           rel_path = excluded.rel_path,
           size = excluded.size,
           sha256 = excluded.sha256,
           r2_key = excluded.r2_key,
           status = 'pending',
           error = '',
           r2_deleted = 0,
           updated_at = excluded.updated_at`,
        body.id,
        body.filename,
        body.rel_path,
        body.size,
        body.sha256,
        body.r2_key,
        existing ? existing.created_at : now,
        now
      );

      const job = this._getJob(body.id);
      this._notifyRole("pc", { type: "job_created", job });
      return jsonResponse({
        ok: true,
        job,
        previous_r2_key: existing ? existing.r2_key : null,
      });
    }

    // Match /jobs/:id and /jobs/:id/ack
    const match = path.match(/^\/jobs\/([a-zA-Z0-9_-]{8,80})(?:\/(ack))?$/);
    if (match) {
      const jobId = match[1];
      const sub = match[2] || "";
      const existing = this._getJob(jobId);

      if (!existing) {
        return jsonResponse({ ok: false, error: "Job not found." }, 404);
      }

      if (sub === "" && request.method === "GET") {
        return jsonResponse({ ok: true, job: existing });
      }

      if (sub === "ack" && request.method === "POST") {
        const body = await request.json();
        const now = Date.now();
        this.sql.exec(
          `UPDATE jobs
           SET status = ?, error = ?, r2_deleted = 1, updated_at = ?
           WHERE id = ?`,
          body.status,
          body.error || "",
          now,
          jobId
        );
        const updated = this._getJob(jobId);
        this._notifyRole("usarm", { type: "job_updated", job: updated });
        return jsonResponse({ ok: true, job: updated });
      }

      if (sub === "" && request.method === "DELETE") {
        this.sql.exec(`DELETE FROM jobs WHERE id = ?`, jobId);
        return jsonResponse({ ok: true, job: existing });
      }
    }

    return jsonResponse({ ok: false, error: "DO route not found" }, 404);
  }

  async webSocketMessage(ws, message) {
    const text = typeof message === "string" ? message : "";
    if (text === "ping" || text.includes('"ping"')) {
      ws.send(JSON.stringify({ type: "pong", ts: Date.now() }));
    }
  }

  async webSocketClose(ws, code, reason) {
    try {
      ws.close(code, reason || "Closed");
    } catch {}
  }

  async webSocketError(ws) {
    try {
      ws.close(1011, "WebSocket error");
    } catch {}
  }
}
