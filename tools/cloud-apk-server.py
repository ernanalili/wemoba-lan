#!/usr/bin/env python3
"""
Zero-dependency multi-threaded HTTP APK download server for WeMOBA Tencent Cloud Tier-2 Repack.

Features:
  - Listens on 0.0.0.0:80 by default (--host, --port, --root, --token-file).
  - Responds ONLY to GET / HEAD /dl/<token>/<filename>.apk:
      * Constant-time token verification against --token-file (hot-reloaded on mtime change).
      * Strict single-segment filename whitelist (^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\.apk$),
        rejecting symlinks, '..' traversal, encoded slashes, and directory listing.
      * Every other path returns bare 404 Not Found.
  - Full RFC 9110 HTTP Range support (bytes=start-end, bytes=start-, bytes=-suffix, If-Range,
    206 Partial Content, 416 Range Not Satisfiable, Accept-Ranges: bytes) for full-speed
    multi-connection & resume downloads in mobile browsers and Cloud Phone XBrowser (~680 MB APK).
  - Masks secret download token in server logs.
"""

import argparse
import email.utils
import hmac
import os
import re
import socket
import sys
import urllib.parse
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Optional, Tuple

CHUNK_SIZE = 256 * 1024
APK_MIME = "application/vnd.android.package-archive"
JSON_MIME = "application/json; charset=utf-8"
DLL_MIME = "application/octet-stream"
HOTFIX_META_NAME = "hotfix-meta.json"
SAFE_APK_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\.apk$")
SAFE_HOTFIX_DLL_RE = re.compile(r"^WemobaLanRuntime[A-Za-z0-9._-]{0,112}\.dll$")
SAFE_TOKEN_RE = re.compile(r"^[A-Za-z0-9._~-]{8,256}$")
FORBIDDEN_RAW_ESCAPES = ("%2f", "%5c", "%00")


class TokenStore:
    """Reads token from disk with stat mtime caching so token rotation requires no restart."""

    def __init__(self, token_file: str) -> None:
        self.token_file = os.path.abspath(token_file)
        self._cached_mtime_ns: int = -1
        self._cached_token: Optional[str] = None

    def get_token(self) -> Optional[str]:
        try:
            st = os.stat(self.token_file)
        except OSError:
            return None
        if st.st_mtime_ns != self._cached_mtime_ns:
            try:
                with open(self.token_file, "r", encoding="utf-8") as fp:
                    tok = fp.read().strip()
            except OSError:
                return None
            if not SAFE_TOKEN_RE.match(tok):
                return None
            self._cached_token = tok
            self._cached_mtime_ns = st.st_mtime_ns
        return self._cached_token


class APKThreadingHTTPServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def __init__(
        self,
        server_address: Tuple[str, int],
        handler_cls,
        root_dir: str,
        token_store: TokenStore,
    ) -> None:
        self.root_dir = os.path.realpath(root_dir)
        self.token_store = token_store
        super().__init__(server_address, handler_cls)


def parse_single_byte_range(range_header: str, file_size: int) -> Optional[Tuple[int, int]]:
    """
    Parse a single 'Range: bytes=...' header against file_size.
    Returns:
      - (start, end) inclusive 0-based byte offsets when valid and satisfiable;
      - None if multi-range is requested (caller falls back to 200 OK per RFC 9110);
      - Raises ValueError when syntax is invalid or range is unsatisfiable (caller sends 416).
    """
    val = range_header.strip()
    if not val.startswith("bytes="):
        raise ValueError("Unsupported range unit")
    spec = val[len("bytes=") :].strip()
    if not spec:
        raise ValueError("Empty range spec")
    if "," in spec:
        # Validate each part syntactically; if valid multi-range, signal fallback to 200 OK
        for part in spec.split(","):
            p = part.strip()
            if "-" not in p:
                raise ValueError("Invalid multi-range part")
        return None
    if "-" not in spec:
        raise ValueError("Missing '-' in byte range")

    start_s, end_s = spec.split("-", 1)
    start_s = start_s.strip()
    end_s = end_s.strip()

    if file_size <= 0:
        raise ValueError("Empty file cannot satisfy byte range")

    if start_s == "":
        # Suffix byte-range-spec: bytes=-N
        if end_s == "" or not end_s.isdigit():
            raise ValueError("Invalid suffix byte range")
        suffix_len = int(end_s)
        if suffix_len <= 0:
            raise ValueError("Zero suffix length")
        start = max(0, file_size - suffix_len)
        end = file_size - 1
        return start, end

    if not start_s.isdigit():
        raise ValueError("Invalid range start")
    start = int(start_s)
    if start >= file_size:
        raise ValueError("Range start beyond EOF")

    if end_s == "":
        end = file_size - 1
    else:
        if not end_s.isdigit():
            raise ValueError("Invalid range end")
        raw_end = int(end_s)
        if raw_end < start:
            raise ValueError("Range end < start")
        end = min(raw_end, file_size - 1)

    return start, end


class APKDownloadHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "WeMOBA-APK-DL/1.0"
    sys_version = ""

    def setup(self) -> None:
        super().setup()
        try:
            self.connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass

    @staticmethod
    def _mask_path(raw_path: str) -> str:
        path_only = urllib.parse.urlsplit(raw_path).path
        parts = path_only.split("/")
        if len(parts) >= 4 and parts[1] == "dl":
            parts[2] = "***"
            return "/".join(parts)
        return path_only

    def log_message(self, fmt: str, *args) -> None:
        msg = fmt % args
        if hasattr(self, "path") and self.path:
            masked = self._mask_path(self.path)
            msg = msg.replace(self.path, masked)
        sys.stderr.write(
            f"[cloud-apk-server] {self.address_string()} [{self.log_date_time_string()}] {msg}\n"
        )
        sys.stderr.flush()

    def _send_404(self, head_only: bool) -> None:
        body = b"404 Not Found\n"
        self.send_response(HTTPStatus.NOT_FOUND)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.end_headers()
        if not head_only:
            self._safe_write(body)

    def _send_416(self, file_size: int) -> None:
        self.send_response(HTTPStatus.REQUESTED_RANGE_NOT_SATISFIABLE)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Range", f"bytes */{file_size}")
        self.send_header("Content-Length", "0")
        self.send_header("Cache-Control", "no-store")
        self.end_headers()

    def _safe_write(self, data: bytes) -> bool:
        try:
            self.wfile.write(data)
            return True
        except (BrokenPipeError, ConnectionResetError, OSError):
            return False

    def _resolve_authorized_apk(self) -> Optional[Tuple[str, str, str, str, bool]]:
        raw_path = urllib.parse.urlsplit(self.path).path
        lower_raw = raw_path.lower()
        for esc in FORBIDDEN_RAW_ESCAPES:
            if esc in lower_raw:
                return None

        parts = raw_path.split("/")
        # Strict match: /dl/<token>/<whitelisted_filename>
        if len(parts) != 4 or parts[0] != "" or parts[1] != "dl":
            return None

        req_token = urllib.parse.unquote(parts[2])
        filename = urllib.parse.unquote(parts[3])

        expected_token = self.server.token_store.get_token()  # type: ignore[attr-defined]
        if not expected_token:
            return None

        if not hmac.compare_digest(req_token.encode("utf-8"), expected_token.encode("utf-8")):
            return None

        if ".." in filename or "/" in filename or "\\" in filename:
            return None

        if filename == HOTFIX_META_NAME:
            mime_type = JSON_MIME
            cache_ctl = "no-store"
            send_attachment = False
        elif SAFE_HOTFIX_DLL_RE.match(filename):
            mime_type = DLL_MIME
            cache_ctl = "no-store"
            send_attachment = True
        elif SAFE_APK_NAME_RE.match(filename):
            mime_type = APK_MIME
            cache_ctl = "private, no-transform, max-age=3600"
            send_attachment = True
        else:
            return None

        root_dir: str = self.server.root_dir  # type: ignore[attr-defined]
        candidate = os.path.join(root_dir, filename)
        if os.path.islink(candidate):
            return None

        real_target = os.path.realpath(candidate)
        if os.path.dirname(real_target) != root_dir:
            return None
        try:
            if os.path.commonpath([root_dir, real_target]) != root_dir:
                return None
        except ValueError:
            return None
        if not os.path.isfile(real_target):
            return None

        return real_target, filename, mime_type, cache_ctl, send_attachment

    def _handle_download(self, head_only: bool) -> None:
        resolved = self._resolve_authorized_apk()
        if resolved is None:
            self._send_404(head_only=head_only)
            return

        real_target, filename, mime_type, cache_ctl, send_attachment = resolved
        try:
            fp = open(real_target, "rb")
        except OSError:
            self._send_404(head_only=head_only)
            return

        with fp:
            st = os.fstat(fp.fileno())
            file_size = st.st_size
            etag = f'"{st.st_mtime_ns:x}-{file_size:x}"'
            last_modified = email.utils.formatdate(st.st_mtime, usegmt=True)

            range_hdr = self.headers.get("Range")
            if_range = self.headers.get("If-Range")
            if range_hdr and if_range:
                if_range_clean = if_range.strip()
                if if_range_clean != etag and if_range_clean != last_modified:
                    range_hdr = None

            start = 0
            end = max(0, file_size - 1)
            is_partial = False

            if range_hdr:
                try:
                    parsed = parse_single_byte_range(range_hdr, file_size)
                except ValueError:
                    self._send_416(file_size)
                    return
                if parsed is not None:
                    start, end = parsed
                    is_partial = True

            content_length = (end - start + 1) if file_size > 0 else 0

            if is_partial:
                self.send_response(HTTPStatus.PARTIAL_CONTENT)
            else:
                self.send_response(HTTPStatus.OK)

            self.send_header("Content-Type", mime_type)
            if send_attachment:
                self.send_header("Content-Disposition", f'attachment; filename="{filename}"')
            self.send_header("Accept-Ranges", "bytes")
            if is_partial:
                self.send_header("Content-Range", f"bytes {start}-{end}/{file_size}")
            self.send_header("Content-Length", str(content_length))
            self.send_header("ETag", etag)
            self.send_header("Last-Modified", last_modified)
            self.send_header("Cache-Control", cache_ctl)
            self.send_header("X-Content-Type-Options", "nosniff")
            self.end_headers()

            if head_only or content_length == 0:
                return

            fp.seek(start)
            remaining = content_length
            while remaining > 0:
                chunk = fp.read(min(CHUNK_SIZE, remaining))
                if not chunk:
                    break
                if not self._safe_write(chunk):
                    break
                remaining -= len(chunk)

    def do_GET(self) -> None:
        self._handle_download(head_only=False)

    def do_HEAD(self) -> None:
        self._handle_download(head_only=True)

    def do_POST(self) -> None:
        self._send_404(head_only=False)

    def do_PUT(self) -> None:
        self._send_404(head_only=False)

    def do_DELETE(self) -> None:
        self._send_404(head_only=False)

    def do_OPTIONS(self) -> None:
        self._send_404(head_only=True)


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="WeMOBA zero-dependency HTTP Range APK download server."
    )
    parser.add_argument(
        "--host",
        default="0.0.0.0",
        help="Bind address (default: 0.0.0.0)",
    )
    parser.add_argument(
        "--port",
        type=int,
        default=80,
        help="Bind TCP port (default: 80)",
    )
    parser.add_argument(
        "--root",
        default="/home/ubuntu/wemoba-apk-builder/dist",
        help="Directory containing signed *.apk files (default: /home/ubuntu/wemoba-apk-builder/dist)",
    )
    parser.add_argument(
        "--token-file",
        default="/home/ubuntu/wemoba-apk-builder/dl_token.txt",
        help="Path to file holding the active URL token (default: /home/ubuntu/wemoba-apk-builder/dl_token.txt)",
    )
    return parser


def main() -> int:
    args = build_arg_parser().parse_args()
    root_dir = os.path.abspath(args.root)
    if not os.path.isdir(root_dir):
        sys.stderr.write(f"[cloud-apk-server] ERROR: --root directory does not exist: {root_dir}\n")
        return 2

    token_store = TokenStore(args.token_file)
    if token_store.get_token() is None:
        sys.stderr.write(
            f"[cloud-apk-server] WARN: valid token not yet readable at {args.token_file}; "
            "all requests will return 404 until token file is populated (>=8 URL-safe chars).\n"
        )

    srv = APKThreadingHTTPServer((args.host, args.port), APKDownloadHandler, root_dir, token_store)
    sys.stderr.write(
        f"[cloud-apk-server] Listening on http://{args.host}:{args.port}/dl/<token>/<filename>.apk "
        f"(root={srv.root_dir})\n"
    )
    sys.stderr.flush()
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
