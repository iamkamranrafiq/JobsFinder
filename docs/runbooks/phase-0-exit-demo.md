# Runbook: Phase 0 exit demo (one real DryRun)

This runbook covers F0.4-AC3 (JF-13): one end-to-end DryRun from a real CV succeeds and is demonstrated (spec §3.23). It is run **by the owner, by hand**, on the owner's own machine.

- **DryRun only.** Nothing is submitted, because no code path in Phase 0 can submit (F0.3-BR1). JF-11 tests that guarantee.
- **What succeeds means.** The cycle ends **`Prepared`**, with the screenshot of the filled form, within 3 minutes. It starts from the real CV and runs on one real Greenhouse posting.
- **Other outcomes.** `NeedsYou(...)` and `Failed(...)` are truthful outcomes (F0.4-BR2), but they do not close Phase 0.
- **Rehearsal.** The automated version of these steps, with a made-up person and local pages, is `PhaseZeroRehearsalTests` in `tests/JobsFinder.IntegrationTests/Cycles/`. Run it first if anything has changed since it last passed.

## What leaves the machine
| What | Where to | When |
|---|---|---|
| CV text | Anthropic | At upload, if `AI:Anthropic:ApiKey` is set. Without a key, the local stub parses it (badly) and nothing is sent. |
| Apify token and actor input | Apify | When you fetch jobs. The input must not contain credentials or cookies. |
| Page requests | `*.greenhouse.io` only | While the posting loads. Once the page has settled, the browser's network is cut, **before** anything is typed or attached. |

The filled-form screenshot shows your personal data. It is stored in your local database only.

## 1. Prerequisites (once)
1. Docker Desktop running, then the database: `docker compose up db`. This is your PostgreSQL on port 5432.
2. **Chromium for the applier.** `Microsoft.Playwright` 1.65.1 uses Chromium revision 1255. Check that `%LOCALAPPDATA%\ms-playwright\chromium-1255` exists. If it doesn't, build once and run `pwsh src/JobsFinder.BrowserAutomation/bin/Debug/net10.0/playwright.ps1 install chromium`.
3. **Secrets, in user-secrets for the API only.** Never put them in `appsettings*.json` and never commit them.
   ```bash
   dotnet user-secrets set "AI:Anthropic:ApiKey" "<key>" --project src/JobsFinder.Api
   dotnet user-secrets set "Apify:Token" "<token>" --project src/JobsFinder.Api
   dotnet user-secrets set "Apify:ActorId" "<user/actor-name>" --project src/JobsFinder.Api
   dotnet user-secrets set "Apify:InputJson" "<actor input JSON>" --project src/JobsFinder.Api
   dotnet user-secrets set "Apify:Fields:ExternalId" "<path>" --project src/JobsFinder.Api
   ```
   Set `Apify:Fields:Company`, `Title`, `Description` and `ApplyUrl` the same way. `Location`, `Remote` and `PostedAt` are optional. Each value is a dotted path into the actor's output item, for example `company.name`.
4. Client packages: `cd client && npm install` (only the first time).

## 2. Start (three terminals, from the repo root)
1. **API first.** It applies migrations in Development: `dotnet run --project src/JobsFinder.Api` (http://localhost:5080).
2. **Worker:** `dotnet run --project src/JobsFinder.Worker`. It has no container yet, and only one worker may run at a time.
3. **Client:** `cd client && npm start`, then open http://localhost:4200.

## 3. Run the demo
1. **CV page.** Upload your CV. If you have a DOCX version, prefer it: PDF text loses line breaks within a page.
2. **Review the parsed profile before anything else.** The applier uses only the reviewed profile, and it never guesses. Check:
   - **Full name is exactly two words, given name then family name.** First/Last Name are filled only from a two-word name. Any other name leaves them for you, and the run ends `NeedsYou(UnknownField)`.
   - **Email, phone and links** match the CV exactly. With PDFs, a line can run into the next, for example a name straight into an email.

   Correct anything that is wrong and save. The newest saved version is the one used.
3. **Jobs page.** Fetch jobs and wait for the fetch to finish.
4. **Pick a posting:**
   - Its apply link must be on `boards.greenhouse.io`, `job-boards.greenhouse.io`, `boards.eu.greenhouse.io` or `job-boards.eu.greenhouse.io`. A company careers site that embeds Greenhouse ends `Failed(UrlNotAllowed)`.
   - Prefer a form whose **required** fields are only name, email, phone and resume/CV. LinkedIn, website and location are fine too. Phase 0 has no model loop, so any required custom question, such as work authorisation, "how did you hear about us" or salary, ends `NeedsYou(UnknownField)`.
   - You may look at the form in your own browser first. Do not fill it in there.
5. **DryRun page.** Choose the posting, then **Run**. The page polls until there is an outcome, which can take up to 3 minutes.
6. **Limit: at most 3 real postings per session.**

## 4. Read the outcome
| Outcome | Meaning | Next |
|---|---|---|
| `Prepared` + screenshot | **AC3 met** | Report (section 5) |
| `NeedsYou(Captcha)` | The page carries a CAPTCHA marker. JF-10 hands off on any marker, including an invisible reCAPTCHA. | **Stop.** This needs an owner Ruling on F0.3 (JF-13 D2); trying another posting will probably end the same way. |
| `NeedsYou(UnknownField)` | A required field could not be answered. The page lists the labels. | Name not two words: see step 3.2. A custom question: try another posting. |
| `NeedsYou(LoginWall)` | The board asks you to sign in | Another posting |
| `Failed(UrlNotAllowed)` | Not on a Greenhouse board host | Another posting |
| `Failed(PageLoad)`, `FormNotRecognised`, `CvNotAttached`, `StepNotReached`, `Screenshot`, `TimedOut`, `BrowserError`, `BrowserUnavailable` | The real page differs from what the applier expects, or the browser failed | **Stop.** Report the reason only. |
| `Failed(Interrupted)` | The worker stopped during the run | Restart the worker and run again |

## 5. Report (no personal data)
Post these on JF-13, or give them to the agent to post:
- date
- cycle id
- outcome and reason
- time to finish
- number of fields filled and number left for you
- board host
- Playwright version (1.65.1)

**Never** share the screenshot, the CV, the profile, field values, or your name or contact details in Jira, git, logs or chat.

## 6. Afterwards
- Stop the worker, the API and the client with Ctrl+C. To stop the database too: `docker compose stop db`.
- The CV, profile, run and screenshot stay in your local database until you delete them.
