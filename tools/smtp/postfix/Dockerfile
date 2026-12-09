FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends postfix ca-certificates python3 \
    && rm -rf /var/lib/apt/lists/*
COPY entrypoint.sh /entrypoint.sh
COPY defer-sink.py /lab-defer-sink.py
# Verify standard library availability and the isolated protocol at image build time.
RUN python3 /lab-defer-sink.py --self-test
ENTRYPOINT ["/bin/sh","/entrypoint.sh"]
