using hotjob.Repositories.Job;
using hotjob.Services.Common;
using hotjob.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace hotjob.Tests.CommonTests;

/// <summary>Shared LIKE escaping: user %, _ and backslash are literal, not wildcards.</summary>
public sealed class SqlLikeTests
{
    [Theory]
    [InlineData("plain", "%plain%")]
    [InlineData(" 100% ", "%100\\%%")]
    [InlineData("a_b", "%a\\_b%")]
    [InlineData("a\\b", "%a\\\\b%")]
    [InlineData("", "%%")]
    public void Contains_EscapesWildcards(string term, string expected) =>
        Assert.Equal(expected, SqlLike.Contains(term));

    [Fact]
    public void Contains_Null_IsMatchAll() =>
        Assert.Equal("%%", SqlLike.Contains(null));

    [Fact]
    public void EscapeCharacter_IsBackslash() =>
        Assert.Equal("\\", SqlLike.EscapeCharacter);

    [Fact]
    public async Task JobSearch_TreatsPercentAndUnderscoreLiterally()
    {
        await using var fx = await TestFixture.CreateAsync();
        var company = await MatchTestData.CreateCompanyAsync(fx);
        await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "100% Remote Dev");
        await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "100X Remote Dev");
        await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "Data_Entry Role");
        await MatchTestData.CreateJobAsync(fx, company.Id, [], title: "DataXEntry Role");
        fx.Db.ChangeTracker.Clear();
        var repo = new JobPostingRepository(fx.Db);

        var (percent, percentTotal) = await repo.ListOwnedAsync(company.Id, null, "100%", 1, 10);
        var (underscore, underscoreTotal) = await repo.ListOwnedAsync(company.Id, null, "Data_Entry", 1, 10);

        Assert.Equal(1, percentTotal);
        Assert.Equal("100% Remote Dev", Assert.Single(percent).Title);
        Assert.Equal(1, underscoreTotal);
        Assert.Equal("Data_Entry Role", Assert.Single(underscore).Title);
    }
}
