"""Read-only LAN gateway for a Samsung TV. Runs separately from the media server."""

import argparse
import hmac
import http.client
import json
import os
import re
import secrets
import socket
import threading
import time
from http.cookies import SimpleCookie
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, quote, urlsplit

ROOT = Path(__file__).resolve().parent.parent
STATE = ROOT / "src" / "BenosMediaServer.Server" / "data" / "tv-gateway"
ID = r"[A-Za-z0-9_-]{1,128}"
TYPES = {
    ".mp4": "video/mp4", ".m4v": "video/mp4", ".mkv": "video/x-matroska",
    ".webm": "video/webm", ".avi": "video/x-msvideo", ".mov": "video/quicktime",
    ".mts": "video/mp2t", ".m2ts": "video/mp2t", ".ts": "video/mp2t",
    ".mpg": "video/mpeg",
}

CSS = """
*{box-sizing:border-box}
body{margin:0;background:#11151c;color:#f2f4f8;font-family:Arial,sans-serif;font-size:22px;padding:32px 48px}
h1{font-size:36px;margin:0 0 24px}h2{font-size:28px}
button,input,select{font:inherit;color:#fff;background:#252d3a;border:2px solid #465164;border-radius:8px;padding:12px 18px}
button{cursor:pointer}button:focus,input:focus,select:focus,video:focus{outline:4px solid #ffd45c;outline-offset:2px}
nav{display:flex;flex-wrap:wrap;margin-bottom:20px}
nav>*{margin:0 12px 12px 0}
nav button.active{background:#245a91}
#search{width:100%;margin-bottom:24px}
#grid{display:flex;flex-wrap:wrap}
.card{width:calc(25% - 18px);margin:0 18px 18px 0;text-align:left;padding:10px;min-height:150px;overflow:hidden}
.card img{display:block;width:100%;height:160px;object-fit:contain;background:#0b0e13;margin-bottom:10px}
.card span{display:block;overflow-wrap:break-word}
#status{min-height:30px;color:#c5cedb}
#pages{margin-top:24px;display:flex;align-items:center}
#pages>*{margin-right:20px}
video{display:block;width:100%;height:72vh;background:#000;margin:20px 0}
#pin{width:300px;font-size:36px;letter-spacing:8px}
[hidden]{display:none!important}
@media(max-width:800px){body{padding:16px;font-size:16px}.card{width:calc(50% - 9px)}}
"""

