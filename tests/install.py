"""Installs, updates and uninstalls Zefirin for real, with the services of this computer. For CI: it needs all rights,
and a computer without Zefirin that nobody minds changing. It also needs openssl.

    python tests/install.py <published server> <the same, published with -p:Version=99.0.0>
"""
import base64, hashlib, http.server, json, os, platform, re, shutil, stat, struct, subprocess, sys, tempfile, threading, time, urllib.error, urllib.request, zlib

if not os.environ.get("CI"):
    sys.exit("This changes the computer. Set CI=true if that is what you want.")

windows = os.name == "nt"
older, newer = (os.path.abspath(p) for p in sys.argv[1:3])
program = "Zefirin.Server.exe" if windows else "Zefirin.Server"
root = os.path.join(os.environ["ProgramFiles"], "Zefirin") if windows else "/opt/zefirin"
versions = os.path.join(root, "versions")
settings = os.path.join(os.environ["ProgramData"], "Zefirin", "settings.json") if windows else "/etc/zefirin/settings.json"
data = os.path.join(os.environ["ProgramData"], "Zefirin", "test-drive") if windows else "/var/lib/zefirin/test-drive"
url, github = "http://127.0.0.1:8085", "http://127.0.0.1:8086"
work = tempfile.mkdtemp(prefix="zefirin-install-")
key = ""


def chunk(kind, content):
    return struct.pack(">I", len(content)) + kind + content + struct.pack(">I", zlib.crc32(kind + content))


PNG = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 8, 8, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress((b"\0" + b"\x80\x40\x20" * 8) * 8)) + chunk(b"IEND", b"")
files = {}


def run(*command, expected=0):
    ended = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    output = ended.stdout.decode(errors="replace")
    print("$", " ".join(command), "\n" + output, flush=True)
    assert expected is None or ended.returncode == expected, f"It ended with {ended.returncode}"
    return output


def installed():
    return os.path.join(versions, next(v for v in os.listdir(versions) if re.fullmatch(r"[\d.]+", v)), program)


def step(text):
    print(f"\n=== {text}", flush=True)


