"""Serve a single prepared Potree cache on loopback with byte range support."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import mimetypes
from pathlib import Path
import re
import sys
from urllib.parse import unquote, urlsplit


def start(root, token):
    class PreviewHandler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_HEAD(self):
            self.serve_file(False)

        def do_GET(self):
            self.serve_file(True)

        def serve_file(self, body):
            request = unquote(urlsplit(self.path).path).split('/')
            if (len(request) < 3 or request[:2] != ['', token]
                    or any(segment in ('', '.', '..') or '\\' in segment or ':' in segment or '\0' in segment
                           for segment in request[2:])):
                self.send_error(404)
                return
            if request[2] not in ('preview.html', 'libs', 'pointclouds'):
                self.send_error(404)
                return
            try:
                path = root.joinpath(*request[2:]).resolve(strict=True)
                if not path.is_relative_to(root) or not path.is_file():
                    raise FileNotFoundError
                with path.open('rb') as stream:
                    length = path.stat().st_size
                    offset, end, status = 0, length - 1, 200
                    if self.headers.get('Range'):
                        span = re.fullmatch(r'bytes=(\d{1,19})-(\d{0,19})', self.headers['Range'])
                        if span:
                            offset = int(span[1])
                            end = min(length - 1, int(span[2])) if span[2] else length - 1
                        if not span or offset > end:
                            self.send_response(416)
                            self.send_header('Content-Range', f'bytes */{length}')
                            self.end_headers()
                            return
                        status = 206
                    remaining = end - offset + 1
                    self.send_response(status)
                    kind = mimetypes.guess_type(path.name)[0] or 'application/octet-stream'
                    self.send_header('Content-Type', kind)
                    self.send_header('Content-Length', str(remaining))
                    self.send_header('Accept-Ranges', 'bytes')
                    self.send_header('Referrer-Policy', 'no-referrer')
                    self.send_header('Content-Security-Policy', "default-src 'self' data: blob:; connect-src 'self' blob:; "
                        "script-src 'self' 'unsafe-inline' 'unsafe-eval' blob:; style-src 'self' 'unsafe-inline'; "
                        "object-src 'none'; frame-ancestors 'none'")
                    if status == 206:
                        self.send_header('Content-Range', f'bytes {offset}-{end}/{length}')
                    self.end_headers()
                    if body:
                        stream.seek(offset)
                        while remaining:
                            block = stream.read(min(remaining, 65536))
                            if not block:
                                break
                            self.wfile.write(block)
                            remaining -= len(block)
            except (FileNotFoundError, PermissionError, ValueError):
                self.send_error(404)
            except (ConnectionResetError, BrokenPipeError):
                pass

    with ThreadingHTTPServer(('127.0.0.1', 0), PreviewHandler) as server:
        print(server.server_address[1], flush=True)
        server.serve_forever()


if __name__ == '__main__':
    start(Path(sys.argv[1]).resolve(strict=True), sys.argv[2])
