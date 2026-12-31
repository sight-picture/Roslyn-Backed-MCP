"""Tests for extract-roslyn-mcp-calls.py over synthetic transcript stores.

Run: python eng/test_extract_roslyn_mcp_calls.py
"""
import contextlib
import importlib.util
import io
import json
import os
import sqlite3
import tempfile
import unittest

_spec = importlib.util.spec_from_file_location(
    "extractor", os.path.join(os.path.dirname(__file__), "extract-roslyn-mcp-calls.py"))
extractor = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(extractor)

NOW = extractor.dt.datetime.now(extractor.dt.timezone.utc)
STAMP = (NOW - extractor.dt.timedelta(hours=1)).isoformat()


def jsonl(path, records):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.writelines(json.dumps(record) + "\n" for record in records)


def field(number, value):
    """Encode one protobuf field: int as varint, str/bytes as length-delimited."""
    def varint(n):
        out = bytearray()
        while True:
            byte, n = n & 127, n >> 7
            out.append(byte | (128 if n else 0))
            if not n:
                return bytes(out)
    if isinstance(value, int):
        return varint(number << 3) + varint(value)
    value = value.encode() if isinstance(value, str) else value
    return varint(number << 3 | 2) + varint(len(value)) + value


class ExtractionTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home, self.out = os.path.join(temp.name, "home"), os.path.join(temp.name, "out")
        self.temp = temp.name

    def run_extractor(self):
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(0, extractor.main(["--home", self.home, "--out", self.out,
                                                "--repo-root", os.path.join(self.temp, "repos")]))
        with open(os.path.join(self.out, "calls.jsonl"), encoding="utf-8") as handle:
            calls = [json.loads(line) for line in handle]
        with open(os.path.join(self.out, "summary.json"), encoding="utf-8") as handle:
            return calls, json.load(handle)

    def test_claude_reads_nested_subagents_and_both_name_prefixes(self):
        def session(path, name, call_id, failed):
            jsonl(os.path.join(self.home, ".claude", "projects", path), [
                {"timestamp": STAMP, "cwd": "D:\\Repos\\SecretRepo", "message": {"content": [
                    {"type": "tool_use", "id": call_id, "name": name, "input": {}}]}},
                {"timestamp": STAMP, "message": {"content": [
                    {"type": "tool_result", "tool_use_id": call_id, "is_error": failed, "content": "x"}]}}])
        session("slug/s1.jsonl", "mcp__plugin_roslyn-mcp_roslyn__symbol_search", "a", False)
        session("slug/s1/subagents/agent-1.jsonl", "mcp__roslyn__compile_check", "b", True)
        calls, summary = self.run_extractor()
        by_id = {c["call_id"]: c for c in calls}
        self.assertEqual("mcp__roslyn__symbol_search", by_id["a"]["tool"])
        self.assertEqual(("s1", True, True), (by_id["b"]["parent_session_id"], by_id["b"]["is_subagent"],
                                              by_id["b"]["errored"]))
        self.assertEqual("private-repo-1", by_id["a"]["repo"])
        self.assertEqual("used", summary["sources"]["claude"]["status"])

    def test_codex_reads_calls_inside_exec_and_stitches_a_waited_result(self):
        def item(payload):
            return {"timestamp": STAMP, "type": "response_item", "payload": payload}
        jsonl(os.path.join(self.home, ".codex", "archived_sessions", "rollout-1.jsonl"), [
            {"timestamp": STAMP, "type": "session_meta", "payload": {"id": "c1", "cwd": "D:/Roslyn-Backed-MCP"}},
            item({"type": "custom_tool_call", "name": "exec", "call_id": "e1",
                  "input": "await tools.mcp__roslyn__find_references({q: 'a)b'})"}),
            item({"type": "custom_tool_call_output", "call_id": "e1", "output": "Script running with cell ID g1:2"}),
            item({"type": "function_call", "name": "wait", "call_id": "w1", "arguments": "{\"cell_id\":\"g1:2\"}"}),
            item({"type": "function_call_output", "call_id": "w1", "output": "{\\\"error\\\": true}"}),
            item({"type": "custom_tool_call", "name": "exec", "call_id": "e2",
                  "input": "tools.mcp__roslyn__symbol_info({}); tools[\"mcp__roslyn__go_to_definition\"]({})"}),
            item({"type": "custom_tool_call_output", "call_id": "e2", "output": "Script failed"})])
        calls, _ = self.run_extractor()
        by_id = {c["call_id"]: c for c in calls}
        self.assertEqual(("{q: 'a)b'}", True), (by_id["e1#0"]["inputs"], by_id["e1#0"]["errored"]))
        self.assertEqual("Roslyn-Backed-MCP", by_id["e1#0"]["repo"])
        self.assertEqual((None, True, 2), tuple(by_id["e2#1"][k] for k in ("errored", "exec_errored", "exec_calls")))

    def antigravity_db(self, name, parent, status, error=None):
        path = os.path.join(self.home, ".gemini", "antigravity", "conversations", name + ".db")
        os.makedirs(os.path.dirname(path), exist_ok=True)
        arguments = json.dumps({"ServerName": "roslyn", "ToolName": "workspace_load", "Arguments": {}})
        call = field(1, "call-" + name) + field(2, "call_mcp_tool") + field(3, arguments)
        metadata = field(1, field(1, int(NOW.timestamp()) - 60)) + field(4, call)
        payload = field(140, field(2, field(1, "{\"ok\": 1}")))
        connection = sqlite3.connect(path)
        connection.execute("create table trajectory_metadata_blob (data blob)")
        connection.execute("create table steps (idx int, step_type int, status int, metadata blob, "
                           "step_payload blob, error_details blob)")
        connection.execute("insert into trajectory_metadata_blob values (?)",
                           (field(1, field(1, "file:///d:/Jedi-Py-MCP")) + field(6, parent),))
        connection.execute("insert into steps values (0, 132, ?, ?, ?, ?)", (status, metadata, payload, error))
        interrupted = field(4, field(1, "x") + field(2, "call_mcp_tool"))
        connection.execute("insert into steps values (1, 132, 3, ?, null, null)", (interrupted,))
        connection.commit()
        connection.close()

    def test_antigravity_decodes_outcome_and_parent_conversation(self):
        self.antigravity_db("root", "root", 3)
        self.antigravity_db("child", "root", 7, field(2, "boom"))
        calls, summary = self.run_extractor()
        self.assertEqual(("used", 2), (summary["sources"]["antigravity"]["status"],
                                       summary["sources"]["antigravity"]["bad_lines"]))
        by_session = {c["session_id"]: c for c in calls}
        self.assertEqual((False, "{\"ok\": 1}", None),
                         tuple(by_session["root"][k] for k in ("errored", "result", "parent_session_id")))
        self.assertEqual((True, "boom", "root"),
                         tuple(by_session["child"][k] for k in ("errored", "result", "parent_session_id")))

    def test_cursor_reads_server_and_tool_name_pairs(self):
        jsonl(os.path.join(self.home, ".cursor", "projects", "d-Repos-x", "agent-transcripts", "u", "u.jsonl"), [
            {"role": "assistant", "message": {"content": [{"type": "tool_use", "name": "CallMcpTool", "input": {
                "server": "user-roslyn", "toolName": "compile_check", "arguments": {"a": 1}}}]}}])
        calls, _ = self.run_extractor()
        self.assertEqual([("mcp__roslyn__compile_check", {"a": 1}, None)],
                         [(c["tool"], c["inputs"], c["errored"]) for c in calls])

    def test_coverage_separates_absent_unreadable_and_grok_without_extractor(self):
        jsonl(os.path.join(self.home, ".codex", "sessions", "rollout-bad.jsonl"), [{"type": "event_msg"}])
        jsonl(os.path.join(self.home, ".grok", "sessions", "w", "s", "chat_history.jsonl"), [{}])
        _, summary = self.run_extractor()
        self.assertEqual({"claude": "absent", "codex": "unreadable", "grok": "no-extractor"},
                         {a: summary["sources"][a]["status"] for a in ("claude", "codex", "grok")})

    def test_aliases_cover_private_checkouts_that_had_no_calls(self):
        for name in ("QuietRepo", "Roslyn-Backed-MCP"):
            os.makedirs(os.path.join(self.temp, "repos", name, ".git"))
        self.run_extractor()
        with open(os.path.join(self.out, "aliases.json"), encoding="utf-8") as handle:
            self.assertEqual(["QuietRepo"], list(json.load(handle)))

    def test_server_version_comes_from_the_server_info_payload_only(self):
        extraction = extractor.Extraction(NOW - extractor.dt.timedelta(days=1), NOW, 200)
        body = '{"version": "1.0.9"} {\\"server\\": \\"roslyn-mcp\\", \\"version\\": \\"5.6.0+abc\\"}'
        extraction.add("codex", "s", "c", "mcp__roslyn__server_info", NOW, "claude-home", {}, body, False, "l")
        self.assertEqual(["5.6.0"], extraction.sessions[("codex", "s")]["server_versions"])
        self.assertEqual("claude-home", extractor.repo_name("C:\\Users\\<user>\\.claude\\.worktrees\\a"))

    def test_out_inside_a_git_checkout_is_refused(self):
        os.makedirs(os.path.join(self.temp, "repo", ".git"))
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            extractor.main(["--home", self.home, "--out", os.path.join(self.temp, "repo", "out")])

    def test_check_report_flags_private_names_and_local_paths(self):
        aliases, report = os.path.join(self.temp, "aliases.json"), os.path.join(self.temp, "report.md")
        with open(aliases, "w", encoding="utf-8") as handle:
            json.dump({"SecretRepo": "private-repo-1"}, handle)
        with open(report, "w", encoding="utf-8") as handle:
            handle.write("private-repo-1 https://example.org/a\nsecretrepo failed\nat D:\\Private\\x\n")
        self.assertEqual([(2, "private repo name"), (3, "local absolute path")],
                         extractor.check_report(report, aliases))


if __name__ == "__main__":
    unittest.main()
