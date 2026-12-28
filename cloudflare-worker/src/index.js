import { DurableObject } from "cloudflare:workers";

const STALE_FINISHED_TTL_MS = 7 * 24 * 60 * 60 * 1000; // Clean unpurged printed/failed metadata after 7 days
const MAX_LONG_POLL_MS = 25000;
const SQLITE_CHUNK_SIZE = 1024 * 1024; // 1 MiB per SQLite BLOB row (well below 2 MiB DO SQLite value limit)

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

async function streamBodyIntoDoSqlite(stub, jobId, readableStream) {
  const reader = readableStream.getReader();
  let chunkIndex = 0;
  let totalBytes = 0;
  let pending = new Uint8Array(SQLITE_CHUNK_SIZE);
  let offset = 0;

  // Clear any prior chunks for idempotent re-upload of same jobId
  await stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}/chunks`, { method: "DELETE" });

  while (true) {
    const { done, value } = await reader.read();
    if (value && value.byteLength > 0) {
      let srcOffset = 0;
      while (srcOffset < value.byteLength) {
        const space = SQLITE_CHUNK_SIZE - offset;
        const toCopy = Math.min(space, value.byteLength - srcOffset);
        pending.set(value.subarray(srcOffset, srcOffset + toCopy), offset);
        offset += toCopy;
        srcOffset += toCopy;
        totalBytes += toCopy;

        if (offset === SQLITE_CHUNK_SIZE) {
          const putRes = await stub.fetch(
            `https://do/jobs/${encodeURIComponent(jobId)}/chunks/${chunkIndex}`,
            { method: "PUT", body: pending }
          );
          if (!putRes.ok) {
            throw new Error(`Failed storing chunk ${chunkIndex}: HTTP ${putRes.status}`);
          }
          chunkIndex++;
          offset = 0;
        }
      }
    }

    if (done) {
      if (offset > 0) {
        const finalSlice = pending.subarray(0, offset);
        const putRes = await stub.fetch(
          `https://do/jobs/${encodeURIComponent(jobId)}/chunks/${chunkIndex}`,
          { method: "PUT", body: finalSlice }
        );
        if (!putRes.ok) {
          throw new Error(`Failed storing final chunk ${chunkIndex}: HTTP ${putRes.status}`);
        }
      }
      break;
    }
  }

  return totalBytes;
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const path = url.pathname;

    if (path === "/" && request.method === "GET") {
      return jsonResponse({ ok: true, service: "print-sync-relay" });
    }

    if (!path.startsWith("/api/")) {
      return jsonResponse({ ok: false, error: "Not found" }, 404);
    }

    const authCheck = await verifyBearerToken(request, env.API_TOKEN);
    if (!authCheck.ok) {
      return jsonResponse({ ok: false, error: authCheck.error }, authCheck.status);
    }

    const stub = getQueueStub(env);
    const hasR2 = Boolean(env.PRINT_BUCKET);

    // 1. Health / Connection Check
    if (path === "/api/health" && request.method === "GET") {
      return stub.fetch(`https://do/health?storage=${hasR2 ? "r2" : "do-sqlite"}`);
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

    // 5. Upload New File from USARM -> R2 (or DO SQLite fallback) + Notify Windows PC: POST /api/jobs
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

      let storedSize = 0;
      let r2Key = "";

      if (hasR2) {
        r2Key = `jobs/${jobId}/${filename}`;
        const r2Obj = await env.PRINT_BUCKET.put(r2Key, request.body, {
          httpMetadata: { contentType: "application/octet-stream" },
          customMetadata: { filename, relPath, sha256, jobId },
        });
        storedSize = r2Obj ? r2Obj.size : 0;
        if (storedSize === 0) {
          await env.PRINT_BUCKET.delete(r2Key);
          return jsonResponse({ ok: false, error: "Uploaded file is empty (0 bytes)." }, 400);
        }
      } else {
        r2Key = `sqlite://${jobId}`;
        storedSize = await streamBodyIntoDoSqlite(stub, jobId, request.body);
        if (storedSize === 0) {
          await stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}/chunks`, { method: "DELETE" });
          return jsonResponse({ ok: false, error: "Uploaded file is empty (0 bytes)." }, 400);
        }
      }

      const registerRes = await stub.fetch("https://do/jobs", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          id: jobId,
          filename,
          rel_path: relPath,
          size: storedSize,
          sha256,
          r2_key: r2Key,
        }),
      });

      const regData = await registerRes.json();
      if (hasR2 && regData.previous_r2_key && !regData.previous_r2_key.startsWith("sqlite://") && regData.previous_r2_key !== r2Key) {
        await env.PRINT_BUCKET.delete(regData.previous_r2_key);
      }
      return jsonResponse({ ok: true, job: regData.job }, 201);
    }

    // Match /api/jobs/:id, /api/jobs/:id/download, /api/jobs/:id/ack
    const jobMatch = path.match(/^\/api\/jobs\/([a-zA-Z0-9_-]{8,80})(?:\/(download|ack))?$/);
    if (jobMatch) {
      const jobId = jobMatch[1];
      const action = jobMatch[2] || "";

      // 6. Download File to Windows PC: GET /api/jobs/:id/download
      if (action === "download" && request.method === "GET") {
        const metaRes = await stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}`);
        if (!metaRes.ok) {
          return metaRes;
        }
        const { job } = await metaRes.json();

        if (!job.r2_key.startsWith("sqlite://") && hasR2) {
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

        // Stream directly from Durable Object SQLite BLOB chunks
        return stub.fetch(`https://do/jobs/${encodeURIComponent(jobId)}/download`);
      }

      // 7. Windows PC Post-Print ACK -> Auto-delete payload + Notify USARM: POST /api/jobs/:id/ack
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
        if (hasR2 && ackData.job && ackData.job.r2_key && !ackData.job.r2_key.startsWith("sqlite://")) {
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
        if (hasR2 && delData.job && delData.job.r2_key && !delData.job.r2_key.startsWith("sqlite://")) {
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
        CREATE TABLE IF NOT EXISTS job_chunks (
          job_id TEXT NOT NULL,
          chunk_index INTEGER NOT NULL,
          data BLOB NOT NULL,
          PRIMARY KEY (job_id, chunk_index)
        );
      `);
    });
  }

  _cleanupStaleFinished() {
    const cutoff = Date.now() - STALE_FINISHED_TTL_MS;
    this.sql.exec(
      `DELETE FROM job_chunks WHERE job_id IN (
         SELECT id FROM jobs WHERE status IN ('printed', 'failed') AND updated_at < ?
       )`,
      cutoff
    );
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

    if (path === "/api/ws") {
      const role = url.searchParams.get("role") === "usarm" ? "usarm" : "pc";
      const pair = new WebSocketPair();
      const [client, server] = Object.values(pair);
      this.ctx.acceptWebSocket(server, [role]);
      server.send(JSON.stringify({ type: "connected", role, ts: Date.now() }));
      return new Response(null, { status: 101, webSocket: client });
    }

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
        storage_backend: url.searchParams.get("storage") || "r2",
        counts,
        connected_pc_sockets: this.ctx.getWebSockets("pc").length,
        connected_usarm_sockets: this.ctx.getWebSockets("usarm").length,
      });
    }

    if (path === "/api/jobs" && request.method === "GET") {
      const statusParam = (url.searchParams.get("status") || "pending").trim();
      const statuses = statusParam
        .split(",")
        .map((s) => s.trim())
        .filter(Boolean);
      const jobs = this._queryJobsByStatuses(statuses);
      return jsonResponse({ ok: true, jobs });
    }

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

    // Chunk storage routes: PUT /jobs/:id/chunks/:idx and DELETE /jobs/:id/chunks
    const chunkMatch = path.match(/^\/jobs\/([a-zA-Z0-9_-]{8,80})\/chunks(?:\/(\d+))?$/);
    if (chunkMatch) {
      const jobId = chunkMatch[1];
      const idxStr = chunkMatch[2];

      if (request.method === "DELETE" && idxStr === undefined) {
        this.sql.exec(`DELETE FROM job_chunks WHERE job_id = ?`, jobId);
        return jsonResponse({ ok: true });
      }

      if (request.method === "PUT" && idxStr !== undefined) {
        const idx = parseInt(idxStr, 10);
        const buf = await request.arrayBuffer();
        this.sql.exec(
          `INSERT OR REPLACE INTO job_chunks (job_id, chunk_index, data) VALUES (?, ?, ?)`,
          jobId,
          idx,
          buf
        );
        return jsonResponse({ ok: true, size: buf.byteLength });
      }
    }

    // Match /jobs/:id, /jobs/:id/ack, /jobs/:id/download
    const match = path.match(/^\/jobs\/([a-zA-Z0-9_-]{8,80})(?:\/(ack|download))?$/);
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

      if (sub === "download" && request.method === "GET") {
        const countRows = this.sql
          .exec(`SELECT COUNT(*) AS cnt FROM job_chunks WHERE job_id = ?`, jobId)
          .toArray();
        const chunkCount = countRows.length > 0 ? Number(countRows[0].cnt) : 0;
        if (chunkCount === 0) {
          return jsonResponse({ ok: false, error: "File payload chunks not found." }, 404);
        }

        const sqlRef = this.sql;
        let nextIdx = 0;
        const stream = new ReadableStream({
          pull(controller) {
            if (nextIdx >= chunkCount) {
              controller.close();
              return;
            }
            const rows = sqlRef
              .exec(`SELECT data FROM job_chunks WHERE job_id = ? AND chunk_index = ? LIMIT 1`, jobId, nextIdx)
              .toArray();
            nextIdx++;
            if (rows.length === 0 || !rows[0].data) {
              controller.error(new Error(`Missing chunk ${nextIdx - 1}`));
              return;
            }
            controller.enqueue(new Uint8Array(rows[0].data));
          },
        });

        const headers = new Headers();
        headers.set("Content-Type", "application/octet-stream");
        headers.set("Content-Length", String(existing.size));
        headers.set("X-File-Sha256", existing.sha256);
        headers.set("X-File-Name", encodeURIComponent(existing.filename));
        headers.set("X-Job-Id", existing.id);
        headers.set("Cache-Control", "no-store");
        return new Response(stream, { status: 200, headers });
      }

      if (sub === "ack" && request.method === "POST") {
        const body = await request.json();
        const now = Date.now();
        this.sql.exec(`DELETE FROM job_chunks WHERE job_id = ?`, jobId);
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
        this.sql.exec(`DELETE FROM job_chunks WHERE job_id = ?`, jobId);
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
