using System.Text;
using System.Text.Json;
using hotjob.DTOs.Candidate;
using hotjob.Services.Candidate.ResumeParsing;
using hotjob.Services.Common;

namespace hotjob.Tests.CandidateTests.ResumeParsing;

public sealed class DeepSeekResumeJsonGpaTests
{
    private const string GpaWarning = "An invalid AI GPA was omitted.";

    [Theory]
    [InlineData("3.5", 3.5)]
    [InlineData("\"3.2/4.0\"", 3.2)]
    [InlineData("\"8.5/10\"", 8.5)]
    [InlineData("\"3,5/4\"", 3.5)]
    public void NumberOrStringGpa_IsParsed(string gpaJson, double expected)
    {
        var result = ParseEducation($"{{\"educations\":[{{\"schoolName\":\"Example University\",\"gpa\":{gpaJson}}}]}}");

        Assert.True(result.Success, string.Join(" ", result.Errors));
        var gpa = Assert.Single(result.Data!.Educations).Value.Gpa;
        Assert.NotNull(gpa);
        Assert.Equal(expected, gpa.Value, 10);
        Assert.DoesNotContain(GpaWarning, result.Data.Warnings);
    }

    [Fact]
    public void NullGpa_IsNullWithoutWarning()
    {
        var result = ParseEducation("{\"educations\":[{\"schoolName\":\"Example University\",\"gpa\":null}]}");

        Assert.True(result.Success, string.Join(" ", result.Errors));
        Assert.Null(Assert.Single(result.Data!.Educations).Value.Gpa);
        Assert.DoesNotContain(GpaWarning, result.Data.Warnings);
    }

    [Fact]
    public void MissingGpa_IsNullWithoutWarning()
    {
        var result = ParseEducation("{\"educations\":[{\"schoolName\":\"Example University\"}]}");

        Assert.True(result.Success, string.Join(" ", result.Errors));
        Assert.Null(Assert.Single(result.Data!.Educations).Value.Gpa);
        Assert.DoesNotContain(GpaWarning, result.Data.Warnings);
    }

    [Fact]
    public void GarbageGpa_IsOmittedWithWarning()
    {
        var result = ParseEducation("{\"educations\":[{\"schoolName\":\"Example University\",\"gpa\":\"not a number\"}]}");

        Assert.True(result.Success, string.Join(" ", result.Errors));
        Assert.Null(Assert.Single(result.Data!.Educations).Value.Gpa);
        Assert.Contains(GpaWarning, result.Data.Warnings);
    }

    private static ServiceResult<ParsedResumeDto> ParseEducation(string inner)
    {
        var outer = JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = inner } } }
        });
        return DeepSeekResumeJson.Parse(Encoding.UTF8.GetBytes(outer));
    }
}
