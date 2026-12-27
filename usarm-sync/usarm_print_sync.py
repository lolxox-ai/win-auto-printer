#!/usr/bin/env python3
"""
USARM Print Sync Daemon
-----------------------
Watches a Syncthing-synced folder on the USARM server (synced from Mac or other
personal machines), uploads stable printable files to the Cloudflare Worker + R2
Free Tier relay, and automatically deletes local files once the Windows PC
confirms that printing succeeded.

Zero third-party dependencies (uses Python 3 standard library only).
"""

import argparse
import datetime
import hashlib
import json
import logging
import os
import shutil
import signal
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from typing import Dict, List, Optional, Set, Tuple

DEFAULT_EXTENSIONS = ["pdf", "docx", "pptx", "xlsx", "png", "jpg", "jpeg", "txt"]
FAILED_SUBDIR = "print_failed"

IGNORED_DIRS = {
    ".stfolder",
    ".stversions",
    ".Spotlight-V100",
    ".Trashes",
    "__MACOSX",
    FAILED_SUBDIR,
}

IGNORED_EXACT_NAMES = {
    ".ds_store",
    ".stignore",
    "thumbs.db",
    "desktop.ini",
}

IGNORED_PREFIXES = (
    ".syncthing.",
    "~syncthing~",
    "._",          # macOS AppleDouble resource fork files
    "~$",          # Microsoft Office lock files
    ".~",          # LibreOffice / Office temp lock files
)

IGNORED_SUFFIXES = (
    ".tmp",
    ".part",
    ".partial",
    ".crdownload",
    ".cfpart",
    ".swp",
)

logger = logging.getLogger("usarm-print-sync")


def is_ignored_path(rel_path: str, allowed_exts: Set[str]) -> bool:
    parts = rel_path.replace("\\", "/").split("/")
    for directory in parts[:-1]:
        if directory in IGNORED_DIRS or directory.startswith("."):
            return True

    name = parts[-1]
    lower = name.lower()
    if lower in IGNORED_EXACT_NAMES:
        return True
    if any(name.startswith(p) or lower.startswith(p) for p in IGNORED_PREFIXES):
        return True
    if any(lower.endswith(s) for s in IGNORED_SUFFIXES):
        return True

    if "*" not in allowed_exts:
        ext = os.path.splitext(lower)[1].lstrip(".")
        if not ext or ext not in allowed_exts:
            return True

    return False


