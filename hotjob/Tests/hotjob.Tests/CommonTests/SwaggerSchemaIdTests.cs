using hotjob.Swagger;

namespace hotjob.Tests.CommonTests;

/// <summary>
/// D3 regression: duplicate simple DTO names across namespaces made
/// Swashbuckle collide on schema ids (<c>GET /swagger/v1/swagger.json</c>
/// returned 500). These tests pin the namespace-qualified selector wired
/// via <c>options.CustomSchemaIds(SchemaIds.GetId)</c> in Program.cs.
/// A full document-generation test would need Swashbuckle's undocumented
/// generator constructors (or the Mvc.Testing package); the selector is
/// the exact delegate Swashbuckle invokes, so distinctness is asserted
/// here directly, plus an assembly-wide uniqueness scan.
/// </summary>
public sealed class SwaggerSchemaIdTests
{
    [Fact]
    public void GetId_ReportedCollision_ProducesDistinctPagedResponseIds()
    {
        var adminPaged = SchemaIds.GetId(
            typeof(hotjob.DTOs.Common.PagedResponse<hotjob.DTOs.Admin.CompanyListItemDto>));
        var publicPaged = SchemaIds.GetId(
            typeof(hotjob.DTOs.Job.PagedResponse<hotjob.DTOs.Company.CompanyListItemDto>));

        Assert.Equal("DTOs.Common.PagedResponseOfDTOs.Admin.CompanyListItemDto", adminPaged);
        Assert.Equal("DTOs.Job.PagedResponseOfDTOs.Company.CompanyListItemDto", publicPaged);
    }

    [Fact]
    public void GetId_CompanyListItemDto_KeepsNamespacesDistinct()
    {
        Assert.Equal(
            "DTOs.Admin.CompanyListItemDto",
            SchemaIds.GetId(typeof(hotjob.DTOs.Admin.CompanyListItemDto)));
        Assert.Equal(
            "DTOs.Company.CompanyListItemDto",
            SchemaIds.GetId(typeof(hotjob.DTOs.Company.CompanyListItemDto)));
    }

    [Fact]
    public void GetId_NestedGenerics_AreStableAndReadable()
    {
        var id = SchemaIds.GetId(
            typeof(HotJob.Dtos.ApiResponse<hotjob.DTOs.Job.PagedResponse<hotjob.DTOs.Company.CompanyListItemDto>>));

        Assert.Equal(
            "Dtos.ApiResponseOfDTOs.Job.PagedResponseOfDTOs.Company.CompanyListItemDto",
            id);
        Assert.Equal(id, SchemaIds.GetId(
            typeof(HotJob.Dtos.ApiResponse<hotjob.DTOs.Job.PagedResponse<hotjob.DTOs.Company.CompanyListItemDto>>)));
    }

    [Fact]
    public void GetId_KnownDuplicateSimpleNames_AreAllDistinct()
    {
        AssertAllDistinct(
            typeof(hotjob.DTOs.Admin.CompanyDetailDto),
            typeof(hotjob.DTOs.Company.CompanyDetailDto));
        AssertAllDistinct(
            typeof(hotjob.DTOs.Admin.ReviewListItemDto),
            typeof(hotjob.DTOs.Employer.ReviewListItemDto),
            typeof(hotjob.DTOs.Review.ReviewListItemDto));
        AssertAllDistinct(
            typeof(hotjob.DTOs.Candidate.ResumeDetailDto),
            typeof(hotjob.DTOs.Employer.ResumeDetailDto));
        AssertAllDistinct(
            typeof(hotjob.DTOs.Employer.CompanyRatingStatsDto),
            typeof(hotjob.DTOs.Review.CompanyRatingStatsDto));
        AssertAllDistinct(
            typeof(hotjob.DTOs.Admin.ReviewDetailDto),
            typeof(hotjob.DTOs.Review.ReviewDetailDto));
    }

    [Fact]
    public void GetId_IdsContainOnlyOpenApiSafeCharacters()
    {
        var types = new[]
        {
            typeof(hotjob.DTOs.Admin.CompanyListItemDto),
            typeof(hotjob.DTOs.Company.CompanyListItemDto),
            typeof(hotjob.DTOs.Common.PagedResponse<hotjob.DTOs.Admin.CompanyListItemDto>),
            typeof(HotJob.Dtos.ApiResponse<hotjob.DTOs.Job.PagedResponse<hotjob.DTOs.Company.CompanyListItemDto>>),
        };

        foreach (var type in types)
        {
            var id = SchemaIds.GetId(type);
            Assert.True(
                id.Length > 0 && id.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-'),
                $"Schema id '{id}' for {type.FullName} contains unsafe characters.");
        }
    }

    [Fact]
    public void GetId_AssignsUniqueIdToEveryExportedType()
    {
        var types = typeof(SchemaIds).Assembly.GetExportedTypes();
        var ids = types.Select(SchemaIds.GetId).ToArray();

        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Program_RegistersCustomSchemaIdsWithSchemaIdsGetId()
    {
        Assert.Contains("CustomSchemaIds(SchemaIds.GetId)", ReadProgramCs());
    }

    private static void AssertAllDistinct(params Type[] types)
    {
        var ids = types.Select(SchemaIds.GetId).ToArray();
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
    }

    private static string ReadProgramCs()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var programPath = Path.Combine(directory.FullName, "Program.cs");
            var projectPath = Path.Combine(directory.FullName, "hotjob.csproj");
            if (File.Exists(programPath) && File.Exists(projectPath))
            {
                return File.ReadAllText(programPath);
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate hotjob/Program.cs above the test output directory.");
    }
}
