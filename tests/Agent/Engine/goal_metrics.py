"""Export one Codex goal's billed request usage and sampled game phases."""

import argparse
from bisect import bisect_right
from collections import Counter
import csv
from datetime import datetime
import json
from pathlib import Path
import re
from statistics import median


def json_lines(path):
    with path.open() as stream:
        for line in stream:
            try:
                yield json.loads(line)
            except json.JSONDecodeError:
                continue


def seconds(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp()


def covered_ms(intervals):
    total = 0
    covered_until = 0
    for start, end in sorted(intervals):
        total += max(0, end - max(start, covered_until))
        covered_until = max(end, covered_until)
    return round(total * 1000)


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
    compaction = set()
    decisions = set()
    native_begins = {}
    native_ends = {}
    native_begin = re.compile(r"^(\d+) \[agent_tool_begin\] id=(\d+) name=(\S+) timestamp=(\d+) node=(.*)$")
    native_end = re.compile(r"^(\d+) \[agent_tool_end\] id=(\d+) name=(\S+) elapsed_ms=([\d.]+)")
    for path in (args.run / "TerraBlindLogs").rglob("*.log"):
        with path.open() as stream:
            for line in stream:
                begin = native_begin.match(line)
                if begin:
                    frame, call, name, timestamp, node = begin.groups()
                    native_begins[call] = (int(frame), name, int(timestamp), node)
                end = native_end.match(line)
                if end:
                    frame, call, _, duration = end.groups()
                    native_ends[call] = (int(frame), float(duration))
                if " [script_decision_" in line:
                    frame, details = line.split(" [script_decision_", 1)
                    kind, separator, payload = details.partition("] ")
                    if frame.isdecimal() and separator and kind in ("request", "result"):
                        decisions.add((int(frame), kind, payload.strip()))
                if " [agent_context_compaction] " in line:
                    frame, details = line.split(" [agent_context_compaction] ", 1)
                    if frame.isdecimal():
                        compaction.add((int(frame), details.strip()))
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
    nodes = sorted((frame, node) for frame, _, _, node in native_begins.values() if node)
    node_frames = [frame for frame, _ in nodes]
    usage_frames = {}
    for (frame, _), usage in usage_notifications.items():
        last = usage["last"]
        signature = (usage["total"]["inputTokens"], last["inputTokens"],
                     last["cachedInputTokens"], last["outputTokens"])
        usage_frames.setdefault(signature, set()).add(frame)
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
    timelines = {}
    records = []
    host_turns = {}
    for path in args.rollout:
        available_at = None
        returned = []
        injected_tokens = 0
        for event in json_lines(path):
            payload = event["payload"]
            if event["type"] == "event_msg" and payload.get("type") == "task_started":
                available_at = event["timestamp"]
                host_turns[payload["turn_id"]] = dict(start=available_at, end=None, duration_ms=None)
                returned = []
                injected_tokens = 0
            elif event["type"] == "event_msg" and payload.get("type") in ("task_complete", "turn_aborted"):
                turn = host_turns.get(payload.get("turn_id"))
                if turn is not None:
                    turn["end"] = event["timestamp"]
                    turn["duration_ms"] = round(1000 * (seconds(turn["end"]) - seconds(turn["start"])))
            elif event["type"] == "response_item" and payload.get("type") == "message" and payload.get("role") == "user":
                injected_tokens += sum(tokens(item.get("text", "")) for item in payload.get("content", []))
            elif event["type"] == "response_item" and payload.get("type") in (
                "custom_tool_call_output", "function_call_output"
            ):
                available_at = event["timestamp"]
                returned.append(payload["call_id"])
            elif event["type"] == "token_usage_record":
                elapsed = None if available_at is None else round(
                    1000 * (seconds(event["timestamp"]) - seconds(available_at))
                )
                timelines[payload["response_id"]] = (elapsed, returned, injected_tokens)
                available_at = event["timestamp"]
                returned = []
                injected_tokens = 0
                records.append(event)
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
        interval, prior_tools, injected_tokens = timelines[response]
        input_total += current
        thread_total[thread] = thread_total.get(thread, 0) + current
        candidates = usage_frames.get((thread_total[thread], current, cached, usage["output_tokens"]), ())
        frame = next(iter(candidates)) if len(candidates) == 1 else None
        node_index = bisect_right(node_frames, frame) - 1 if frame is not None else -1
        node_frame, node = nodes[node_index] if node_index >= 0 else (None, None)
        rows.append(dict(round=len(rows) + 1, timestamp=event["timestamp"],
                         thread=thread, turn=payload["turn_id"], response=response, input=current,
                         delta=None if thread not in previous else current - previous[thread],
                         thread_cumulative_input=thread_total[thread],
                         cumulative_input=input_total, cached=cached, uncached=current - cached,
                         output=usage["output_tokens"], wall_interval_ms=interval,
                         prior_tool_calls=" ".join(prior_tools), injected_user_text_estimate=injected_tokens,
                         host_frame=frame, latest_dag_node=node, latest_dag_node_frame=node_frame))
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

    native_tools = [
        dict(call=call, tool=name, node=node, start_frame=frame, start_stopwatch_tick=timestamp,
             end_frame=native_ends.get(call, (None, None))[0], duration_ms=native_ends.get(call, (None, None))[1])
        for call, (frame, name, timestamp, node) in sorted(native_begins.items(), key=lambda pair: pair[1][2])
    ]
    for name, records in (("rounds", rows), ("tools", tools), ("model-tools", model_tools),
                          ("native-tools", native_tools)):
        if records:
            with (args.run / f"metrics-{name}.csv").open("w", newline="") as stream:
                writer = csv.DictWriter(stream, fieldnames=records[0])
                writer.writeheader()
                writer.writerows(records)
    if usage_notifications:
        with (args.run / "metrics-usage-notifications.jsonl").open("w") as stream:
            for (frame, _), usage in sorted(usage_notifications.items()):
                stream.write(json.dumps(dict(frame=frame, **usage)) + "\n")
    rollout_usage = Counter(
        (row["thread_cumulative_input"], row["input"], row["cached"], row["output"])
        for row in rows
    )
    unmatched_usage = []
    for usage in usage_notifications.values():
        last = usage["last"]
        signature = (usage["total"]["inputTokens"], last["inputTokens"],
                     last["cachedInputTokens"], last["outputTokens"])
        if rollout_usage[signature]:
            rollout_usage[signature] -= 1
        else:
            unmatched_usage.append(last)
    if compaction:
        with (args.run / "metrics-compaction.jsonl").open("w") as stream:
            for frame, details in sorted(compaction):
                stream.write(json.dumps(dict(frame=frame, details=details)) + "\n")
    if decisions:
        with (args.run / "metrics-decisions.csv").open("w", newline="") as stream:
            writer = csv.writer(stream)
            writer.writerow(("frame", "kind", "payload_text_tokens_estimate"))
            writer.writerows((frame, kind, tokens(payload)) for frame, kind, payload in sorted(decisions))
    task, _, state_and_goal = first_input.partition("\n现状：")
    state, _, goal = state_and_goal.partition("\n宿主目标：")
    deltas = [row["delta"] for row in rows if row["delta"] is not None]
    sample_path = args.run / "hosted-queen-samples.jsonl"
    sampled_status_ms = Counter()
    milestones = {}
    last_sample = None
    stationary_since = None
    stationary = []

    def record_stationary(last):
        if stationary_since is not None and last["ms"] - stationary_since["ms"] >= 2000:
            stationary.append(dict(start_ms=stationary_since["ms"], end_ms=last["ms"],
                                   duration_ms=last["ms"] - stationary_since["ms"],
                                   status=stationary_since["status"], x=last["x"], y=last["y"]))

    if sample_path.exists():
        for sample in json_lines(sample_path):
            if last_sample is not None:
                sampled_status_ms[last_sample["status"]] += sample["ms"] - last_sample["ms"]
                if all(last_sample[key] == sample[key] for key in ("status", "x", "y")):
                    if stationary_since is None:
                        stationary_since = last_sample
                else:
                    record_stationary(last_sample)
                    stationary_since = None
            last_sample = sample
            for name, reached in (
                ("first_crystal_used", sample["permanent_hp"] > 100),
                ("permanent_health_300", sample["permanent_hp"] >= 300),
                ("first_death", sample["deaths"] > 0),
                ("chakram_obtained", sample["chakram"] > 0),
                ("queen_seen", sample["queen_alive"]),
                ("host_conditions_observed", sample["permanent_hp"] >= 300 and sample["chakram"] > 0
                 and sample["queen_defeated"] and sample["native_queen_kills"] > 0
                 and sample["bot_damage"] > 0 and sample["chakram_damage"] > 0
                 and sample["human_damage"] == 0),
            ):
                if reached:
                    milestones.setdefault(name, sample["ms"])
        if last_sample is not None:
            record_stationary(last_sample)
    print(json.dumps(dict(
        rounds=len(rows), first_input=rows[0]["input"] if rows else None,
        peak_input=max((row["input"] for row in rows), default=None),
        cumulative_input=input_total, cached=sum(row["cached"] for row in rows),
        thread_inputs=thread_total,
        output=sum(row["output"] for row in rows),
        median_context_delta=median(deltas) if deltas else None,
        largest_context_growth=sorted((row for row in rows if row["delta"] is not None),
                                      key=lambda row: row["delta"], reverse=True)[:5],
        compaction_events=len(compaction),
        script_decision_events=Counter(kind for _, kind, _ in decisions),
        sampled_status_ms=sampled_status_ms, milestones_ms=milestones,
        host_turns=host_turns,
        model_tool_wall_ms=covered_ms((seconds(tool["start"]), seconds(tool["end"])) for tool in model_tools),
        recorded_turn_wall_ms=covered_ms((seconds(turn["start"]), seconds(turn["end"]))
                                        for turn in host_turns.values() if turn["end"] is not None),
        longest_stationary=sorted(stationary, key=lambda item: item["duration_ms"], reverse=True)[:10],
        game_sample_elapsed_ms=last_sample["ms"] if last_sample else None,
        host_acceptance_report=(args.run / "hosted-queen-result.json").is_file(),
        unmatched_host_notifications=dict(count=len(unmatched_usage),
                                          input=sum(usage["inputTokens"] for usage in unmatched_usage),
                                          cached=sum(usage["cachedInputTokens"] for usage in unmatched_usage)),
        observed_tool_calls=len(tools),
        native_tool_counts=Counter(tool["tool"] for tool in native_tools),
        first_payload_estimates={**{key: tokens(value) for key, value in first_setup.items()},
                                 "turn_input": tokens(first_input), "task": tokens(task),
                                 "initial_state": tokens(state), "goal_notice": tokens(goal)}
    ), ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
