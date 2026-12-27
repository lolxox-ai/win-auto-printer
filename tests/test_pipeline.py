import hashlib
import http.server
import json
import os
import re
import shutil
import socketserver
import sys
import tempfile
import threading
import time
import unittest
import urllib.parse

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(REPO_ROOT, "usarm-sync"))

import usarm_print_sync as usarm  # noqa: E402


class MockCloudflareRelayServer:
    """In-memory mock implementing the exact Cloudflare Worker + R2 + DO REST contract."""

    def __init__(self, expected_token: str = "secret-test-token-12345"):
        self.expected_token = expected_token
        self.r2_blobs = {}  # r2_key -> bytes
        self.jobs = {}      # job_id -> dict
        self.lock = threading.Lock()
        self._httpd = None
        self._thread = None
        self.base_url = ""

    def start(self):
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                pass

            def _send_json(self, code: int, obj: dict):
                raw = json.dumps(obj).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _check_auth(self) -> bool:
                auth = self.headers.get("Authorization", "")
                if auth != f"Bearer {outer.expected_token}":
                    self._send_json(403, {"ok": False, "error": "Forbidden"})
                    return False
                return True

            def do_GET(self):
                if not self._check_auth():
                    return
                parsed = urllib.parse.urlparse(self.path)
                path = parsed.path
                qs = urllib.parse.parse_qs(parsed.query)

                if path == "/api/health":
                    with outer.lock:
                        counts = {"pending": 0, "printed": 0, "failed": 0}
                        for j in outer.jobs.values():
                            counts[j["status"]] = counts.get(j["status"], 0) + 1
                    self._send_json(200, {"ok": True, "counts": counts})
                    return

                if path == "/api/jobs":
                    statuses = set(qs.get("status", ["pending"])[0].split(","))
                    with outer.lock:
                        items = [
                            dict(j) for j in outer.jobs.values()
                            if "all" in statuses or j["status"] in statuses
                        ]
                    self._send_json(200, {"ok": True, "jobs": items})
                    return

                if path == "/api/poll":
                    role = qs.get("role", ["pc"])[0]
                    exclude = set(filter(None, qs.get("exclude", [""])[0].split(",")))
                    target = {"printed", "failed"} if role == "usarm" else {"pending"}
                    with outer.lock:
                        items = [
                            dict(j) for j in outer.jobs.values()
                            if j["status"] in target and j["id"] not in exclude
                        ]
                    self._send_json(200, {"ok": True, "jobs": items})
                    return

                m = re.match(r"^/api/jobs/([^/]+)/download$", path)
                if m:
                    job_id = urllib.parse.unquote(m.group(1))
                    with outer.lock:
                        job = outer.jobs.get(job_id)
                        blob = outer.r2_blobs.get(job["r2_key"]) if job else None
                    if not job or blob is None:
                        self._send_json(404, {"ok": False, "error": "Not found in R2"})
                        return
                    self.send_response(200)
                    self.send_header("Content-Type", "application/octet-stream")
                    self.send_header("Content-Length", str(len(blob)))
                    self.send_header("X-File-Sha256", job["sha256"])
                    self.end_headers()
                    self.wfile.write(blob)
                    return

                self._send_json(404, {"ok": False, "error": "Not found"})

            def do_POST(self):
                if not self._check_auth():
                    return
                parsed = urllib.parse.urlparse(self.path)
                path = parsed.path
                length = int(self.headers.get("Content-Length", "0"))
                body = self.rfile.read(length) if length > 0 else b""

                if path == "/api/jobs":
                    job_id = self.headers.get("X-Job-Id") or "generated-id"
                    filename = urllib.parse.unquote(self.headers.get("X-File-Name", "doc.pdf"))
                    rel_path = urllib.parse.unquote(self.headers.get("X-Rel-Path", filename))
                    sha256 = self.headers.get("X-File-Sha256", "")
                    r2_key = f"jobs/{job_id}/{filename}"
                    with outer.lock:
                        old = outer.jobs.get(job_id)
                        if old and old["r2_key"] != r2_key:
                            outer.r2_blobs.pop(old["r2_key"], None)
                        outer.r2_blobs[r2_key] = body
                        job = {
                            "id": job_id,
                            "filename": filename,
                            "rel_path": rel_path,
                            "size": len(body),
                            "sha256": sha256,
                            "r2_key": r2_key,
                            "status": "pending",
                            "error": "",
                            "r2_deleted": False,
                        }
                        outer.jobs[job_id] = job
                    self._send_json(201, {"ok": True, "job": job})
                    return

                m = re.match(r"^/api/jobs/([^/]+)/ack$", path)
                if m:
                    job_id = urllib.parse.unquote(m.group(1))
                    payload = json.loads(body.decode("utf-8"))
                    with outer.lock:
                        job = outer.jobs.get(job_id)
                        if not job:
                            self._send_json(404, {"ok": False, "error": "Not found"})
                            return
                        outer.r2_blobs.pop(job["r2_key"], None)
                        job["status"] = payload["status"]
                        job["error"] = payload.get("error", "")
                        job["r2_deleted"] = True
                    self._send_json(200, {"ok": True, "r2_deleted": True, "job": job})
                    return

                self._send_json(404, {"ok": False, "error": "Not found"})

            def do_DELETE(self):
                if not self._check_auth():
                    return
                m = re.match(r"^/api/jobs/([^/]+)$", self.path)
                if m:
                    job_id = urllib.parse.unquote(m.group(1))
                    with outer.lock:
                        job = outer.jobs.pop(job_id, None)
                        if not job:
                            self._send_json(404, {"ok": False, "error": "Not found"})
                            return
                        outer.r2_blobs.pop(job["r2_key"], None)
                    self._send_json(200, {"ok": True, "deleted": True})
                    return
                self._send_json(404, {"ok": False, "error": "Not found"})

        class ThreadedTCPServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
            allow_reuse_address = True

        self._httpd = ThreadedTCPServer(("127.0.0.1", 0), Handler)
        port = self._httpd.server_address[1]
        self.base_url = f"http://127.0.0.1:{port}"
        self._thread = threading.Thread(target=self._httpd.serve_forever, daemon=True)
        self._thread.start()

    def stop(self):
        if self._httpd:
            self._httpd.shutdown()
            self._httpd.server_close()


