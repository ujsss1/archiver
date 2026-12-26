"""Проверка локального сервиса после перезапуска, в том числе на архивах старого CLI."""
import argparse
import hashlib
import http.client
import json
import os
from pathlib import Path
import random
import socket
import subprocess
import time
from contextlib import contextmanager


parser = argparse.ArgumentParser()
parser.add_argument("service", type=Path)
parser.add_argument("folders", type=Path, nargs="+")
parser.add_argument("--old-cli", type=Path)
parser.add_argument("--bash-check", type=Path, help="Новая папка для service-check.sh")
args = parser.parse_args()
host = "127.0.0.1"
environment = dict(os.environ, ARENA_TOKEN="local-test", Logging__LogLevel__Default="Warning")
hidden = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def request(port, action, data=None, timeout=10):
    headers = {"Authorization": "Bearer local-test", "Content-Type": "application/octet-stream"}
    connection = http.client.HTTPConnection(host, port, timeout=timeout)
    try:
        if data is None:
            connection.request("GET", "/v1/" + action)
        else:
            chunks = (data[i:i + 16384] for i in range(0, len(data), 16384))
            connection.request("POST", "/v1/" + action, chunks, headers, encode_chunked=True)
        response = connection.getresponse()
        return response.status, response.read()
    finally:
        connection.close()


@contextmanager
def service():
    with socket.socket() as sock:
        sock.bind((host, 0))
        port = sock.getsockname()[1]
    url = f"http://{host}:{port}"
    process = subprocess.Popen(["dotnet", args.service, "--urls", url], env=environment,
                               creationflags=hidden)
    try:
        for _ in range(150):
            if process.poll() is not None:
                raise RuntimeError("Сервис завершился до проверки")
            try:
                status, body = request(port, "health")
                if status == 200 and json.loads(body)["status"] == "ok":
                    break
            except OSError:
                time.sleep(0.1)
        else:
            raise RuntimeError("Сервис не запустился")
        yield port, url
    finally:
        if process.poll() is None:
            process.terminate()
        process.wait(timeout=15)


def timed(port, action, data, name, length):
    limit = 10 + length / 500000
    started = time.perf_counter()
    status, body = request(port, action, data, timeout=limit)
    seconds = time.perf_counter() - started
    if status != 200 or seconds > limit:
        raise RuntimeError((name, action, status, seconds, body[:160]))
    return body, seconds


items = []
worst_encode = worst_decode = 0
files = [file for folder in args.folders for file in sorted(folder.iterdir()) if file.is_file()]
if not files:
    raise ValueError("Нет входных файлов")
if args.old_cli:
    for file in files:
        old = subprocess.run(["dotnet", args.old_cli, "compress", file, "-"], capture_output=True,
                             creationflags=hidden, check=True, timeout=220)
        items.append((file, old.stdout, "старый"))
    print("Старых архивов:", len(items), flush=True)

with service() as (port, url):
    if args.bash_check:
        if args.bash_check.exists():
            raise FileExistsError(args.bash_check)
        bash = "C:/Program Files/Git/bin/bash.exe" if os.name == "nt" else "bash"
        subprocess.run([bash, "scripts/service-check.sh", url, args.bash_check.as_posix()],
                       env=environment, creationflags=hidden, check=True, timeout=150)
    for file in files:
        raw = file.read_bytes()
        packed, elapsed = timed(port, "compress", raw, file, len(raw))
        worst_encode = max(worst_encode, elapsed)
        if len(packed) > 2 * len(raw) + 1024:
            raise ValueError(f"Слишком большой архив {file}")
        items.append((file, packed, "новый"))
    print("Новых архивов:", len(files), flush=True)

random.Random(27).shuffle(items)
with service() as (port, _):
    for file, packed, version in items:
        raw = file.read_bytes()
        restored, elapsed = timed(port, "decompress", packed, file, len(raw))
        worst_decode = max(worst_decode, elapsed)
        if restored != raw or hashlib.sha256(restored).digest() != hashlib.sha256(raw).digest():
            raise ValueError(f"Не совпало после перезапуска: {version}, {file}")
        status, error = request(port, "decompress", packed[:-1])
        if status != 400 or "error" not in json.loads(error):
            raise ValueError(f"Сервис принял обрезанный архив: {version}, {file}, {status}")
    if request(port, "health")[0] != 200:
        raise RuntimeError("Сервис не ответил после проверки повреждённых архивов")
print(f"Проверено {len(items)} архивов и столько же обрезанных копий.")
print(f"Худшее время HTTP, сжатие {worst_encode:.3f} с, распаковка {worst_decode:.3f} с")
