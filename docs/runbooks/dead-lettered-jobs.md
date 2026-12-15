# Dead-lettered background jobs (F1.3, JF-29)

The worker runs background work (so far: cycles) from the durable queue in `background_jobs`. A job gets **3 attempts**
(F1.3-BR2). After a failed attempt it waits and runs again: 10 s before the second attempt, 20 s before the third
(`CycleWorkerSettings.RetryDelay`, capped by `MaxBackoff`). A retried cycle resumes from its last completed stage.

When the queue gives up on a job, the job is **dead-lettered** (F1.3-AC2). It stays in `background_jobs` with
`State = 'Failed'`, and it is never run again. This happens when:

- its 3rd attempt fails with an error;
- its 3 attempts were all cut off by a worker crash or a lost database. The worker does not run it a 4th time, so a job
  that crashes the worker cannot crash it again;
- running it again cannot help. This covers a job without a tenant, a payload that names no work, and a job type with
  no handler. These are dead-lettered on their first attempt.

Before the job is dead-lettered, its work records the failure. A cycle ends as `Failed(Unexpected)`, so the user sees
that it failed.

A graceful stop of the worker (a deploy or restart) is not a failure. The job goes back to the queue and the attempt
does not count. A database outage does count: the job running at the time loses that attempt and resumes once the
database answers.

## Seeing them

Until the F1.5 observability baseline (JF-35..38) ships the logs to Seq/Grafana, there are two places to look.

**The worker log.** Each dead letter writes one Error line:

```
Background job {JobId} ({Type}) is dead-lettered after {Attempts} attempts: {Error}
```

Each failed attempt before it writes a Warning, `... failed on attempt {Attempt} of 3`, with the exception and its stack
trace.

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
- If the error starts with `Gave up before attempt 4`, the third attempt was cut off by a crash or a lost database
  before its end was stored. Look in the log for crashes or outages around `StartedAt`. If an earlier attempt failed
  with an error, that error follows as `Last stored error: ...`.
- If it ends with `Its work could not record the failure: ...`, the job's work may still look as if it is running. For
  a cycle, that means a cycle still `Running`. Check the cycle named in `Payload`.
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
3. **Re-run the work.** For a cycle, the user starts a new cycle for the posting. The dead-lettered cycle is already
   `Failed(Unexpected)`.

   Do not set a dead-lettered cycle job back to `Queued`. Its cycle has finished, so the worker would just close the job
   as `Succeeded` without doing anything.
4. **Leave the row as it is.** Dead letters are the record of what failed. There is no clean-up job yet.
