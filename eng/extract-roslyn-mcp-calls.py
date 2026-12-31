#!/usr/bin/env python3
"""Extract Roslyn MCP tool calls from local agent transcripts into one normalized stream.

Read-only on every transcript store. Consumer: ai_docs/prompts/roslyn-mcp-multisession-retro.md.
The output holds private transcript content, so --out must lie outside any git checkout.

  extract:  extract-roslyn-mcp-calls.py --out <dir> [--days 14 | --since ISO --until ISO]
  privacy:  extract-roslyn-mcp-calls.py --check-report <report.md> --aliases <dir>/aliases.json
"""
import argparse
import collections
import datetime as dt
import glob
import json
import os
import re
import sqlite3
import sys

PUBLIC_REPOS = {"roslyn-backed-mcp", "jedi-py-mcp", "tsc-backed-mcp"}
FLAT_NAME = re.compile(r"^mcp__\S*?roslyn\S*?__(\w+)$", re.I)
CODEX_CALL = re.compile(r"\btools(?:\.|\[\s*[\"'])(mcp__\w*?roslyn\w*?__\w+)(?:[\"']\s*\])?\s*\(", re.I)
CODEX_CELL = re.compile(r"Script running with cell ID ([\w:.-]+)")
ERROR_MARK = re.compile(r"\"(?:error|isError)\"\s*:\s*true", re.I)
SERVER_VERSION = re.compile(r"\"roslyn-mcp\"\s*,\s*\"version\"\s*:\s*\"(\d+\.\d+\.\d+)")
MENTION = re.compile(r"roslyn[- ]mcp|/roslyn-mcp:|mcp__\w*roslyn", re.I)


def tool_name(name):
    match = FLAT_NAME.match(name or "")
    return "mcp__roslyn__" + match.group(1) if match else None


def parse_time(value):
    if isinstance(value, (int, float)):
        return dt.datetime.fromtimestamp(value, dt.timezone.utc)
    try:
        parsed = dt.datetime.fromisoformat(str(value).replace("Z", "+00:00"))
    except ValueError:
        return None
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=dt.timezone.utc)


def text_of(value):
    """Flatten a tool result or message body to plain text."""
    if value is None:
        return ""
    if isinstance(value, str):
        return value
    if isinstance(value, list):
        return "\n".join(filter(None, (text_of(item) for item in value)))
    if isinstance(value, dict):
        if isinstance(value.get("text"), str):
            return value["text"]
        return json.dumps(value)
    return str(value)


def repo_name(path):
    """Repository folder name from a working directory, folding worktrees into their repo."""
    if not path:
        return "unknown"
    clean = re.sub(r"^file:///", "", str(path).replace("%3A", ":").replace("\\", "/")).rstrip("/")
    if re.match(r"^[A-Za-z]:/Users/[^/]+/\.claude(?:/|$)", clean):
        return "claude-home"
    match = re.match(r"^[A-Za-z]:/(?:Repos/|Code-Repo/)?([^/]+)", clean)
    if not match or match.group(1).lower() in ("users", "windows"):
        return "outside-repos"
    return match.group(1).split(".worktrees")[0]


