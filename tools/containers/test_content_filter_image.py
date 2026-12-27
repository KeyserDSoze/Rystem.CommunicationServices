import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
# The longest wait of the platform for a verdict: ContentFilter:Rspamd:TimeoutSeconds.
LONGEST_WAIT = 15
# The most different links a message may have (specification 015).
MOST_LINKS = 100_000


class ContentFilterImage(unittest.TestCase):
    """The settings of the rspamd image without which mail would be accepted half judged (015-AC-30, AC-32)."""

    def setUp(self):
        text = (ROOT / "deploy/rspamd/local.d/options.inc").read_text(encoding="utf-8")
        self.options = dict(re.findall(r"^\s*(\w+)\s*=\s*([^;]+);", text, re.M))

    def test_every_link_of_an_accepted_message_is_read(self):
        # Reading stops at max_urls, so reaching it has to refuse: one more than is allowed. The lists of links are
        # rules in Lua, which see max_lua_urls of them.
        self.assertEqual(MOST_LINKS + 1, int(self.options["max_urls"]))
        self.assertEqual(MOST_LINKS + 1, int(self.options["max_lua_urls"]))
        rule = (ROOT / "deploy/rspamd/lua.local.d/rystem_limits.lua").read_text(encoding="utf-8")
        self.assertIn("options.max_urls", rule)
        self.assertIn("set_pre_result('reject'", rule)
        dockerfile = (ROOT / "infra/azure/images/rspamd.Dockerfile").read_text(encoding="utf-8")
        self.assertIn("COPY lua.local.d/ /etc/rspamd/lua.local.d/", dockerfile)

    def test_rspamd_waits_longer_than_the_platform(self):
        # When its own limit ends first, rspamd answers "no action" with what it has, which reads as a verdict.
        self.assertGreater(int(self.options["task_timeout"].removesuffix("s")), LONGEST_WAIT)


if __name__ == "__main__":
    unittest.main()
