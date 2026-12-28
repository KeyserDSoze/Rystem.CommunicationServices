from pathlib import Path
import tempfile
import unittest
from render_edges import ROOT, prepare, render_pair

class EdgeRenderTests(unittest.TestCase):
    def test_exact_origin_and_tls_substitutions(self):
        admin=render_pair("admin","admin.example.org","private-app","application.internal",8443)
        public=render_pair("email","mail.example.org","mail-app","mail.internal",9443)
        self.assertIn("server_name admin.example.org;",admin["nginx.conf"])
        self.assertIn("proxy_pass https://private-app:8443;",admin["admin-proxy.conf"])
        self.assertIn("proxy_ssl_name application.internal;",admin["admin-proxy.conf"])
        self.assertIn("proxy_ssl_verify on;",admin["admin-proxy.conf"])
        self.assertIn("proxy_set_header Authorization \"\";",admin["admin-proxy.conf"])
        self.assertIn("proxy_pass https://mail-app:9443;",public["email-proxy.conf"])
        self.assertIn("proxy_ssl_verify on;",public["email-proxy.conf"])
        self.assertNotIn("/api/admin/",public["nginx.conf"])
        self.assertNotIn("admin-proxy.conf",public["nginx.conf"])
        self.assertNotIn("location = /api/email/messages",admin["nginx.conf"])
        self.assertIn("proxy_pass https://mail-app:9443;",public["upload-proxy.conf"])
        self.assertIn("proxy_set_header Host mail.example.org;",public["upload-proxy.conf"])
        self.assertIn("proxy_ssl_name mail.internal;",public["upload-proxy.conf"])

    def test_an_upload_is_proxied_like_any_other_public_request(self):
        # Only the allowance, the request buffering and the time given differ.
        def shared(name):
            own=("limit_","proxy_request_buffering","proxy_send_timeout","proxy_read_timeout","#")
            return [line for line in (ROOT/name).read_text().splitlines() if not line.startswith(own)]
        self.assertEqual(shared("email-proxy.conf"),shared("upload-proxy.conf"))
        self.assertIn("proxy_request_buffering off;",(ROOT/"upload-proxy.conf").read_text().splitlines())

    def test_refuses_injection_or_invalid_hosts(self):
        for value in ("https://host.test","a.test;return 200","a.test\n","*.test","127.0.0.1","host.test.","UPPER.test","host.test/path","a.test:8443"):
            with self.subTest(value=value),self.assertRaises(ValueError):
                render_pair("admin","admin.example.org",value,"application.internal",8443)
        with self.assertRaises(ValueError):
            render_pair("admin","admin.example.org","private-app","application.internal",0)

    def test_separate_new_directory_only(self):
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"generation"
            args=(output,"admin.example.org","mail.example.org","private-app","mail-app",
                  "application.internal","mail.internal")
            self.assertFalse(prepare(*args)["deployed"])
            self.assertEqual({"admin","email"},{p.name for p in output.iterdir()})
            self.assertEqual({"nginx.conf","admin-proxy.conf"},{p.name for p in (output/"admin").iterdir()})
            self.assertEqual({"nginx.conf","email-proxy.conf","upload-proxy.conf"},{p.name for p in (output/"email").iterdir()})
            with self.assertRaises(ValueError): prepare(*args)
            with self.assertRaises(ValueError):
                prepare(Path(tmp)/"other","same.example.org","same.example.org","a","b","a.internal","b.internal")
