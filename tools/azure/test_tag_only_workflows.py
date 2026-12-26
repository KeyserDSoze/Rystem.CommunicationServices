"""Regression guard for the deliberate validation policy, run only in tagged CI."""
from pathlib import Path
import re
import unittest

ROOT=Path(__file__).resolve().parents[2]
EXPECTED={"ci.yml":"test-*","frontend.yml":"test-*","terraform.yml":"test-*",
          "psl-update.yml":"psl-candidate-*"}

class TagOnlyWorkflowTests(unittest.TestCase):
    def test_all_workflows_have_only_the_reviewed_tag_trigger(self):
        directory=ROOT/".github"/"workflows"
        files={path.name:path for path in directory.iterdir() if path.suffix in (".yaml",".yml")}
        self.assertEqual(set(EXPECTED),set(files))
        for name,tag in EXPECTED.items():
            with self.subTest(workflow=name):
                source=files[name].read_text(encoding="utf-8")
                # Deliberately accept only the repository's canonical trigger
                # stanza. New workflow syntax requires an explicit policy review.
                matches=re.findall(r"^on:[^\n]*\n(?:[ \t]+[^\n]*\n)*",source,re.MULTILINE)
                self.assertEqual(["on:\n  push:\n    tags: ['"+tag+"']\n"],matches)
                self.assertNotRegex(source,r"(?m)^[\"']on[\"']\s*:")
                self.assertNotRegex(source,r"(?m)^on[ \t]*:[ \t]*[^ \t\r\n]")

    def test_azure_offline_and_provider_validation_are_both_present(self):
        source=(ROOT/".github"/"workflows"/"terraform.yml").read_text(encoding="utf-8")
        for command in ("python3 -m unittest discover -s ../../../tools/azure -v",
                        "terraform init -backend=false -input=false","terraform validate","terraform test"):
            self.assertIn(command,source)
        self.assertLess(source.index("python3 -m unittest discover"),source.index("terraform init"))
        self.assertNotIn("continue-on-error:",source)
        self.assertIn("root: [aks, network]",source)

    def test_the_chart_and_installer_tests_cannot_be_skipped(self):
        # Without helm and PyYAML the chart tests skip themselves: both workflows require them.
        for name in ("ci.yml","terraform.yml"):
            with self.subTest(workflow=name):
                source=(ROOT/".github"/"workflows"/name).read_text(encoding="utf-8")
                for part in ("azure/setup-helm@v4","REQUIRE_HELM: '1'","pyyaml==","cryptography=="):
                    self.assertIn(part,source)
                self.assertRegex(source,r"unittest discover -s [./]*tools/azure")
