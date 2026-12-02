"""Bounded read-only HTTP load diagnostics for the private LOCUS service.

Persistent connections, warmup outside the sample, 10 simultaneous clients.
Measures full request/response latency, including JSON bytes and network.
No credentials, response bodies, or request identifiers in the report.
"""
from concurrent.futures import ThreadPoolExecutor
import http.client
import json
import math
import os
import platform
import threading
import time
from urllib.parse import urlsplit

CLIENTS = 10
SAMPLES_PER_CLIENT = 12
MAX_RESPONSE = 2 * 1024 * 1024
TARGET_MS = 250

def percentile(values, p):
    ordered = sorted(values)
    return round(ordered[max(0, math.ceil(len(ordered) * p)-1)], 3)

def measure(origin, name, path, bearer=None):
    target = urlsplit(origin)
    if (target.scheme not in ("http", "https") or not target.hostname or
            target.path not in ("", "/") or target.query or target.fragment or
            target.username or target.password or not path.startswith("/api/v1/")):
        raise ValueError("Invalid private load target")
    # Only loopback HTTP is allowed by this private diagnostic.
    if target.scheme == "http" and target.hostname not in ("127.0.0.1", "::1", "localhost"):
        raise ValueError("Non-loopback HTTP is unsupported")
    headers = {"Accept": "application/json"}
    if bearer is not None:
        headers["Authorization"] = "Bearer " + bearer
    connection_class = http.client.HTTPSConnection if target.scheme == "https" else http.client.HTTPConnection
    ready = threading.Barrier(CLIENTS, timeout=30)

    def request(connection):
        connection.request("GET", path, headers=headers)
        with connection.getresponse() as response:
            status = response.status
            body = response.read(MAX_RESPONSE+1)
        if status != 200 or len(body) > MAX_RESPONSE:
            raise RuntimeError(f"Load request failed: HTTP {status}, bytes {len(body)}")
        return body

    def worker(_):
        connection = connection_class(target.hostname, target.port, timeout=15)
        try:
            # Warm the connection and verify response shape outside samples.
            warm = json.loads(request(connection))
            if not isinstance(warm, dict) or not isinstance(warm.get("items"), list):
                raise RuntimeError("Unexpected load response contract")
            ready.wait()
            timings = []
            for _ in range(SAMPLES_PER_CLIENT):
                start = time.perf_counter_ns()
                body = request(connection)
                timings.append((time.perf_counter_ns()-start)/1_000_000)
                # Validate outside latency interval; never skip failed reads.
                if not isinstance(json.loads(body).get("items"), list):
                    raise RuntimeError("Unexpected load response contract")
            return timings
        except BaseException:
            ready.abort()
            raise
        finally:
            connection.close()

    with ThreadPoolExecutor(max_workers=CLIENTS) as pool:
        timings = [sample for client in pool.map(worker, range(CLIENTS)) for sample in client]
    p95 = percentile(timings, .95)
    return {"endpoint": name, "clients": CLIENTS, "samples": len(timings),
            "p50Ms": percentile(timings, .50), "p95Ms": p95,
            "p99Ms": percentile(timings, .99), "maxMs": round(max(timings),3),
            "targetP95Ms": TARGET_MS, "withinTarget": p95 <= TARGET_MS}

def report(origin, endpoints, dataset):
    # CI runner hardware is descriptive, not the declared release host.
    memory = None
    try:
        with open("/proc/meminfo", encoding="ascii") as info:
            memory = int(next(line.split()[1] for line in info if line.startswith("MemTotal:"))) * 1024
    except (OSError, StopIteration, ValueError):
        pass
    results = [measure(origin, *endpoint) for endpoint in endpoints]
    return {"dataset": dataset, "hardware": {"architecture": platform.machine(),
            "logicalCpus": os.cpu_count(), "memoryBytes": memory},
            "results": results, "withinTarget": all(row["withinTarget"] for row in results)}
