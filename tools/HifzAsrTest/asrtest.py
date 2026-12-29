#!/usr/bin/env python3
"""Runs EveryAyah recitations through Google's recognizer on Android emulators.

  asrtest.py run --reciters Husary_128kbps --ayahs 54:28-37 [--hours 4] [--workers N] [--speed X]

Raw recognizer output is appended to <data>/<name>.jsonl after every ayah, so an
interrupted run continues where it stopped. Score it with score.sh.
"""
import argparse, collections, concurrent.futures as cf, json, os, queue, re, subprocess, sys, threading, time, urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
DATA = Path(os.environ.get("HIFZ_ASR_DATA", Path(__file__).resolve().parents[2] / "kuttab-asr-data"))
RECITERS = re.findall(r'new ReciterOption \{ FolderName = "([^"]+)"', (REPO / "Kuttab.Android/SettingsActivity.cs").read_text())
QURAN = [tuple(map(int, l.split("|")[:2])) for l in (REPO / "Kuttab.Android/Assets/quran-uthmani.txt").read_text(encoding="utf-8-sig").splitlines() if l.count("|") >= 2]

# Recognizer settings the test app copies. If the app changes them, update MainActivity.java too.
APP_EXTRAS = ["ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm", "ExtraLanguage, _languageCode",
    "ExtraLanguagePreference, _languageCode", "ExtraPartialResults, true", '"android.speech.extra.MASK_OFFENSIVE_WORDS", false',
    "ExtraMaxResults, 3", "ExtraSpeechInputCompleteSilenceLengthMillis, 3000", "ExtraSpeechInputPossiblyCompleteSilenceLengthMillis, 2000",
    "ExtraSpeechInputMinimumLengthMillis, 1000",
    '"android.speech.extra.SEGMENTED_SESSION", RecognizerIntent.ExtraSpeechInputCompleteSilenceLengthMillis']

def check_app_settings():
    src = (REPO / "Kuttab.Android/Services/SpeechRecognitionService.cs").read_text()
    found = [re.sub(r"^RecognizerIntent\.", "", x) for x in re.findall(r"intent\.PutExtra\((.*)\);", src)]
    if found != APP_EXTRAS:
        sys.exit(f"The app's recognizer settings changed; update MainActivity.java and APP_EXTRAS.\n{found}")

def parse_ayahs(spec):
    want = []
    for part in spec.split(","):
        if part == "all": want += QURAN; continue
        m = re.fullmatch(r"(\d+)(?:-(\d+))?(?::(\d+)(?:-(\d+))?)?", part)
        if not m: sys.exit(f"bad ayah range: {part}")
        s1, s2, a1, a2 = (int(x) if x else None for x in m.groups())
        want += [(s, a) for s, a in QURAN if s1 <= s <= (s2 or s1) and (a1 is None or a1 <= a <= (a2 or a1))]
    return list(dict.fromkeys(want))

def fetch_pcm(reciter, s, a, pad):
    mp3 = DATA / "audio" / reciter / f"{s:03}{a:03}.mp3"
    if not mp3.exists():
        mp3.parent.mkdir(parents=True, exist_ok=True)
        for attempt in range(4):
            try:
                req = urllib.request.Request(f"https://everyayah.com/data/{reciter}/{mp3.name}", headers={"User-Agent": "KuttabHifzTest/1.0"})
                body = urllib.request.urlopen(req, timeout=60).read()
                tmp = mp3.with_suffix(f".{threading.get_ident()}.tmp"); tmp.write_bytes(body); tmp.rename(mp3)
                break
            except urllib.error.HTTPError as e:
                if e.code == 404: raise
                if attempt == 3: raise
                time.sleep(2 ** attempt)
            except OSError:
                if attempt == 3: raise
                time.sleep(2 ** attempt)
    return subprocess.run(["ffmpeg", "-v", "error", "-i", str(mp3), "-ac", "1", "-ar", "16000", "-af", f"apad=pad_dur={pad}", "-f", "s16le", "-"],
                          check=True, capture_output=True).stdout