class Extraction:
    def __init__(self, since, until, max_chars):
        self.since, self.until, self.max_chars = since, until, max_chars
        self.calls = {}
        self.sessions = {}
        self.aliases = {}
        self.sources = {}

    # -- bookkeeping ---------------------------------------------------------
    def source(self, agent, root):
        return self.sources.setdefault(agent, {
            "root": root, "present": os.path.isdir(root), "files_in_window": 0,
            "unreadable_files": [], "bad_lines": 0, "mention_only_sessions": set()})

    def alias(self, repo):
        if repo.lower() in PUBLIC_REPOS or repo in ("unknown", "outside-repos", "claude-home"):
            return repo
        return self.aliases.setdefault(repo, f"private-repo-{len(self.aliases) + 1}")

    def in_window(self, stamp):
        return stamp is not None and self.since <= stamp <= self.until

    def recent_files(self, pattern):
        floor = self.since.timestamp()
        return sorted(p for p in glob.glob(pattern, recursive=True)
                      if os.path.isfile(p) and os.path.getmtime(p) >= floor)

    def add(self, agent, session, call_id, tool, stamp, repo, inputs, result, errored, locator,
            parent=None, is_subagent=False, **extra):
        key = (agent, call_id)
        if key in self.calls:
            return None
        body = text_of(result)
        record = {
            "agent": agent, "session_id": session, "parent_session_id": parent,
            "is_subagent": is_subagent, "call_id": call_id, "tool": tool,
            "ts": stamp.isoformat() if stamp else None, "repo": self.alias(repo),
            "inputs": inputs, "errored": errored, "result": body[: self.max_chars],
            "result_truncated": len(body) > self.max_chars, "locator": locator, **extra}
        self.calls[key] = record
        entry = self.sessions.setdefault((agent, session), {
            "agent": agent, "session_id": session, "parent_session_id": parent,
            "is_subagent": is_subagent, "repo": record["repo"], "calls": 0, "server_versions": []})
        entry["calls"] += 1
        if tool == "mcp__roslyn__server_info":
            found = SERVER_VERSION.search(body.replace('\\"', '"'))
            if found and found.group(1) not in entry["server_versions"]:
                entry["server_versions"].append(found.group(1))
        return record

    def lines(self, path, stats):
        with open(path, encoding="utf-8", errors="replace") as handle:
            for number, line in enumerate(handle, 1):
                try:
                    record = json.loads(line)
                except ValueError:
                    stats["bad_lines"] += 1
                    continue
                if isinstance(record, dict):
                    yield number, record

    def each_file(self, stats, paths, reader):
        for path in paths:
            stats["files_in_window"] += 1
            try:
                reader(path, stats)
            except (OSError, sqlite3.Error, ValueError, KeyError, TypeError, AttributeError) as failure:
                stats["unreadable_files"].append(f"{os.path.basename(path)}: {type(failure).__name__}")

    # -- Claude Code -----------------------------------------------------------
    def claude(self, home):
        root = os.path.join(home, ".claude", "projects")
        stats = self.source("claude", root)
        self.each_file(stats, self.recent_files(os.path.join(root, "**", "*.jsonl")),
                       lambda path, s: self.claude_file(root, path, s))

    def claude_file(self, root, path, stats):
        parts = os.path.relpath(path, root).split(os.sep)
        nested = "subagents" in parts
        session = os.path.splitext(parts[-1])[0]
        parent = parts[1] if nested and len(parts) > 2 else None
        pending, mentioned, called = {}, False, False
        for number, record in self.lines(path, stats):
            message = record.get("message")
            if not isinstance(message, dict):
                continue
            stamp = parse_time(record.get("timestamp"))
            content = message.get("content")
            if isinstance(content, str):
                mentioned |= self.in_window(stamp) and bool(MENTION.search(content))
                continue
            for block in content or []:
                if not isinstance(block, dict):
                    continue
                kind = block.get("type")
                if kind == "text":
                    mentioned |= self.in_window(stamp) and bool(MENTION.search(block.get("text", "")))
                elif kind == "tool_use":
                    tool = tool_name(block.get("name"))
                    if tool and self.in_window(stamp):
                        called = True
                        pending[block["id"]] = (tool, stamp, block.get("input"), record.get("cwd"), number)
                    elif block.get("name") == "Skill" and self.in_window(stamp):
                        mentioned |= str((block.get("input") or {}).get("skill", "")).startswith("roslyn-mcp:")
                elif kind == "tool_result" and block.get("tool_use_id") in pending:
                    tool, started, inputs, cwd, line = pending.pop(block["tool_use_id"])
                    body = text_of(block.get("content"))
                    self.add("claude", session, block["tool_use_id"], tool, started, repo_name(cwd), inputs,
                             body, bool(block.get("is_error")) or bool(ERROR_MARK.search(body[:2000])),
                             f"{parts[-1]}:{line}", parent, nested)
        for call_id, (tool, started, inputs, cwd, line) in pending.items():
            self.add("claude", session, call_id, tool, started, repo_name(cwd), inputs, None, None,
                     f"{parts[-1]}:{line}", parent, nested)
        if mentioned and not called:
            stats["mention_only_sessions"].add(session)

    # -- Codex -----------------------------------------------------------------
    def codex(self, home):
        root = os.path.join(home, ".codex")
        stats = self.source("codex", root)
        paths = (self.recent_files(os.path.join(root, "sessions", "**", "rollout-*.jsonl"))
                 + self.recent_files(os.path.join(root, "archived_sessions", "rollout-*.jsonl")))
        self.each_file(stats, paths, self.codex_file)

    def codex_file(self, path, stats):
        meta, pending, waits, mentioned, called = None, {}, {}, False, False
        for number, record in self.lines(path, stats):
            payload = record.get("payload")
            if not isinstance(payload, dict):
                continue
            kind, stamp = payload.get("type"), parse_time(record.get("timestamp"))
            if record.get("type") == "session_meta":
                meta = meta or payload
            elif kind == "message" and self.in_window(stamp):
                body = text_of(payload.get("content"))
                # Instruction preambles name the server in every session; they are not discussion.
                if not body.lstrip().startswith(("<", "# AGENTS.md")):
                    mentioned |= bool(MENTION.search(body))
            elif kind == "custom_tool_call" and payload.get("name") == "exec" and self.in_window(stamp):
                script = str(payload.get("input", ""))
                found = [(m.group(1), m.end()) for m in CODEX_CALL.finditer(script)]
                if found:
                    called = True
                    pending[payload.get("call_id")] = {
                        "calls": [(tool_name(name), call_arguments(script, end)) for name, end in found],
                        "ts": stamp, "line": number, "output": []}
            elif kind in ("function_call", "custom_tool_call"):
                arguments = str(payload.get("arguments") or payload.get("input") or "")
                if "cell_id" in arguments:
                    for cell, owner in list(waits.items()):
                        if cell in arguments:
                            waits[payload.get("call_id")] = owner
            elif kind in ("function_call_output", "custom_tool_call_output"):
                call_id = payload.get("call_id")
                owner = call_id if call_id in pending else waits.get(call_id)
                if owner:
                    body = text_of(payload.get("output"))
                    pending[owner]["output"].append(body)
                    running = CODEX_CELL.search(body[:200])
                    if running:
                        waits[running.group(1)] = owner
        if meta is None:
            raise ValueError("no session_meta")
        session = meta.get("id")
        parent = meta.get("parent_thread_id")
        is_subagent = meta.get("thread_source") == "subagent"
        for call_id, item in pending.items():
            body = "\n".join(item["output"])
            failed = None
            if item["output"]:
                failed = body.startswith("Script failed") or bool(ERROR_MARK.search(body.replace('\\"', '"')))
            single = len(item["calls"]) == 1
            for index, (tool, arguments) in enumerate(item["calls"]):
                # One exec output covers every call in the script, so a failure in a
                # multi-call script cannot be pinned on one of them.
                self.add("codex", session, f"{call_id}#{index}", tool, item["ts"], repo_name(meta.get("cwd")),
                         arguments, body if item["output"] else None, failed if single else None,
                         f"{os.path.basename(path)}:{item['line']}", parent, is_subagent,
                         exec_calls=len(item["calls"]), exec_errored=failed)
        if mentioned and not called:
            stats["mention_only_sessions"].add(session)

    # -- Antigravity -------------------------------------------------------------
    def antigravity(self, home):
        root = os.path.join(home, ".gemini")
        stats = self.source("antigravity", root)
        pattern = os.path.join(root, "antigravity*", "conversations", "*.db")
        stats["present"] = bool(glob.glob(pattern))
        floor = self.since.timestamp()
        paths = [p for p in sorted(glob.glob(pattern))
                 if any(os.path.getmtime(f) >= floor for f in (p, p + "-wal") if os.path.exists(f))]
        self.each_file(stats, paths, self.antigravity_file)

    def antigravity_file(self, path, stats):
        session = os.path.splitext(os.path.basename(path))[0]
        uri = "file:" + os.path.abspath(path).replace("\\", "/").replace("#", "%23").replace("?", "%3f")
        connection = sqlite3.connect(uri + "?mode=ro", uri=True)
        try:
            row = connection.execute("select data from trajectory_metadata_blob").fetchone()
            blob = row[0] if row else b""
            workspace = proto_get(blob, 1, 1)
            parent = proto_get(blob, 6)
            parent = parent.decode() if parent and parent.decode() != session else None
            rows = connection.execute(
                "select idx, status, metadata, step_payload, error_details from steps where step_type = 132")
            for index, status, metadata, payload, error in rows:
                call = proto_get(metadata, 4)
                if not call or proto_get(call, 2) != b"call_mcp_tool":
                    continue
                raw = proto_get(call, 3)
                if raw is None:  # a step interrupted before its arguments were stored
                    stats["bad_lines"] += 1
                    continue
                arguments = json.loads(raw)
                if "roslyn" not in str(arguments.get("ServerName", "")).lower():
                    continue
                seconds = proto_get(metadata, 1, 1)
                stamp = parse_time(seconds) if seconds else None
                if not self.in_window(stamp):
                    continue
                failed = bool(error) or status == 7
                body = proto_get(error, 2) if failed else proto_get(payload, 140, 2, 1)
                self.add("antigravity", session, proto_get(call, 1).decode(),
                         "mcp__roslyn__" + arguments["ToolName"], stamp,
                         repo_name(workspace.decode() if workspace else None), arguments.get("Arguments"),
                         body.decode("utf-8", "replace") if body else None, failed,
                         f"{os.path.basename(path)}#steps.idx={index}", parent, parent is not None)
        finally:
            connection.close()

    # -- Cursor --------------------------------------------------------------------
    def cursor(self, home):
        root = os.path.join(home, ".cursor", "projects")
        stats = self.source("cursor", root)
        pattern = os.path.join(root, "*", "agent-transcripts", "**", "*.jsonl")
        self.each_file(stats, self.recent_files(pattern), lambda path, s: self.cursor_file(root, path, s))

    def cursor_file(self, root, path, stats):
        parts = os.path.relpath(path, root).split(os.sep)
        session = os.path.splitext(parts[-1])[0]
        nested = "subagents" in parts
        parent = parts[parts.index("subagents") - 1] if nested else None
        slug = re.sub(r"^[A-Za-z]-(?:Repos-|Code-Repo-)?", "", parts[0])
        # Cursor records carry no timestamp and no tool result; the file time selects them.
        stamp = parse_time(os.path.getmtime(path))
        mentioned, called = False, False
        for number, record in self.lines(path, stats):
            message = record.get("message")
            content = message.get("content") if isinstance(message, dict) else None
            for position, block in enumerate(content if isinstance(content, list) else []):
                if not isinstance(block, dict) or not self.in_window(stamp):
                    continue
                if block.get("type") == "text":
                    mentioned |= bool(MENTION.search(block.get("text", "")))
                    continue
                inputs = block.get("input")
                tool = tool_name(block.get("name"))
                if (block.get("name") in ("call_mcp_tool", "CallMcpTool") and isinstance(inputs, dict)
                        and "roslyn" in str(inputs.get("server", "")).lower()):
                    tool = "mcp__roslyn__" + str(inputs.get("toolName"))
                    inputs = inputs.get("arguments")
                if tool:
                    called = True
                    self.add("cursor", session, f"{session}:{number}:{position}", tool, stamp, slug, inputs,
                             None, None, f"{parts[-1]}:{number}", parent, nested, time_basis="file-mtime")
        if mentioned and not called:
            stats["mention_only_sessions"].add(session)

    # -- Grok ------------------------------------------------------------------------
    def grok(self, home):
        root = os.path.join(home, ".grok", "sessions")
        stats = self.source("grok", root)
        paths = self.recent_files(os.path.join(root, "**", "*.jsonl"))
        stats["files_in_window"] = len(paths)

    # -- output ------------------------------------------------------------------------
    def coverage(self):
        report = {}
        for agent, stats in self.sources.items():
            calls = sum(1 for key in self.calls if key[0] == agent)
            if not stats["present"]:
                status = "absent"
            elif agent == "grok" and stats["files_in_window"]:
                status = "no-extractor"
            elif stats["unreadable_files"]:
                status = "partial" if calls else "unreadable"
            else:
                status = "used" if calls else "not-used"
            report[agent] = {
                **stats, "status": status, "calls": calls,
                "sessions_with_calls": sum(1 for key in self.sessions if key[0] == agent),
                "mention_only_sessions": sorted(stats["mention_only_sessions"])}
        return report

    def usage(self):
        table = collections.defaultdict(lambda: {"calls": 0, "errored": 0, "unknown_outcome": 0})
        for record in self.calls.values():
            row = table[(record["agent"], record["tool"])]
            row["calls"] += 1
            row["errored"] += record["errored"] is True
            row["unknown_outcome"] += record["errored"] is None
        return [{"agent": agent, "tool": tool, **row} for (agent, tool), row in sorted(table.items())]

    def alias_local_repos(self, roots):
        """Alias every private checkout, so the privacy check also knows repos with no calls."""
        for root in roots:
            for marker in sorted(glob.glob(os.path.join(root, "*", ".git"))):
                self.alias(os.path.basename(os.path.dirname(marker)))

    def write(self, out):
        os.makedirs(out, exist_ok=True)
        with open(os.path.join(out, "calls.jsonl"), "w", encoding="utf-8") as handle:
            for record in self.calls.values():
                handle.write(json.dumps(record) + "\n")
        summary = {
            "window": {"since": self.since.isoformat(), "until": self.until.isoformat()},
            "sources": self.coverage(), "usage": self.usage(), "sessions": list(self.sessions.values())}
        for name, data in (("summary.json", summary), ("aliases.json", self.aliases)):
            with open(os.path.join(out, name), "w", encoding="utf-8") as handle:
                json.dump(data, handle, indent=2)
        return summary


