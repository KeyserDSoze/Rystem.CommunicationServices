# Public Suffix List data

Current provenance and byte identity are recorded in snapshot.json. The initial unmodified UTF-8 snapshot was pinned from upstream publicsuffix/list commit e371ced15b1b762f8665f8c7e966cf57f8eb9819 (2026-12-05).

Data is licensed under MPL-2.0; see LICENSE. Subsequent reviewed candidates come from https://publicsuffix.org/list/public_suffix_list.dat (download no more than daily). See docs/psl-maintenance.md and ADR 0018. CI checks the byte identity and check date; the hash is not a signature. The snapshot is a conservative admission filter, not an authoritative live registry or DNS trust source.