class Run:
    def __init__(self, a, jobs, out):
        self.a, self.out, self.total = a, out, len(jobs)
        self.lock, self.ready = threading.Lock(), queue.Queue(maxsize=a.workers * len(a.devices) * 2 + 4)
        self.active, self.attempts = {}, {}
        self.finished = self.failed = 0
        self.audio = 0.0
        self.start = self.last = time.time()
        self.recent = collections.deque(maxlen=40)
        self.refused = False
        threading.Thread(target=self.prepare, args=(jobs,), daemon=True).start()

    def expired(self): return self.a.hours and time.time() - self.start > self.a.hours * 3600

    def prepare(self, jobs):
        ahead = 16
        with cf.ThreadPoolExecutor(6) as ex:
            it, pend = iter(jobs), []
            while True:
                while len(pend) < ahead and (j := next(it, None)): pend.append((j, ex.submit(fetch_pcm, *j, self.a.pad)))
                if not pend or self.expired(): break
                j, f = pend.pop(0)
                try: self.ready.put((j, f.result()))
                except Exception as e: self.save({"id": "%s/%d/%d" % j, "audioError": str(e)}); self.count(False)
            for _, f in pend: f.cancel()

    def count(self, ok, audio=0):
        with self.lock:
            self.finished += 1; self.failed += not ok; self.audio += audio; self.last = time.time()
            el = self.last - self.start
            if self.finished % self.a.log_every == 0 or self.finished == self.total:
                print(f"{time.strftime('%H:%M:%S')} {self.finished}/{self.total} failed={self.failed} audio={self.audio/60:.1f}min {self.audio/el:.2f}x realtime", flush=True)

    def save(self, r):
        with self.lock, open(self.out, "a", encoding="utf-8") as f: f.write(json.dumps(r, ensure_ascii=False) + "\n")

    def next(self):
        if self.done(): return None
        try: return self.ready.get(timeout=2)
        except queue.Empty: return ()

    def result(self, r):
        with self.lock: job = self.active.pop(r["id"], None)
        if not job: return
        # errors 6/7 (no speech, no match) are genuine results: Google heard no words
        bad = any(e[1] in ("timeout", "exception", "feed-error") or e[1] == "error" and e[2] not in ("6", "7") for e in r["events"])
        self.recent.append(bad)
        # The recognizer is an online service: stop rather than keep pushing when it refuses
        if len(self.recent) == 40 and sum(self.recent) >= 30: self.refused = True
        n = self.attempts[r["id"]] = self.attempts.get(r["id"], 0) + 1
        if bad and n < self.a.attempts:
            print("retry", r["id"], [e[1:] for e in r["events"] if e[1] not in ("partial", "ready", "begin", "end")][-3:], flush=True)
            threading.Thread(target=self.ready.put, args=(job,), daemon=True).start(); return
        r["attempts"], r["infraFail"] = n, bad
        self.save(r); self.count(not bad, r["audioMs"] / 1000)

    def done(self): return self.refused or self.expired() or self.finished >= self.total

def serve(run, port):
    class H(BaseHTTPRequestHandler):
        def log_message(self, *a): pass
        def do_GET(self):
            j = run.next()
            if j is None or j == ():
                self.send_response(410 if j is None else 204); self.end_headers(); return
            (rec, s, a), pcm = j
            id_ = f"{rec}/{s}/{a}"
            with run.lock: run.active[id_] = j
            self.send_response(200)
            for k, v in {"X-Id": id_, "X-Speed": run.a.speed, "X-Mode": run.a.mode, "Content-Length": len(pcm)}.items(): self.send_header(k, str(v))
            self.end_headers(); self.wfile.write(pcm)
        def do_POST(self):
            r = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            self.send_response(200); self.end_headers(); run.result(r)
    srv = ThreadingHTTPServer(("127.0.0.1", port), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv

def launch(a):
    for d in a.devices:
        adb = ["adb", "-s", d, "shell"]
        subprocess.run(adb + ["am force-stop com.kuttab.asrtest; input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard; "
            f"am start -n com.kuttab.asrtest/.MainActivity --es server http://10.0.2.2:{a.port} --ei workers {a.workers}"], check=True, stdout=subprocess.DEVNULL)

def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("cmd", choices=["run"]); p.add_argument("--name", default="results")
    p.add_argument("--reciters", default="all"); p.add_argument("--ayahs", default="all")
    p.add_argument("--hours", type=float, default=0); p.add_argument("--workers", type=int, default=2, help="sessions per emulator; Google refuses more than 2")
    p.add_argument("--devices", default="emulator-5554"); p.add_argument("--speed", type=float, default=16, help="audio speed; 1-32 give identical text, unlimited (0) fails")
    p.add_argument("--mode", choices=["silence", "audio"], default="audio"); p.add_argument("--pad", type=float, default=1.0)
    p.add_argument("--attempts", type=int, default=3); p.add_argument("--port", type=int, default=8765); p.add_argument("--log-every", type=int, default=10)
    a = p.parse_args(); a.devices = a.devices.split(",")
    check_app_settings()
    recs = RECITERS if a.reciters == "all" else a.reciters.split(",")
    if bad := set(recs) - set(RECITERS): sys.exit(f"unknown reciters {bad}; known: {RECITERS}")
    DATA.mkdir(exist_ok=True); out = DATA / f"{a.name}.jsonl"
    have = set()
    if out.exists():
        for l in open(out, encoding="utf-8"):
            try: r = json.loads(l)
            except ValueError: continue
            if not r.get("infraFail") and ("audioError" not in r or "404" in r["audioError"]): have.add(r["id"])
    # Short surahs first, all reciters side by side, so every batch covers all reciters
    jobs = [(r, s, v) for s, v in parse_ayahs(a.ayahs) for r in recs if f"{r}/{s}/{v}" not in have]
    jobs.sort(key=lambda j: -j[1])
    print(f"{len(jobs)} ayahs to do, {len(have)} already done -> {out}", flush=True)
    if not jobs: return
    run = Run(a, jobs, out); srv = serve(run, a.port); launch(a)
    while not run.done():
        time.sleep(1)
        if time.time() - run.last > 400:
            print("no progress, restarting test app", flush=True)
            with run.lock: stuck = list(run.active.values()); run.active.clear(); run.last = time.time()
            for j in stuck: threading.Thread(target=run.ready.put, args=(j,), daemon=True).start()
            launch(a)
    time.sleep(3)
    el = time.time() - run.start
    if run.refused: print("STOPPED: most recent sessions were refused by the recognizer; try again later")
    print(f"finished {run.finished}/{run.total}, failed {run.failed}, {run.audio/60:.1f} min audio in {el/60:.1f} min = {run.audio/el:.2f}x realtime")

if __name__ == "__main__": main()
