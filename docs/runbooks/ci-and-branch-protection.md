# CI gate and branch protection (F1.7, JF-42)

The workflow `.github/workflows/ci.yml` runs on every PR to `master`, every push to `master`, nightly at 02:00 UTC
and on demand. Its last job, **`CI gate`**, is green only when every other job succeeded. That one check is what the
branch ruleset requires (F1.7-BR1).

| Job (check name) | What it proves |
|---|---|
| Build, format, unit tests | `dotnet build` (warnings are errors), `dotnet format --verify-no-changes`, unit tests |
| Migrations (BR4) | model and migrations in sync; no shipped migration edited, deleted or renamed; new ones sort last; SQL of new migrations in the job summary |
| Integration (applying / qa / rest) | the integration suite in 3 shards that together cover every test: Testcontainers PostgreSQL plus real Chromium |
| Client lint, unit, build | ESLint, Vitest, `ng build` |
| E2E (stubbed) | Playwright project `chromium`: specs that stub the API, against `ng serve` |
| E2E (compose stack) | `docker compose up --build` of the local-dev stack, then Playwright project `qa` against it |
| Secret scan (AC3) | gitleaks over every commit the PR adds, plus a self-test that fake secrets fail the scan |
| ~~Dependency review~~ | **Disabled for now** (see below). When on: PRs only, fails on new dependencies with high or critical advisories |
| Workflow lint | no secrets or elevated PR triggers, least privilege, SHA-pinned actions, clean Docker context; actionlint; zizmor |

### Disabled for now: Dependency review

Disabled by owner decision on 2026-12-04 (JF-42) to speed up development. It failed with "Forbidden" because the
repository's dependency graph is off. Dependabot itself is unchanged. To re-enable it in the last phase:

1. Turn on Settings > Code security > **Dependency graph**.
2. In `.github/workflows/ci.yml`, uncomment the `dependency-review` job.
3. In the `gate` job, add `dependency-review` back to `needs`, and restore the exception that lets this PR-only job be
   skipped on push, schedule and manual runs. The exact lines are in the comment above `needs`.
4. Remove this note and the strikethrough in the table above.

## Settings the owner applies by hand

Agents never change repository settings. Apply these once, **after the first PR run of the workflow**, because the
`CI gate` check only appears in the picker once it has run. Apply them only after the known `Post_ThenGet_ReturnsCreatedJob`
failure is fixed, or nothing can merge.

### 1. Branch ruleset (Settings > Rules > Rulesets > New ruleset > New branch ruleset)

- **Ruleset name:** `master-gate`
- **Enforcement status:** Active
- **Bypass list:** empty (any bypass breaks F1.7-BR1)
- **Target branches:** Add target > Include default branch
- **Rules:**
  - Restrict deletions: on
  - Block force pushes: on
  - Require linear history: on
  - Require a pull request before merging: on
    - Required approvals: **0** (a sole maintainer cannot approve their own PR; migrations are reviewed through the
      "Migrations (BR4)" job summary and the PR template checkbox)
    - Require conversation resolution before merging: on
  - Require status checks to pass: on
    - Require branches to be up to date before merging: on
    - Add check: **`CI gate`**, source **GitHub Actions**
  - Leave every other rule off.

### 2. Code security (Settings > Advanced Security, or Code security)

- Dependabot alerts: on
- Dependabot security updates: on
- Secret scanning: on
- Push protection: on

Push protection blocks a push that contains a known token type, but it produces no PR check. The `Secret scan (AC3)`
job is the PR check.

### 3. Actions (Settings > Actions > General)

- Workflow permissions: "Read repository contents and packages permissions"
- Allow GitHub Actions to create and approve pull requests: off
- Approval for running fork pull request workflows: "Require approval for first-time contributors"
- If the option is offered: "Require actions to be pinned to a full-length commit SHA": on

### How to verify

1. Read-only, no credentials needed (public repo):
   `curl -s https://api.github.com/repos/iamkamranrafiq/JobsFinder/rules/branches/master`
   The response lists `deletion`, `non_fast_forward`, `required_linear_history`, `pull_request` and
   `required_status_checks` with the context `CI gate`.
