"""Parallel, resumable range downloader -> per-chunk part files, then concatenate.
Usage: python -u fast_download.py RESOLVE_URL OUT [THREADS] [CHUNK_MB]
"""
import os, sys, time, threading, queue, shutil, hashlib, requests, urllib3
from concurrent.futures import ThreadPoolExecutor, as_completed

urllib3.disable_warnings()

RESOLVE = [u.strip() for u in sys.argv[1].split(",") if u.strip()]
OUT = sys.argv[2]
THREADS = int(sys.argv[3]) if len(sys.argv) > 3 else 8
CHUNK = int(sys.argv[4]) * 1024 * 1024 if len(sys.argv) > 4 else 64 * 1024 * 1024
PARTS = OUT + ".parts"
TOTAL = 0
SHA_EXPECT = sys.argv[5] if len(sys.argv) > 5 else None

url_lock = threading.Lock()
resolved = [None] * len(RESOLVE)
resolved_at = [0.0] * len(RESOLVE)
_rr = [0]


def refresh_url(slot=None, force=False):
    with url_lock:
        if slot is None:
            _rr[0] += 1
            slot = _rr[0] % len(RESOLVE)
        now = time.time()
        if not force and resolved[slot] and now < resolved_at[slot] + 1500:
            return resolved[slot]
        last = None
        base = RESOLVE[slot]
        for attempt in range(10):
            try:
                r = requests.get(base, stream=True, allow_redirects=False, timeout=(15, 30))
                r.close()
                if r.status_code in (301, 302, 303, 307, 308):
                    resolved[slot] = r.headers["Location"]
                elif r.status_code == 200:
                    resolved[slot] = base
                else:
                    raise RuntimeError(f"resolve status {r.status_code}")
                resolved_at[slot] = time.time()
                return resolved[slot]
            except Exception as e:
                last = e
                print(f"[resolve {slot} retry {attempt}] {e}", flush=True)
                time.sleep(min(2 ** attempt, 10))
        if resolved[slot]:
            return resolved[slot]
        raise RuntimeError(f"cannot resolve URL: {last}")


def probe_size():
    url = refresh_url()
    r = requests.get(url, headers={"Range": "bytes=0-0"}, stream=True, timeout=(15, 40))
    r.close()
    if r.status_code not in (200, 206):
        raise RuntimeError(f"size probe status {r.status_code}")
    cr = r.headers.get("Content-Range", "")
    if "/" in cr:
        return int(cr.split("/")[-1])
    return int(r.headers["Content-Length"])


def worker(idx, progress_q):
    global TOTAL
    s = idx * CHUNK
    e = min(s + CHUNK - 1, TOTAL - 1)
    expected = e - s + 1
    part = os.path.join(PARTS, f"{idx:06d}.part")
    if os.path.exists(part) and os.path.getsize(part) == expected:
        return idx
    tmp = part + ".tmp"
    already = os.path.getsize(tmp) if os.path.exists(tmp) and os.path.getsize(tmp) <= expected else 0
    pos = s + already
    attempts = 0
    slot = idx % len(RESOLVE)
    with open(tmp, "ab", buffering=0) as fh:
        while pos <= e:
            attempts += 1
            if attempts > 80:
                raise RuntimeError(f"chunk {idx} failed at {pos}")
            try:
                url = refresh_url(slot=slot, force=(attempts % 6 == 0 and pos > s + already))
                headers = {"Range": f"bytes={pos}-{e}", "User-Agent": "Mozilla/5.0"}
                with requests.get(url, headers=headers, stream=True, timeout=(15, 30)) as r:
                    if r.status_code in (401, 403):
                        refresh_url(slot=slot, force=True)
                        raise RuntimeError(f"auth {r.status_code}")
                    if r.status_code not in (200, 206):
                        raise RuntimeError(f"http {r.status_code}")
                    if r.status_code == 200 and pos != 0:
                        raise RuntimeError("server ignored Range")
                    for data in r.iter_content(chunk_size=512 * 1024):
                        if not data:
                            continue
                        if pos + len(data) > e + 1:
                            data = data[: e + 1 - pos]
                        fh.write(data)
                        pos += len(data)
                        progress_q.put(len(data))
                        if pos > e:
                            break
                if pos <= e:
                    time.sleep(0.3)
            except Exception as ex:
                if attempts <= 3 or attempts % 6 == 0:
                    print(f"[chunk {idx} retry {attempts} @ {pos/1024**2:.1f}MB] {ex}", flush=True)
                time.sleep(min(0.5 * attempts, 10))
    # only rename once complete
    if os.path.exists(part):
        os.remove(part)
    os.replace(tmp, part)
    return idx


