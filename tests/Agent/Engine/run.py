"""Run real game tools in a disposable client, with optional live model modes."""
import argparse
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import subprocess
import sys
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--role", choices=("agent", "navigation"), default="agent")
    parser.add_argument("--world", type=Path, required=True, help="World .wld file copied into the disposable save")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--behavior", action="store_true", help="Saved JS combat, live Jev judgment, loot and original-goal continuation")
    mode.add_argument("--control", action="store_true", help="Native control takeover and terrain veto trial, no model calls")
    mode.add_argument("--live", action="store_true", help="After checks, run the real Codex agent for at most 180 seconds; consumes model quota")
    mode.add_argument("--batch", action="store_true", help="Only collect ten placed crystals through production gather; no model calls")
    mode.add_argument("--health-live", action="store_true", help="Real agent obtains 300 permanent HP with navigation stubbed; consumes model quota")
    mode.add_argument("--workflow-live", action="store_true", help="Real model writes monitored gathering, pauses on low HP, then resumes; consumes quota")
    mode.add_argument("--watch-live", action="store_true", help="Real model handles a passive chest event, loots, changes gathering target and resumes; consumes quota")
    mode.add_argument("--decision-live", action="store_true", help="Also require a model-authored explicit decision point between looting and resumed collection")
    mode.add_argument("--biome-check", action="store_true", help="Verify a jungle entrance against sky exposure, body clearance and native player biome")
    mode.add_argument("--automatic-live", action="store_true", help="Luna collects and loots without being told to register watches or background handles")
    mode.add_argument("--planning-readonly", action="store_true", help="Real model queries actual game state then proposes an action without executing it")
    mode.add_argument("--interactions", action="store_true", help="Real equipment swaps and generic NPC dialogue buttons, no model calls")
    mode.add_argument("--hornets", action="store_true", help="Sequential hornets in a low arena, throwing knives, no model calls")
    mode.add_argument("--hornets-wall", action="store_true", help="Same hornet trial with a short stone obstacle")
    mode.add_argument("--script", action="store_true", help="Real script-tool collection/use/verification and timeout cleanup, no model calls")
    mode.add_argument("--continuation", action="store_true", help="Pause and resume real gathering across host-persisted script segments")
    mode.add_argument("--model-script", type=Path, help="Replay a saved model per-item.json through real game APIs, without further model calls")
    mode.add_argument("--teleport-check", action="store_true", help="Check exact teleports without terrain edits, fall reset and nearest tile ordering")
    args = parser.parse_args()
    source = args.world.expanduser()
    if not source.is_file():
        parser.error(f"World file not found: {source}")
    engine_dir = Path(__file__).resolve().parent
    dev_client = engine_dir.parents[2] / "scripts/dev_client.py"
    build_info = subprocess.check_output([sys.executable, str(dev_client), "info", "--role", args.role], text=True)
    artifact = Path(json.loads(build_info)["artifact"])
    if not artifact.is_file():
        parser.error(f"Built mod not found: {artifact}\nBuild this checkout with: python3 scripts/dev_client.py build --role {args.role}")

    root = Path("/tmp") / ("terrablind-agent-engine-" + str(time.time_ns()))
    (root / "Mods").mkdir(parents=True)
    (root / "Worlds").mkdir()
    if args.model_script:
        events = json.loads(args.model_script.read_text())
        scripts = [event["args"]["code"] for event in events if event.get("tool") == "run_script"]
        if len(scripts) != 1:
            raise ValueError("This per-item acceptance requires exactly one model-authored script")
        shutil.copy2(args.model_script, root / "model-script.json")
    shutil.copy2(source, root / "Worlds/Checks.wld")
    shutil.copy2(artifact, root / "Mods/TerraBlind.tmod")
    user = Path.home() / "Library/Application Support/Terraria/tModLoader"
    if args.behavior:
        key = json.loads((user / "ModConfigs/TerraBlind_Config.json").read_text()).get("TypeSafeKey", "")
        if not key.strip():
            raise RuntimeError("The isolated behavior trial requires a configured TypeSafe key")
        (root / "ModConfigs").mkdir()
        config = root / "ModConfigs/TerraBlind_Config.json"
        config.write_text(json.dumps({"TypeSafeKey": key}))
        config.chmod(0o600)
    for name in ("config.json", "input profiles.json"):
        shutil.copy2(user / name, root / name)
    if args.control and (os.getenv("TB_NAV_EQUIPMENT_CHECK") == "1" or os.getenv("TB_UNATTENDED_TRIAL") == "1"):
        settings = root / "config.json"
        config = dict(json.loads(settings.read_text()), LightingMode=1, FrameSkipMode=1,
                      ResourcePacks=[], DisplayWidth=1280, DisplayHeight=720, Fullscreen=False)
        settings.write_text(json.dumps(config))
    enabled = ["TerraBlind", "Engine"]
    for path in filter(None, os.environ.get("TB_TRIAL_MODS", "").split(os.pathsep)):
        mod = Path(path)
        shutil.copy2(mod, root / "Mods" / mod.name)
        enabled.append(mod.stem)
    if any(mod != "TickLab" for mod in enabled[2:]) and source.with_suffix(".twld").exists():
        shutil.copy2(source.with_suffix(".twld"), root / "Worlds/Checks.twld")
    (root / "Mods/enabled.json").write_text(json.dumps(enabled))
    project = engine_dir / "AgentChecks.csproj"
    subprocess.run(["dotnet", "build", str(project), f'-p:ExtraBuildModFlags=-tmlsavedirectory "{root}"', "-v", "q"], check=True)
    tml = Path.home() / "Library/Application Support/Steam/steamapps/common/tModLoader"
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    print("AGENT_ENGINE_ROOT", root, flush=True)
    print("AGENT_ENGINE_ARTIFACT", artifact, flush=True)
    runtime = str(tml / "dotnet_arm64/dotnet")
    if sys.platform == "darwin" and os.uname().machine == "arm64":
        installed = subprocess.check_output(["dotnet", "--list-runtimes"], text=True)
        if any(line.startswith("Microsoft.NETCore.App 8.0.") for line in installed.splitlines()):
            runtime = shutil.which("dotnet")
    print("AGENT_ENGINE_RUNTIME", runtime, flush=True)
    command = [runtime, "tModLoader.dll", "-nosteam",
        "-tmlsavedirectory", str(root), "-agentenginecheck", "-tbhttpport", str(port)]
    if args.control:
        command.remove("-agentenginecheck")
        command.append("-agentcontrolcheck")
    if args.behavior:
        command.remove("-agentenginecheck")
        command.append("-agentbehaviorcheck")
    if args.live:
        command.append("-agentlivecheck")
    if args.batch:
        command.append("-agentbatchcheck")
    if args.health_live:
        command.append("-agenthealthcheck")
    if args.workflow_live:
        command.append("-agentworkflowcheck")
    if args.watch_live or args.decision_live or args.automatic_live:
        command.append("-agentwatchcheck")
    if args.decision_live:
        command.append("-agentdecisioncheck")
    if args.biome_check:
        command.append("-agentbiomecheck")
    if args.automatic_live:
        command.append("-agentautomaticcheck")
    if args.planning_readonly:
        command.append("-agentplanningcheck")
    if args.interactions:
        command.append("-agentinteractioncheck")
    if args.hornets or args.hornets_wall:
        command.append("-agenthornetcheck")
    if args.hornets_wall:
        command.append("-agenthornetwall")
    if args.script or args.model_script or args.continuation:
        command.append("-agentscriptcheck")
    if args.continuation:
        command.append("-agentcontinuationcheck")
    if args.teleport_check:
        command.append("-agentteleportcheck")
    with (root / "client.log").open("w") as log:
        process = subprocess.Popen(command, cwd=tml,
            env=dict(os.environ, DYLD_LIBRARY_PATH=str(tml / "Libraries/Native/OSX"), TB_UNATTENDED_TRIAL="1"),
            start_new_session=sys.platform == "darwin",
            stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
        print("AGENT_ENGINE_PID", process.pid, flush=True)
        try:
            material_review = args.behavior and os.environ.get("TB_MATERIAL_MODEL_REVIEW") == "1"
            full_craft = args.behavior and os.environ.get("TB_FULL_CRAFT_TRIAL") == "1"
            health_trial = full_craft and os.environ.get("TB_JUNGLE_HEALTH_TRIAL") == "1"
            deadline = None if health_trial else time.monotonic() + (1900 if full_craft else 300 if material_review or args.live or args.health_live or args.workflow_live or args.watch_live or args.decision_live or args.automatic_live or args.planning_readonly else 180)
            if args.control and "TB_VIDEO_SHOTS" in os.environ:
                deadline = time.monotonic() + 660
            with (root / "client.log").open(errors="replace") as reader:
                tail = ""
                while True:
                    finished = process.poll() is not None or (root / "agent-engine-result.json").exists()
                    output = tail + reader.read()
                    if "An error occurred while loading" in output or "TRIAL_DIALOG " in output:
                        raise RuntimeError(f"tModLoader reported an error; inspect {root}/client.log")
                    if finished:
                        break
                    tail = output[-32:]
                    if deadline is not None and time.monotonic() > deadline:
                        raise TimeoutError(f"Engine check timed out; inspect {root}/client.log")
                    time.sleep(.25)
        finally:
            if sys.platform == "darwin":
                # SIGTERM tears down SDL while Vulkan can still be presenting frames.
                try:
                    os.killpg(process.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                process.wait(timeout=5)
            elif process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)
    report = root / "agent-engine-result.json"
    if not report.exists():
        raise RuntimeError(f"Engine stopped before reporting: exit={process.returncode}; inspect {root}/client.log")
    result = json.loads(report.read_text())
    if not result["ok"]:
        reason = str(result.get("detail", "check failed")).partition("\n")[0]
        raise RuntimeError(f"{reason}; inspect {root}/client.log")
    if args.control:
        live = os.environ.get("TB_COMPANION_TRIP") == "1" or "TB_VIDEO_SHOTS" in os.environ
        check = "companion=live" if live else "model_calls=0"
        if f"CONTROL_TAKEOVER_COMPLETE native_engine=true {check}" not in (root / "client.log").read_text():
            raise RuntimeError(f"Missing control completion marker; inspect {root}/client.log")
        print("CONTROL_TRIAL_PASS", root, flush=True)
        return
    print(result["detail"], flush=True)


if __name__ == "__main__":
    main()
