"""Controlled changes to the native publication inventory."""

from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import publication_inventory as releases  # noqa: E402


class PublicationInventoryTests(unittest.TestCase):
    def test_growth_requires_review_even_if_another_file_shrinks(self):
        base = dict(
            target="linux-x64",
            runtime=["10.0.16"],
            executable="Zipper",
            bytes=100,
            additional_files={"font.ttf": 30},
        )
        self.assertFalse(releases.compare(base, base)["growth_review"])
        result = releases.compare(base, dict(base, bytes=110, additional_files={}))
        self.assertTrue(result["growth_review"])
        self.assertEqual(result["executable_delta"], 10)
        self.assertEqual(result["additional_deltas"], {"font.ttf": -30})
        self.assertTrue(
            releases.compare(base, dict(base, additional_files={"font.ttf": 31}))[
                "growth_review"
            ]
        )
        with self.assertRaisesRegex(ValueError, "incompatible target"):
            releases.compare(base, dict(base, target="win-x64"))

    def test_external_framework_fails(self):
        with self.assertRaisesRegex(ValueError, "external .NET runtime"):
            releases.included_runtime(
                {"runtimeOptions": {"framework": {"name": "Microsoft.NETCore.App"}}}
            )

    def test_license_must_be_present(self):
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work, "example", "1.0.0")
            folder.mkdir(parents=True)
            spec = folder / "example.nuspec"
            for license_tag in ("", '<license type="file">missing.txt</license>'):
                spec.write_text(
                    f"<package><metadata>{license_tag}</metadata></package>",
                    encoding="utf-8",
                )
                with self.assertRaisesRegex(ValueError, "missing license"):
                    releases.license_info(Path(work), "Example/1.0.0")
