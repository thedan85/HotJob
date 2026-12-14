using System.Reflection;
using hotjob.DTOs.Billing;
using hotjob.DTOs.Candidate;
using hotjob.DTOs.Job;
using hotjob.Models.Job;
using hotjob.Services.Authentication;
using hotjob.Services.Billing;
using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Services.Job;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using EmployerJobsPageComponent = hotjob.Components.Pages.Employer.Jobs;

namespace hotjob.Tests.JobTests;

/// <summary>
/// Final Task 4 (Issue 6): the employer job form picks categories and skills by name
/// from the existing catalogues instead of numeric-id / id:weight text. These tests
/// render the real page against stub catalogue services and drive its private
/// handlers/fields via reflection (the StaticHtmlRenderer convention used by the
/// other page tests in this suite).
/// </summary>
public sealed class EmployerJobsTaxonomyPageTests
{
    private static readonly IReadOnlyList<JobCategoryDto> Categories =
    [
        new(11, "Backend"),
        new(12, "Frontend"),
        new(13, "Data")
    ];

    private static readonly IReadOnlyList<SkillOptionDto> Skills =
    [
        new(21, "C#", "Backend"),
        new(22, "SQL", "Data"),
        new(23, "Python", "Data")
    ];

    [Fact]
    public async Task CreateForm_LoadsCataloguesByName_SearchesAndPostsSelectedIds()
    {
        await using var ui = await EmployerJobsPage.CreateAsync(new StubJobService(), new StubResumeService());
        await ui.SettleAsync();

        // Both catalogues are loaded once, through the page's services.
        Assert.Equal(1, ui.JobService.CategoriesCalls);
        Assert.Equal(1, ui.ResumeService.SkillsCalls);

        await ui.InvokeAsync("OpenCreateForm");
        var html = await ui.HtmlAsync();
        Assert.Contains("Search categories", html);
        Assert.Contains("Backend", html);
        Assert.Contains("Frontend", html);
        Assert.Contains("Search skills", html);
        Assert.Contains("Add skill", html);
        Assert.DoesNotContain("Category ids", html);
        Assert.DoesNotContain("id:weight", html);
        Assert.DoesNotContain("e.g. 1, 2", html);
        Assert.DoesNotContain("3:8:3", html);

        // Category search filters by name, not by id.
        ui.SetField("categorySearch", "front");
        Assert.Equal(["Frontend"], ui.FilteredCategoryNames());
        ui.SetField("categorySearch", string.Empty);

        // Ticking categories binds their ids once, however often toggled on.
        await ui.InvokeAsync("ToggleCategory", 11, new ChangeEventArgs { Value = true });
        await ui.InvokeAsync("ToggleCategory", 11, new ChangeEventArgs { Value = true });
        await ui.InvokeAsync("ToggleCategory", 12, new ChangeEventArgs { Value = true });
        var form = ui.JobForm();
        Assert.Equal([11, 12], form.CategoryIds);

        // A fresh skill row starts unchosen at a mid-range weight.
        await ui.InvokeAsync("AddSkill");
        Assert.Single(form.Skills);
        Assert.Equal(0, form.Skills[0].SkillId);
        form.Skills[0].SkillId = 21;
        form.Skills[0].ImportanceWeight = 8;
        form.Skills[0].MinYears = 3;

        var rowHtml = await ui.HtmlAsync();
        Assert.Contains("Choose a skill", rowHtml);
        Assert.Contains("Importance (0–10)", rowHtml);
        Assert.Contains("Minimum years (0–50)", rowHtml);

        // A second row cannot offer the skill the first row already picked.
        await ui.InvokeAsync("AddSkill");
        Assert.Equal(2, form.Skills.Count);
        Assert.DoesNotContain(21, ui.AvailableSkillIdsForRow(1));
        Assert.Contains(22, ui.AvailableSkillIdsForRow(1));

        // Skill search narrows a row's choices but never strands its current pick.
        ui.SetField("skillSearch", "sql");
        Assert.Equal([21, 22], ui.AvailableSkillIdsForRow(0));
        ui.SetField("skillSearch", string.Empty);

        // Duplicates are rejected with a named explanation before anything is posted.
        form.Skills[1].SkillId = 21;
        await ui.InvokeAsync("SaveAsync");
        Assert.Equal(0, ui.JobService.CreateCalls);
        Assert.Contains("only once", ui.TaxonomyError());
        Assert.Contains("C#", ui.TaxonomyError());

        form.Skills[1].SkillId = 22;
        form.Skills[1].ImportanceWeight = 6;
        form.Skills[1].MinYears = 2;
        form.Title = "Senior .NET Developer";
        form.Description = "Build things.";

        await ui.InvokeAsync("SaveAsync");

        Assert.Equal(1, ui.JobService.CreateCalls);
        Assert.Equal([11, 12], ui.JobService.CreatedCategoryIds);
        Assert.Equal(
            [(21, 8.0, 3), (22, 6.0, 2)],
            ui.JobService.CreatedSkills!.Select(skill => (skill.SkillId, skill.ImportanceWeight, skill.MinYears)));
    }

