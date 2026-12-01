#!/usr/bin/env python3
"""Run with python3 .zipper-runner/tests/test_claude_plugin.py."""
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

spec = importlib.util.spec_from_file_location(
    "claude_plugin", Path(__file__).resolve().parents[1] / "plugins" / "claude.py"
)
plugin = importlib.util.module_from_spec(spec)
spec.loader.exec_module(plugin)


class ClaudePluginPromptTransportTests(unittest.TestCase):
    @unittest.skipIf(os.name == "nt",
                     "the fake executable relies on a POSIX shebang; runner tests run POSIX-only")
    def test_prompt_reaches_cli_verbatim(self):
        # Real child process validates argument transport. subprocess.run uses
        # list-form argv (shell=False), so the prompt must reach the CLI
        # byte-for-byte: shell escaping here would corrupt every single quote in
        # a mission prompt.
        with tempfile.TemporaryDirectory() as directory:
            fake = Path(directory) / "claude"
            fake.write_text("#!/usr/bin/env python3\nimport json, sys\nprint(json.dumps(sys.argv[1:]))\n")
            fake.chmod(0o755)
            with patch.dict(os.environ, {"PATH": directory + os.pathsep + os.environ["PATH"]}):
                prompt = "Mission: keep 'quotes', \"double quotes\", $variables, and `backticks` literal."
                for model in (None, "claude-opus-4-6"):
                    with self.subTest(model=model):
                        code, out, err = plugin.run_mission(prompt, directory, model=model)
                        self.assertEqual((code, err), (0, ""), (code, out, err))
                        args = json.loads(out.splitlines()[0])
                        expected = ["-p", prompt, "--permission-mode", "acceptEdits"]
                        if model:
                            expected += ["--model", model]
                        self.assertEqual(args, expected)


if __name__ == "__main__":
    unittest.main()
