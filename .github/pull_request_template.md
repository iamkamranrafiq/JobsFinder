## What and why

<!-- Title: JF-<n>: imperative summary. Link the Jira issue and list the REQ IDs covered. -->

## Checks

- [ ] `CI gate` is green (every job passed; a flaky job was re-run at most once and logged, see docs/runbooks/ci-and-branch-protection.md)
- [ ] No secrets, tokens, `.env` files or `.work/` notes are committed

## Migrations (F1.7-BR4)

- [ ] No migration in this PR, **or**
- [ ] New migration(s) only (no shipped migration edited, deleted or renamed), and I reviewed the SQL in the
      "Migrations (BR4)" job summary