    [Fact]
    public async Task TaxonomySearches_AcceptPlainInputEvents_AndFilterAsYouType()
    {
        await using var ui = await EmployerJobsPage.CreateAsync(new StubJobService(), new StubResumeService());
        await ui.SettleAsync();
        await ui.InvokeAsync("OpenCreateForm");

        // Regression (D1): typing must dispatch a real oninput event through the
        // renderer as a Blazor Server circuit does for a keystroke. With the old
        // <InputText @bind-Value:event="oninput"> markup that event carried a
        // ChangeEventArgs into a string binding and crashed the circuit; the
        // plain <input @bind @bind:event="oninput"> markup must update the bound
        // search field and filter as the user types instead.
        await ui.TypeIntoSearchAsync("Search by category name", "front");
        Assert.Equal("front", ui.GetField<string>("categorySearch"));
        Assert.Equal(["Frontend"], ui.FilteredCategoryNames());
        var html = await ui.HtmlAsync();
        Assert.Contains("Frontend", html);
        Assert.DoesNotContain("Backend", html);

        await ui.TypeIntoSearchAsync("Search by category name", string.Empty);
        Assert.Equal(string.Empty, ui.GetField<string>("categorySearch"));
        Assert.Equal(["Backend", "Frontend", "Data"], ui.FilteredCategoryNames());

        await ui.InvokeAsync("AddSkill");
        ui.JobForm().Skills[0].SkillId = 21;

        await ui.TypeIntoSearchAsync("Search by skill name", "sql");
        Assert.Equal("sql", ui.GetField<string>("skillSearch"));
        Assert.Equal([21, 22], ui.AvailableSkillIdsForRow(0));

        await ui.TypeIntoSearchAsync("Search by skill name", string.Empty);
        Assert.Equal(string.Empty, ui.GetField<string>("skillSearch"));
        Assert.Equal([21, 22, 23], ui.AvailableSkillIdsForRow(0));
    }

