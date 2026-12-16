import hmac
import json
import multiprocessing as mp
import os
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path


def pressure():
    try:
        stats = Path('/proc/pressure/memory').read_text().splitlines()
        return any(float(line.split()[1].split('=')[1]) >= threshold
                   for line, threshold in zip(stats, (5, 1)))
    except OSError:
        return False


def serve_model(pipe, name):
    from engine import Engine
    model = Engine(name)
    while pipe.poll(120):
        data, direction, language = pipe.recv()
        try:
            pipe.send(model.extract(data, direction, language))
        except (ValueError, OSError):
            pipe.send(None)


class Worker:
    process = None

    def stop(self):
        if self.process:
            if self.process.is_alive():
                self.process.kill()
            self.process.join()
            self.pipe.close()
            self.process = None

    def run(self, data, direction, name, language=''):
        start = time.monotonic()
        cold = not self.process or not self.process.is_alive() or name != self.name
        if cold:
            self.stop()
            self.pipe, child = mp.Pipe()
            self.name = name
            self.process = mp.Process(target=serve_model, args=(child, name), daemon=True)
            self.process.start()
            child.close()
        try:
            self.pipe.send((data, direction, language))
            if not self.pipe.poll(59):
                self.stop()
                return 504, "OCR exceeded the page timeout"
            result = self.pipe.recv()
        except (EOFError, OSError):
            self.stop()
            return 503, "OCR process exited; check the memory limit and model files"
        if result is None:
            return 422, "Invalid image or page exceeds processing limits"
        peak = Path('/sys/fs/cgroup/memory.peak')
        result.update(cold=cold, elapsedMs=round((time.monotonic()-start)*1000),
                      peakMiB=int(peak.read_text())//1048576 if peak.exists() else None)
        return 200, result


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        name = self.path.lstrip('/')
        if not hmac.compare_digest(self.headers.get('Authorization',''), 'Bearer ' + TOKEN):
            return self.send_error(403)
        size = int(self.headers.get('Content-Length', '0'))
        direction = self.headers.get('Reading-Direction','auto')
        if direction not in ('rtl','ltr','auto') or not 0 < size <= 16*1024**2 or name not in ('small','manga','korean','hybrid'):
            return self.send_error(400)
        data = self.rfile.read(size)
        if pressure():
            worker.stop()
            return self.send_error(429)
        code, result = worker.run(data, direction, name, self.headers.get('Chapter-Language',''))
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(result, allow_nan=False).encode())


if __name__ == '__main__':
    TOKEN = os.environ['OCR_TOKEN']
    if len(TOKEN) < 32:
        raise ValueError('Set a dedicated OCR token of at least 32 characters')
    worker = Worker()
    HTTPServer(('0.0.0.0', 8094), Handler).serve_forever()
