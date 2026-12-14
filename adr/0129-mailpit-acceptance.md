# ADR 0129 — Isolated Mailpit acceptance

Status: accepted (#157, parent #5).

Disposable internal Docker subnet, no published ports, synthetic trust certificate and required STARTTLS. Exercise existing signed MailKit transport and verify one captured message and exact synthetic recipients through Mailpit API. No external relay or production mail. Lab image tag can be overridden with reviewed digest. Run only on disposable CI runner; test evidence pending.
