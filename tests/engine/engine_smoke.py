"""End-to-end smoke test for clipforge-engine.exe over its stdio protocol.

Drives the real engine against the real GPU: monitor capture + desktop/mic
audio, hardware encoder auto-selection, replay buffer, two rapid saves (to
exercise save merging), a screenshot, then validates outputs with ffprobe.

Usage:  python -I engine_smoke.py <runtime-bin-dir> <scratch-data-dir>
Exit code 0 = all checks passed.
"""
import json
import os
import queue
import subprocess
import sys
import threading
import time
from pathlib import Path


class EngineClient:
    def __init__(self, exe: Path, data_dir: Path):
        self.proc = subprocess.Popen(
            [str(exe), "--data-dir", str(data_dir)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            cwd=str(exe.parent), creationflags=0x08000000,  # CREATE_NO_WINDOW
        )
        self.events: "queue.Queue[dict]" = queue.Queue()
        self.next_id = 1
        threading.Thread(target=self._read, daemon=True).start()
        threading.Thread(target=self._drain_stderr, daemon=True).start()

    def _read(self):
        for raw in self.proc.stdout:
            line = raw.decode("utf-8", "replace").strip()
            if line:
                self.events.put(json.loads(line))

    def _drain_stderr(self):
        for raw in self.proc.stderr:
            print("  [engine stderr]", raw.decode("utf-8", "replace").rstrip())

    def wait_event(self, predicate, timeout):
        deadline = time.time() + timeout
        while time.time() < deadline:
            try:
                event = self.events.get(timeout=0.25)
            except queue.Empty:
                continue
            if event.get("event") != "stats":
                print("  <-", json.dumps(event)[:300])
            if predicate(event):
                return event
        raise TimeoutError("timed out waiting for event")

    def call(self, cmd, timeout=30, **args):
        request_id = self.next_id
        self.next_id += 1
        payload = {"requestId": request_id, "cmd": cmd, **args}
        print("  ->", cmd)
        self.proc.stdin.write((json.dumps(payload) + "\n").encode("utf-8"))
        self.proc.stdin.flush()
        reply = self.wait_event(lambda e: e.get("event") == "reply" and e.get("requestId") == request_id, timeout)
        if not reply.get("ok"):
            raise RuntimeError(f"{cmd} failed: {reply.get('error')}")
        return reply.get("data", {})


def probe(path: Path) -> dict:
    out = subprocess.run(
        ["ffprobe", "-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,width,height",
         "-of", "json", str(path)], capture_output=True, text=True, check=True)
    return json.loads(out.stdout)


def main() -> int:
    runtime_bin, data_dir = Path(sys.argv[1]), Path(sys.argv[2])
    data_dir.mkdir(parents=True, exist_ok=True)
    engine = EngineClient(runtime_bin / "clipforge-engine.exe", data_dir)
    engine.wait_event(lambda e: e.get("event") == "engineReady", 15)

    info = engine.call("init", timeout=60, video={"baseWidth": 1920, "baseHeight": 1080,
                                                   "outputWidth": 1920, "outputHeight": 1080, "fps": 60})
    print("init:", info)
    print("encoders:", engine.call("listEncoders"))
    monitors = engine.call("listOptions", sourceType="monitor_capture", property="monitor_id")["items"]
    print("monitors:", monitors)
    # CLIPFORGE_CAPTURE_METHOD: 0 auto, 1 DXGI, 2 WGC. CLIPFORGE_MONITOR: index into the list.
    method = int(os.environ.get("CLIPFORGE_CAPTURE_METHOD", "0"))
    monitor_index = int(os.environ.get("CLIPFORGE_MONITOR", "0"))
    monitor_id = monitors[monitor_index]["value"] if monitors else ""
    print(f"capturing monitor #{monitor_index} with method {method}")
    capture_mode = os.environ.get("CLIPFORGE_CAPTURE_MODE", "monitor")
    configured = engine.call("configure",
                             capture={"mode": capture_mode, "captureCursor": True, "method": method,
                                      "monitorId": monitor_id},
                             audio={"desktop": {"enabled": True}, "microphone": {"enabled": True}},
                             encoder={"rateControl": "CBR", "bitrateKbps": 20000, "preset": "balanced"})
    print("configured:", configured)

    engine.call("startReplay", maxSeconds=30, maxMegabytes=1024, cacheDirectory=str(data_dir / "replay-cache"))
    print("buffering 12 s ...")
    time.sleep(12)

    engine.call("saveReplay", saveId="A")
    engine.call("saveReplay", saveId="B")  # arrives during A's mux -> merged into next save
    saved_paths = {}
    while len(saved_paths) < 2:
        event = engine.wait_event(lambda e: e.get("event") in ("replaySaved", "replaySaveFailed"), 60)
        if event["event"] == "replaySaveFailed":
            raise RuntimeError(f"save failed: {event}")
        for item in event["ids"]:
            saved_paths[item["id"]] = Path(event["path"])

    shot = data_dir / "shots" / "smoke.png"
    engine.call("screenshot", path=str(shot), format="png")
    stats = engine.call("stats")
    print("stats:", stats)
    engine.call("stopReplay")
    engine.call("shutdown", timeout=30)
    engine.proc.wait(timeout=30)

    failures = []
    for save_id, path in saved_paths.items():
        if not path.exists():
            failures.append(f"{save_id}: missing {path}")
            continue
        info = probe(path)
        duration = float(info["format"]["duration"])
        kinds = [s["codec_type"] for s in info["streams"]]
        print(f"{save_id}: {path.name} {duration:.2f}s streams={[(s['codec_type'], s['codec_name']) for s in info['streams']]}")
        if not 9.0 <= duration <= 31.0:
            failures.append(f"{save_id}: unexpected duration {duration}")
        if "video" not in kinds or kinds.count("audio") < 1:
            failures.append(f"{save_id}: missing streams {kinds}")
    if not shot.exists() or shot.stat().st_size < 1000:
        failures.append("screenshot missing")
    # 0x0 content = the source never delivered a frame (black clip).
    if stats.get("contentWidth", 0) == 0:
        failures.append("capture source produced no frames (black video)")
    print("engine exit code:", engine.proc.returncode)
    if engine.proc.returncode != 0:
        failures.append(f"engine exit code {engine.proc.returncode}")
    print("FAILURES:" if failures else "ALL CHECKS PASSED", failures or "")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
