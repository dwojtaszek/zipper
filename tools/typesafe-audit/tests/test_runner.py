#!/usr/bin/env python3
"""Unit tests for the TypeSafe audit runner (stdlib only, no network)."""

from __future__ import annotations

import http.client
import io
import json
import os
import shutil
import sys
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import runner  # noqa: E402


def make_inputs(tmp: Path, files: dict[str, str]) -> Path:
    file_list = tmp / "files.list"
    file_list.write_text("\n".join(files), encoding="utf-8")
    for name, content in files.items():
        target = runner.REPO_ROOT / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")
    return file_list


def isolate_repo_root(testcase: unittest.TestCase) -> None:
    """Point runner.REPO_ROOT at a temp checkout so tests never touch the real tree."""
    repo = Path(tempfile.mkdtemp()) / "repo"
    repo.mkdir()
    testcase.addCleanup(lambda: shutil.rmtree(repo.parent, ignore_errors=True))
    patcher = mock.patch.object(runner, "REPO_ROOT", repo)
    patcher.start()
    testcase.addCleanup(patcher.stop)


class FakeResponse:
    def __init__(self, data: bytes):
        self.data = data

    def read(self) -> bytes:
        return self.data

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc_val, exc_tb):
        pass


class ResolveInputsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        # Isolate the checkout root: scratch files live in the temp dir and the
        # escape check is exercised against a synthetic root.
        isolate_repo_root(self)

    def make_repo_file(self, name: str, content: str) -> None:
        target = runner.REPO_ROOT / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")

    def test_resolves_files_inside_checkout_with_hash_and_content(self):
        self.make_repo_file("inside.txt", "hello")
        file_list = self.tmp / "files.list"
        file_list.write_text("inside.txt", encoding="utf-8")
        inputs = runner.resolve_inputs(file_list, 1024, 4096)
        self.assertEqual(1, len(inputs))
        self.assertEqual("inside.txt", inputs[0]["path"])
        self.assertEqual(64, len(inputs[0]["sha256"]))
        self.assertEqual("hello", inputs[0]["content"])

    def test_rejects_path_outside_checkout(self):
        outside = self.tmp / "outside.txt"
        outside.write_text("secret", encoding="utf-8")
        file_list = self.tmp / "files.list"
        file_list.write_text(str(outside), encoding="utf-8")
        with self.assertRaises(SystemExit) as ctx:
            runner.resolve_inputs(file_list, 1024, 4096)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)

    def test_rejects_missing_file(self):
        file_list = self.tmp / "files.list"
        file_list.write_text("does-not-exist.txt", encoding="utf-8")
        with self.assertRaises(SystemExit) as ctx:
            runner.resolve_inputs(file_list, 1024, 4096)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)

    def test_rejects_file_over_per_file_limit(self):
        self.make_repo_file("inside.txt", "x" * 100)
        file_list = self.tmp / "files.list"
        file_list.write_text("inside.txt", encoding="utf-8")
        with self.assertRaises(SystemExit):
            runner.resolve_inputs(file_list, 10, 4096)

    def test_rejects_total_over_budget(self):
        self.make_repo_file("inside.txt", "x" * 60)
        self.make_repo_file("evil.txt", "y" * 60)
        file_list = self.tmp / "files.list"
        file_list.write_text("inside.txt\nevil.txt", encoding="utf-8")
        with self.assertRaises(SystemExit):
            runner.resolve_inputs(file_list, 1024, 100)

    def test_rejects_file_list_invalid_utf8(self):
        file_list = self.tmp / "files_invalid.list"
        file_list.write_bytes(b"\xff\xfe")
        with self.assertRaises(SystemExit) as ctx:
            runner.resolve_inputs(file_list, 1024, 4096)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)


class QuestionsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())

    def test_loads_valid_questions(self):
        path = self.tmp / "q.json"
        path.write_text(json.dumps({
            "q1": {"type": "noul", "instructions": "yes?"},
        }), encoding="utf-8")
        questions = runner.load_questions(path)
        self.assertIn("q1", questions)

    def test_rejects_question_missing_instructions(self):
        path = self.tmp / "q.json"
        path.write_text(json.dumps({"q1": {"type": "noul"}}), encoding="utf-8")
        with self.assertRaises(SystemExit) as ctx:
            runner.load_questions(path)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)

    def test_rejects_unsupported_type(self):
        path = self.tmp / "q.json"
        path.write_text(json.dumps({"q1": {"type": "essay", "instructions": "x"}}), encoding="utf-8")
        with self.assertRaises(SystemExit):
            runner.load_questions(path)

    def test_rejects_question_invalid_utf8(self):
        path = self.tmp / "q_invalid.json"
        path.write_bytes(b"\xff\xfe")
        with self.assertRaises(SystemExit) as ctx:
            runner.load_questions(path)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)


