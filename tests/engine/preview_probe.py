"""Checks the engine's live preview stream: size and frame rate of each mode.

Uses the solid-color test source, so it needs a GPU but no game or monitor.
Only the frame counter is checked here; the picture itself is checked in the
app (see UiSnapshots), because reading the textures needs Direct3D.

Usage:  python preview_probe.py <runtime-bin-dir> <scratch-data-dir>
"""
import mmap
import struct
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from engine_smoke import EngineClient  # noqa: E402

RATE_TOLERANCE = 0.1


def read_counter(view: mmap.mmap) -> tuple[int, int]:
    value = struct.unpack_from("<Q", view, 0)[0]
    return value >> 2, value & 3


def measure(info: dict, seconds: float = 3.0) -> float:
    view = mmap.mmap(-1, 8, tagname=info["mapping"], access=mmap.ACCESS_READ)
    time.sleep(0.3)
    first, started = read_counter(view)[0], time.perf_counter()
    time.sleep(seconds)
    last, ended = read_counter(view)[0], time.perf_counter()
    view.close()
    return (last - first) / (ended - started)


def main() -> int:
    runtime_bin, data_dir = Path(sys.argv[1]), Path(sys.argv[2])
    data_dir.mkdir(parents=True, exist_ok=True)
    engine = EngineClient(runtime_bin / "clipforge-engine.exe", data_dir)
    engine.wait_event(lambda e: e.get("event") == "engineReady", 15)
    video = {"baseWidth": 2560, "baseHeight": 1440, "outputWidth": 2560, "outputHeight": 1440, "fps": 60}
    engine.call("init", timeout=60, video=video)
    engine.call("configure", capture={"mode": "test"}, audio={"desktop": {"enabled": False}, "microphone": {"enabled": False}})

    failures = []

    def check(name: str, ok: bool, detail: str = "") -> None:
        print(("PASS " if ok else "FAIL ") + name, detail)
        if not ok:
            failures.append(name)

    time.sleep(1)
    before = engine.call("stats")
    time.sleep(5)
    idle = engine.call("stats")
    for divisor, size, fps in ((1, (2560, 1440), 60), (2, (1280, 720), 30), (4, (640, 360), 15)):
        info = engine.call("startPreview", divisor=divisor)
        rate = measure(info)
        check(f"1/{divisor} size", (info["width"], info["height"]) == size, str((info["width"], info["height"])))
        check(f"1/{divisor} rate", abs(rate - fps) <= fps * RATE_TOLERANCE, f"{rate:.1f} fps, expected {fps}")
        check(f"1/{divisor} handles", len({t["handle"] for t in info["textures"]} - {0, 0xFFFFFFFF}) == 3)
    after = engine.call("stats")
    print("render lag: idle", idle["renderLagged"] - before["renderLagged"],
          "of", idle["renderTotal"] - before["renderTotal"],
          "| streaming", after["renderLagged"] - idle["renderLagged"], "of", after["renderTotal"] - idle["renderTotal"])

    memory_before = engine.call("stats")["memoryMb"]
    for i in range(50):
        engine.call("startPreview", divisor=(1, 2, 4)[i % 3])
    memory_after = engine.call("stats")["memoryMb"]
    check("50 switches don't leak", memory_after - memory_before < 60, f"{memory_before} -> {memory_after} MB")

    engine.call("startPreview", divisor=1)
    engine.proc.stdin.write(
        b'{"requestId":9001,"cmd":"configure","video":{"baseWidth":1920,"baseHeight":1080,"outputWidth":1920,"outputHeight":1080,"fps":60}}\n')
    engine.proc.stdin.flush()
    engine.wait_event(lambda e: e.get("event") == "previewReset", 10)
    engine.wait_event(lambda e: e.get("requestId") == 9001 and e.get("ok"), 10)
    info = engine.call("startPreview", divisor=1)
    rate = measure(info)
    check("reopens after a resolution change", (info["width"], info["height"]) == (1920, 1080) and rate > 54, f"{rate:.1f} fps")

    # Leave the stream running: shutdown has to clean it up by itself.
    engine.call("shutdown", timeout=30)
    engine.proc.wait(timeout=30)
    check("clean exit while streaming", engine.proc.returncode == 0, str(engine.proc.returncode))
    print("FAILURES:" if failures else "ALL CHECKS PASSED", failures or "")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
