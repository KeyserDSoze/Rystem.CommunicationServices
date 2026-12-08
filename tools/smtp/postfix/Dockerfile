FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends postfix ca-certificates python3-minimal \
    && rm -rf /var/lib/apt/lists/*
COPY entrypoint.sh /entrypoint.sh
COPY defer-sink.py /lab-defer-sink.py
ENTRYPOINT ["/bin/sh","/entrypoint.sh"]
