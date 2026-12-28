import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from prepare_email_edge_image import prepare

class EmailEdgeImageTests(unittest.TestCase):
    def test_exact_email_only_context(self):
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"context"
            result=prepare(output,"nginx@sha256:"+"a"*64,"mail.example.org","rystem-lab-emailapi","email-api.internal")
            self.assertFalse(result["imageBuilt"])
            self.assertEqual({"Dockerfile",".dockerignore","nginx.conf","email-proxy.conf","upload-proxy.conf",
                              "context-review.json"},
                             {p.name for p in output.iterdir()})
            config=(output/"nginx.conf").read_text()
            proxy=(output/"email-proxy.conf").read_text()
            self.assertIn("location = /api/email/messages",config)
            self.assertNotIn("/api/admin/",config)
            self.assertIn("proxy_pass https://rystem-lab-emailapi:10443;",proxy)
            self.assertIn('proxy_set_header X-Forwarded-For "";',proxy)
            self.assertIn("proxy_ssl_verify on;",proxy)
            self.assertIn("/tls/edge-crt;",config)
            self.assertIn("/tls/edge-key;",config)
            self.assertIn("/tls/upstream-ca;",proxy)
            self.assertIn("proxy_ignore_headers X-Accel-Redirect;",proxy)
            upload=(output/"upload-proxy.conf").read_text()
            for line in ("proxy_pass https://rystem-lab-emailapi:10443;",'proxy_set_header X-Forwarded-For "";',
                         "proxy_ssl_verify on;","/tls/upstream-ca;","proxy_ignore_headers X-Accel-Redirect;"):
                self.assertIn(line,upload)
            self.assertIn("COPY --chown=0:0 upload-proxy.conf /etc/nginx/upload-proxy.conf",(output/"Dockerfile").read_text())
            self.assertIn("!upload-proxy.conf",(output/".dockerignore").read_text())
            self.assertIn("USER 101:101",(output/"Dockerfile").read_text())
            receipt=json.loads((output/"context-review.json").read_text())
            self.assertEqual("backend-peer-only",receipt["clientIdentity"])
            self.assertEqual("azure-secret-volume",receipt["tlsLayout"])
            for name,digest in receipt["sha256"].items():
                self.assertEqual(digest,hashlib.sha256((output/name).read_bytes()).hexdigest())
            self.assertNotIn("!context-review.json",(output/".dockerignore").read_text())

    def test_refuse_mutable_base_and_existing_output(self):
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"context"
            with self.assertRaises(ValueError):
                prepare(output,"nginx:latest","mail.example.org","private-app","email-api.internal")
            self.assertFalse(output.exists())
            output.mkdir()
            with self.assertRaises(ValueError):
                prepare(output,"nginx@sha256:"+"a"*64,"mail.example.org","private-app","email-api.internal")
