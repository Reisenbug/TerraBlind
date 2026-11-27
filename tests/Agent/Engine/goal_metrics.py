"""Export one Codex goal's billed request usage and sampled game phases."""

import argparse
import csv
from datetime import datetime
import json
from pathlib import Path
import re


def json_lines(path):
    with path.open() as stream:
        for line in stream:
            try:
                yield json.loads(line)
            except json.JSONDecodeError:
                continue


def seconds(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("rollout", type=Path, nargs="+")
    args = parser.parse_args()
    import tiktoken

    tokenizer = tiktoken.get_encoding("o200k_base")

    def tokens(value):
        if not isinstance(value, str):
            value = json.dumps(value, ensure_ascii=False, separators=(",", ":"))
        return len(tokenizer.encode_ordinary(value))

    marks = re.compile(r"^(\d+) \[agent-measure-(setup|input|tool)\] (.*)$")
    timing_mark = re.compile(r"^(\d+) \[agent-timing\] phase=tool_returned turn=(\S+) tool=(\S+) elapsed_ms=(\d+) tool_ms=(\d+)")
    captures = []
    timings = {}
    usage_notifications = {}
    for path in (args.run / "TerraBlindLogs").rglob("*.log"):
        with path.open() as stream:
            for line in stream:
                if " [agent-usage] " in line:
                    frame, payload = line.split(" [agent-usage] ", 1)
                    try:
                        usage_notifications[int(frame), payload] = json.loads(payload)
                    except (ValueError, json.JSONDecodeError):
                        continue
                timing = timing_mark.match(line)
                if timing:
                    frame, turn, name, end, duration = timing.groups()
                    timings[int(frame), name] = dict(turn=turn, start_ms=int(end) - int(duration),
                                                     end_ms=int(end), duration_ms=int(duration))
                match = marks.match(line)
                if match:
                    try:
                        captures.append((int(match[1]), match[2], json.loads(match[3])))
                    except json.JSONDecodeError:
                        continue
    captures.sort(key=lambda capture: capture[0])
    first_setup = next((value for _, kind, value in captures if kind == "setup"), {})
    first_input = next((value for _, kind, value in captures if kind == "input"), "")
    tools = [
        dict(frame=frame, tool=value["tool"], argument_tokens=tokens(value["arguments"]),
             output_tokens=tokens(value["output"]), image=value["has_image"],
             **timings.get((frame, value["tool"]), dict(turn=None, start_ms=None,
                                                      end_ms=None, duration_ms=None)))
        for frame, kind, value in captures if kind == "tool"
    ]
    rows = []
    input_total = 0
    previous = {}
    thread_total = {}
    seen = set()
    records = (event for path in args.rollout for event in json_lines(path)
               if event["type"] == "token_usage_record")
    for event in sorted(records, key=lambda value: value["timestamp"]):
        payload = event["payload"]
        response = payload["response_id"]
        if response in seen:
            continue
        seen.add(response)
        usage = payload["usage"]
        current = usage["input_tokens"]
        cached = usage["cached_input_tokens"]
        thread = payload["thread_id"]
        input_total += current
        thread_total[thread] = thread_total.get(thread, 0) + current
        rows.append(dict(round=len(rows) + 1, timestamp=event["timestamp"],
                         thread=thread, turn=payload["turn_id"], response=response, input=current,
                         delta=None if thread not in previous else current - previous[thread],
                         thread_cumulative_input=thread_total[thread],
                         cumulative_input=input_total, cached=cached, uncached=current - cached,
                         output=usage["output_tokens"]))
        previous[thread] = current

    model_tools = []
    for path in args.rollout:
        calls = {}
        for event in json_lines(path):
            if event["type"] != "response_item":
                continue
            payload = event["payload"]
            call = payload.get("call_id")
            if payload["type"] in ("custom_tool_call", "function_call"):
                calls[call] = event
            elif payload["type"] in ("custom_tool_call_output", "function_call_output") and call in calls:
                start = calls.pop(call)
                request = start["payload"]
                model_tools.append(dict(call=call, tool=request["name"],
                                        start=start["timestamp"], end=event["timestamp"],
                                        elapsed_ms=round(1000 * (seconds(event["timestamp"]) - seconds(start["timestamp"]))),
                                        argument_tokens=tokens(request.get("input", request.get("arguments"))),
                                        output_tokens=tokens(payload.get("output"))))

    for name, records in (("rounds", rows), ("tools", tools), ("model-tools", model_tools)):
        if records:
            with (args.run / f"metrics-{name}.csv").open("w", newline="") as stream:
                writer = csv.DictWriter(stream, fieldnames=records[0])
                writer.writeheader()
                writer.writerows(records)
    if usage_notifications:
        with (args.run / "metrics-usage-notifications.jsonl").open("w") as stream:
            for (frame, _), usage in sorted(usage_notifications.items()):
                stream.write(json.dumps(dict(frame=frame, **usage)) + "\n")
    task, _, state_and_goal = first_input.partition("\n现状：")
    state, _, goal = state_and_goal.partition("\n宿主目标：")
    print(json.dumps(dict(
        rounds=len(rows), first_input=rows[0]["input"] if rows else None,
        peak_input=max((row["input"] for row in rows), default=None),
        cumulative_input=input_total, cached=sum(row["cached"] for row in rows),
        thread_inputs=thread_total,
        output=sum(row["output"] for row in rows),
        observed_tool_calls=len(tools),
        first_payload_estimates={**{key: tokens(value) for key, value in first_setup.items()},
                                 "turn_input": tokens(first_input), "task": tokens(task),
                                 "initial_state": tokens(state), "goal_notice": tokens(goal)}
    ), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