def call_arguments(script, start):
    """Raw argument text of one call: from just after '(' to its matching ')'."""
    depth, quote, index = 1, None, start
    while index < len(script):
        char = script[index]
        if quote:
            if char == "\\":
                index += 1
            elif char == quote:
                quote = None
        elif char in "\"'`":
            quote = char
        elif char == "(":
            depth += 1
        elif char == ")":
            depth -= 1
            if not depth:
                break
        index += 1
    return script[start:index][:2000]


def proto_get(data, *path):
    """First protobuf field along `path`; None when absent or not a message."""
    for wanted in path:
        if not isinstance(data, bytes):
            return None
        index, found = 0, None
        while index < len(data) and found is None:
            key, index = varint(data, index)
            number, wire = key >> 3, key & 7
            if wire == 0:
                value, index = varint(data, index)
            elif wire in (1, 5):
                size = 8 if wire == 1 else 4
                value, index = data[index:index + size], index + size
            elif wire == 2:
                size, index = varint(data, index)
                value, index = data[index:index + size], index + size
            else:
                return None
            if index > len(data):
                return None
            if number == wanted:
                found = value
        data = found
    return data


def varint(data, index):
    value = shift = 0
    while True:
        if index >= len(data) or shift > 63:
            raise ValueError("truncated protobuf")
        byte = data[index]
        index += 1
        value |= (byte & 127) << shift
        if not byte & 128:
            return value, index
        shift += 7