def compute_sha256(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


class CloudflareRelayClient:
    def __init__(self, base_url: str, api_token: str, timeout: int = 60):
        self.base_url = base_url.rstrip("/")
        self.api_token = api_token.strip()
        self.timeout = timeout

    def _request(
        self,
        method: str,
        path: str,
        body: Optional[bytes] = None,
        headers: Optional[Dict[str, str]] = None,
        timeout: Optional[int] = None,
    ) -> Tuple[int, bytes]:
        url = f"{self.base_url}{path}"
        req_headers = {
            "Authorization": f"Bearer {self.api_token}",
            "User-Agent": "USARM-PrintSync/1.0",
        }
        if headers:
            req_headers.update(headers)

        req = urllib.request.Request(url, data=body, headers=req_headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=timeout or self.timeout) as resp:
                return resp.getcode(), resp.read()
        except urllib.error.HTTPError as exc:
            err_body = exc.read() if exc.fp else b""
            raise RuntimeError(
                f"HTTP {exc.code} on {method} {path}: {err_body.decode('utf-8', errors='replace')}"
            ) from exc

    def health(self) -> dict:
        _, raw = self._request("GET", "/api/health", timeout=15)
        return json.loads(raw.decode("utf-8"))

    def upload_file(self, full_path: str, rel_path: str, sha256: str, job_id: str) -> dict:
        filename = os.path.basename(full_path)
        with open(full_path, "rb") as f:
            payload = f.read()

        headers = {
            "Content-Type": "application/octet-stream",
            "Content-Length": str(len(payload)),
            "X-Job-Id": job_id,
            "X-File-Name": urllib.parse.quote(filename),
            "X-Rel-Path": urllib.parse.quote(rel_path.replace("\\", "/")),
            "X-File-Sha256": sha256,
        }
        _, raw = self._request("POST", "/api/jobs", body=payload, headers=headers, timeout=max(self.timeout, 120))
        return json.loads(raw.decode("utf-8"))

    def list_jobs(self, statuses: str) -> List[dict]:
        q = urllib.parse.quote(statuses)
        _, raw = self._request("GET", f"/api/jobs?status={q}", timeout=20)
        data = json.loads(raw.decode("utf-8"))
        return data.get("jobs", [])

    def poll_finished(self, timeout_secs: int = 25) -> List[dict]:
        _, raw = self._request(
            "GET",
            f"/api/poll?role=usarm&timeout={timeout_secs}",
            timeout=timeout_secs + 10,
        )
        data = json.loads(raw.decode("utf-8"))
        return data.get("jobs", [])

    def delete_job(self, job_id: str) -> None:
        encoded = urllib.parse.quote(job_id)
        try:
            self._request("DELETE", f"/api/jobs/{encoded}", timeout=20)
        except RuntimeError as exc:
            if "HTTP 404" in str(exc):
                return
            raise


class UsarmSyncManager:
    def __init__(
        self,
        watch_dir: str,
        client: CloudflareRelayClient,
        state_file: str,
        allowed_exts: Set[str],
        scan_interval: float = 2.0,
        stable_seconds: float = 1.5,
        recursive: bool = False,
        on_print_failed: str = "move",
    ):
        self.watch_dir = os.path.abspath(watch_dir)
        self.client = client
        self.state_file = os.path.abspath(state_file)
        self.allowed_exts = allowed_exts
        self.scan_interval = scan_interval
        self.stable_seconds = stable_seconds
        self.recursive = recursive
        self.on_print_failed = on_print_failed

        self._lock = threading.Lock()
        self._stop_event = threading.Event()
        self._wake_event = threading.Event()
        # rel_path -> (size, mtime_ns, first_stable_seen_ts)
        self._observations: Dict[str, Tuple[int, int, float]] = {}
        # rel_path -> {"job_id": ..., "sha256": ..., "size": ..., "mtime_ns": ...}
        self._uploaded: Dict[str, dict] = self._load_state()

    def _load_state(self) -> Dict[str, dict]:
        try:
            if os.path.exists(self.state_file):
                with open(self.state_file, "r", encoding="utf-8") as f:
                    data = json.load(f)
                    if isinstance(data, dict) and isinstance(data.get("uploaded"), dict):
                        return data["uploaded"]
        except Exception as exc:
            logger.warning("Could not read state file %s: %s", self.state_file, exc)
        return {}

    def _save_state(self) -> None:
        os.makedirs(os.path.dirname(self.state_file), exist_ok=True)
        tmp = f"{self.state_file}.tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({"uploaded": self._uploaded}, f, indent=2, ensure_ascii=False)
        os.replace(tmp, self.state_file)

    def _iter_local_files(self) -> Dict[str, str]:
        """Return mapping of normalized rel_path -> full_path."""
        found: Dict[str, str] = {}
        if not os.path.isdir(self.watch_dir):
            return found

        if self.recursive:
            for root, dirs, files in os.walk(self.watch_dir):
                dirs[:] = [d for d in dirs if d not in IGNORED_DIRS and not d.startswith(".")]
                for fname in files:
                    full = os.path.join(root, fname)
                    rel = os.path.relpath(full, self.watch_dir).replace("\\", "/")
                    if not is_ignored_path(rel, self.allowed_exts):
                        found[rel] = full
        else:
            for fname in os.listdir(self.watch_dir):
                full = os.path.join(self.watch_dir, fname)
                if not os.path.isfile(full):
                    continue
                if not is_ignored_path(fname, self.allowed_exts):
                    found[fname] = full
        return found

    def process_finished_jobs(self, jobs: Optional[List[dict]] = None) -> int:
        """
        Handle jobs marked 'printed' or 'failed' by the Windows PC:
        - 'printed': auto-delete local file from USARM Syncthing folder (if hash matches) & purge job
        - 'failed': move to print_failed/ subfolder (default) so Mac user sees failure & purge job
        """
        if jobs is None:
            jobs = self.client.list_jobs("printed,failed")

        processed = 0
        for job in jobs:
            job_id = job.get("id")
            status = job.get("status")
            if not job_id or status not in ("printed", "failed"):
                continue

            with self._lock:
                matched_rel = None
                for rel, entry in list(self._uploaded.items()):
                    if entry.get("job_id") == job_id:
                        matched_rel = rel
                        break
                target_rel = matched_rel or job.get("rel_path") or job.get("filename")
                full_path = self._safe_resolve_in_watch_dir(target_rel) if target_rel else None

                if full_path and os.path.isfile(full_path):
                    try:
                        current_hash = compute_sha256(full_path)
                    except OSError:
                        current_hash = ""

                    if current_hash and current_hash != job.get("sha256"):
                        logger.info(
                            "Local file '%s' changed since upload; keeping newer version on disk.",
                            target_rel,
                        )
                    elif status == "printed":
                        try:
                            os.remove(full_path)
                            logger.info("Print confirmed on PC -> auto-deleted local file: %s", target_rel)
                            self._cleanup_empty_parents(os.path.dirname(full_path))
                        except OSError as exc:
                            logger.error("Failed to delete printed file '%s': %s", full_path, exc)
                            continue
                    elif status == "failed":
                        err_msg = job.get("error", "unknown print error")
                        logger.warning("Print FAILED on PC for '%s': %s", target_rel, err_msg)
                        if self.on_print_failed == "delete":
                            try:
                                os.remove(full_path)
                            except OSError:
                                pass
                        elif self.on_print_failed == "move":
                            self._move_to_failed(full_path)

                if matched_rel and matched_rel in self._uploaded:
                    del self._uploaded[matched_rel]
                    self._observations.pop(matched_rel, None)
                    self._save_state()

            try:
                self.client.delete_job(job_id)
                processed += 1
            except Exception as exc:
                logger.warning("Could not purge finished job %s from Worker: %s", job_id, exc)

        return processed

    def _safe_resolve_in_watch_dir(self, rel_path: str) -> Optional[str]:
        candidate = os.path.abspath(os.path.join(self.watch_dir, rel_path))
        watch_prefix = self.watch_dir.rstrip(os.sep) + os.sep
        if candidate.startswith(watch_prefix):
            return candidate
        return None

    def _cleanup_empty_parents(self, directory: str) -> None:
        watch_norm = os.path.abspath(self.watch_dir)
        cur = os.path.abspath(directory)
        while cur.startswith(watch_norm + os.sep) and cur != watch_norm:
            try:
                os.rmdir(cur)
                cur = os.path.dirname(cur)
            except OSError:
                break

    def _move_to_failed(self, full_path: str) -> None:
        failed_dir = os.path.join(self.watch_dir, FAILED_SUBDIR)
        os.makedirs(failed_dir, exist_ok=True)
        ts = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        base = os.path.basename(full_path)
        dest = os.path.join(failed_dir, f"{ts}_{base}")
        idx = 1
        while os.path.exists(dest):
            name, ext = os.path.splitext(base)
            dest = os.path.join(failed_dir, f"{ts}_{name}_{idx}{ext}")
            idx += 1
        try:
            shutil.move(full_path, dest)
            logger.warning("Moved failed print file to: %s", dest)
        except OSError as exc:
            logger.error("Could not move failed file '%s': %s", full_path, exc)

    def scan_and_upload_once(self) -> int:
        """Scan watch folder, cancel jobs deleted locally, and upload newly stabilized files."""
        os.makedirs(self.watch_dir, exist_ok=True)
        local_files = self._iter_local_files()
        now = time.monotonic()
        uploaded_count = 0

        # 1. If user manually deleted an unprinted file on Mac/USARM, cancel it on Cloudflare R2
        with self._lock:
            removed_rels = [rel for rel in self._uploaded if rel not in local_files]

        for rel in removed_rels:
            with self._lock:
                entry = self._uploaded.get(rel)
            if not entry:
                continue
            job_id = entry.get("job_id")
            try:
                if job_id:
                    self.client.delete_job(job_id)
                logger.info("File removed locally -> cancelled pending R2 job for: %s", rel)
                with self._lock:
                    self._uploaded.pop(rel, None)
                    self._observations.pop(rel, None)
                    self._save_state()
            except Exception as exc:
                logger.warning("Could not cancel removed file '%s' (%s): %s", rel, job_id, exc)

        # 2. Check stability and upload new or modified files
        for rel, full_path in sorted(local_files.items()):
            try:
                st = os.stat(full_path)
            except OSError:
                continue

            if st.st_size <= 0:
                self._observations.pop(rel, None)
                continue

            with self._lock:
                existing = self._uploaded.get(rel)
            if existing and existing.get("size") == st.st_size and existing.get("mtime_ns") == st.st_mtime_ns:
                continue

            obs = self._observations.get(rel)
            if obs is None or obs[0] != st.st_size or obs[1] != st.st_mtime_ns:
                self._observations[rel] = (st.st_size, st.st_mtime_ns, now)
                continue

            if (now - obs[2]) < self.stable_seconds:
                continue

            # File is stable — compute SHA-256 and check if content actually changed
            try:
                sha256 = compute_sha256(full_path)
                st_after = os.stat(full_path)
            except OSError:
                continue

            if st_after.st_size != st.st_size or st_after.st_mtime_ns != st.st_mtime_ns:
                # Modified during hashing; wait for next cycle
                self._observations[rel] = (st_after.st_size, st_after.st_mtime_ns, now)
                continue

            if existing and existing.get("sha256") == sha256:
                with self._lock:
                    existing["size"] = st_after.st_size
                    existing["mtime_ns"] = st_after.st_mtime_ns
                    self._save_state()
                continue

            job_id = existing["job_id"] if existing and existing.get("job_id") else uuid.uuid4().hex
            try:
                logger.info("Uploading to Cloudflare R2: %s (%d bytes)", rel, st_after.st_size)
                self.client.upload_file(full_path, rel, sha256, job_id)
                with self._lock:
                    self._uploaded[rel] = {
                        "job_id": job_id,
                        "sha256": sha256,
                        "size": st_after.st_size,
                        "mtime_ns": st_after.st_mtime_ns,
                        "uploaded_at": int(time.time()),
                    }
                    self._save_state()
                uploaded_count += 1
                logger.info("Uploaded -> waiting for Windows PC print confirmation: %s (job=%s)", rel, job_id)
            except Exception as exc:
                logger.error("Upload failed for '%s': %s", rel, exc)

        return uploaded_count

    def _long_poll_loop(self) -> None:
        while not self._stop_event.is_set():
            try:
                jobs = self.client.poll_finished(timeout_secs=25)
                if jobs:
                    self.process_finished_jobs(jobs)
            except Exception as exc:
                if not self._stop_event.is_set():
                    logger.debug("Long-poll cycle retry: %s", exc)
                    self._stop_event.wait(5.0)

    def run_forever(self) -> None:
        os.makedirs(self.watch_dir, exist_ok=True)
        logger.info("USARM Print Sync started")
        logger.info("  Watch folder : %s", self.watch_dir)
        logger.info("  State file   : %s", self.state_file)
        logger.info("  Relay URL    : %s", self.client.base_url)

        try:
            health = self.client.health()
            logger.info("Connected to Cloudflare Worker: %s", health.get("counts", {}))
        except Exception as exc:
            logger.warning("Initial health check failed (will retry automatically): %s", exc)

        poll_thread = threading.Thread(target=self._long_poll_loop, daemon=True)
        poll_thread.start()

        last_reconcile = 0.0
        while not self._stop_event.is_set():
            try:
                now = time.monotonic()
                if now - last_reconcile >= 15.0:
                    self.process_finished_jobs()
                    last_reconcile = now
                self.scan_and_upload_once()
            except Exception as exc:
                logger.error("Sync loop error: %s", exc)

            self._stop_event.wait(self.scan_interval)

    def stop(self) -> None:
        self._stop_event.set()
        self._wake_event.set()


def load_json_config(path: Optional[str]) -> dict:
    if not path:
        return {}
    with open(path, "r", encoding="utf-8") as f:
        return json.load(f)


def build_arg_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description="USARM Syncthing -> Cloudflare R2 Print Sync Daemon")
    p.add_argument("--config", help="Path to JSON configuration file")
    p.add_argument("--watch-dir", help="Local Syncthing folder to watch")
    p.add_argument("--worker-url", help="Cloudflare Worker URL (e.g. https://print.yourdomain.com)")
    p.add_argument("--api-token", help="Shared API Bearer token (or set PRINT_SYNC_TOKEN env var)")
    p.add_argument(
        "--state-file",
        default=os.path.expanduser("~/.local/share/usarm-print-sync/state.json"),
        help="Path to state JSON file (kept outside Syncthing folder)",
    )
    p.add_argument(
        "--extensions",
        help="Comma-separated extensions to upload (default: pdf,docx,pptx,xlsx,png,jpg,jpeg,txt or *)",
    )
    p.add_argument("--scan-interval", type=float, help="Folder scan interval in seconds (default: 2.0)")
    p.add_argument("--stable-seconds", type=float, help="File stability wait in seconds (default: 1.5)")
    p.add_argument("--recursive", action="store_true", help="Also watch subdirectories")
    p.add_argument(
        "--on-print-failed",
        choices=["move", "delete", "keep"],
        help="Action on USARM when PC reports print failure (default: move to print_failed/)",
    )
    return p


