"""Export one Codex goal's billed request usage and sampled game phases."""

import argparse
import csv
import json
from pathlib import Path
import re


def json_lines(path):
    for line in path.read_text().splitlines():
        try:
            yield json.loads(line)
        except json.JSONDecodeError:
            continue


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("rollout", type=Path)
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
    for path in (args.run / "TerraBlindLogs").rglob("*.log"):
        with path.open() as stream:
            for line in stream:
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
    previous = None
    seen = set()
    for event in json_lines(args.rollout):
        if event["type"] != "token_usage_record":
            continue
        payload = event["payload"]
        response = payload["response_id"]
        if response in seen:
            continue
        seen.add(response)
        usage = payload["usage"]
        current = usage["input_tokens"]
        cached = usage["cached_input_tokens"]
        input_total += current
        rows.append(dict(round=len(rows) + 1, timestamp=event["timestamp"],
                         turn=payload["turn_id"], response=response, input=current,
                         delta=None if previous is None else current - previous,
                         cumulative_input=input_total, cached=cached, uncached=current - cached,
                         output=usage["output_tokens"]))
        previous = current

    for name, records in (("rounds", rows), ("tools", tools)):
        if records:
            with (args.run / f"metrics-{name}.csv").open("w", newline="") as stream:
                writer = csv.DictWriter(stream, fieldnames=records[0])
                writer.writeheader()
                writer.writerows(records)
    task, _, state_and_goal = first_input.partition("\n现状：")
    state, _, goal = state_and_goal.partition("\n宿主目标：")
    print(json.dumps(dict(
        rounds=len(rows), first_input=rows[0]["input"] if rows else None,
        peak_input=max((row["input"] for row in rows), default=None),
        cumulative_input=input_total, cached=sum(row["cached"] for row in rows),
        output=sum(row["output"] for row in rows),
        observed_tool_calls=len(tools),
        first_payload_estimates={**{key: tokens(value) for key, value in first_setup.items()},
                                 "turn_input": tokens(first_input), "task": tokens(task),
                                 "initial_state": tokens(state), "goal_notice": tokens(goal)}
    ), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