    [Fact]
    public async Task EditForm_PopulatesSelectionsAndValues_ThenUpdatePostsChangedIds()
    {
        var existing = new JobDetailResponse(
            99, 1, "Old title", "Old description.", 1000, 2000, 3, JobType.FullTime, null,
            JobStatus.Draft, "Acme", [new JobSkillDto(21, "C#", 8, 3)], [new JobCategoryDto(11, "Backend")],
            0, DateTime.UtcNow, null, null, null, null, null);
        await using var ui = await EmployerJobsPage.CreateAsync(
            new StubJobService(existing), new StubResumeService());
        await ui.SettleAsync();

        await ui.InvokeAsync("OpenEditFormAsync", 99);

        // Stored selections arrive preselected in the name-based controls.
        Assert.Equal(99, ui.GetField<int?>("editingId"));
        var form = ui.JobForm();
        Assert.Equal([11], form.CategoryIds);
        var skill = Assert.Single(form.Skills);
        Assert.Equal(21, skill.SkillId);
        Assert.Equal(8, skill.ImportanceWeight);
        Assert.Equal(3, skill.MinYears);

        var html = await ui.HtmlAsync();
        Assert.Contains("Backend", html);
        Assert.Contains("C#", html);
        Assert.DoesNotContain("id:weight", html);

        // Change the taxonomy through the same handlers a user would trigger.
        await ui.InvokeAsync("ToggleCategory", 12, new ChangeEventArgs { Value = true });
        await ui.InvokeAsync("RemoveSkill", 0);
        Assert.Empty(form.Skills);
        await ui.InvokeAsync("AddSkill");
        form.Skills[0].SkillId = 22;
        form.Skills[0].ImportanceWeight = 4;
        form.Skills[0].MinYears = 1;

        await ui.InvokeAsync("SaveAsync");

        Assert.Equal(0, ui.JobService.CreateCalls);
        Assert.Equal(1, ui.JobService.UpdateCalls);
        Assert.Equal(99, ui.JobService.UpdatedId);
        Assert.Equal([11, 12], ui.JobService.UpdatedCategoryIds);
        Assert.Equal(
            [(22, 4.0, 1)],
            ui.JobService.UpdatedSkills!.Select(s => (s.SkillId, s.ImportanceWeight, s.MinYears)));
    }

    [Fact]
    public async Task PendingCompany_ShowsApprovalExplanationInsteadOfGenericError()
    {
        var stub = new StubJobService { ListError = ServiceErrorType.Unauthorized };
        await using var ui = await EmployerJobsPage.CreateAsync(stub, new StubResumeService());
        await ui.SettleAsync();

        var html = await ui.HtmlAsync();

        Assert.Contains("awaiting admin approval", html);
        Assert.DoesNotContain("Posting is unavailable until the employer workspace loads.", html);
    }

    [Fact]
    public async Task EditInReviewJob_SubmitsAsPublishedInsteadOfRejectedStatus()
    {
        var existing = new JobDetailResponse(
            77, 1, "In review", "Old description.", 1000, 2000, 3, JobType.FullTime, null,
            JobStatus.PendingApproval, "Acme", [], [], 0, DateTime.UtcNow, null, null, null, null, null);
        await using var ui = await EmployerJobsPage.CreateAsync(
            new StubJobService(existing), new StubResumeService());
        await ui.SettleAsync();

        await ui.InvokeAsync("OpenEditFormAsync", 77);

        Assert.Equal(JobStatus.Published, ui.JobForm().Status);
        Assert.Contains("admin review again", await ui.HtmlAsync());

        await ui.InvokeAsync("SaveAsync");

        Assert.Equal(1, ui.JobService.UpdateCalls);
        Assert.Equal(JobStatus.Published, ui.JobService.UpdatedStatus);
    }

    [Fact]
    public async Task Save_RejectsEmptySkillRowAndOutOfRangeValues()
    {
        await using var ui = await EmployerJobsPage.CreateAsync(new StubJobService(), new StubResumeService());
        await ui.SettleAsync();
        await ui.InvokeAsync("OpenCreateForm");
        var form = ui.JobForm();
        form.Title = "Senior .NET Developer";
        form.Description = "Build things.";

        await ui.InvokeAsync("AddSkill");
        await ui.InvokeAsync("SaveAsync");
        Assert.Equal(0, ui.JobService.CreateCalls);
        Assert.Contains("Choose a skill", ui.TaxonomyError());

        form.Skills[0].SkillId = 21;
        form.Skills[0].ImportanceWeight = 11;
        await ui.InvokeAsync("SaveAsync");
        Assert.Equal(0, ui.JobService.CreateCalls);
        Assert.Contains("C#", ui.TaxonomyError());
        Assert.Contains("between 0 and 10", ui.TaxonomyError());

        form.Skills[0].ImportanceWeight = 8;
        form.Skills[0].MinYears = 51;
        await ui.InvokeAsync("SaveAsync");
        Assert.Equal(0, ui.JobService.CreateCalls);
        Assert.Contains("Minimum years for C# must be between 0 and 50", ui.TaxonomyError());

        // Back inside the backend ranges, the same form saves.
        form.Skills[0].MinYears = 3;
        await ui.InvokeAsync("SaveAsync");
        Assert.Equal(1, ui.JobService.CreateCalls);
    }

