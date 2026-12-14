# ADR 0144 — Azure Blob immutable artifact adapter

Status: accepted (#173, parent #10).

Injected HTTPS private BlobContainerClient, conditional If-None-Match upload and bounded streamed read with shared integrity contract. No automatic container, identity, network or host registration. Unit tests inspect condition and redaction; real service acceptance pending.