JS = r"""
(function () {
  var $ = function (id) { return document.getElementById(id); };
  var library = "", page = 0, query = "", sequence = 0, timer = null, lastFocus = null;
  var video = $("video");

  function show(id, visible) { $(id).hidden = !visible; }
  function request(url) {
    return fetch(url, {credentials: "same-origin"}).then(function (r) {
      if (r.status === 401) {
        closePlayer();
        show("browse", false); show("login", true);
        $("pin").focus();
        throw new Error("Enter the PIN to continue.");
      }
      if (!r.ok) throw new Error("Unable to load media (" + r.status + ").");
      return r.json();
    });
  }
  function fail(e) { $("status").textContent = e.message; }
  function init() {
    request("/tv/libraries").then(function (libs) {
      show("login", false); show("browse", true);
      var nav = $("libraries");
      nav.innerHTML = "";
      [{id: "", name: "All videos"}].concat(libs).forEach(function (lib) {
        var b = document.createElement("button");
        b.textContent = lib.name;
        b.setAttribute("data-library", lib.id);
        b.onclick = function () { library = lib.id; page = 0; load(); };
        nav.appendChild(b);
      });
      load();
    }).catch(fail);
  }
  function load() {
    var seq = ++sequence;
    var buttons = $("libraries").getElementsByTagName("button");
    for (var i = 0; i < buttons.length; i++) {
      buttons[i].className = buttons[i].getAttribute("data-library") === library ? "active" : "";
    }
    $("status").textContent = "Loading...";
    request("/tv/items?library=" + encodeURIComponent(library) + "&page=" + page +
            "&q=" + encodeURIComponent(query)).then(function (data) {
      if (seq !== sequence) return;
      var grid = $("grid");
      grid.innerHTML = "";
      data.items.forEach(function (item) {
        var b = document.createElement("button");
        b.className = "card";
        var img = document.createElement("img");
        img.alt = "";
        img.loading = "lazy";
        img.onerror = function () { img.style.visibility = "hidden"; };
        img.src = "/tv/media/" + encodeURIComponent(item.id) + "/poster";
        var title = document.createElement("span");
        title.textContent = item.title + (item.year ? " (" + item.year + ")" : "");
        b.appendChild(img); b.appendChild(title);
        b.onclick = function () { play(item, b); };
        grid.appendChild(b);
      });
      $("status").textContent = data.total ? data.total + " videos" : "No videos found.";
      $("page").textContent = "Page " + (page + 1) + " of " + Math.max(1, data.pages);
      $("prev").disabled = page === 0;
      $("next").disabled = page + 1 >= data.pages;
    }).catch(function (e) { if (seq === sequence) fail(e); });
  }
  function play(item, button) {
    lastFocus = button;
    show("browse", false); show("player", true);
    $("title").textContent = item.title;
    $("play-status").textContent = "";
    video.src = "/tv/media/" + encodeURIComponent(item.id) + "/stream";
    var p = video.play();
    if (p && p.catch) p.catch(function (e) {
      if (e.name === "NotAllowedError") $("play-status").textContent = "Press play to start the video.";
    });
    $("back").focus();
  }
  function closePlayer() {
    video.pause();
    video.removeAttribute("src");
    video.load();
    show("player", false);
    if ($("login").hidden) show("browse", true);
    if (lastFocus && document.documentElement.contains(lastFocus)) lastFocus.focus();
  }
  video.onerror = function () {
    if (video.getAttribute("src")) $("play-status").textContent = "The TV browser cannot play this video.";
  };
  $("back").onclick = closePlayer;
  $("toggle").onclick = function () {
    if (video.paused) {
      var p = video.play();
      if (p && p.catch) p.catch(function () {});
    } else video.pause();
  };
  $("rewind").onclick = function () { video.currentTime = Math.max(0, video.currentTime - 10); };
  $("forward").onclick = function () { video.currentTime = Math.min(video.duration || 0, video.currentTime + 10); };
  $("prev").onclick = function () { if (page > 0) { page--; load(); } };
  $("next").onclick = function () { page++; load(); };
  $("search").oninput = function () {
    clearTimeout(timer);
    timer = setTimeout(function () { query = $("search").value; page = 0; load(); }, 300);
  };
  document.addEventListener("keydown", function (e) {
    var k = e.keyCode;
    if ((k === 27 || k === 10009) && !$("player").hidden) {
      e.preventDefault(); closePlayer(); return;
    }
    if (!$("player").hidden) {
      if (k === 415) { video.play(); e.preventDefault(); return; }
      if (k === 19) { video.pause(); e.preventDefault(); return; }
      if (k === 10252) { $("toggle").click(); e.preventDefault(); return; }
    }
    if (k < 37 || k > 40) return;
    var current = document.activeElement;
    if (current === video || ((current === $("search") || current === $("pin")) && (k === 37 || k === 39))) return;
    var nodes = document.querySelectorAll("button,input,video");
    var best = null, bestScore = Infinity;
    var a = current.getBoundingClientRect();
    for (var i = 0; i < nodes.length; i++) {
      var n = nodes[i];
      if (n === current || n.disabled || !n.getClientRects().length) continue;
      var b = n.getBoundingClientRect();
      var dx = (b.left + b.right - a.left - a.right) / 2;
      var dy = (b.top + b.bottom - a.top - a.bottom) / 2;
      var primary = k === 37 ? -dx : k === 39 ? dx : k === 38 ? -dy : dy;
      var secondary = (k === 37 || k === 39) ? Math.abs(dy) : Math.abs(dx);
      if (primary <= 1) continue;
      var score = primary + secondary * 2;
      if (score < bestScore) { bestScore = score; best = n; }
    }
    if (best) {
      e.preventDefault(); best.focus();
      best.scrollIntoView({block: "nearest", inline: "nearest"});
    }
  });
  init();
})();
"""

