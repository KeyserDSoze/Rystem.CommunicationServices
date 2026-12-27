import hashlib
import json
from pathlib import Path
import re
import tempfile
import unittest
from prepare_metrics_collector import API_METRICS, FILTER_METRICS, WORKER_METRICS, config, prepare

IMAGE="otel/opentelemetry-collector-contrib@sha256:"+"a"*64
ROOT=Path(__file__).resolve().parents[2]

class CollectorContextTests(unittest.TestCase):
    def test_only_reviewed_metrics_pipeline(self):
        value=config()
        self.assertEqual({"metrics"},set(value["service"]["pipelines"]))
        self.assertEqual({"http"},set(value["receivers"]["otlp"]["protocols"]))
        receiver=value["receivers"]["otlp"]["protocols"]["http"]
        self.assertEqual(262144,receiver["max_request_body_size"])
        self.assertEqual("1.2",receiver["tls"]["min_version"])
        self.assertEqual({"prometheus"},set(value["exporters"]))
        self.assertEqual("127.0.0.1:8889",value["exporters"]["prometheus"]["endpoint"])
        self.assertEqual("propagate",value["processors"]["filter/rystem"]["error_mode"])
        self.assertEqual("propagate",value["processors"]["transform/rystem"]["error_mode"])

    def test_metric_names_match_authored_backend_meters(self):
        for file,names in (("Applications/Email/PublicEmailRequestBudget.cs",API_METRICS),
                           ("Applications/Email/WorkerTelemetry.cs",WORKER_METRICS),
                           ("Infrastructures/Filtering/RspamdContentFilter.cs",FILTER_METRICS)):
            source=(ROOT/"src/backend"/file).read_text()
            actual=set(re.findall(r'Create(?:Counter|UpDownCounter|Histogram)<[^>]+>\("(rystem[.][^"]+)"',source))
            self.assertEqual(set(names),actual)

    def test_webhook_attempts_are_counted_by_their_outcome_alone_and_their_worker_is_accepted(self):
        processors=config()["processors"]
        conditions=processors["filter/rystem"]["metric_conditions"]
        [profiles]=[x for x in conditions if x.startswith('not IsMatch(resource.attributes["rystem.runtime.profile"]')]
        self.assertIn("|webhooks",profiles)
        attempts=" ".join(x for x in conditions if "webhooks[.]attempts" in x)
        self.assertIn('^(succeeded|retrying|failed|disabled|postponed|lease_lost)$',attempts)
        self.assertIn('^(combined|webhooks)$',attempts)
        [workers]=[x for x in conditions if 'datapoint.attributes["worker"]' in x and "not IsMatch" in x]
        self.assertIn("|webhooks",workers)
        self.assertTrue(any('keep_keys(datapoint.attributes, ["outcome"])' in statement and "webhooks[.]attempts" in statement
                            for statement in processors["transform/rystem"]["metric_statements"]))

    def test_the_content_filter_is_counted_by_the_processes_that_take_mail_and_only_by_outcome(self):
        processors=config()["processors"]
        conditions=" ".join(processors["filter/rystem"]["metric_conditions"])
        self.assertIn('scope.name == "Rystem.CommunicationServices.ContentFilter"',conditions)
        self.assertIn('^(accepted|rejected|unavailable)$',conditions)
        self.assertIn('^(rystem[.]email[.]content_filter[.]checks)$',conditions)
        self.assertTrue(any('keep_keys(datapoint.attributes, ["outcome"])' in statement and "content_filter" in statement
                            for statement in processors["transform/rystem"]["metric_statements"]))

    def test_minimal_context_and_review_hashes(self):
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"candidate"
            result=prepare(output,IMAGE)
            self.assertFalse(result["collectorStarted"])
            self.assertEqual({"collector.yaml","Dockerfile",".dockerignore","context-review.json"},
                             {p.name for p in output.iterdir()})
            self.assertEqual(config(),json.loads((output/"collector.yaml").read_text()))
            self.assertIn("USER 10001:10001",(output/"Dockerfile").read_text())
            self.assertNotIn("!context-review.json",(output/".dockerignore").read_text())
            receipt=json.loads((output/"context-review.json").read_text())
            for name,digest in receipt["sha256"].items():
                self.assertEqual(digest,hashlib.sha256((output/name).read_bytes()).hexdigest())
            with self.assertRaises(ValueError):
                prepare(output,IMAGE)

    def test_mutable_or_unapproved_image_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"candidate"
            for image in ("otel/opentelemetry-collector-contrib:latest","unknown@sha256:"+"b"*64):
                with self.assertRaises(ValueError):
                    prepare(output,image)
            self.assertFalse(output.exists())

    def test_native_azure_volume_layout(self):
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"candidate"
            prepare(output,IMAGE,azure_volume=True)
            data=json.loads((output/"collector.yaml").read_text())
            tls=data["receivers"]["otlp"]["protocols"]["http"]["tls"]
            self.assertEqual("/tls/server-crt",tls["cert_file"])
            self.assertEqual("/tls/server-key",tls["key_file"])
            self.assertEqual("azure-secret-volume",json.loads((output/"context-review.json").read_text())["tlsLayout"])

    def test_explicit_mtls_requires_client_ca_in_selected_layout(self):
        for azure,expected in ((False,"/tls/client-ca.crt"),(True,"/tls/client-ca")):
            with self.subTest(azure=azure):
                self.assertNotIn("client_ca_file",config(azure)["receivers"]["otlp"]["protocols"]["http"]["tls"])
                self.assertEqual(expected,config(azure,True)["receivers"]["otlp"]["protocols"]["http"]["tls"]["client_ca_file"])
        with tempfile.TemporaryDirectory() as tmp:
            output=Path(tmp)/"candidate"
            prepare(output,IMAGE,azure_volume=True,mutual_tls=True)
            self.assertTrue(json.loads((output/"context-review.json").read_text())["clientCertificateRequired"])
