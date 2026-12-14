# Explicit tag-only GitHub Actions validation

Issue #242. Development proceeds directly on main without automatic CI on branch pushes, pull requests, schedules or manual workflow dispatch. All existing job definitions and read-only permissions are retained.

| Tag pattern | Workflows |
|---|---|
| test-* | CI (backend, DNSSEC, PSL verification, container packaging), Frontend CI, Azure Terraform validation |
| psl-candidate-* | PSL update candidate only (download/prepare a candidate; no automatic commit) |
| Any other tag or branch push | No workflow in this repository |

Use a unique tag on a reviewed commit containing this trigger policy. For example, from a local checkout, after fetching the current main:

```sh
git fetch origin main
git tag -a test-2026-12-14-01 origin/main -m "Explicit validation batch"
git push origin refs/tags/test-2026-12-14-01
```

Creating a tag locally does not trigger GitHub Actions; publishing the matching tag does. Use the same tag for the entire validation batch, not one tag per workflow. For a deliberate PSL candidate refresh use a unique psl-candidate-* tag instead. Never create or move tags automatically on development commits. Do not tag older revisions predating this policy: GitHub evaluates the workflow definitions at the pushed tag's revision. Protect tag creation permissions independently and review the commit before publishing. Do not reuse or force-move validation tags. If a batch fails, fix main and choose a new unique validation tag.

Already queued or running workflows are not cancelled by changing their triggers; cancel them separately in the GitHub Actions UI if desired. Keep workflows enabled so matching tags can run. Required status checks configured externally may need review because branch pushes no longer produce these checks. This policy does not disable GitHub Apps or external CI.

No validation tag, manual execution, or test run was initiated by this change.

## Independent diagnostics within the same tagged Azure job (#260)

The existing Terraform workflow already discovers every Python test under `tools/azure`. Run that step before provider resolution, so provider download failures cannot hide offline tool diagnostics. Provider setup/init/validate/test still proceed after an offline test failure when their own prerequisites succeeded; any failing step still fails the job. No additional job, workflow or trigger. The offline suite includes a regression guard for the four canonical tag-only trigger stanzas; a changed workflow inventory requires explicit policy review. This is a source-level convention check, not a complete YAML security parser. No validation tag was published.