PAGE = """<!doctype html>
<html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Benos Media Server - TV</title><link rel="stylesheet" href="/tv.css"></head>
<body><h1>Benos Media Server</h1>
<section id="login" hidden><form method="post" action="/login">
<p><label for="pin">Enter the TV access PIN</label></p>
<p><input id="pin" name="pin" type="password" inputmode="numeric" pattern="[0-9]{6}" maxlength="6" autocomplete="off" required></p>
<button type="submit">Connect</button>LOGIN_ERROR</form></section>
<section id="browse" hidden>
<nav id="libraries" aria-label="Libraries"></nav>
<input id="search" type="search" placeholder="Search videos" aria-label="Search videos">
<p id="status" role="status"></p><div id="grid"></div>
<div id="pages"><button id="prev">Previous</button><span id="page"></span><button id="next">Next</button></div>
</section>
<section id="player" hidden><h2 id="title"></h2>
<nav><button id="back">Back to library</button><button id="rewind">Back 10 seconds</button>
<button id="toggle">Play / pause</button><button id="forward">Forward 10 seconds</button></nav>
<video id="video" controls playsinline></video><p id="play-status" role="status"></p>
</section><script src="/tv.js"></script></body></html>"""


class Gateway(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = False

    def server_bind(self):
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()

    def __init__(self, args, pin):
        self.args = args
        self.pin = pin
        self.sessions = {}
        self.failures = []
        self.lock = threading.Lock()
        self.cache_lock = threading.Lock()
        self.cache_time = 0
        self.items = []
        self.by_id = {}
        super().__init__((args.bind, args.port), Handler)

    def upstream_json(self, path):
        conn = http.client.HTTPConnection("127.0.0.1", self.args.backend_port, timeout=30)
        try:
            conn.request("GET", path)
            response = conn.getresponse()
            if response.status != 200:
                raise OSError(f"Media server returned {response.status}")
            return json.loads(response.read())
        finally:
            conn.close()

    def catalog(self):
        with self.cache_lock:
            if time.monotonic() - self.cache_time > 15 or not self.cache_time:
                items = [i for i in self.upstream_json("/api/library/items") if not i.get("missing")]
                def title(i):
                    if i.get("isSeries") and i.get("showTitle"):
                        season = i.get("season") or 0
                        episode = i.get("episode") or 0
                        return f'{i["showTitle"]} S{season:02d}E{episode:02d} - {i.get("title") or i.get("fileName") or ""}'
                    return i.get("title") or i.get("fileName") or "Untitled"
                items.sort(key=lambda i: title(i).casefold())
                self.items = items
                self.by_id = {i["id"]: i for i in items}
                self.titles = {i["id"]: title(i) for i in items}
                self.cache_time = time.monotonic()
            return self.items


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "BenosTV"
    timeout = 60

    def log_message(self, fmt, *args):
        pass

    def send_headers(self, status, content_type, length=None, extra=None):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        if length is not None:
            self.send_header("Content-Length", str(length))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("X-Frame-Options", "DENY")
        self.send_header("Referrer-Policy", "same-origin")
        self.send_header("Cross-Origin-Resource-Policy", "same-origin")
        self.send_header("Content-Security-Policy",
                         "default-src 'self'; script-src 'self'; style-src 'self'; "
                         "img-src 'self'; media-src 'self'; connect-src 'self'; "
                         "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'")
        for key, value in (extra or {}).items():
            self.send_header(key, value)
        self.end_headers()

    def send_body(self, status, body, content_type="application/json; charset=utf-8", extra=None):
        if isinstance(body, str):
            body = body.encode("utf-8")
        elif not isinstance(body, bytes):
            body = json.dumps(body).encode("utf-8")
        self.send_headers(status, content_type, len(body), extra)
        if self.command != "HEAD":
            self.wfile.write(body)

    def error(self, status, message):
        self.close_connection = True
        self.send_body(status, {"error": message}, extra={"Connection": "close"})

    def allowed(self):
        args = self.server.args
        if self.client_address[0] not in (args.tv, args.bind, "127.0.0.1"):
            self.error(403, "This device is not allowed to connect.")
            return False
        expected = f"{args.bind}:{self.server.server_address[1]}"
        if self.headers.get("Host") != expected:
            self.error(403, "Invalid host.")
            return False
        origin = self.headers.get("Origin")
        if origin is not None and origin != f"http://{expected}":
            self.error(403, "Requests from other websites are blocked.")
            return False
        site = self.headers.get("Sec-Fetch-Site")
        if site and site not in ("same-origin", "none"):
            self.error(403, "Requests from other websites are blocked.")
            return False
        return True

    def authenticated(self):
        cookie = SimpleCookie()
        try:
            cookie.load(self.headers.get("Cookie", ""))
        except Exception:
            return False
        token = cookie.get("benos_tv")
        if not token:
            return False
        with self.server.lock:
            return self.server.sessions.get(token.value, 0) > time.time()

    def do_GET(self):
        try:
            self.handle_get()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError):
            self.close_connection = True
        except (OSError, http.client.HTTPException, ValueError):
            # Close the connection if streaming has already started.
            if getattr(self, "streaming", False):
                self.close_connection = True
            else:
                self.error(502, "The media server is unavailable.")

    do_HEAD = do_GET

    def handle_get(self):
        self.streaming = False
        if not self.allowed():
            return
        url = urlsplit(self.path)
        path = url.path
        if path == "/":
            return self.send_body(200, PAGE.replace("LOGIN_ERROR", ""), "text/html; charset=utf-8")
        if path == "/tv.css":
            return self.send_body(200, CSS, "text/css; charset=utf-8")
        if path == "/tv.js":
            return self.send_body(200, JS, "application/javascript; charset=utf-8")
        if not self.authenticated():
            return self.error(401, "Enter the TV access PIN.")
        if path == "/tv/libraries":
            libs = self.server.upstream_json("/api/libraries")
            return self.send_body(200, [{"id": lib["id"], "name": lib["name"]} for lib in libs])
        if path == "/tv/items":
            params = parse_qs(url.query)
            library = params.get("library", [""])[0]
            query = params.get("q", [""])[0].casefold()
            try:
                page = max(0, int(params.get("page", ["0"])[0]))
            except ValueError:
                return self.error(400, "Invalid page.")
            items = self.server.catalog()
            titles = self.server.titles
            selected = [
                i for i in items
                if (not library or i.get("libraryId") == library)
                and (not query or query in titles.get(i["id"], "").casefold())
            ]
            size = 24
            pages = (len(selected) + size - 1) // size
            page = min(page, max(0, pages - 1))
            result = [
                {"id": i["id"], "title": titles.get(i["id"], ""), "year": i.get("year")}
                for i in selected[page * size:(page + 1) * size]
            ]
            return self.send_body(200, {"items": result, "total": len(selected), "pages": pages})
        match = re.fullmatch(rf"/tv/media/({ID})/(poster|stream)", path)
        if match:
            item_id, kind = match.groups()
            self.server.catalog()
            item = self.server.by_id.get(item_id)
            if item is None:
                return self.error(404, "Video not found.")
            return self.proxy_media(item, kind)
        return self.error(404, "Not found.")

    def proxy_media(self, item, kind):
        extension = Path(item.get("relativePath") or "").suffix.lower()
        endpoint = kind
        if kind == "stream" and extension in (".mts", ".m2ts", ".ts"):
            endpoint = "compatible-stream"
        headers = {}
        if kind == "stream":
            for name in ("Range", "If-Range"):
                if self.headers.get(name):
                    headers[name] = self.headers[name]
        conn = http.client.HTTPConnection("127.0.0.1", self.server.args.backend_port, timeout=300)
        try:
            conn.request("GET", f'/api/library/items/{quote(item["id"], safe="")}/{endpoint}', headers=headers)
            response = conn.getresponse()
            if response.status not in (200, 206, 416):
                return self.error(404 if response.status == 404 else 502, "Media is unavailable.")
            content_type = response.getheader("Content-Type", "application/octet-stream")
            if kind == "stream":
                content_type = "video/mp4" if endpoint == "compatible-stream" else TYPES.get(extension, content_type)
            extra = {}
            for name in ("Content-Range", "Accept-Ranges", "ETag", "Last-Modified"):
                if response.getheader(name):
                    extra[name] = response.getheader(name)
            length = response.getheader("Content-Length")
            if length is None or self.command == "HEAD":
                self.close_connection = True
                extra["Connection"] = "close"
            self.send_headers(response.status, content_type, length, extra)
            self.streaming = True
            if self.command != "HEAD":
                while True:
                    chunk = response.read(128 * 1024)
                    if not chunk:
                        break
                    self.wfile.write(chunk)
        finally:
            conn.close()

    def do_POST(self):
        self.close_connection = True
        if not self.allowed():
            return
        if self.path != "/login":
            return self.error(405, "This TV connection is read-only.")
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            return self.error(400, "Invalid request.")
        if length <= 0 or length > 1024:
            return self.error(400, "Invalid request.")
        body = self.rfile.read(length).decode("utf-8", errors="replace")
        pin = parse_qs(body).get("pin", [""])[0]
        now = time.time()
        with self.server.lock:
            self.server.failures = [t for t in self.server.failures if now - t < 300]
            if len(self.server.failures) >= 10:
                limited = True
                success = False
            else:
                limited = False
                success = hmac.compare_digest(pin.encode(), self.server.pin.encode())
                if not success:
                    self.server.failures.append(now)
            if success:
                self.server.sessions = {k: v for k, v in self.server.sessions.items() if v > now}
                token = secrets.token_urlsafe(32)
                self.server.sessions[token] = now + 12 * 3600
        if limited:
            return self.error(429, "Too many attempts. Try again in five minutes.")
        if not success:
            page = PAGE.replace("LOGIN_ERROR", "<p>Incorrect PIN. Try again.</p>")
            page = page.replace('<section id="login" hidden>', '<section id="login">')
            return self.send_body(401, page, "text/html; charset=utf-8", {"Connection": "close"})
        self.send_body(303, b"", extra={
            "Location": "/",
            "Set-Cookie": f"benos_tv={token}; Path=/; HttpOnly; SameSite=Strict; Max-Age=43200",
            "Connection": "close",
        })

    def reject_write(self):
        if self.allowed():
            self.error(405, "This TV connection is read-only.")

    do_PUT = do_PATCH = do_DELETE = do_OPTIONS = reject_write


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", required=True, help="Private LAN address of this PC")
    parser.add_argument("--tv", required=True, help="LAN address of the TV")
    parser.add_argument("--port", type=int, default=8746)
    parser.add_argument("--backend-port", type=int, default=8741)
    args = parser.parse_args()

    import ipaddress
    private_networks = [ipaddress.ip_network(n) for n in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8")]
    for value in (args.bind, args.tv):
        address = ipaddress.ip_address(value)
        if not any(address in network for network in private_networks):
            parser.error("Only private LAN addresses are supported.")

    STATE.mkdir(parents=True, exist_ok=True)
    pin_file = STATE / "pin.txt"
    if pin_file.exists():
        pin = pin_file.read_text(encoding="ascii").strip()
        if not re.fullmatch(r"[0-9]{6}", pin):
            raise SystemExit(f"Invalid PIN file: {pin_file}")
    else:
        pin = f"{secrets.randbelow(1000000):06d}"
        pin_file.write_text(pin, encoding="ascii")

    with Gateway(args, pin) as server:
        (STATE / "gateway.pid").write_text(str(os.getpid()), encoding="ascii")
        print(f"TV gateway listening on http://{args.bind}:{args.port}", flush=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
