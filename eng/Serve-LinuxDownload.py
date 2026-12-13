import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import re
import shutil


class DownloadHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_download(include_body=True)

    def do_HEAD(self):
        self.send_download(include_body=False)

    def send_download(self, include_body):
        file = self.server.downloads.get(self.path)
        if file is None and self.server.repository and self.path.startswith("/packages/"):
            route = self.path.removeprefix("/packages/")
            if re.fullmatch(r"[A-Za-z0-9_./+-]+", route) and all(
                segment not in {"", ".", ".."} for segment in route.split("/")
            ):
                candidate = (self.server.repository / route).resolve()
                if candidate.is_relative_to(self.server.repository) and candidate.is_file():
                    file = candidate
        if file is None:
            self.send_error(404)
            return
        try:
            with file.open("rb") as content:
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Length", str(file.stat().st_size))
                self.send_header("Content-Disposition", f'attachment; filename="{file.name}"')
                self.send_header("X-Content-Type-Options", "nosniff")
                self.end_headers()
                if include_body:
                    shutil.copyfileobj(content, self.wfile, length=256 * 1024)
        except (BrokenPipeError, ConnectionResetError):
            return


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Serve one Sound Relay installer and its checksum.")
    parser.add_argument("installer", type=Path)
    parser.add_argument("--port", type=int, default=43906)
    parser.add_argument("--repository", type=Path)
    args = parser.parse_args()
    installer = args.installer.resolve(strict=True)
    checksum = installer.with_suffix(".sh.sha256")
    if not installer.is_file() or installer.suffix != ".sh" or not checksum.is_file():
        parser.error("Provide a packaged installer with its adjacent SHA-256 file.")
    with ThreadingHTTPServer(("127.0.0.1", args.port), DownloadHandler) as server:
        server.downloads = {"/install-linux-x64.sh": installer, "/install-linux-x64.sh.sha256": checksum}
        server.repository = args.repository.resolve(strict=True) if args.repository else None
        if server.repository and not server.repository.is_dir():
            parser.error("The package repository must be a directory.")
        server.serve_forever()