class PipelineTests(unittest.TestCase):
    def setUp(self):
        self.tmp_dir = tempfile.mkdtemp(prefix="win_auto_printer_test_")
        self.watch_dir = os.path.join(self.tmp_dir, "syncthing_inbox")
        self.state_file = os.path.join(self.tmp_dir, "state", "state.json")
        os.makedirs(self.watch_dir, exist_ok=True)

        self.server = MockCloudflareRelayServer()
        self.server.start()
        self.client = usarm.CloudflareRelayClient(self.server.base_url, self.server.expected_token)
        self.manager = usarm.UsarmSyncManager(
            watch_dir=self.watch_dir,
            client=self.client,
            state_file=self.state_file,
            allowed_exts={"pdf", "docx", "png", "txt"},
            scan_interval=0.1,
            stable_seconds=0.05,
        )

    def tearDown(self):
        self.server.stop()
        shutil.rmtree(self.tmp_dir, ignore_errors=True)

    def test_mac_and_syncthing_temp_files_are_ignored(self):
        exts = {"pdf", "docx", "png"}
        ignored_samples = [
            ".DS_Store",
            "._invoice.pdf",
            ".syncthing.invoice.pdf.tmp",
            "~syncthing~invoice.pdf.tmp",
            ".stfolder/marker",
            ".stversions/invoice.pdf",
            "~$contract.docx",
            ".~lock.contract.docx",
            "download.pdf.crdownload",
            "partial.pdf.cfpart",
            "print_failed/20261227_invoice.pdf",
            "script.exe",
        ]
        for path in ignored_samples:
            self.assertTrue(usarm.is_ignored_path(path, exts), f"Should ignore: {path}")

        valid_samples = [
            "invoice.pdf",
            "合同_2026_最终版.pdf",
            "scan.PNG",
            "notes/report.docx",
        ]
        for path in valid_samples:
            self.assertFalse(usarm.is_ignored_path(path, exts), f"Should allow: {path}")

    def test_closed_loop_upload_print_ack_and_auto_delete(self):
        # 1. Mac syncs a CJK filename PDF into USARM folder
        pdf_path = os.path.join(self.watch_dir, "采购合同_2026.pdf")
        payload = b"%PDF-1.7 test document content for printing"
        with open(pdf_path, "wb") as f:
            f.write(payload)

        # First scan observes file; after stable_seconds second scan uploads it to Cloudflare R2
        self.assertEqual(self.manager.scan_and_upload_once(), 0)
        time.sleep(0.08)
        self.assertEqual(self.manager.scan_and_upload_once(), 1)

        # 2. Verify pending job and R2 blob exist on server
        pending = self.client.list_jobs("pending")
        self.assertEqual(len(pending), 1)
        job = pending[0]
        self.assertEqual(job["filename"], "采购合同_2026.pdf")
        self.assertEqual(job["sha256"], hashlib.sha256(payload).hexdigest())
        self.assertEqual(len(self.server.r2_blobs), 1)

        # 3. Simulate Windows PC downloading file, verifying SHA-256, printing, and sending ACK
        _, downloaded = self.client._request("GET", f"/api/jobs/{job['id']}/download")
        self.assertEqual(downloaded, payload)

        ack_body = json.dumps({"status": "printed", "error": ""}).encode("utf-8")
        self.client._request(
            "POST",
            f"/api/jobs/{job['id']}/ack",
            body=ack_body,
            headers={"Content-Type": "application/json"},
        )

        # R2 payload must already be deleted immediately upon PC ACK
        self.assertEqual(len(self.server.r2_blobs), 0)

        # 4. USARM processes finished notification -> auto-deletes local Syncthing file & purges job
        self.assertEqual(self.manager.process_finished_jobs(), 1)
        self.assertFalse(os.path.exists(pdf_path))
        self.assertEqual(len(self.server.jobs), 0)

    def test_failed_print_moves_file_to_print_failed_subfolder(self):
        doc_path = os.path.join(self.watch_dir, "broken.pdf")
        with open(doc_path, "wb") as f:
            f.write(b"corrupted-pdf-bytes")

        self.manager.scan_and_upload_once()
        time.sleep(0.08)
        self.assertEqual(self.manager.scan_and_upload_once(), 1)

        job = self.client.list_jobs("pending")[0]
        ack_body = json.dumps({"status": "failed", "error": "Invalid PDF header"}).encode("utf-8")
        self.client._request(
            "POST",
            f"/api/jobs/{job['id']}/ack",
            body=ack_body,
            headers={"Content-Type": "application/json"},
        )
        self.assertEqual(len(self.server.r2_blobs), 0)

        self.assertEqual(self.manager.process_finished_jobs(), 1)
        self.assertFalse(os.path.exists(doc_path))
        failed_dir = os.path.join(self.watch_dir, "print_failed")
        self.assertTrue(os.path.isdir(failed_dir))
        self.assertEqual(len(os.listdir(failed_dir)), 1)

    def test_newer_edit_is_preserved_if_file_modified_during_printing(self):
        txt_path = os.path.join(self.watch_dir, "memo.txt")
        with open(txt_path, "wb") as f:
            f.write(b"version 1")

        self.manager.scan_and_upload_once()
        time.sleep(0.08)
        self.assertEqual(self.manager.scan_and_upload_once(), 1)
        job = self.client.list_jobs("pending")[0]

        # User edits memo.txt on Mac while v1 is printing on PC
        with open(txt_path, "wb") as f:
            f.write(b"version 2 - updated content")

        ack_body = json.dumps({"status": "printed"}).encode("utf-8")
        self.client._request(
            "POST",
            f"/api/jobs/{job['id']}/ack",
            body=ack_body,
            headers={"Content-Type": "application/json"},
        )

        self.manager.process_finished_jobs()
        # Newer v2 file must NOT be deleted!
        self.assertTrue(os.path.exists(txt_path))
        with open(txt_path, "rb") as f:
            self.assertEqual(f.read(), b"version 2 - updated content")

    def test_local_deletion_cancels_unprinted_r2_job(self):
        img_path = os.path.join(self.watch_dir, "photo.png")
        with open(img_path, "wb") as f:
            f.write(b"\x89PNG\r\n\x1a\nfake-png")

        self.manager.scan_and_upload_once()
        time.sleep(0.08)
        self.assertEqual(self.manager.scan_and_upload_once(), 1)
        self.assertEqual(len(self.server.r2_blobs), 1)

        # User deletes unprinted file on Mac/USARM
        os.remove(img_path)
        self.manager.scan_and_upload_once()
        self.assertEqual(len(self.server.jobs), 0)
        self.assertEqual(len(self.server.r2_blobs), 0)


if __name__ == "__main__":
    unittest.main()