def main():
    global TOTAL
    os.makedirs(PARTS, exist_ok=True)
    url = refresh_url()
    TOTAL = probe_size()
    nchunks = (TOTAL + CHUNK - 1) // CHUNK
    print(f"size={TOTAL} bytes ({TOTAL/1024**3:.2f} GiB), threads={THREADS}, chunk={CHUNK//1024**2} MiB, chunks={nchunks}", flush=True)

    def chunk_ok(i):
        s = i * CHUNK
        e = min(s + CHUNK - 1, TOTAL - 1)
        p = os.path.join(PARTS, f"{i:06d}.part")
        return os.path.exists(p) and os.path.getsize(p) == e - s + 1

    todo = [i for i in range(nchunks) if not chunk_ok(i)]
    done_before = nchunks - len(todo)
    print(f"chunks already complete={done_before} todo={len(todo)}", flush=True)

    progress_q = queue.Queue()
    stop_progress = threading.Event()
    done_count = [done_before]
    lock = threading.Lock()

    def report():
        total = 0
        last_t = time.time()
        last_total = 0
        start_t = time.time()
        while not stop_progress.is_set():
            time.sleep(1)
            try:
                while True:
                    total += progress_q.get_nowait()
            except queue.Empty:
                pass
            now = time.time()
            if now - last_t >= 10:
                inst = (total - last_total) / (now - last_t) / 1024 / 1024
                avg = total / max(now - start_t, 0.001) / 1024 / 1024
                print(f"progress +{total/1024**3:.2f} GiB {inst:.2f} MB/s now, {avg:.2f} MB/s avg, chunks done={done_count[0]}/{nchunks}", flush=True)
                last_t = now
                last_total = total

    rt = threading.Thread(target=report, daemon=True)
    rt.start()

    failed = []
    t0 = time.time()
    with ThreadPoolExecutor(max_workers=THREADS) as ex:
        futs = {ex.submit(worker, i, progress_q): i for i in todo}
        for fut in as_completed(futs):
            i = futs[fut]
            try:
                fut.result()
                with lock:
                    done_count[0] += 1
            except Exception as e:
                print(f"[FAILED chunk {i}] {e}", flush=True)
                failed.append(i)
    stop_progress.set()
    rt.join(timeout=2)
    print(f"download loop finished in {(time.time()-t0)/60:.1f} min, failed={len(failed)}", flush=True)
    if failed:
        sys.exit(2)

    # concatenate parts
    print("concatenating parts...", flush=True)
    tmp_out = OUT + ".assembling"
    h = hashlib.sha256() if SHA_EXPECT else None
    with open(tmp_out, "wb") as out_f:
        for i in range(nchunks):
            p = os.path.join(PARTS, f"{i:06d}.part")
            with open(p, "rb") as pf:
                while True:
                    buf = pf.read(4 * 1024 * 1024)
                    if not buf:
                        break
                    out_f.write(buf)
                    if h:
                        h.update(buf)
    size = os.path.getsize(tmp_out)
    print(f"assembled size={size} (expected {TOTAL})", flush=True)
    if size != TOTAL:
        print("SIZE MISMATCH", flush=True)
        sys.exit(3)
    if h:
        digest = h.hexdigest()
        print(f"sha256={digest}", flush=True)
        if digest.lower() != SHA_EXPECT.lower():
            print(f"SHA256 MISMATCH expected {SHA_EXPECT}", flush=True)
            sys.exit(4)
        print("sha256 OK", flush=True)
    if os.path.exists(OUT):
        os.remove(OUT)
    os.replace(tmp_out, OUT)
    shutil.rmtree(PARTS, ignore_errors=True)
    print("DONE", flush=True)


if __name__ == "__main__":
    main()
