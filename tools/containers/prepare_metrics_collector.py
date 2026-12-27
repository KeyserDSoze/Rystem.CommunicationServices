#!/usr/bin/env python3
"""Prepare a private, metrics-only collector context from reviewed OCI digest."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile

API_METER="Rystem.CommunicationServices.PublicEmail"
WORKER_METER="Rystem.CommunicationServices.Workers"
FILTER_METER="Rystem.CommunicationServices.ContentFilter"
API_METRICS=("rystem.email.api.requests","rystem.email.api.active","rystem.email.api.duration",
             "rystem.email.api.sending_refusals")
WORKER_METRICS=("rystem.email.worker.cycles","rystem.email.worker.duration","rystem.sending.automatic_pauses",
                "rystem.webhooks.attempts")
FILTER_METRICS=("rystem.email.content_filter.checks",)
PROFILE_RE="^(combined|email_api|dispatch|dns_refresh|retention|webhooks)$"
API_OUTCOMES="^(ok|accepted|bad_request|unauthorized|forbidden|not_found|conflict|too_large|unsupported_media|throttled|unavailable|other|fault|deadline|saturated|client_cancelled)$"
WORKER_OUTCOMES="^(idle|worked|completed|recovery_required|fault|stopped)$"
REFUSAL_REASONS="^(paused|limit|too_many_recipients)$"
FILTER_OUTCOMES="^(accepted|rejected|unavailable)$"
WEBHOOK_OUTCOMES="^(succeeded|retrying|failed|disabled|postponed|lease_lost)$"

def name_pattern(names):
    return "^("+"|".join(name.replace(".","[.]") for name in names)+")$"

def config(azure_volume=False, mutual_tls=False):
    api=name_pattern(API_METRICS)
    worker=name_pattern(WORKER_METRICS)
    # The last metrics of each meter have labels of their own.
    calls=name_pattern(API_METRICS[:3])
    cycles=name_pattern(WORKER_METRICS[:2])
    refusals=name_pattern(API_METRICS[3:])
    pauses=name_pattern(WORKER_METRICS[2:3])
    attempts=name_pattern(WORKER_METRICS[3:])
    checks=name_pattern(FILTER_METRICS)
    # OTTL conditions: matching conditions drop data. Fail closed on an
    # evaluation error, rather than forwarding data without the review filter.
    conditions=[
        'resource.attributes["service.name"] != "Rystem.CommunicationServices"',
        'not IsMatch(resource.attributes["service.instance.id"], "^[0-9a-f]{32}$")',
        'not IsMatch(resource.attributes["rystem.runtime.profile"], "'+PROFILE_RE+'")',
        'not ((scope.name == "'+API_METER+'" and IsMatch(metric.name, "'+api+'")) or (scope.name == "'+WORKER_METER+'" and IsMatch(metric.name, "'+worker+'")) or (scope.name == "'+FILTER_METER+'" and IsMatch(metric.name, "'+checks+'")))',
        'IsMatch(metric.name, "'+checks+'") and not IsMatch(resource.attributes["rystem.runtime.profile"], "^(combined|email_api)$")',
        'IsMatch(metric.name, "'+checks+'") and not IsMatch(datapoint.attributes["outcome"], "'+FILTER_OUTCOMES+'")',
        'IsMatch(metric.name, "'+api+'") and not IsMatch(resource.attributes["rystem.runtime.profile"], "^(combined|email_api)$")',
        'IsMatch(metric.name, "'+worker+'") and not IsMatch(resource.attributes["rystem.runtime.profile"], "^(combined|dispatch|dns_refresh|retention|webhooks)$")',
        'IsMatch(metric.name, "'+calls+'") and not IsMatch(datapoint.attributes["operation"], "^(submission|status)$")',
        'IsMatch(metric.name, "'+name_pattern((API_METRICS[0],API_METRICS[2]))+'") and not IsMatch(datapoint.attributes["outcome"], "'+API_OUTCOMES+'")',
        'IsMatch(metric.name, "'+refusals+'") and not IsMatch(datapoint.attributes["reason"], "'+REFUSAL_REASONS+'")',
        'IsMatch(metric.name, "'+pauses+'") and not IsMatch(resource.attributes["rystem.runtime.profile"], "^(combined|dispatch)$")',
        'IsMatch(metric.name, "'+attempts+'") and not IsMatch(resource.attributes["rystem.runtime.profile"], "^(combined|webhooks)$")',
        'IsMatch(metric.name, "'+attempts+'") and not IsMatch(datapoint.attributes["outcome"], "'+WEBHOOK_OUTCOMES+'")',
        'IsMatch(metric.name, "'+cycles+'") and not IsMatch(datapoint.attributes["worker"], "^(dispatch|retention|dns_refresh|dsn_intake|webhooks)$")',
        'IsMatch(metric.name, "'+cycles+'") and not IsMatch(datapoint.attributes["outcome"], "'+WORKER_OUTCOMES+'")',
        'IsMatch(metric.name, "'+cycles+'") and resource.attributes["rystem.runtime.profile"] != "combined" and resource.attributes["rystem.runtime.profile"] != datapoint.attributes["worker"]'
    ]
    tls={"cert_file":"/tls/server-crt" if azure_volume else "/tls/server.crt",
         "key_file":"/tls/server-key" if azure_volume else "/tls/server.key","min_version":"1.2"}
    if mutual_tls:
        tls["client_ca_file"]="/tls/client-ca" if azure_volume else "/tls/client-ca.crt"
    return {
        "receivers":{"otlp":{"protocols":{"http":{
            "endpoint":"0.0.0.0:4318","max_request_body_size":262144,
            "read_timeout":"10s","read_header_timeout":"5s","write_timeout":"10s",
            "include_metadata":False,
            "tls":tls
        }}}},
        "processors":{
            "memory_limiter":{"check_interval":"1s","limit_mib":192,"spike_limit_mib":48},
            "filter/rystem":{"error_mode":"propagate","metric_conditions":conditions},
            "transform/rystem":{"error_mode":"propagate","metric_statements":[
                'keep_keys(resource.attributes, ["service.name", "service.instance.id", "rystem.runtime.profile"])',
                'keep_keys(datapoint.attributes, ["operation", "worker", "outcome", "reason"])',
                'keep_keys(datapoint.attributes, ["operation"]) where metric.name == "rystem.email.api.active"',
                'keep_keys(datapoint.attributes, ["operation", "outcome"]) where IsMatch(metric.name, "'+calls+'") and metric.name != "rystem.email.api.active"',
                'keep_keys(datapoint.attributes, ["worker", "outcome"]) where IsMatch(metric.name, "'+cycles+'")',
                'keep_keys(datapoint.attributes, ["reason"]) where IsMatch(metric.name, "'+refusals+'")',
                'delete_matching_keys(datapoint.attributes, ".*") where IsMatch(metric.name, "'+pauses+'")',
                'keep_keys(datapoint.attributes, ["outcome"]) where IsMatch(metric.name, "'+checks+'")',
                'keep_keys(datapoint.attributes, ["outcome"]) where IsMatch(metric.name, "'+attempts+'")',
                'set(metric.description, "")'
            ]}
        },
        "exporters":{"prometheus":{
            "endpoint":"127.0.0.1:8889","metric_expiration":"5m",
            "enable_open_metrics":False,
            "resource_constant_labels":{"included":["rystem.runtime.profile"]}
        }},
        "service":{"telemetry":{"logs":{"level":"error"}},
            "pipelines":{"metrics":{"receivers":["otlp"],"processors":["memory_limiter","filter/rystem","transform/rystem"],"exporters":["prometheus"]}}}
    }

def prepare(output,image,azure_volume=False,mutual_tls=False):
    if not re.fullmatch(r"otel/opentelemetry-collector-contrib@sha256:[0-9a-f]{64}",image) or image.endswith("0"*64):
        raise ValueError()
    if not output.is_absolute() or output!=Path(os.path.normpath(output)):
        raise ValueError()
    if output.exists() or output.is_symlink() or any(not p.is_dir() or p.is_symlink() for p in output.parents):
        raise ValueError()
    work=Path(tempfile.mkdtemp(prefix=".metrics-collector-",dir=output.parent))
    try:
        # JSON is a YAML subset and permits a deterministic stdlib-only fixture.
        (work/"collector.yaml").write_text(json.dumps(config(azure_volume,mutual_tls),sort_keys=True,indent=2)+"\n",encoding="ascii")
        (work/"Dockerfile").write_text(
            "FROM "+image+"\n"
            "COPY --chown=0:0 collector.yaml /etc/rystem/collector.yaml\n"
            "USER 10001:10001\nEXPOSE 4318\n"
            'ENTRYPOINT ["/otelcol-contrib","--config=/etc/rystem/collector.yaml"]\n',encoding="ascii")
        (work/".dockerignore").write_text("*\n!Dockerfile\n!collector.yaml\n",encoding="ascii")
        for name in ("collector.yaml","Dockerfile",".dockerignore"):
            (work/name).chmod(0o644)
        receipt={"format":1,"baseImage":image,"clientCertificateRequired":mutual_tls,"tlsLayout":"azure-secret-volume" if azure_volume else "pem-files","sha256":{name:hashlib.sha256((work/name).read_bytes()).hexdigest()
                    for name in ("collector.yaml","Dockerfile",".dockerignore")}}
        (work/"context-review.json").write_text(json.dumps(receipt,sort_keys=True,separators=(",",":"))+"\n",encoding="ascii")
        if output.exists() or output.is_symlink():
            raise ValueError()
        work.rename(output)
    finally:
        if work.exists():
            shutil.rmtree(work)
    return {"prepared":True,"imageBuilt":False,"collectorStarted":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output",required=True,type=Path)
    parser.add_argument("--collector-image",required=True)
    parser.add_argument("--azure-secret-volume",action="store_true")
    parser.add_argument("--mutual-tls",action="store_true")
    args=parser.parse_args()
    try:
        result=prepare(args.output,args.collector_image,args.azure_secret_volume,args.mutual_tls)
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Collector context preparation refused; review private configuration.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
