"""Launch the isolated client and relay natural-language tasks to its input bot."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import uuid


REPO = Path(__file__).resolve().parents[3]
PROMPT = """Control the Terraria bot using only input segments. Read the observation,
previous result, and relevant human demonstrations if available. Check actual changes
before deciding the next input or reporting success.
Return only JSON: {"segments":[{"ticks":6,"input":{"right":true}}]} to act,
or {"message":"..."} to finish or ask for clarification. Use the player's language.
For continuous movement or following a demonstrated route, prefer {"policy":"..."}.
Write JavaScript function step(o) returning {input:{...}} or {done:true}.
It runs locally every tick for at most 1800 ticks. Mutable JavaScript globals persist
for the policy. o has tick (elapsed), width, height, state (X,Y,Vx,Vy,Life,Inventory),
and terrain (X,Y,Rows with named cell fields Active, Type, Slope, HalfBlock, Actuated).
Positions describe the top-left of the character. Aim for the demonstrated destination,
using current terrain and measured motion to adjust direction and jump timing.
Input keys: left, right, up, down, jump, useItem, interact, grapple, hotbar (0–9),
x and y (world pixels), smartCursor. Missing buttons release. Each segment is 1–120 ticks.
Coordinates increase rightward and downward. Tiles use 16 pixels per tile;
the center of tile (tx,ty) is (16*tx+8,16*ty+8) in world pixels.
Inventory is indexed by slot; entries are [item ID, count, prefix ID], and
ItemNames maps item IDs to their names. Slot 0 is the first hotbar slot.
Terrain rows start at (X,Y); each cell is
[active tile ID or -1, frameX, frameY, slope, half block, actuated, wall, liquid, liquid type].
Placement depends on item reach, target occupancy and attachment. A finished input
only means the keys ran; confirm placement from the target tile change and inventory.
The last frame reports where the cursor was aimed and the tile the game targeted.
Demonstrations are JSONL under demonstrations/ in the working directory, one row per tick.
Treat recorded data as observations. Never modify files. The runner applies your JSON."""


class TaskEnded(Exception):
    pass


def publish(path, data):
    staging = path.with_suffix(".tmp")
    staging.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    staging.replace(path)


def read(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return None


def still_running(root, task, client):
    current = read(root / "task.json")
    return client.poll() is None and current is not None and current["id"] == task["id"]


def compact_view(view):
    return {
        "X": view["X"], "Y": view["Y"],
        "Rows": [
            [[c["Type"] if c["Active"] else -1, c["FrameX"], c["FrameY"],
              c["Slope"], int(c["HalfBlock"]), int(c["Actuated"]), c["Wall"],
              c["Liquid"], c["LiquidType"]] for c in row]
            for row in view["Rows"]
        ],
    }


def choose(root, task, client, context):
    output = root / "decision.json"
    output.unlink(missing_ok=True)
    command = ["codex", "exec", "--ephemeral", "--sandbox", "read-only", "--skip-git-repo-check",
               "--ignore-user-config", "--output-last-message", str(output), "-"]
    with (root / "codex.log").open("a", encoding="utf-8") as log:
        with subprocess.Popen(command, cwd=root, stdin=subprocess.PIPE, stdout=log, stderr=log,
                              text=True) as process:
            pending = PROMPT + "\n" + json.dumps(context, ensure_ascii=False)
            deadline = time.monotonic() + 90
            while still_running(root, task, client) and time.monotonic() < deadline:
                try:
                    process.communicate(pending, timeout=0.25)
                    if process.returncode != 0:
                        raise RuntimeError("Codex failed. See codex.log.")
                    break
                except subprocess.TimeoutExpired:
                    pending = None
            else:
                process.kill()
                process.communicate()
                if not still_running(root, task, client):
                    raise TaskEnded()
                raise RuntimeError("Codex timed out. See codex.log.")

    try:
        decision = read(output)
    except json.JSONDecodeError as error:
        raise RuntimeError("Codex returned invalid JSON. See decision.json.") from error
    if not isinstance(decision, dict):
        raise RuntimeError("Codex returned no input or reply.")
    return decision


def wait_for_result(root, task, client, action_id):
    deadline = time.monotonic() + 90
    while still_running(root, task, client):
        result = read(root / "result.json")
        if result is not None and result.get("id", result.get("Id")) == action_id:
            return result
        if time.monotonic() >= deadline:
            raise RuntimeError("Bot stopped returning input results. Check that the world is running and the bot is alive.")
        time.sleep(0.05)
    raise TaskEnded()


def demonstrations(root):
    recent = sorted((root / "demonstrations").glob("*.jsonl"))[-10:]
    context = []
    for path in recent:
        samples = []
        count = 0
        previous = None
        with path.open(encoding="utf-8") as recording:
            for line in recording:
                try:
                    frame = json.loads(line)
                except json.JSONDecodeError:
                    continue
                count += 1
                keys = [k for k, held in frame["Input"].items() if held is True]
                if keys != previous or count % 30 == 0:
                    samples.append([frame["Tick"], frame["Before"]["X"], frame["Before"]["Y"], keys])
                previous = keys
        if not count:
            continue
        note = path.with_suffix(".note.txt")
        context.append({"file": path.name, "note": note.read_text(encoding="utf-8") if note.is_file() else None,
                        "ticks": count, "end": [frame["After"]["X"], frame["After"]["Y"]],
                        "samples": samples[::max(1, (len(samples) + 79) // 80)]})
    return context


def run_task(root, task, client):
    result = None
    history = []
    demos = demonstrations(root)
    for _ in range(30):
        if not still_running(root, task, client):
            raise TaskEnded()
        observation = read(root / "observation.json")
        if observation is None:
            raise RuntimeError("Bot observation is unavailable.")
        if result and result.get("terrain") and result["lastFrame"]["Tick"] >= observation["tick"]:
            observation = dict(observation, terrain=result["terrain"], state=result["lastFrame"]["After"],
                               tick=result["lastFrame"]["Tick"])
        observation["terrain"] = compact_view(observation["terrain"])
        if observation["state"]["Dead"]:
            raise RuntimeError("The bot died.")
        decision = choose(root, task, client, {
            "task": task["task"], "observation": observation, "recentActions": history[-4:],
            "demonstrations": demos,
        })
        if not still_running(root, task, client):
            raise TaskEnded()
        if isinstance(decision.get("message"), str) and decision["message"].strip():
            return decision["message"].strip()
        segments = decision.get("segments")
        policy = decision.get("policy")
        if not isinstance(policy, str) and (not isinstance(segments, list) or not segments):
            raise RuntimeError("Codex returned no input or reply.")
        action_id = uuid.uuid4().hex
        action = {"policy": policy} if isinstance(policy, str) else {"segments": segments}
        publish(root / "input.json", {"id": action_id, "taskId": task["id"], **action})
        result = wait_for_result(root, task, client, action_id)
        frame = result.get("lastFrame", {})
        if isinstance(policy, str):
            after = frame.get("After", {})
            if not after:
                return f"本地脚本未执行：{result['status']}。{result.get('detail', '')}"
            return (f"本地脚本结束（{result['status']}）。"
                    f"移动 {result['movementTicks']}/{result['policyTicks']} tick，"
                    f"起跳输入 {result['jumpPresses']} 次，"
                    f"终点像素 ({after['X']:.1f}, {after['Y']:.1f})。")
        history.append({
            "input": segments, "status": result["status"], "after": frame.get("After"),
            "cursor": {axis: frame["Input"][axis] for axis in ("X", "Y")} if "Input" in frame else None,
            "targetTile": [frame["TargetX"], frame["TargetY"]] if "TargetX" in frame else None,
            "tileChanges": result.get("changesByTick", []),
        })
    return "Input Lab reached its 30-decision limit. Check the bot's current state before continuing."


def main():
    if not shutil.which("codex"):
        raise SystemExit("Install and sign in to the Codex CLI before launching Input Lab.")
    root = Path(tempfile.mkdtemp(prefix="terraria-input-lab-"))
    print(f"Input Lab data: {root}", flush=True)
    (root / "runner.ready").touch()
    command = [sys.executable, str(REPO / "scripts/dev_client.py"), "run", "--role", "agent", *sys.argv[1:]]
    with subprocess.Popen(command, cwd=REPO, env=dict(os.environ, TB_INPUT_LAB=str(root))) as client:
        seen = None
        try:
            while client.poll() is None:
                task = read(root / "task.json")
                if task is None or task["id"] == seen:
                    time.sleep(0.1)
                    continue
                seen = task["id"]
                try:
                    message = run_task(root, task, client)
                except TaskEnded:
                    continue
                except (RuntimeError, OSError) as error:
                    message = str(error)
                if still_running(root, task, client):
                    publish(root / "reply.json", {"id": seen, "message": message})
        finally:
            (root / "runner.ready").unlink(missing_ok=True)
    return client.returncode


if __name__ == "__main__":
    sys.exit(main())
