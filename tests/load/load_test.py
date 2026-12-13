import concurrent.futures
import json
import math
import time
import urllib.request

BASE = "http://127.0.0.1:8080"
PATHS = ["/health/live", "/api/car/references?pageSize=10&pageNumber=0", "/api/car/filters"]

def request(path):
    start = time.monotonic()
    try:
        with urllib.request.urlopen(BASE + path, timeout=10) as response:
            data = json.load(response)
            valid = response.status == 200 and isinstance(data, dict)
            if "references" in path:
                valid = valid and isinstance(data.get("items"), list) and isinstance(data.get("totalCount"), int)
            if "filters" in path:
                valid = valid and isinstance(data.get("companies"), list) and isinstance(data.get("models"), list)
            return path, valid, (time.monotonic()-start)*1000
    except Exception:
        return path, False, (time.monotonic()-start)*1000

failed = False
for concurrency in (1, 10, 25):
    start = time.monotonic()
    with concurrent.futures.ThreadPoolExecutor(max_workers=concurrency) as pool:
        results = list(pool.map(request, PATHS * 30))
    elapsed = time.monotonic()-start
    for path in PATHS:
        rows = [r for r in results if r[0] == path]
        times = sorted(r[2] for r in rows)
        p95 = times[math.ceil(.95*len(times))-1]
        errors = sum(not r[1] for r in rows)
        print(json.dumps(dict(concurrency=concurrency, path=path, requests=len(rows), errors=errors, p95_ms=round(p95,2), max_ms=round(max(times),2), batch_rps=round(len(results)/elapsed,2))), flush=True)
        failed |= errors > 0 or p95 > 2000
if failed:
    raise SystemExit("Load baseline failed")
