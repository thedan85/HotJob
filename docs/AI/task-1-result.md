# Task 1 — Why "AI was unavailable; local rules were used." appears

Date: 2026-12-14 · Repo: `HotJob` · Project: `hotjob` (net10.0)

## 1. Confirmed root cause

**The DeepSeek call succeeds; the client rejects the *parsed result* because the model returns `gpa` as a string such as `"3.2/4.0"`, and `DeepSeekResumeJson.Parse` calls `gpa.GetDouble()` on it. That throws `InvalidOperationException`, is swallowed at the end of the JSON parser, converts to `Fail(...)`, and `ResumeParserService` returns the local rule-based result with `ModeUsed = Rules`.**

Failing line (committed source, `HEAD`):

- `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs:48`
  `Gpa = item.TryGetProperty("gpa", out var gpa) && gpa.ValueKind != JsonValueKind.Null ? gpa.GetDouble() : null,`
- `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs:68-70` — catches `InvalidOperationException` and returns `Fail()` (message: `"AI returned an unreadable suggestion response."`).
- `hotjob/Services/Candidate/ResumeParsing/ResumeParserService.cs:50-55` — `!suggested.Success` → returns the rules result.
- `hotjob/Components/Account/CandidateCvReview.razor.cs:178-179` — `mode == Ai && ModeUsed == Rules` → the exact UI message.

Evidence from the live run (all fake CVs; no real personal data; API key logged masked only):

| Case | HTTP status | finish_reason | elapsed | result |
|---|---|---|---|---|
| short CV (no GPA) | 200 | stop | 960 ms | **success**, ModeUsed = Ai |
| rich CV (`"gpa":"3.2/4.0"`, `"gpa":"8.5/10"`) | 200 | stop | 994 ms | **failure** |
| Vietnamese CV (`"gpa":"3.5/4.0"`) | 200 | stop | 728 ms | **failure** |
| prompt-injection text | 200 | stop | 427 ms | success |

- Configured `model=deepseek-chat`; response reports `model=deepseek-flash` (alias), i.e. **not** `deepseek-reasoner`.
- `usage` for the rich case: `prompt_tokens=468, completion_tokens=336, total_tokens=804` — so the request was processed and billed, matching the dashboard.
- Exception (exact): `System.InvalidOperationException: The requested operation requires an element of type 'Number', but the target element has type 'String'.`
- Raw content snippet (rich case, first 500 chars):
  `{"summary":"Senior backend developer with 8 years of experience building web APIs and data pipelines.","educations":[{"schoolName":"Example University","degree":"BSc","fieldOfStudy":"Computer Science","startDate":"2015-09-01","endDate":"2019-06-01","gpa":"3.2/4.0","description":null},{"schoolName":"Example Institute","degree":"MSc","fieldOfStudy":"Software Engineering","startDate":"2019-01-01","endDate":"2021-01-01","gpa":"8.5/10", ...`
- Vietnamese case snippet: `..."gpa":"3.5/4.0"...`
- Key was observed only as `sk-e****` (first 4 chars + `****`).

Why "every time": real CVs almost always contain a GPA written as `3.2/4.0` / `8.5/10`. The model faithfully copies that string into JSON; the strict numeric read rejects the entire otherwise-valid response. A short CV with no GPA succeeds, which is why a minimal happy-path test missed it.

## 2. Every branch leading to the message

Only **one** producer exists:

- `hotjob/Components/Account/CandidateCvReview.razor.cs:179` — `statusMessage = "AI was unavailable; local rules were used."`, guarded by `:178` (`mode == ResumeParseMode.Ai && result.Data.ModeUsed == ResumeParseMode.Rules`).

`ModeUsed == Rules` reaches it only via:

- `hotjob/Services/Candidate/ResumeParsing/ResumeParserService.cs:49` — `ai.ParseAsync(...)`.
- `hotjob/Services/Candidate/ResumeParsing/ResumeParserService.cs:50-55` — `!suggested.Success` → returns `local with { Warnings = ... }` (line 46 `local = rulesParser.Parse(...)`, whose `ModeUsed` defaults to `Rules`).
- The success path at `:56-62` explicitly sets `ModeUsed = ResumeParseMode.Ai`, so the message cannot appear if the AI call succeeded.

