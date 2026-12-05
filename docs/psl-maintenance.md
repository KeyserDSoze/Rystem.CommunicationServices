# Maintaining the Public Suffix List

The embedded data, license, source notes and snapshot.json live in src/backend/Domains/Email/PublicSuffix. The snapshot is reproducible and is not fetched by the application at runtime.

CI checks byte consistency (Git blob SHA-1, not a digital signature), list structure, source metadata, and a UTC check age of 0–30 days inclusive. It fails on stale, future-dated, mismatched or incomplete data. Never edit checked_on just to bypass CI. A successful download of unchanged official bytes is sufficient to renew the check date.

## Weekly review

The PSL update candidate workflow runs Monday at 04:23 UTC and can also be started manually in GitHub Actions on main. It runs when its workflow definition is changed on main, to verify changes to the job itself. Avoid repeating downloads more than once a day. The workflow token is read-only. Download the psl-update-candidate artifact (retained for 14 days). Review the rules and metadata before applying. A failing freshness check after a successful artifact upload means that the checked-in snapshot must be renewed.

For local review from repository root (Python 3, no dependencies):

```sh
python3 tools/psl/psl_snapshot.py prepare --output /tmp/rystem-psl-candidate
python3 tools/psl/psl_snapshot.py check --directory /tmp/rystem-psl-candidate
git diff --no-index src/backend/Domains/Email/PublicSuffix/public_suffix_list.dat /tmp/rystem-psl-candidate/public_suffix_list.dat
```

The candidate directory must not already exist. A diff exit code 1 means differences were found. Review added/removed public and private suffixes, especially changes that affect current registrations. Copy only the reviewed pair public_suffix_list.dat and snapshot.json into src/backend/Domains/Email/PublicSuffix, retain the MPL-2.0 license, and run:

```sh
python3 -m unittest discover -s tools/psl -v
python3 tools/psl/psl_snapshot.py check
dotnet test Rystem.CommunicationServices.slnx --configuration Release
```

Commit the approved change to main and verify CI. Do not fetch a candidate for each build. Do not bypass the freshness gate by manually changing the date or hash. Initial provenance was pinned from upstream Git; subsequent official downloads are recorded as official-https. This is a review process, not a cryptographic signature verification. No automated pushes or deployment occur.

Future production packaging must depend on green CI including the PSL job. DNSSEC, public-only recursive resolution, split-horizon behavior and egress validation remain #42. See ADR 0018.
