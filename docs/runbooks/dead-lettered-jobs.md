# Dead-lettered background jobs (F1.3, JF-29)

The worker runs background work (so far: cycles) from the durable queue in `background_jobs`. A job gets **3 attempts**
(F1.3-BR2). After a failed attempt it waits and runs again: 10 s before the second attempt, 20 s before the third
(`CycleWorkerSettings.RetryDelay`, capped by `MaxBackoff`). A retried cycle resumes from its last completed stage.

When the queue gives up on a job, the job is **dead-lettered** (F1.3-AC2). It stays in `background_jobs` with
`State = 'Failed'`, and it is never run again. This happens when:

- its 3rd attempt fails with an error;
- its 3rd attempt was cut off by a worker crash or a lost database before its end was stored. The worker does not run
  it a 4th time, so a job that crashes the worker cannot crash it again;
- running it again cannot help. This covers a job without a tenant, a payload that names no work, and a job type with
  no handler. These are dead-lettered when a worker finds the problem, normally on their first attempt.

What happens to the job's cycle depends on why the job was dead-lettered:

- **Attempts used up** (the first two cases): the cycle records the failure first, if it can, and ends as
  `Failed(Unexpected)`, so the user sees that it failed. A cycle that had already finished keeps its own outcome, for
  example `Prepared`. Then only the job was left open, by a crash or a lost database.
- **Dead-lettered at once** (the last case): the cycle is not touched. It stays `Queued`, or `Running` if an earlier
  attempt had started it, and nothing will run it any more. The user still sees it as waiting or running.

A graceful stop of the worker (a deploy or restart) is not a failure. The job goes back to the queue and the attempt
does not count. A database outage does count: the job running at the time loses that attempt and, if it has attempts
left, resumes once the database answers.

## Seeing them

Until the F1.5 observability baseline (JF-35..38) ships the logs to Seq/Grafana, there are two places to look.

**The worker log.** Each dead letter writes this Error line:

```
Background job {JobId} ({Type}) is dead-lettered after {Attempts} attempts: {Error}
```

What the log says about the attempts before it depends on how they ended:

- **An error:** a Warning, `... failed on attempt {Attempt} of 3`, with the exception and its stack trace.
- **A lost database:** a Warning, `... lost the database on attempt {Attempt}; ...`. If the work had ended and only the
  job could not be updated, it is `... could not be moved to {State}; ...`. Both come with the exception.
- **A worker crash:** nothing for that job. The next worker start only logs, without a job id,
  `{Count} background jobs were still running and are back in the queue to resume`.

**The database.** Run this with a role that can read every tenant's rows:

```sql
SELECT "Id", "Type", "TenantId", "Attempts", "LastError", "Payload", "CreatedAt", "StartedAt", "CompletedAt"
FROM background_jobs
WHERE "State" = 'Failed'
ORDER BY "CompletedAt" DESC
LIMIT 50;
```

What the columns tell you:

- `LastError` is why the queue gave up. It holds the exception type and message, plus every inner exception's, joined
  by ` ---> `. It is cut to 2000 characters. The stack trace is only in the log.
- `Attempts` counts how often a worker claimed the job, leaving out claims that a graceful stop gave back. The work only
  runs on attempts 1 to 3. `4` means that the worker claimed the job once more only to give up on it. A higher number
  means that it had to give up again: giving up was itself interrupted, for example by another outage, or someone set
  the dead letter back to `Queued` by hand (see step 3 below). The log line counts the same way
  (`dead-lettered after 4 attempts`).
- If `LastError` starts with `Gave up before attempt 4` (or a higher number), the attempt before it was cut off by a
  crash or a lost database before its end was stored, or someone set the dead letter back to `Queued` by hand. An error
  stored before that follows as `Last stored error: ...`.
- `StartedAt` is when a worker last claimed the job. For a job with the `Gave up before attempt` error, that is when the
  worker gave up, not when the last real attempt ran. Any crash or outage came **before** it, possibly long before if
  the worker was down in between. Search the log backwards from `StartedAt`.
- If `LastError` contains `Its work could not record the failure: ...`, the job's work may still look as if it is
  running. For a cycle, that means a cycle still `Queued` or `Running`. A very long error can push this text out of
  `LastError`, but the log always has its own Error line for it:
  `The failure of background job {JobId} ({Type}) cannot be recorded on its work; ...`.
- Jobs dead-lettered before this release say `Failed before F1.3 stored job errors; see the worker log around
  CompletedAt.`

A job that succeeded can still carry a `LastError`. That is the error of an earlier attempt, and it marks a flaky job:

```sql
SELECT "Id", "Type", "Attempts", "LastError", "CompletedAt"
FROM background_jobs
WHERE "State" = 'Succeeded' AND "Attempts" > 1
ORDER BY "CompletedAt" DESC
LIMIT 50;
```

## Handling them

1. **Find the cause** from `LastError` and the log lines with the same `JobId`. The payload names the work by id only,
   for example `{"cycleId":"..."}`.
2. **Fix the cause.** That might be a code fix, configuration, or a broken external site or service.
3. **Look at the cycle first, then re-run the work if needed.** The cycle's id is in `Payload`; its `Status` and
   `Reason` are in the `cycles` table.
   - **It has an outcome of its own** (`Prepared`, `NeedsYou`, or `Failed` with a reason other than `Unexpected`): there
     is nothing to re-run. Go to step 4.
   - **It is `Failed(Unexpected)`**, or still `Queued` or `Running` because the job was dead-lettered at once or the
     failure could not be recorded: the user starts a new cycle for the posting. The API accepts a new cycle while the
     old one is open. If **Run** is disabled, the user reloads the page first: the page keeps **Run** disabled until it
     has seen the old cycle end, and it stops checking after three failed requests in a row, for example during an
     outage.

   Do not set a job whose cycle has finished, with any outcome, back to `Queued`. The cycle stays as it is, and the job
   only becomes harder to read:
   - With `Attempts` at 3 or more, as the queue leaves it, the worker gives up on the job again without running it.
     `Attempts` goes up by one, and `LastError` now starts with `Gave up before attempt`, which wrongly points at a
     crash or a lost database.
   - With `Attempts` below 3 (reset by hand, or dead-lettered before this release), the worker closes the job as
     `Succeeded` without doing anything, and it no longer shows up as a dead letter.
4. **Leave the row as it is.** Dead letters are the record of what failed. There is no clean-up job yet.
