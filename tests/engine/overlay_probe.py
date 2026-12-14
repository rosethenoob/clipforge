"""Checks input overlays in the engine: drawn, placed, gated and recorded.

Without --keys it sends no input at all: it only compares screenshots of the
solid-color test source with and without overlays, and saves a replay while
overlays change. With --keys it also presses W for a moment (into whatever
window has the focus), so only use that on an idle PC.

Usage:  python overlay_probe.py <runtime-bin-dir> <scratch-data-dir> [--keys]
Needs:  scripts/sync-input-overlay.ps1 to have run, ffmpeg/ffprobe on PATH.
"""
import ctypes
import json
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from engine_smoke import EngineClient, probe  # noqa: E402

PRESETS = Path(__file__).resolve().parents[2] / "plugins" / "input-overlay" / "presets"
WIDTH, HEIGHT = 1280, 720


def overlay(preset: str, image: str, **changes) -> dict:
    """The same message the app builds in EngineCommands.InputOverlays."""
    path = PRESETS / preset
    layout = json.loads(path.read_text(encoding="utf-8-sig"))
    elements = [{
        "type": e["type"], "x": e["pos"][0], "y": e["pos"][1],
        "u": e["mapping"][0], "v": e["mapping"][1], "w": e["mapping"][2], "h": e["mapping"][3],
        "code": e.get("code", 0), "side": e.get("side", 0), "radius": e.get("mouse_radius", e.get("stick_radius", 0)),
        "direction": e.get("direction", 0), "triggerIsButton": e.get("trigger_mode", False), "mouseArrow": e.get("mouse_type", 0) == 1,
    } for e in layout["elements"]]
    return {"id": preset, "pictureKey": preset + image, "image": str(path.parent / image), "width": layout["overlay_width"],
            "height": layout["overlay_height"], "elements": elements, "centerX": 0.5, "centerY": 0.5, "heightFraction": 0.5,
            "opacity": 1.0, "sharpPixels": False, "usesGamepad": False, "always": True, "controller": "", "mouseCounts": 50} | changes


def pixels(path: Path, *extra: str) -> bytes:
    return subprocess.run(["ffmpeg", "-v", "error", *extra, "-i", str(path), "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"],
                          capture_output=True, check=True).stdout