    private sealed class StubJobService(JobDetailResponse? existing = null) : IJobService
    {
        public ServiceErrorType? ListError { get; set; }
        public JobStatus? UpdatedStatus { get; private set; }
        public int CategoriesCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public int? UpdatedId { get; private set; }
        public IReadOnlyList<int>? CreatedCategoryIds { get; private set; }
        public IReadOnlyList<int>? UpdatedCategoryIds { get; private set; }
        public IReadOnlyList<JobSkillInput>? CreatedSkills { get; private set; }
        public IReadOnlyList<JobSkillInput>? UpdatedSkills { get; private set; }

        private static JobSkillInput Clone(JobSkillInput skill) => new()
        {
            SkillId = skill.SkillId,
            ImportanceWeight = skill.ImportanceWeight,
            MinYears = skill.MinYears
        };

        private static JobDetailResponse Detail(int id, CreateJobRequest request) => new(
            id, 1, request.Title, request.Description, request.SalaryMin, request.SalaryMax,
            request.ExperienceRequired, request.JobType, request.ExpiryDate, JobStatus.Draft, "Acme",
            request.Skills.Select(skill => new JobSkillDto(
                skill.SkillId,
                Skills.FirstOrDefault(option => option.Id == skill.SkillId)?.Name ?? $"skill {skill.SkillId}",
                skill.ImportanceWeight,
                skill.MinYears)).ToList(),
            request.CategoryIds
                .Select(categoryId => Categories.FirstOrDefault(category => category.Id == categoryId)!)
                .Where(category => category is not null)
                .ToList(),
            0, DateTime.UtcNow, null, null, null, null, null);

        public Task<ServiceResult<IReadOnlyList<JobCategoryDto>>> GetCategoriesAsync(
            CancellationToken cancellationToken = default)
        {
            CategoriesCalls++;
            return Task.FromResult(ServiceResult<IReadOnlyList<JobCategoryDto>>.Ok(Categories));
        }

        public Task<ServiceResult<JobDetailResponse>> CreateAsync(
            string userId, CreateJobRequest request, CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            CreatedCategoryIds = request.CategoryIds.ToList();
            CreatedSkills = request.Skills.Select(Clone).ToList();
            return Task.FromResult(ServiceResult<JobDetailResponse>.Ok(Detail(501, request)));
        }

        public Task<ServiceResult<JobDetailResponse>> UpdateAsync(
            string userId, int id, UpdateJobRequest request, CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            UpdatedId = id;
            UpdatedStatus = request.Status;
            UpdatedCategoryIds = request.CategoryIds.ToList();
            UpdatedSkills = request.Skills.Select(Clone).ToList();
            return Task.FromResult(ServiceResult<JobDetailResponse>.Ok(Detail(id, request)));
        }

