"""Wait for host headroom and launch one short-lived MangaHub embedding batch."""

import json
import os
from pathlib import Path
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Event
from time import monotonic
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

MIN_AVAILABLE_KIB = 1536 * 1024
MAX_PRESSURE_AVG10 = 1.0
MAX_RESPONSE_BYTES = 128 * 1024
RECHECK_SECONDS = 300


def parse_headroom(meminfo, pressure):
    try:
        available = next(int(line.split()[1]) for line in meminfo.splitlines() if line.startswith("MemAvailable:"))
        avg10 = next(float(field.split("=")[1]) for line in pressure.splitlines()
                     if line.startswith("some ") for field in line.split() if field.startswith("avg10="))
        return available, avg10
    except (StopIteration, ValueError, IndexError):
        return None


def can_start(meminfo, pressure, minimum_kib=MIN_AVAILABLE_KIB):
    metrics = parse_headroom(meminfo, pressure)
    return metrics is not None and metrics[0] >= minimum_kib and 0 <= metrics[1] < MAX_PRESSURE_AVG10


def read_headroom():
    try:
        return parse_headroom(Path("/proc/meminfo").read_text(), Path("/proc/pressure/memory").read_text())
    except OSError:
        return None


def host_has_headroom(minimum):
    metrics = read_headroom()
    return metrics is not None and metrics[0] >= minimum and 0 <= metrics[1] < MAX_PRESSURE_AVG10


def describe_headroom(minimum):
    metrics = read_headroom()
    if metrics is None:
        return "Unable to read host MemAvailable or memory pressure."
    available, pressure = metrics
    return (f"Available: {available / 1024:.0f} MiB (need {minimum / 1024:.0f}); "
            f"memory PSI avg10: {pressure:.2f}% (need < {MAX_PRESSURE_AVG10:.2f}%).")


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def request(url, token, payload=None):
    headers = {"X-MangaHub-Encoder-Token": token, "Accept": "application/json"}
    if payload is not None:
        headers["Content-Type"] = "application/json"
    with build_opener(ProxyHandler({}), NoRedirect()).open(Request(url, data=payload, headers=headers), timeout=30) as response:
        body = response.read(MAX_RESPONSE_BYTES + 1)
        if len(body) > MAX_RESPONSE_BYTES:
            raise ValueError("API result too large")
        return json.loads(body)


def encode(packet):
    script = Path(__file__).with_name("benchmark-manga-embeddings.py")
    with TemporaryDirectory() as directory:
        source = Path(directory) / "export.json"
        output = Path(directory) / "vectors.json"
        source.write_text(json.dumps(packet), encoding="utf-8")
        environment = {key: value for key, value in os.environ.items()
                       if key != "MANGAHUB_EMBEDDING_TOKEN"}
        subprocess.run([sys.executable, str(script), "--export", str(source), "--output", str(output),
                        "--threads", "1", "--batch-size", "4"],
                       env=environment, check=True, timeout=120)
        return output.read_bytes()


def run_batch(url, token, minimum, stopped):
    if stopped.is_set() or not host_has_headroom(minimum):
        return "waiting"
    packet = request(url, token)
    if not isinstance(packet.get("items"), list) or len(packet["items"]) > 8:
        raise ValueError("Unexpected encoder export")
    if not packet["items"]:
        return "idle"
    if stopped.is_set() or not host_has_headroom(minimum):
        return "waiting"
    payload = encode(packet)
    if stopped.is_set():
        return "waiting"
    result = request(url, token, payload)
    print(f"Embedding batch: {result['imported']} imported, {result['staleOrMissing']} stale, "
          f"{result['invalid']} invalid.", flush=True)
    return "processed" if result["imported"] else "idle"


def main():
    if sys.platform != "linux":
        sys.exit("The automatic scheduler requires Linux host memory metrics.")
    base = os.environ.get("MANGAHUB_EMBEDDING_API", "http://mangahub-api:8080")
    parsed = urlsplit(base)
    token = os.environ.get("MANGAHUB_EMBEDDING_TOKEN", "")
    if (parsed.scheme not in ("http", "https") or not parsed.hostname or parsed.username or parsed.password
            or parsed.query or parsed.fragment or parsed.path not in ("", "/") or len(token) < 32):
        sys.exit("Set an internal API origin and an embedding token of at least 32 characters.")
    url = base.rstrip("/") + "/internal/recommendation-embeddings"
    minimum = max(768, int(os.environ.get("MANGAHUB_EMBEDDING_MIN_AVAILABLE_MIB", "1536"))) * 1024
    os.nice(10)
    stopped = Event()
    signal.signal(signal.SIGTERM, lambda *_: stopped.set())
    signal.signal(signal.SIGINT, lambda *_: stopped.set())
    last_status = None
    next_wait_log = 0
    while not stopped.is_set():
        try:
            status = run_batch(url, token, minimum, stopped)
            now = monotonic()
            if status == "waiting" and (last_status != status or now >= next_wait_log) and not stopped.is_set():
                print(f"Waiting for host memory headroom and low memory pressure. {describe_headroom(minimum)}", flush=True)
                next_wait_log = now + 1800
            last_status = status
        except (HTTPError, URLError, OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
            # Avoid printing URLs, payloads, or credentials into container logs.
            code = f" HTTP {error.code}" if isinstance(error, HTTPError) else ""
            print(f"Embedding batch deferred: {type(error).__name__}{code}.", file=sys.stderr, flush=True)
            status = "error"
        stopped.wait(30 if status == "processed" else RECHECK_SECONDS)


if __name__ == "__main__":
    main()