def inside_git_checkout(path):
    current = os.path.abspath(path)
    while True:
        if os.path.exists(os.path.join(current, ".git")):
            return True
        parent = os.path.dirname(current)
        if parent == current:
            return False
        current = parent


def check_report(report, aliases):
    """Line numbers of the report that carry a private repo name or a local absolute path."""
    with open(aliases, encoding="utf-8") as handle:
        names = list(json.load(handle))
    patterns = [("private repo name", re.compile(rf"(?<![\w-]){re.escape(n)}(?![\w-])", re.I)) for n in names]
    patterns.append(("local absolute path", re.compile(r"(?<![A-Za-z])[A-Za-z]:[\\/]+(?=\w)")))
    with open(report, encoding="utf-8") as handle:
        return [(number, label) for number, line in enumerate(handle, 1)
                for label, pattern in patterns if pattern.search(line)]


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out")
    parser.add_argument("--days", type=float, default=14)
    parser.add_argument("--since")
    parser.add_argument("--until")
    parser.add_argument("--home", default=os.path.expanduser("~"))
    parser.add_argument("--repo-root", action="append", help="folder of checkouts; default D:/Repos and D:/")
    parser.add_argument("--max-result-chars", type=int, default=4000)
    parser.add_argument("--check-report")
    parser.add_argument("--aliases")
    options = parser.parse_args(argv)

    if options.check_report:
        if not options.aliases:
            parser.error("--check-report needs --aliases")
        findings = check_report(options.check_report, options.aliases)
        for number, label in findings:
            print(f"line {number}: {label}")
        print(f"{len(findings)} privacy finding(s)")
        return 1 if findings else 0

    if not options.out:
        parser.error("--out is required")
    if inside_git_checkout(options.out):
        parser.error("--out must be outside any git checkout: the output holds private transcript content")
    until = parse_time(options.until) if options.until else dt.datetime.now(dt.timezone.utc)
    since = parse_time(options.since) if options.since else until and until - dt.timedelta(days=options.days)
    if since is None or until is None:
        parser.error("--since and --until must be ISO-8601")

    extraction = Extraction(since, until, options.max_result_chars)
    for harness in (extraction.claude, extraction.codex, extraction.antigravity, extraction.cursor, extraction.grok):
        harness(options.home)
    extraction.alias_local_repos(options.repo_root or ["D:/Repos", "D:/"])
    summary = extraction.write(options.out)
    for agent, info in summary["sources"].items():
        print(f"{agent}: {info['status']} calls={info['calls']} sessions={info['sessions_with_calls']} "
              f"files={info['files_in_window']} unreadable={len(info['unreadable_files'])}")
    print(f"written to {os.path.abspath(options.out)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
