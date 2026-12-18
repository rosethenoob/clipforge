"""Checks which sound lands on which track in the engine's "split" mode.

Two small players with different program names play quiet tones: one stands in
for the game, the other for everything else. Records a test pattern (never the
screen, never the microphone), saves the replay and measures both tones on every
track. The other sounds of the PC are recorded too, so the file is deleted.

Usage:  python audio_split_probe.py <runtime-bin-dir> <scratch-data-dir>
Runs for about a minute. Needs ffmpeg on PATH.
"""
import array
import math
import os
import shutil
import subprocess
import sys
import time
import wave
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from engine_smoke import EngineClient  # noqa: E402

RATE = 16000
LEVEL = 0.001  # -60 dB: plenty to measure, next to nothing to hear, whatever the volume is set to
GAME_HZ, OTHER_HZ = 500, 3000
NO_WINDOW = 0x08000000


# A window is how OBS finds a program, so the player has one: off the screen, never focused, deaf to keys.
# With "hidden" it has none, like an app closed to the tray.
PLAYER = """
using System; using System.Drawing; using System.Media; using System.Windows.Forms;
class Player : Form {
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000; return p; } }
    [STAThread] static void Main(string[] args) {
        new SoundPlayer(args[0]).PlayLooping();
        if (args.Length > 1 && args[1] == "hidden") { System.Threading.Thread.Sleep(-1); return; }
        Application.Run(new Player { Text = "ClipForge sound test", StartPosition = FormStartPosition.Manual,
            Location = new Point(-4000, -4000), Size = new Size(200, 100), FormBorderStyle = FormBorderStyle.FixedSingle });
    }
}
"""
CSC = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"  # part of Windows


def build_player(data: Path) -> Path:
    source, exe = data / "player.cs", data / "player.exe"
    source.write_text(PLAYER, encoding="utf-8")
    subprocess.run([str(CSC), "/nologo", "/target:winexe", f"/out:{exe}", str(source)], check=True, creationflags=NO_WINDOW)
    return exe


def play(exe: Path, hz: int, hidden: bool = False) -> subprocess.Popen:
    sound = exe.with_suffix(".wav")
    with wave.open(str(sound), "wb") as file:  # one second holds whole periods, so it loops without a click
        file.setnchannels(1)
        file.setsampwidth(2)
        file.setframerate(48000)
        file.writeframes(array.array("h", (round(LEVEL * 32767 * math.sin(2 * math.pi * hz * i / 48000)) for i in range(48000))).tobytes())
    return subprocess.Popen([str(exe), str(sound)] + (["hidden"] if hidden else []), creationflags=NO_WINDOW)


def tones(path: Path, track: int, start: float, length: float = 2.0):
    """How loud each tone is on a track, where 1 = as played."""
    raw = subprocess.run(["ffmpeg", "-v", "error", "-ss", str(start), "-t", str(length), "-i", str(path), "-map", f"0:a:{track}",
                          "-af", "pan=mono|c0=c0", "-ar", str(RATE), "-f", "f32le", "-"], capture_output=True, check=True).stdout
    samples = array.array("f", raw)

    def amplitude(hz):
        step = 2 * math.pi * hz / RATE
        re = sum(s * math.cos(step * i) for i, s in enumerate(samples))
        im = sum(s * math.sin(step * i) for i, s in enumerate(samples))
        return round(2 * math.hypot(re, im) / max(1, len(samples)) / LEVEL, 2)
    return amplitude(GAME_HZ), amplitude(OTHER_HZ)