class RequestTests(unittest.TestCase):
    def test_build_request_batches_all_questions_over_shared_state(self):
        inputs = [{"path": "a.md", "sha256": "h", "content": "text"}]
        questions = {"q1": {"type": "noul", "instructions": "yes?"}}
        request = runner.build_request(inputs, questions, "jev-1.13.0")
        self.assertEqual("jev-1.13.0", request["model"])
        self.assertEqual(1, len(request["state"]["files"]))
        self.assertEqual({"q1"}, set(request["questions"]))

    def test_fixture_key_is_stable_across_runs(self):
        request = {"state": {"files": [{"path": "a", "sha256": "h", "content": "t"}]}, "model": "m", "questions": {"q": {}}}
        self.assertEqual(runner.request_fixture_key(request), runner.request_fixture_key(dict(reversed(list(request.items())))))


class RedactionTests(unittest.TestCase):
    def test_scrubs_secrets_from_text(self):
        text = "HTTPError: Authorization: Bearer sk-super-secret in body"
        out = runner.redact(text, ["sk-super-secret"])
        self.assertNotIn("sk-super-secret", out)
        self.assertIn(runner.REDACTED, out)

    def test_empty_secret_is_noop(self):
        self.assertEqual("unchanged", runner.redact("unchanged", [""]))


class PolicyTests(unittest.TestCase):
    def test_low_confidence_is_finding(self):
        row = {"id": "q", "type": "choice", "answer": "a", "confidence": 0.3}
        self.assertTrue(runner.is_finding(row, {}))

    def test_high_confidence_is_not_finding(self):
        row = {"id": "q", "type": "choice", "answer": "a", "confidence": 0.95}
        self.assertFalse(runner.is_finding(row, {}))

    def test_noul_mid_range_answer_is_finding(self):
        row = {"id": "q", "type": "noul", "answer": 0.5, "confidence": None}
        self.assertTrue(runner.is_finding(row, {}))

    def test_noul_extreme_answer_is_not_finding(self):
        row = {"id": "q", "type": "noul", "answer": 0.98, "confidence": None}
        self.assertFalse(runner.is_finding(row, {}))


class SerializationTests(unittest.TestCase):
    def test_report_json_is_stable_byte_for_byte(self):
        report = {
            "runner_version": "1.0.0",
            "model": "jev-1.13.0",
            "mode": "fixture",
            "source_files": [{"path": "b.md", "sha256": "h2"}, {"path": "a.md", "sha256": "h1"}],
            "usage": {"input_tokens": 10, "output_tokens": 2},
            "answers": [{"id": "q", "type": "noul", "answer": 0.9, "confidence": None, "is_finding": False, "instructions": "i"}],
        }
        first = json.dumps(report, indent=2, sort_keys=True)
        second = json.dumps(dict(reversed(list(report.items()))), indent=2, sort_keys=True)
        self.assertEqual(first, second)


class ExitCodeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        isolate_repo_root(self)
        self.file_list = make_inputs(self.tmp, {"inside.txt": "hello"})
        self.questions = self.tmp / "q.json"
        self.questions.write_text(json.dumps({"q1": {"type": "noul", "instructions": "yes?"}}), encoding="utf-8")

    def run_runner(self, extra_args: list[str], response: dict) -> "mock.MagicMock":
        base = [
            "--files", str(self.file_list),
            "--questions", str(self.questions),
            "--json-out", str(self.tmp / "out.json"),
            "--md-out", str(self.tmp / "out.md"),
        ]
        env = {"TYPESAFE_API_KEY": "test-key"}
        with mock.patch.dict(os.environ, env, clear=True), mock.patch.object(runner, "run_live", return_value=response) as live:
            code = runner.main(base + extra_args)
            return live, code

    def test_advisory_findings_exit_zero(self):
        _, code = self.run_runner(["--mode", "live"], {"model": "m", "answers": {"q1": {"type": "noul", "noul": 0.5}}})
        self.assertEqual(runner.EXIT_OK, code)

    def test_strict_findings_exit_one(self):
        _, code = self.run_runner(["--mode", "live", "--strict"], {"model": "m", "answers": {"q1": {"type": "noul", "noul": 0.5}}})
        self.assertEqual(runner.EXIT_FINDING, code)

    def test_no_findings_exit_zero_even_strict(self):
        _, code = self.run_runner(["--mode", "live", "--strict"], {"model": "m", "answers": {"q1": {"type": "noul", "noul": 0.99}}})
        self.assertEqual(runner.EXIT_OK, code)

    def test_remote_failure_exit_three(self):
        with mock.patch.dict(os.environ, {"TYPESAFE_API_KEY": "test-key"}, clear=True), \
             mock.patch.object(runner, "run_live", side_effect=SystemExit(runner.EXIT_REMOTE_ERROR)):
            base = [
                "--mode", "live",
                "--files", str(self.file_list),
                "--questions", str(self.questions),
                "--json-out", str(self.tmp / "o.json"),
                "--md-out", str(self.tmp / "o.md"),
            ]
            with self.assertRaises(SystemExit) as ctx:
                runner.main(base)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)

    def test_live_without_api_key_exits_input_error(self):
        base = [
            "--mode", "live",
            "--files", str(self.file_list),
            "--questions", str(self.questions),
            "--json-out", str(self.tmp / "o.json"),
            "--md-out", str(self.tmp / "o.md"),
        ]
        with mock.patch.dict(os.environ, {}, clear=True):
            code = runner.main(base)
        self.assertEqual(runner.EXIT_INPUT_ERROR, code)

    def test_live_mode_real_transport_invalid_utf8_propagates_remote_error(self):
        base = [
            "--mode", "live",
            "--files", str(self.file_list),
            "--questions", str(self.questions),
            "--json-out", str(self.tmp / "o.json"),
            "--md-out", str(self.tmp / "o.md"),
        ]
        with mock.patch.dict(os.environ, {"TYPESAFE_API_KEY": "test-key"}, clear=True), \
             mock.patch.object(runner.urllib.request, "urlopen", return_value=FakeResponse(b"\xff")), \
             mock.patch("sys.stderr", io.StringIO()):
            with self.assertRaises(SystemExit) as ctx:
                runner.main(base)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)