class GitHub(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        name = self.path[1:]
        body = files.get(name)
        if name == "latest":
            assets = [{"name": f, "browser_download_url": f"{github}/{f}"} for f in files]
            body = json.dumps({"tag_name": "v99.0.0", "html_url": "https://example.com", "body": "Notes", "published_at": "2026-12-01T00:00:00Z", "assets": assets}).encode()
        self.send_response(200 if body else 404)
        self.send_header("Content-Length", str(len(body or b"")))
        self.end_headers()
        self.wfile.write(body or b"")

    def log_message(self, *_):
        pass


def publish(settings_of_program=None):
    folder = os.path.join(work, "zefirin-99.0.0")
    shutil.rmtree(folder, ignore_errors=True)
    shutil.copytree(newer, folder)
    if settings_of_program:
        with open(os.path.join(folder, "appsettings.json"), "w") as file:
            file.write(settings_of_program)
    arch = {"x86_64": "x64", "amd64": "x64", "aarch64": "arm64", "arm64": "arm64"}[platform.machine().lower()]
    base = os.path.join(work, f"zefirin-99.0.0-{'win' if windows else 'linux'}-{arch}")
    path = shutil.make_archive(base, "zip" if windows else "gztar", work, "zefirin-99.0.0")
    with open(path, "rb") as file:
        content = file.read()
    manifest = json.dumps({"version": "99.0.0", "database": 1, "storage": 1, "files": [{"name": os.path.basename(path), "size": len(content), "sha256": hashlib.sha256(content).hexdigest()}]}).encode()
    with open(os.path.join(work, "release.json"), "wb") as file:
        file.write(manifest)
    signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", os.path.join(work, "key.pem"), os.path.join(work, "release.json")], check=True, stdout=subprocess.PIPE).stdout
    files.clear()
    files.update({os.path.basename(path): content, "release.json": manifest, "release.json.sig": base64.b64encode(signature)})


def api(method, path, body=None, content_type="application/json"):
    request = urllib.request.Request(url + path, body.encode() if isinstance(body, str) else body, {"Authorization": f"Bearer {key}", "Content-Type": content_type}, method=method)
    with urllib.request.urlopen(request, timeout=30) as response:
        return response.read().decode()


def answers():
    try:
        return api("GET", "/health") == "ok"
    except (urllib.error.URLError, ConnectionError, TimeoutError):
        return False


def check(version):
    assert api("GET", "/v1/projects/shop/files/a.txt") == "hello"
    assert json.loads(api("GET", "/v1/updates"))["version"] == version


def wait(condition, seconds):
    end = time.monotonic() + seconds
    while not condition():
        assert time.monotonic() < end, "It took too long."
        time.sleep(0.5)


threading.Thread(target=http.server.ThreadingHTTPServer(("127.0.0.1", 8086), GitHub).serve_forever, daemon=True).start()
try:
    assert not os.path.exists(root) and not os.path.exists(settings), "Zefirin is installed here already."
    subprocess.run(["openssl", "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", os.path.join(work, "key.pem")], check=True)
    public = subprocess.run(["openssl", "ec", "-in", os.path.join(work, "key.pem"), "-pubout"], check=True, stdout=subprocess.PIPE).stdout.decode()

    step("Install")
    run(os.path.join(older, program), "install", "--data", data, "--port", "8085", "--yes")
    with open(os.path.join(data, "meta", "admin.key")) as file:
        key = file.read().strip()
    api("POST", "/v1/projects", '{"slug":"shop"}')
    api("PUT", "/v1/projects/shop/files/a.txt", "hello", "text/plain")
    # An image worker has its own sandbox, which has to work inside the service's.
    api("PUT", "/v1/projects/shop/files/a.png", PNG, "image/png")
    assert json.loads(api("GET", "/v1/projects/shop/images/a.png"))["width"] == 8
    version = os.path.basename(os.path.dirname(installed()))
    check(version)
    assert "installed already" in run(os.path.join(older, program), "install", "--yes", expected=1)

    step("The server has few rights")
    if windows:
        assert r"NT SERVICE\Zefirin" in run("sc.exe", "qc", "Zefirin")
        assert r"BUILTIN\Users" not in run("icacls.exe", data)
    else:
        assert run("ps", "-o", "user=", "-C", program).split()[0] == "zefirin"
        for path in (root, versions, installed(), settings):
            run("runuser", "-u", "zefirin", "--", "test", "-w", path, expected=1)
        assert stat.S_IMODE(os.stat(settings).st_mode) == 0o640 and stat.S_IMODE(os.stat(data).st_mode) == 0o750

    with open(settings) as file:
        content = json.load(file)
    content["AllowedHosts"] = "files.example.com;127.0.0.1"
    content["Zefirin"]["Updates"] = {"Source": f"{github}/latest", "PublicKey": public}
    with open(settings, "w") as file:
        json.dump(content, file)
    if windows:
        run("powershell.exe", "-NoProfile", "-Command", "Restart-Service Zefirin")
    else:
        run("systemctl", "restart", "zefirin")
    wait(answers, 60)

    step("An update that does not start")
    publish('{ "Zefirin": { "Storage": { "CompressionLevel": 99 } } }')
    assert "runs again" in run(installed(), "update", "--yes", expected=1)
    check(version)

    step("An update")
    publish()
    assert "Completed" in run(installed(), "update", "--yes")
    check("99.0.0")
    wait(lambda: os.listdir(versions) == ["99.0.0"], 90)
    assert "newest version" in run(installed(), "update", "--yes")

    step("Uninstall")
    run(os.path.join(newer, program), "uninstall", "--yes")
    assert not answers() and not os.path.exists(root)
    assert os.path.exists(settings) and os.path.exists(os.path.join(data, "drive.id"))

    step("Install it again with the settings and files from before")
    run(os.path.join(older, program), "install", "--yes")
    check(version)
    run(os.path.join(older, program), "uninstall", "--yes")
    print("\nAll passed.")
except BaseException:
    if windows:
        run("powershell.exe", "-NoProfile", "-Command", "Get-WinEvent -LogName Application -MaxEvents 30 | Format-List TimeCreated, ProviderName, Message; Get-Service Zefirin*", expected=None)
    else:
        run("journalctl", "--no-pager", "-n", "100", "-u", "zefirin", "-u", "zefirin-update", expected=None)
    raise
finally:
    shutil.rmtree(work, ignore_errors=True)