        public Task<ServiceResult<JobDetailResponse>> GetAsync(
            string userId, int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(existing is not null && existing.Id == id
                ? ServiceResult<JobDetailResponse>.Ok(existing)
                : ServiceResult<JobDetailResponse>.Fail(ServiceErrorType.NotFound, "Job not found."));

        public Task<ServiceResult<PagedResponse<JobListItemResponse>>> ListAsync(
            string userId, JobStatus? status, string? search, int page, int pageSize,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ListError is { } error
                ? ServiceResult<PagedResponse<JobListItemResponse>>.Fail(error, "Employer membership is not active or the company is not approved.")
                : ServiceResult<PagedResponse<JobListItemResponse>>.Ok(
                    new PagedResponse<JobListItemResponse> { Items = [], TotalCount = 0, Page = page, PageSize = pageSize }));

        public Task<ServiceResult<IReadOnlyDictionary<JobStatus, int>>> GetStatusCountsAsync(
            string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<IReadOnlyDictionary<JobStatus, int>>.Ok(
                new Dictionary<JobStatus, int>()));

        public Task<ServiceResult<JobDeleteResponse>> DeleteOrCloseAsync(
            string userId, int id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<JobDetailResponse>> AssignCategoriesAsync(
            string userId, int id, AssignCategoriesRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<JobDetailResponse>> AssignSkillsAsync(
            string userId, int id, AssignSkillsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<PagedResponse<PublicJobListItemResponse>>> BrowsePublishedAsync(
            string? keyword, string? city, string? skill, int? companyId, JobType? jobType, int? categoryId,
            decimal? salaryMin, decimal? salaryMax, int page, int pageSize,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<PagedResponse<SkillMatchJobListItemDto>>> GetJobsMatchingResumeAsync(
            string userId, int resumeId, string? city, JobType? jobType, int minSkillMatches, int page, int pageSize,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<JobDetailResponse>> GetPublishedAsync(
            int id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<PagedResponse<SavedJobDto>>> GetSavedJobsAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<bool>> IsSavedAsync(
            string? userId, int jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<bool>> SaveJobAsync(
            string? userId, int jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<bool>> UnsaveJobAsync(
            string? userId, int jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubResumeService : IResumeService
    {
        public int SkillsCalls { get; private set; }

        public Task<ServiceResult<IReadOnlyList<SkillOptionDto>>> ListSkillsAsync(
            CancellationToken cancellationToken = default)
        {
            SkillsCalls++;
            return Task.FromResult(ServiceResult<IReadOnlyList<SkillOptionDto>>.Ok(Skills));
        }

        public Task<ServiceResult<IReadOnlyList<ResumeListItemDto>>> ListAsync(
            string? userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> GetAsync(
            string? userId, int resumeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> CreateAsync(
            string? userId, ResumeInput input, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> UpdateAsync(
            string? userId, int resumeId, ResumeInput input, CancellationToken cancellationToken = default,
            bool preserveZeroSkillYears = false) => throw new NotSupportedException();
        public Task<ServiceResult> DeleteAsync(
            string? userId, int resumeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> SetPrimaryAsync(
            string? userId, int resumeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> UploadFileAsync(
            string? userId, int resumeId, string? fileName, long length, Stream content,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> ReplaceFileAsync(
            string? userId, int resumeId, string? fileName, long length, Stream content,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<ResumeDetailDto>> RemoveResumeFileAsync(
            string? userId, int resumeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubEntitlementService : IEntitlementService
    {
        private static readonly EmployerEntitlement Entitlement = new(1, true, "free", "Free", 3, 0, null);

        public Task<EmployerEntitlement?> GetForUserAsync(
            string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<EmployerEntitlement?>(Entitlement);
        public Task<EmployerEntitlement?> GetForCompanyAsync(
            int companyProfileId, bool isOwner, CancellationToken cancellationToken = default) =>
            Task.FromResult<EmployerEntitlement?>(Entitlement);
        public Task<IReadOnlyList<hotjob.Models.Billing.Plan>> GetPurchasableEmployerPlansAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<hotjob.Models.Billing.Plan>>([]);
    }

    private sealed class StubBillingService : IBillingService
    {
        public Task<ServiceResult<CheckoutResponse>> CreateEmployerPlanCheckoutAsync(
            string userId, string planCode, string clientIp, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<CheckoutResponse>> CreateFeaturedCheckoutAsync(
            string userId, int jobId, string clientIp, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ServiceResult<CheckoutResponse>> CreateCandidatePremiumCheckoutAsync(
            string userId, string planCode, string clientIp, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<VnPayProcessResult> ProcessCallbackAsync(
            IReadOnlyDictionary<string, string?> query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class EmployerJobsPage(
        ServiceProvider services, PageRenderer renderer, HtmlRootComponent root,
        PageActivator activator, StubJobService jobService, StubResumeService resumeService) : IAsyncDisposable
    {
        public StubJobService JobService => jobService;
        public StubResumeService ResumeService => resumeService;
        private EmployerJobsPageComponent Page => activator.Page;

        public static async Task<EmployerJobsPage> CreateAsync(StubJobService jobService, StubResumeService resumeService)
        {
            var session = new AuthSession();
            session.SetTokens(new AuthTokens(
                "test-access", DateTime.UtcNow.AddHours(1), string.Empty, DateTime.UtcNow,
                "employer-test", "employer@example.test", ["Employer"]));
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddAuthorizationCore();
            collection.AddCascadingAuthenticationState();
            collection.AddSingleton(session);
            collection.AddSingleton<ITokenService>(new TokenService(Microsoft.Extensions.Options.Options.Create(new JwtOptions
            {
                SecretKey = "test-secret-key-at-least-32-chars-long",
                Issuer = "HotJobTest",
                Audience = "HotJobTestClient",
                AccessTokenMinutes = 60
            })));
            collection.AddSingleton<AuthenticationStateProvider, HotJobAuthStateProvider>();
            collection.AddHttpContextAccessor();
            collection.AddScoped<hotjob.Services.Account.PasswordRecovery.PasswordResetCallerContext>();
            collection.AddSingleton<IJobService>(jobService);
            collection.AddSingleton<IResumeService>(resumeService);
            collection.AddSingleton<IEntitlementService>(new StubEntitlementService());
            collection.AddSingleton<IBillingService>(new StubBillingService());
            collection.AddSingleton(new CircuitDbGate());
            var activator = new PageActivator();
            collection.AddSingleton<IComponentActivator>(activator);
            collection.AddSingleton<NavigationManager>(new PageNavigation());
            var services = collection.BuildServiceProvider();
            var renderer = new PageRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var root = await renderer.Dispatcher.InvokeAsync(
                () => renderer.BeginRenderingComponent(typeof(EmployerJobsPageComponent), ParameterView.Empty));
            return new(services, renderer, root, activator, jobService, resumeService);
        }

        public Task SettleAsync() => root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));

        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        public Task InvokeAsync(string methodName, params object?[] arguments) =>
            renderer.Dispatcher.InvokeAsync(async () =>
            {
                var method = typeof(EmployerJobsPageComponent).GetMethod(
                    methodName, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(method);
                if (method.Invoke(Page, arguments) is Task task)
                {
                    await task;
                }

                typeof(ComponentBase).GetMethod(
                        "StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(Page, null);
            });

        public T? GetField<T>(string name) => (T?)Page.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(Page);

        public CreateJobRequest JobForm() => GetField<CreateJobRequest>("jobForm")!;

        public string? TaxonomyError() => GetField<string?>("taxonomyError");

        public void SetField(string name, object? value)
        {
            var field = Page.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(Page, value);
        }

        public IReadOnlyList<string> FilteredCategoryNames()
        {
            var property = typeof(EmployerJobsPageComponent).GetProperty(
                "FilteredCategories", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(property);
            return ((System.Collections.IEnumerable)property.GetValue(Page)!)
                .Cast<JobCategoryDto>()
                .Select(category => category.Name)
                .ToList();
        }

        /// <summary>
        /// Types into a search box by dispatching a real oninput event through the
        /// renderer, the same path a Blazor Server circuit uses for a keystroke. The
        /// handler id is read from the current render-tree frames of the page and its
        /// descendant components (the taxonomy inputs live in the EditForm child's
        /// tree), skipping any input rendered inside an Input* component: the search
        /// box must be a plain element owned by the form, not an InputText.
        /// </summary>
        public Task TypeIntoSearchAsync(string placeholder, string value) =>
            renderer.Dispatcher.InvokeAsync(async () =>
            {
                var rootComponentId = (int)typeof(HtmlRootComponent)
                    .GetField("_componentId", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(root)!;
                var getFrames = typeof(Renderer).GetMethod(
                    "GetCurrentRenderTreeFrames",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Assert.NotNull(getFrames);

                var visited = new HashSet<int> { rootComponentId };
                var queue = new Queue<(int ComponentId, Type ComponentType)>();
                queue.Enqueue((rootComponentId, typeof(EmployerJobsPageComponent)));
                ulong? handlerId = null;
                while (queue.Count > 0 && handlerId is null)
                {
                    var (componentId, componentType) = queue.Dequeue();
                    var range = (ArrayRange<RenderTreeFrame>)getFrames.Invoke(renderer, [componentId])!;
                    var frames = range.Array;
                    var skipInputs = componentType.Name.StartsWith("Input", StringComparison.Ordinal);

                    for (var index = 0; index < range.Count; index++)
                    {
                        var frame = frames[index];
                        if (frame.FrameType == RenderTreeFrameType.Component)
                        {
                            if (frame.ComponentId != 0 && visited.Add(frame.ComponentId))
                            {
                                queue.Enqueue((frame.ComponentId, frame.ComponentType));
                            }

                            continue;
                        }

                        if (skipInputs
                            || frame.FrameType != RenderTreeFrameType.Element
                            || frame.ElementName != "input")
                        {
                            continue;
                        }

                        string? elementPlaceholder = null;
                        ulong? elementHandlerId = null;
                        for (var attributeIndex = index + 1;
                            attributeIndex < range.Count
                            && frames[attributeIndex].FrameType == RenderTreeFrameType.Attribute;
                            attributeIndex++)
                        {
                            var attribute = frames[attributeIndex];
                            if (attribute.AttributeName == "placeholder")
                            {
                                elementPlaceholder = attribute.AttributeValue?.ToString();
                            }
                            else if (attribute.AttributeName == "oninput")
                            {
                                elementHandlerId = attribute.AttributeEventHandlerId;
                            }
                        }

                        if (elementPlaceholder == placeholder)
                        {
                            handlerId = elementHandlerId;
                            break;
                        }
                    }
                }

                Assert.True(handlerId is not null,
                    $"No plain <input> with placeholder '{placeholder}' and an oninput handler was rendered by the page.");
                await renderer.DispatchEventAsync(
                    handlerId!.Value, null, new ChangeEventArgs { Value = value });
            });

        public IReadOnlyList<int> AvailableSkillIdsForRow(int index)
        {
            var method = typeof(EmployerJobsPageComponent).GetMethod(
                "AvailableSkillsForRow", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            return ((System.Collections.IEnumerable)method.Invoke(Page, [index])!)
                .Cast<SkillOptionDto>()
                .Select(skill => skill.Id)
                .ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)renderer).DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class PageActivator : IComponentActivator
    {
        public EmployerJobsPageComponent Page { get; private set; } = null!;

        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is EmployerJobsPageComponent page)
            {
                Page = page;
            }

            return component;
        }
    }

    private sealed class PageRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator,
            IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);
    }

    private sealed class PageNavigation : NavigationManager
    {
        public PageNavigation() => Initialize("http://localhost/", "http://localhost/employer/jobs");

        protected override void NavigateToCore(string uri, bool forceLoad) =>
            throw new InvalidOperationException("Rendering must not navigate.");
    }
}