class LiveTransportTests(unittest.TestCase):
    def setUp(self):
        self.config = {
            "endpoint": "https://api.typesafe.example.com/v1/eval",
            "timeout_seconds": 15,
            "model": "jev-1.13.0",
        }
        self.request = {
            "state": {"files": [{"path": "a.txt", "sha256": "hash", "content": "hello"}]},
            "model": "jev-1.13.0",
            "questions": {"q1": {"type": "noul", "instructions": "test?"}},
        }
        self.api_key = "synthetic-secret-token-xyz"
        self.secrets = [self.api_key]
        self.valid_response = {"model": "jev-1.13.0", "answers": {"q1": {"noul": 0.85}}}

    def test_valid_response_and_request_construction(self):
        resp_bytes = json.dumps(self.valid_response).encode("utf-8")
        with mock.patch.object(runner.urllib.request, "urlopen", return_value=FakeResponse(resp_bytes)) as mock_urlopen:
            result = runner.run_live(self.request, self.config, self.api_key, self.secrets)

        self.assertEqual(self.valid_response, result)
        self.assertEqual(1, mock_urlopen.call_count)
        call_req = mock_urlopen.call_args[0][0]
        timeout_arg = mock_urlopen.call_args[1].get("timeout")
        self.assertEqual(15, timeout_arg)
        self.assertEqual("https://api.typesafe.example.com/v1/eval", call_req.full_url)
        self.assertEqual("POST", call_req.get_method())
        self.assertEqual(runner.canonical_payload(self.request), call_req.data)
        self.assertEqual(f"Bearer {self.api_key}", call_req.headers.get("Authorization"))
        self.assertEqual("application/json", call_req.headers.get("Content-type"))

    def test_invalid_utf8_response_exits_remote_error(self):
        with mock.patch.object(runner.urllib.request, "urlopen", return_value=FakeResponse(b"\xff")) as mock_urlopen, \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)
        self.assertEqual(1, mock_urlopen.call_count)
        self.assertIn("typesafe-audit: remote error:", stderr.getvalue())

    def test_malformed_json_response_exits_remote_error(self):
        with mock.patch.object(runner.urllib.request, "urlopen", return_value=FakeResponse(b"{broken-json")) as mock_urlopen, \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)
        self.assertEqual(1, mock_urlopen.call_count)
        self.assertIn("typesafe-audit: remote error:", stderr.getvalue())

    def test_timeout_exits_remote_error(self):
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=TimeoutError("gateway timed out")) as mock_urlopen, \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)
        self.assertEqual(1, mock_urlopen.call_count)
        self.assertIn("typesafe-audit: remote error: gateway timed out", stderr.getvalue())

    def test_url_error_exits_remote_error(self):
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=urllib.error.URLError("connection refused")) as mock_urlopen, \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)
        self.assertEqual(1, mock_urlopen.call_count)
        self.assertIn("typesafe-audit: remote error: <urlopen error connection refused>", stderr.getvalue())

    def test_http_exception_exits_remote_error(self):
        # RemoteDisconnected / IncompleteRead are http.client.HTTPException, not
        # urllib.error.URLError. They must stay advisory-neutral (exit 3), not
        # escape as an unhandled traceback.
        exceptions = (
            http.client.RemoteDisconnected(f"peer closed connection for {self.api_key}"),
            http.client.IncompleteRead(b"partial", 100),
        )
        outputs = []
        for exc in exceptions:
            with self.subTest(exception=type(exc).__name__), \
                 mock.patch.object(runner.urllib.request, "urlopen", side_effect=exc) as mock_urlopen, \
                 mock.patch("sys.stderr", io.StringIO()) as stderr:
                with self.assertRaises(SystemExit) as ctx:
                    runner.run_live(self.request, self.config, self.api_key, self.secrets)
                self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)
            self.assertEqual(1, mock_urlopen.call_count)
            output = stderr.getvalue()
            self.assertIn("typesafe-audit: remote error:", output)
            self.assertNotIn(self.api_key, output)
            outputs.append(output)
        self.assertIn(runner.REDACTED, outputs[0])

    def make_http_error(self, code: int, msg: str, body: bytes) -> urllib.error.HTTPError:
        err = urllib.error.HTTPError(self.config["endpoint"], code, msg, {}, io.BytesIO(body))
        self.addCleanup(err.close)
        return err

    def test_retryable_429_then_success(self):
        http_err = self.make_http_error(429, "Too Many Requests", b"rate limit")
        valid_resp = FakeResponse(json.dumps(self.valid_response).encode("utf-8"))
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=[http_err, valid_resp]) as mock_urlopen, \
             mock.patch.object(runner.time, "sleep") as mock_sleep:
            result = runner.run_live(self.request, self.config, self.api_key, self.secrets)

        self.assertEqual(self.valid_response, result)
        self.assertEqual(2, mock_urlopen.call_count)
        mock_sleep.assert_called_once_with(2)

    def test_retryable_529_then_success(self):
        http_err = self.make_http_error(529, "Site Overloaded", b"overloaded")
        valid_resp = FakeResponse(json.dumps(self.valid_response).encode("utf-8"))
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=[http_err, valid_resp]) as mock_urlopen, \
             mock.patch.object(runner.time, "sleep") as mock_sleep:
            result = runner.run_live(self.request, self.config, self.api_key, self.secrets)

        self.assertEqual(self.valid_response, result)
        self.assertEqual(2, mock_urlopen.call_count)
        mock_sleep.assert_called_once_with(2)

    def test_retry_exhaustion_on_429_exits_remote_error(self):
        err1 = self.make_http_error(429, "Too Many Requests", b"rate limit 1")
        err2 = self.make_http_error(429, "Too Many Requests", b"rate limit 2")
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=[err1, err2]) as mock_urlopen, \
             mock.patch.object(runner.time, "sleep") as mock_sleep, \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)

        self.assertEqual(2, mock_urlopen.call_count)
        mock_sleep.assert_called_once_with(2)
        self.assertIn("typesafe-audit: remote error: HTTP 429: rate limit 2", stderr.getvalue())

    def test_retry_exhaustion_on_529_exits_remote_error(self):
        err1 = self.make_http_error(529, "Site Overloaded", b"overloaded 1")
        err2 = self.make_http_error(529, "Site Overloaded", b"overloaded 2")
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=[err1, err2]) as mock_urlopen, \
             mock.patch.object(runner.time, "sleep") as mock_sleep, \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)

        self.assertEqual(2, mock_urlopen.call_count)
        mock_sleep.assert_called_once_with(2)
        self.assertIn("typesafe-audit: remote error: HTTP 529: overloaded 2", stderr.getvalue())

    def test_nonretryable_http_errors_exit_remote_error(self):
        for code in (400, 401, 403, 404, 500, 503):
            with self.subTest(code=code):
                err = self.make_http_error(code, f"HTTP {code}", f"fail {code}".encode("utf-8"))
                with mock.patch.object(runner.urllib.request, "urlopen", side_effect=err) as mock_urlopen, \
                     mock.patch.object(runner.time, "sleep") as mock_sleep, \
                     mock.patch("sys.stderr", io.StringIO()) as stderr:
                    with self.assertRaises(SystemExit) as ctx:
                        runner.run_live(self.request, self.config, self.api_key, self.secrets)
                    self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)
                self.assertEqual(1, mock_urlopen.call_count)
                mock_sleep.assert_not_called()
                self.assertIn(f"typesafe-audit: remote error: HTTP {code}: fail {code}", stderr.getvalue())

    def test_diagnostics_redact_synthetic_secrets_in_http_error(self):
        err = self.make_http_error(
            500, "Internal Server Error",
            f"crash for key {self.api_key}".encode("utf-8")
        )
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=err), \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)

        output = stderr.getvalue()
        self.assertNotIn(self.api_key, output)
        self.assertIn(runner.REDACTED, output)

    def test_diagnostics_redact_synthetic_secrets_in_url_error(self):
        err = urllib.error.URLError(f"connect failed for {self.api_key}")
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=err), \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)

        output = stderr.getvalue()
        self.assertNotIn(self.api_key, output)
        self.assertIn(runner.REDACTED, output)

    def test_diagnostics_redact_synthetic_secrets_in_timeout_error(self):
        err = TimeoutError(f"timed out contacting endpoint with key {self.api_key}")
        with mock.patch.object(runner.urllib.request, "urlopen", side_effect=err), \
             mock.patch("sys.stderr", io.StringIO()) as stderr:
            with self.assertRaises(SystemExit) as ctx:
                runner.run_live(self.request, self.config, self.api_key, self.secrets)
            self.assertEqual(runner.EXIT_REMOTE_ERROR, ctx.exception.code)

        output = stderr.getvalue()
        self.assertNotIn(self.api_key, output)
        self.assertIn(runner.REDACTED, output)


class FixtureModeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        isolate_repo_root(self)
        self.file_list = make_inputs(self.tmp, {"inside.txt": "hello"})
        self.questions = self.tmp / "q.json"
        self.questions.write_text(json.dumps({"q1": {"type": "noul", "instructions": "yes?"}}), encoding="utf-8")

    def test_missing_fixture_is_input_error(self):
        base = [
            "--mode", "fixture",
            "--fixture-dir", str(self.tmp / "none"),
            "--files", str(self.file_list),
            "--questions", str(self.questions),
            "--json-out", str(self.tmp / "o.json"),
            "--md-out", str(self.tmp / "o.md"),
        ]
        with self.assertRaises(SystemExit) as ctx:
            runner.main(base)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)

    def test_recorded_fixture_replays_deterministically_without_network(self):
        inputs = runner.resolve_inputs(self.file_list, 1024, 4096)
        questions = runner.load_questions(self.questions)
        request = runner.build_request(inputs, questions, "jev-1.13.0")
        response = {"model": "jev-1.13.0", "answers": {"q1": {"type": "noul", "noul": 0.9}}}
        runner.record_fixture(request, self.tmp / "fixtures", response)

        base = [
            "--mode", "fixture",
            "--fixture-dir", str(self.tmp / "fixtures"),
            "--files", str(self.file_list),
            "--questions", str(self.questions),
            "--json-out", str(self.tmp / "o.json"),
            "--md-out", str(self.tmp / "o.md"),
        ]
        with mock.patch.object(runner.urllib.request, "urlopen") as must_not_network:
            code = runner.main(base)
        self.assertEqual(runner.EXIT_OK, code)
        must_not_network.assert_not_called()

        first = (self.tmp / "o.json").read_text(encoding="utf-8")
        runner.main(base)
        self.assertEqual(first, (self.tmp / "o.json").read_text(encoding="utf-8"))

    def test_invalid_fixture_utf8_is_input_error(self):
        inputs = runner.resolve_inputs(self.file_list, 1024, 4096)
        questions = runner.load_questions(self.questions)
        request = runner.build_request(inputs, questions, "jev-1.13.0")
        fixture_dir = self.tmp / "fixtures"
        fixture_dir.mkdir(parents=True, exist_ok=True)
        key = runner.request_fixture_key(request)
        (fixture_dir / f"{key}.json").write_bytes(b"\xff\xfe")
        with self.assertRaises(SystemExit) as ctx:
            runner.run_fixture(request, fixture_dir)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)


class ConfigTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)

    def test_load_config_invalid_utf8_is_input_error(self):
        path = self.tmp / "bad_config.json"
        path.write_bytes(b"\xff\xfe")
        with self.assertRaises(SystemExit) as ctx:
            runner.load_config(path)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)

    def test_load_config_missing_keys_is_input_error(self):
        path = self.tmp / "bad_config.json"
        path.write_text("{}", encoding="utf-8")
        with self.assertRaises(SystemExit) as ctx:
            runner.load_config(path)
        self.assertEqual(runner.EXIT_INPUT_ERROR, ctx.exception.code)


if __name__ == "__main__":
    unittest.main()
