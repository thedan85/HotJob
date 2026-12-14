# Task 2 — Apply the GPA string fix

Date: 2026-12-14 · Repo: `HotJob` · Project: `hotjob` (net10.0)

## Files changed

1. `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs` — replaced the strict `gpa.GetDouble()` read with the tolerant local helper `Gpa(JsonElement item)` and used it at the education mapping.
2. `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekResumeJsonGpaTests.cs` — **new** unit tests covering number, `"3.2/4.0"`, `"8.5/10"`, `"3,5/4"`, garbage string, `null`, and missing GPA.

No other file was edited. The pre-existing modifications to `.gitignore`, `hotjob/appsettings.json`, and `opencode.jsonc` were present before this task and were left untouched. No `.env` / `.env.local` file was read or written; no API key was printed.

## Final diff

### `hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs`

```diff
diff --git a/hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs b/hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs
index 61a1b69..947f968 100644
--- a/hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs
+++ b/hotjob/Services/Candidate/ResumeParsing/DeepSeekResumeJson.cs
@@ -37,6 +37,16 @@ internal static class DeepSeekResumeJson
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
@@ -45,7 +55,7 @@ internal static class DeepSeekResumeJson
             var educations = Items("educations", 21).Select(item => new ParsedEducationDto(new()
             {
                 SchoolName = String(item, "schoolName") ?? "", StartDate = Date(item, "startDate"), EndDate = Date(item, "endDate"),
-                Gpa = item.TryGetProperty("gpa", out var gpa) && gpa.ValueKind != JsonValueKind.Null ? gpa.GetDouble() : null,
+                Gpa = Gpa(item),
                 Description = String(item, "description")
             }, String(item, "degree"), String(item, "fieldOfStudy"), ResumeParseConfidence.Medium)).ToArray();
             var work = Items("workExperiences", 21).Select(item => new ParsedWorkExperienceDto(new()
```

### `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekResumeJsonGpaTests.cs` (new file)

```diff
--- /dev/null
+++ b/hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekResumeJsonGpaTests.cs
@@ -0,0 +1,67 @@
+using System.Text;
+using System.Text.Json;
+using hotjob.DTOs.Candidate;
+using hotjob.Services.Candidate.ResumeParsing;
+using hotjob.Services.Common;
+
+namespace hotjob.Tests.CandidateTests.ResumeParsing;
+
+public sealed class DeepSeekResumeJsonGpaTests
+{
+    private const string GpaWarning = "An invalid AI GPA was omitted.";
+
+    [Theory]
+    [InlineData("3.5", 3.5)]
+    [InlineData("\"3.2/4.0\"", 3.2)]
+    [InlineData("\"8.5/10\"", 8.5)]
+    [InlineData("\"3,5/4\"", 3.5)]
+    public void NumberOrStringGpa_IsParsed(string gpaJson, double expected)
+    {
+        var result = ParseEducation($"{{\"educations\":[{{\"schoolName\":\"Example University\",\"gpa\":{gpaJson}}}]}}");
+
+        Assert.True(result.Success, string.Join(" ", result.Errors));
+        var gpa = Assert.Single(result.Data!.Educations).Value.Gpa;
+        Assert.NotNull(gpa);
+        Assert.Equal(expected, gpa.Value, 10);
+        Assert.DoesNotContain(GpaWarning, result.Data.Warnings);
+    }
+
+    [Fact]
+    public void NullGpa_IsNullWithoutWarning()
+    {
+        var result = ParseEducation("{\"educations\":[{\"schoolName\":\"Example University\",\"gpa\":null}]}");
+
+        Assert.True(result.Success, string.Join(" ", result.Errors));
+        Assert.Null(Assert.Single(result.Data!.Educations).Value.Gpa);
+        Assert.DoesNotContain(GpaWarning, result.Data.Warnings);
+    }
+
+    [Fact]
+    public void MissingGpa_IsNullWithoutWarning()
+    {
+        var result = ParseEducation("{\"educations\":[{\"schoolName\":\"Example University\"}]}");
+
+        Assert.True(result.Success, string.Join(" ", result.Errors));
+        Assert.Null(Assert.Single(result.Data!.Educations).Value.Gpa);
+        Assert.DoesNotContain(GpaWarning, result.Data.Warnings);
+    }
+
+    [Fact]
+    public void GarbageGpa_IsOmittedWithWarning()
+    {
+        var result = ParseEducation("{\"educations\":[{\"schoolName\":\"Example University\",\"gpa\":\"not a number\"}]}");
+
+        Assert.True(result.Success, string.Join(" ", result.Errors));
+        Assert.Null(Assert.Single(result.Data!.Educations).Value.Gpa);
+        Assert.Contains(GpaWarning, result.Data.Warnings);
+    }
+
+    private static ServiceResult<ParsedResumeDto> ParseEducation(string inner)
+    {
+        var outer = JsonSerializer.Serialize(new
+        {
+            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = inner } } }
+        });
+        return DeepSeekResumeJson.Parse(Encoding.UTF8.GetBytes(outer));
+    }
+}
```

## Test results (Release)

Build/test command:

```powershell
dotnet test hotjob/Tests/hotjob.Tests/hotjob.Tests.csproj -c Release `
  --filter "FullyQualifiedName~ResumeParsing" --logger "console;verbosity=minimal"
```

- New GPA tests: **7 passed, 0 failed** (4 theory cases + `null` + missing + garbage).
- Existing ResumeParsing suite (includes the new tests): **161 passed, 0 failed, 0 skipped**.
- No existing test was modified; no behavior outside GPA parsing changed.

## Leftover temp code noticed

A scan of the working tree (`TEMP DIAG`, `TEMP FIX TEST`, `DeepSeekLiveRepro.cs`) found **none**:

- No `TEMP DIAG` / `TEMP FIX TEST` markers remain in `hotjob/**/*.cs`.
- `hotjob/Tests/hotjob.Tests/CandidateTests/ResumeParsing/DeepSeekLiveRepro.cs` does not exist.
- The prior investigation report `docs/admin/task-1-result.md` still exists (report only, not code).
- Outside the repo, the old capture file `%LOCALAPPDATA%\Temp\opencode\deepseek-repro.log` still exists; it was **not** removed. It contains only fake-CV diagnostics from the earlier session (no real CV, no API key — the key was masked as `sk-e****`).

Nothing was removed or cleaned up, per the task rule.