def main() -> int:
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s  %(levelname)-7s  %(message)s",
        datefmt="%Y-%m-%d %H:%M:%S",
    )
    args = build_arg_parser().parse_args()
    cfg = load_json_config(args.config)

    watch_dir = args.watch_dir or cfg.get("watch_dir") or os.environ.get("PRINT_SYNC_WATCH_DIR")
    worker_url = args.worker_url or cfg.get("worker_url") or os.environ.get("PRINT_SYNC_WORKER_URL")
    api_token = args.api_token or cfg.get("api_token") or os.environ.get("PRINT_SYNC_TOKEN")
    state_file = args.state_file
    if args.config and "state_file" in cfg and "--state-file" not in sys.argv:
        state_file = cfg["state_file"]

    if not watch_dir or not worker_url or not api_token:
        logger.error("Missing required settings: watch_dir, worker_url, and api_token are required.")
        return 2

    raw_exts = args.extensions or cfg.get("extensions") or DEFAULT_EXTENSIONS
    if isinstance(raw_exts, str):
        allowed_exts = {e.strip().lstrip(".").lower() for e in raw_exts.split(",") if e.strip()}
    else:
        allowed_exts = {str(e).strip().lstrip(".").lower() for e in raw_exts if str(e).strip()}

    scan_interval = args.scan_interval if args.scan_interval is not None else float(cfg.get("scan_interval", 2.0))
    stable_seconds = args.stable_seconds if args.stable_seconds is not None else float(cfg.get("stable_seconds", 1.5))
    recursive = bool(args.recursive or cfg.get("recursive", False))
    on_print_failed = args.on_print_failed or cfg.get("on_print_failed", "move")

    client = CloudflareRelayClient(worker_url, api_token)
    manager = UsarmSyncManager(
        watch_dir=os.path.expanduser(watch_dir),
        client=client,
        state_file=os.path.expanduser(state_file),
        allowed_exts=allowed_exts,
        scan_interval=scan_interval,
        stable_seconds=stable_seconds,
        recursive=recursive,
        on_print_failed=on_print_failed,
    )

    def _handle_sig(_signum, _frame):
        logger.info("Shutting down USARM Print Sync…")
        manager.stop()

    signal.signal(signal.SIGINT, _handle_sig)
    signal.signal(signal.SIGTERM, _handle_sig)

    manager.run_forever()
    return 0


if __name__ == "__main__":
    sys.exit(main())