def changed_box(a: bytes, b: bytes, tolerance: int = 12):
    """Bounding box (left, top, right, bottom) of the pixels that differ, or None."""
    columns, rows = [], []
    for y in range(HEIGHT):
        start = y * WIDTH * 3
        row_a, row_b = a[start:start + WIDTH * 3], b[start:start + WIDTH * 3]
        if row_a == row_b:
            continue
        hits = [i // 3 for i in range(WIDTH * 3) if abs(row_a[i] - row_b[i]) > tolerance]
        if hits:
            rows.append(y)
            columns += [hits[0], hits[-1]]
    return (min(columns), rows[0], max(columns), rows[-1]) if rows else None


def main() -> int:
    runtime_bin, data_dir = Path(sys.argv[1]), Path(sys.argv[2])
    data_dir.mkdir(parents=True, exist_ok=True)
    engine = EngineClient(runtime_bin / "clipforge-engine.exe", data_dir)
    engine.wait_event(lambda e: e.get("event") == "engineReady", 15)
    engine.call("init", timeout=60, video={"baseWidth": WIDTH, "baseHeight": HEIGHT, "outputWidth": WIDTH, "outputHeight": HEIGHT, "fps": 60})
    silent = {"desktop": {"enabled": False}, "microphone": {"enabled": False}}
    engine.call("configure", capture={"mode": "test"}, audio=silent, encoder={"rateControl": "CBR", "bitrateKbps": 12000, "preset": "balanced"})

    failures = []

    def check(name: str, ok: bool, detail="") -> None:
        print(("PASS " if ok else "FAIL ") + name, detail)
        if not ok:
            failures.append(name)

    def shot(name: str) -> bytes:
        time.sleep(0.4)
        path = data_dir / f"{name}.png"
        engine.call("screenshot", path=str(path), format="png")
        return pixels(path)

    def show(*overlays: dict) -> list:
        return engine.call("setInputOverlays", overlays=list(overlays))["failed"]

    wasd = overlay("wasd/wasd-full.json", "wasd.png")
    empty = shot("empty")

    check("no overlay failed to load", show(wasd) == [])
    released = shot("released")
    box = changed_box(empty, released)
    check("drawn in the middle at half height", box is not None and abs((box[1] + box[3]) / 2 - HEIGHT / 2) < 30
          and HEIGHT * 0.3 < box[3] - box[1] <= HEIGHT * 0.5 + 2, str(box))

    show(wasd | {"always": False})
    check("'only in games' draws nothing without a game", changed_box(empty, shot("gated")) is None)

    # The Preview page can leave the overlays out. Recordings and screenshots can't be affected by that.
    def preview(name: str) -> bytes:
        time.sleep(0.4)
        path = data_dir / f"{name}.jpg"
        engine.call("previewFrame", path=str(path), width=WIDTH)
        return pixels(path)

    # A controller overlay, because keys typed on this PC light up the keyboard one and change the picture.
    steady = overlay("xbox-controller/xbox-controller.json", "xbox-controller.png", usesGamepad=True)
    show(steady)
    time.sleep(2)  # SDL looks for controllers on its own thread
    recorded = shot("recorded")
    with_overlay = preview("preview-with")
    engine.call("setPreviewOverlays", shown=False)
    without = preview("preview-without")
    check("the preview can hide the overlays", changed_box(empty, without, tolerance=24) is None and changed_box(with_overlay, without, tolerance=40) is not None,
          f"{changed_box(empty, without, tolerance=24)}")
    check("and the recorded picture keeps them", changed_box(recorded, shot("still-recorded")) is None)
    engine.call("setPreviewOverlays", shown=True)
    check("shown again", changed_box(with_overlay, preview("preview-again"), tolerance=24) is None)

    show(wasd | {"centerX": 0.2, "centerY": 0.2, "heightFraction": 0.2})
    moved = changed_box(empty, shot("moved"))
    check("moves and resizes", moved is not None and moved[2] < WIDTH / 2 and moved[3] < HEIGHT * 0.31, str(moved))

    show(wasd | {"opacity": 0.5})
    faded = shot("faded")
    strongest = max(range(0, len(empty), 3), key=lambda i: abs(released[i] - empty[i]))
    # OBS blends in linear light, so "halfway" is the average of the light, not of the stored values.
    linear = [(v / 255 / 12.92) if v <= 10 else ((v / 255 + 0.055) / 1.055) ** 2.4 for v in (released[strongest], empty[strongest])]
    expected = 255 * (1.055 * (sum(linear) / 2) ** (1 / 2.4) - 0.055)
    check("half opacity is halfway", abs(faded[strongest] - expected) < 12, f"{faded[strongest]}, expected about {expected}")

    check("a missing image is reported", show(wasd | {"pictureKey": "gone", "image": str(data_dir / "gone.png")}) == [{"id": wasd["id"]}])

    pad = overlay("xbox-controller/xbox-controller.json", "xbox-controller.png", usesGamepad=True, centerX=0.75, heightFraction=0.4)
    check("controller overlay loads", show(wasd | {"centerX": 0.25}, pad) == [])
    time.sleep(2)  # SDL looks for controllers on its own thread
    print("controllers:", engine.call("listGamepads"))
    shot("two-overlays")

    # Each way of reading controllers starts, answers and stops. Press buttons while this runs to check the mapping.
    for mode in ("xinput", "directinput", "automatic"):
        check(f"{mode} overlay loads", show(pad | {"padMode": mode}) == [])
        time.sleep(2.5)
        print(f"  controllers through {mode}:", [g["name"] for g in engine.call("listGamepads", padMode=mode)["gamepads"]])
        others = [m for m in ("xinput", "directinput", "automatic") if m != mode]
        check(f"only {mode} is read", all(not engine.call("listGamepads", padMode=m)["gamepads"] for m in others))
    show(wasd | {"centerX": 0.25}, pad)
    engine.call("configure", capture={"mode": "monitor"})
    engine.call("configure", capture={"mode": "test"})
    check("still on top after the source was rebuilt", changed_box(empty, shot("rebuilt")) is not None)

    # The replay buffer has to keep running while overlays change, and the clip has to contain them.
    show()
    engine.call("startReplay", maxSeconds=30, maxMegabytes=512, cacheDirectory=str(data_dir / "replay-cache"))
    time.sleep(4)
    for step in range(60):
        show(wasd | {"centerX": 0.3 + step * 0.005})
    show(wasd)
    if "--keys" in sys.argv:
        press(0x57, True)
        time.sleep(0.4)
        held = shot("held")
        press(0x57, False)
        check("W lights up while it's down", changed_box(released, held) is not None, str(changed_box(released, held)))
        check("and goes out again", changed_box(released, shot("after")) is None)
    time.sleep(4)
    engine.call("saveReplay", saveId="A")
    saved = engine.wait_event(lambda e: e.get("event") in ("replaySaved", "replaySaveFailed"), 60)
    check("replay saved", saved["event"] == "replaySaved", str(saved))
    clip = Path(saved["path"])
    duration = float(probe(clip)["format"]["duration"])
    check("one unbroken clip", duration > 7.5, f"{duration:.1f} s")
    first, last = pixels(clip), pixels(clip, "-sseof", "-1")
    in_clip = changed_box(first, last, tolerance=40)
    check("the overlay is in the clip", in_clip is not None and abs(in_clip[1] - box[1]) < 12 and abs(in_clip[3] - box[3]) < 12, str(in_clip))

    engine.call("shutdown", timeout=30)
    engine.proc.wait(timeout=30)
    check("clean exit with overlays on", engine.proc.returncode == 0, str(engine.proc.returncode))
    print("FAILURES:" if failures else "ALL CHECKS PASSED", failures or "")
    return 1 if failures else 0


def press(virtual_key: int, down: bool) -> None:
    ctypes.windll.user32.keybd_event(virtual_key, ctypes.windll.user32.MapVirtualKeyW(virtual_key, 0), 0 if down else 2, 0)


if __name__ == "__main__":
    sys.exit(main())