def main() -> int:
    runtime, data = Path(sys.argv[1]), Path(sys.argv[2])
    data.mkdir(parents=True, exist_ok=True)
    player = build_player(data)
    game_exe, other_exe = data / "cfprobe-game.exe", data / "cfprobe-other.exe"
    for copy in (game_exe, other_exe):
        shutil.copyfile(player, copy)
    engine = EngineClient(runtime / "clipforge-engine.exe", data)
    players, failures, dumps = [], [], []

    def audio(apps=()):
        return {"desktop": {"enabled": True}, "microphone": {"enabled": False}, "gameAudioMode": "split",
                "applications": [{"window": a, "volume": 1.0} for a in apps],
                "trackNames": [{"name": n} for n in ("Everything", "Game", "Microphone", "Everything else")]}

    def record(name, expected, seconds=6, device_tracks=()):
        engine.call("startReplay", maxSeconds=30, maxMegabytes=512, cacheDirectory=str(data / "replay-cache"))
        time.sleep(seconds)
        engine.call("saveReplay", saveId=name)
        path = Path(engine.wait_event(lambda e: e.get("event") == "replaySaved", 60)["path"])
        dumps.append(path)
        engine.call("stopReplay")
        if any(p.poll() is not None for p in players):
            failures.append(f"{name}: a player was closed during the test, so its result means nothing")
        for track, wanted in expected.items():
            got = tones(path, track - 1, 2.0)
            if track in device_tracks and min(got) > 0.02:
                # Recording a whole device follows the PC's volume on some hardware; both tones then shrink alike.
                got = tuple(round(g / max(got), 2) for g in got)
            ok = all(abs(w - g) < 0.2 for w, g in zip(wanted, got))
            print(f"{'ok    ' if ok else 'FAILED'} {name}, track {track}: game {got[0]}, other {got[1]} (wanted {wanted})")
            if not ok:
                failures.append(f"{name} track {track}")
        return path

    try:
        engine.wait_event(lambda e: e.get("event") == "engineReady", 15)
        engine.call("init", timeout=60, video={"baseWidth": 640, "baseHeight": 360, "outputWidth": 640, "outputHeight": 360, "fps": 30})
        settings = {"capture": {"mode": "test"}, "encoder": {"rateControl": "CBR", "bitrateKbps": 2000, "preset": "balanced"}}
        engine.call("configure", audio=audio(), **settings)
        players = [play(game_exe, GAME_HZ), play(other_exe, OTHER_HZ)]
        time.sleep(2)

        record("no game", {1: (1, 1), 2: (1, 1), 4: (0, 0)}, device_tracks=(1, 2))

        engine.call("setGameAudio", window="::cfprobe-game.exe")
        time.sleep(1)
        path = record("game and the rest", {1: (1, 1), 2: (1, 0), 4: (0, 1)})
        names = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "a", "-show_entries", "stream_tags=title", "-of", "csv=p=0", str(path)],
                               capture_output=True, text=True, check=True).stdout.split("\n")
        print("track names:", [n for n in names if n])
        if [n.strip() for n in names if n] != ["Everything", "Game", "Microphone", "Everything else"]:
            failures.append("track names")

        # The game restarts: same program, new process. Its sound must not stay on "everything else".
        players[0].kill()
        time.sleep(2)
        players[0] = play(game_exe, GAME_HZ)
        time.sleep(6)
        record("game restarted", {1: (1, 1), 2: (1, 0), 4: (0, 1)})

        engine.call("configure", audio=audio(["::cfprobe-other.exe"]), **settings)
        engine.call("setGameAudio", window="::cfprobe-game.exe")
        time.sleep(2)
        record("one app picked", {1: (1, 1), 2: (1, 0), 4: (0, 1)})

        engine.call("setGameAudio", window="")
        time.sleep(1)
        record("no game, one app picked", {1: (1, 1), 2: (1, 1), 4: (0, 1)}, device_tracks=(1, 2))

        # The app track finds apps by program name, not by window: one closed to the tray is still recorded.
        engine.call("setGameAudio", window="::cfprobe-game.exe")
        players[1].kill()
        time.sleep(1)
        players[1] = play(other_exe, OTHER_HZ, hidden=True)
        time.sleep(3)
        record("app with no window", {2: (1, 0), 4: (0, 1)})
        listed = [i["value"] for i in engine.call("listOptions", sourceType="clipforge_app_audio", property="window")["items"]]
        found = any(v.lower().endswith(":cfprobe-other.exe") for v in listed)
        print(f"{'ok    ' if found else 'FAILED'} the app with no window can be picked")
        if not found:
            failures.append("app list")

        # A second copy of the app is recorded too, so its tone is there twice.
        players.append(play(other_exe, OTHER_HZ, hidden=True))
        time.sleep(3)
        record("two copies of the app", {2: (1, 0), 4: (0, 2)})
        engine.call("shutdown", timeout=30)
        engine.proc.wait(timeout=30)
    finally:
        for process in players:
            process.kill()
        if engine.proc.poll() is None:
            engine.proc.kill()
        for path in dumps:
            path.unlink(missing_ok=True)
        time.sleep(1)
        game_exe.unlink(missing_ok=True)
        other_exe.unlink(missing_ok=True)
    print("FAILURES: " + ", ".join(failures) if failures else "ALL CHECKS PASSED")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