2. Open a throwaway **draft** PR with a deliberate formatting error (for example, extra spaces inside a C# method).
   `Build, format, unit tests` and `CI gate` go red, and the PR shows "Merging is blocked". Close it without merging and
   delete the branch.

## When the gate is red

- Open the failed job. Test results (TRX), Playwright output, compose logs and gitleaks reports are uploaded as
  artifacts. gitleaks reports are redacted: they show the file, line and rule, never the value.
- **Flaky tests.** No test is skipped, filtered out, quarantined or given an automatic retry to make the gate green.
  The client's Playwright config already retries up to twice on CI, and that is unchanged.
  - You may use "Re-run failed jobs" **once**. Record each re-run (PR, job, test, error) in the flake log below and
    raise a Jira bug when the same test appears twice.
  - A second failure of the same job is treated as a real failure.
- **Secret found.** Treat the value as compromised: revoke or rotate it at its source first, then remove it from the
  branch history before merging. Never allowlist a real secret in `.gitleaks.toml`.
- **Migration check.** Shipped migrations are immutable. Add a new migration instead of editing an old one.

### Flake log

| Date | PR | Job | Test | Error | Re-run result |
|---|---|---|---|---|---|

## Notes

- **Playwright versions.** The .NET side installs Chromium with the `playwright.ps1` that the build emits, so it always
  matches the referenced `Microsoft.Playwright`. The client installs with `npx playwright install`, matching the
  lockfile. When Dependabot opens the two Playwright PRs (nuget and npm), merge them together.
- **Chromium sandbox on Linux.** The product keeps `ChromiumSandbox = true`. The integration jobs relax Ubuntu
  24.04's AppArmor user-namespace restriction on the throwaway runner only. The browser-worker image (JF-43) needs its
  own answer, for example an AppArmor profile for the Chromium binary.
- **Nightly runs.** GitHub disables scheduled workflows after 60 days without repository activity. Re-enable them on
  the Actions tab if that happens.
- **What the secret scan covers, and what it does not.** It scans the text diff of every commit in the PR,
  including the diff of merge commits against each parent, so a secret typed while resolving a merge conflict is
  caught. Its limits:
  - **Binary files are not scanned.** gitleaks skips binary content in git mode, so a token inside a binary file
    (an image, an archive, a compiled file) is not found. Key-store files (`.pfx`, `.p12`, `.jks`, `.keystore`,
    `.bcfks`) are refused by extension instead: committing one fails the scan whatever it contains, and whatever
    characters its name has (non-ASCII, quotes, backslashes, newlines). A key store renamed to another extension is
    not caught. Keep binaries that
    could hold credentials out of the repo; GitHub push protection (settings section 2) is a second layer.
  - **Commit messages are not scanned.** gitleaks reads diffs, not messages. Never paste a credential into a commit
    message or PR description.
  - A merge of `master` into a PR branch is scanned against both parents, so a finding that already sits in an
    older part of `master` could show up on that merge. Every change on `master` has passed this scan since JF-42,
    so this is not expected; if it happens, fix the finding on `master` rather than allowlisting it.
- **Whole-history secret scan.** The nightly run also scans the whole history as a report, not a gate (input for
  JF-149). At the time of JF-42 it reports one finding: the clearly fake test sentinel `Token` constant in
  `tests/JobsFinder.IntegrationTests/QA/JF-7/SecurityAndMigrationQaTests.cs` (rule `generic-api-key`), listed twice: once for
  the commit that added it and once for the merge commit that brought it into `master`.
- **Local runs (Git Bash):**
  - `GITLEAKS=<path-to-gitleaks> .github/scripts/secret-scan-selftest.sh`
  - `.github/scripts/check-migrations-selftest.sh`
  - `.github/scripts/check-migrations.sh . origin/master HEAD`
  - `.github/scripts/check-workflows.sh`
  - `.github/scripts/check-workflows-selftest.sh`