Branches that make `ai.ParseAsync` return `!Success` (`hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeClient.cs`, committed line numbers):

- `:39` `!IsAiAvailable` → "AI parsing is not configured."
- `:44` redaction failure.
- `:55-57` 30 s CTS / caller cancellation (`OperationCanceledException` → catch `:92-96`).
- `:59` daily usage limit reached.
- `:76` non-2xx status (e.g. 401/429/5xx).
- `:77`, `:87` response > 256 KB.
- `:89` → `DeepSeekResumeJson.Parse` failure:
  - `DeepSeekResumeJson.cs:17` `finish_reason != "stop"` (e.g. `"length"`).
  - `:19` `tool_calls` present; `:20` role not `assistant`; `:21` `message.content` not parseable JSON; `:23` not an object; `:25` no recognized top-level property.
  - `:15`/`:24` duplicate property names → `JsonException`.
  - `:36-38` invalid date → warning only (does not fail).
  - **`:48` `gpa.GetDouble()` ← confirmed root cause**; `:55` `isCurrent.GetBoolean()`; `:62` `id.GetInt32()`; `:30` `GetString()` on a non-string — all throw on type mismatch.
  - `:68-70` catch → `Fail("AI returned an unreadable suggestion response.")`.
- `:92-96` catch-all → generic "AI parsing is temporarily unavailable." and, before the temporary logging, **no exception logging at all**.

Not this message (for completeness): `CandidateCvReview.razor.cs:128-132` shows "AI parsing is not available." when `IsAiAvailable == false`; `:166-173` shows a generic read error when `!result.Success`.

## 3. Timeout / model / generation settings / response handling — ruled out

- `HttpClient.Timeout` is `Timeout.InfiniteTimeSpan` (`Configuration/ResumeParsingRegistration.cs:37`). There is a request-level `new CancellationTokenSource(TimeSpan.FromSeconds(30), clock)` (`DeepSeekResumeClient.cs:55`). Observed completions were 424–986 ms, so no timeout/cancellation occurred and `deepseek-reasoner` is not configured (`DeepSeek:Model = deepseek-chat`; response `model=deepseek-flash`).
- `max_tokens = 4096`, `temperature = 0`, `stream = false`, `response_format = {"type":"json_object"}` (`DeepSeekResumeClient.cs:50-52`). `finish_reason = "stop"` and completion tokens 37–336 in every case — no truncation, no `finish_reason = "length"`.
- `choices[0].message.content` is read correctly (`DeepSeekResumeJson.cs:21`); content was plain strict JSON in every case — no ```json fences, no leading/trailing prose, no `reasoning_content` to strip.
- `choices[0].finish_reason` and `message.role` were correct; no `tool_calls`. The prompt-injection case was ignored as designed.
- The only validation rule that failed is the strict numeric read of `gpa`.

## 4. Reproduction

Added a temporary xUnit harness `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekLiveRepro.cs`. It loads the app's own configuration with `DevelopmentEnvironmentFile.Load` (Development environment, path only — it never reads/prints the `.env.local` contents itself), resolves `DeepSeekResumeClient` through the real `AddResumeParsing` registration, and sends four fake CVs. Console output at Warning level was captured in `%LOCALAPPDATA%\Temp\opencode\deepseek-repro.log`.

Run command:

```powershell
dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj -c Release `
  --filter "FullyQualifiedName~DeepSeekLiveRepro" --logger "console;verbosity=detailed"
```

(Build in `Release`; the user's running Debug app locks `bin\Debug\net10.0\hotjob.dll`.)

Result before fix: `short` success, `rich` and `vietnamese` fail with the `InvalidOperationException` above. Result with the fix temporarily applied: all four cases succeed (`rich`: skills=10, educations=2, work=2; `vietnamese`: skills=5, educations=1, work=1). The full `ResumeParsing` suite passed: **151 passed, 0 failed**. The fix was then reverted; the working tree currently contains diagnostics only.

## 5. Exact fix (code diff) — NOT applied in the working tree

```diff
--- a/hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs
+++ b/hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs
@@ -40,6 +40,16 @@
                 warnings.Add("An invalid AI date was omitted.");
                 return null;
             }
+            double? Gpa(JsonElement item)
+            {
+                if (!item.TryGetProperty("gpa", out var value) || value.ValueKind == JsonValueKind.Null) return null;
+                if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)) return number;
+                var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
+                if (text is not null && double.TryParse(text.Split('/')[0].Trim().Replace(',', '.'),
+                        NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) return parsed;
+                warnings.Add("An invalid AI GPA was omitted.");
+                return null;
+            }
             IEnumerable<JsonElement> Items(string name, int limit)
             {
                 if (!root.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null) return [];
@@ -45,7 +55,7 @@
             var educations = Items("educations", 21).Select(item => new ParsedEducationDto(new()
             {
                 SchoolName = String(item, "schoolName") ?? "", StartDate = Date(item, "startDate"), EndDate = Date(item, "endDate"),
-                Gpa = item.TryGetProperty("gpa", out var gpa) && gpa.ValueKind != JsonValueKind.Null ? gpa.GetDouble() : null,
+                Gpa = Gpa(item),
                 Description = String(item, "description")
             }, String(item, "degree"), String(item, "fieldOfStudy"), ResumeParseConfidence.Medium)).ToArray();
```

No new `using` is needed (`System.Globalization` is already imported). Verified temporarily as described in §4.

### Risky / out-of-scope changes (do NOT bundle)

- **Do not** wrap the whole `DeepSeekResumeJson.Parse` body in a broad try/catch that returns partial data: it would hide genuine schema violations (duplicate keys, wrong roles, `tool_calls`) that the existing tests deliberately reject.
- **Do not** change `model`, `max_tokens`, `response_format`, `temperature`, or the 30 s timeout for this bug — the request completes in <1 s with `finish_reason=stop`. Changing them alters cost/behavior without addressing the cause.
- Optional hardening, **not** part of this fix: `isCurrent.GetBoolean()` (`DeepSeekResumeJson.cs:55`) and `id.GetInt32()` (`:62`) have the same strict-type failure mode if the model ever emits `"false"` or `"1"` as strings. Not observed in the live run; applying tolerant helpers there is low-risk but expands scope.
- The tolerant helper accepts any finite number and leaves range clamping to the existing `ParsedResumeNormalizer` (`:34-35`), which already drops GPAs outside 0–4 with a warning. Final saved data is unchanged.

## 6. Temporary logging to remove afterwards

All temporary items are marked with a `TEMP DIAG` / `TEMP FIX TEST` comment.

- `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeClient.cs`
  - `ILogger<DeepSeekResumeClient> log` added to the primary constructor (+ `using System.Diagnostics;`, `using Microsoft.Extensions.Logging;`).
  - `Stopwatch sw`; request log with **masked** key (`:50-52`); response-headers log (`:83`); HTTP error-body log (`:86-88`); raw-response log with `finish_reason`, `usage` and first 500 chars of `content` (`:103-105`, `:117-143`); exception log in the previously swallowed catch (`:110-112`).
  - Helpers `Mask`, `Truncate`, `LogRawResponse`.
  - `DeepSeekResumeJson.Parse(body, log)` now passes the logger.
- `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs`
  - Optional `ILogger? log` parameter on `Parse` (`:11`), local `Fail(reason)` that logs (`:13-18`), explicit reason strings on each rejection (`:24-33`, `:79-80`), and exception log (`:79`). The now-unused private static `Fail()` near the bottom (currently `:97-98`) should also be removed.
- `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekResumeClientTests.cs:19` and `hotjob/Tests/hotjob.Tests/Support/ResumeParsing/ResumeParserTestContext.cs:35` — `NullLogger<DeepSeekResumeClient>.Instance` constructor argument (only needed while the constructor has the logger parameter).
- `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekLiveRepro.cs` — **delete the whole file**.
- `%LOCALAPPDATA%\Temp\opencode\deepseek-repro.log` — captured output; delete after review.

Security notes: the API key is never printed — only `sk-e****` (first 4 chars + `****`) appears in logs. Only fake CVs were sent; raw content is truncated at 500 characters; no full CV or provider error body is logged in normal code paths (the error-body log is temporary and fake-CV-only).
