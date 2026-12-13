using System.Reflection;
using System.Security.Claims;
using hotjob.Components.Pages.Employer;
using hotjob.DTOs.Employer;
using hotjob.DTOs.Job;
using hotjob.Models.Application;
using hotjob.Models.Job;
using hotjob.Services.Authentication;
using hotjob.Services.Common;
using hotjob.Services.Employer;
using hotjob.Services.Job;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace hotjob.Tests.EmployerTests;

/// <summary>
/// Renders the real employer Interviews page against fake services and checks
/// the interview time boundary: pickers/displays speak Vietnam wall-clock time
/// (UTC+7) while the service boundary receives stored UTC instants.
/// </summary>
public sealed class EmployerInterviewsPageTests
{
    // 09:00 in Vietnam is 02:00Z on the same day.
    private static readonly DateTime StoredUtc = new(2026, 12, 5, 2, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DisplayAndEditPrefill_UseVietnamWallClock()
    {
        await using var ui = await InterviewsPage.CreateAsync();
        await ui.InvokeAsync("SelectAsync", 7);

        var html = await ui.HtmlAsync();

        // 02:00Z stored is 09:00 in Vietnam; the date line keeps its existing
        // culture-sensitive format, so assert on the time and zone label.
        Assert.Contains("09:00", html);
        Assert.Contains("Vietnam time (UTC+7)", html);
        Assert.Contains("Date &amp; time (Vietnam time, UTC+7, future)", html);

        await ui.InvokeAsync("StartEditInterview", ui.Interviews.Stored);

        var editForm = ui.EditForm;
        Assert.Equal(new DateTime(2026, 12, 5, 9, 0, 0), editForm.InterviewDate);
        Assert.Equal(DateTimeKind.Unspecified, editForm.InterviewDate!.Value.Kind);
    }

    [Fact]
    public async Task SaveEdit_ConvertsVietnamWallClockToStoredUtc()
    {
        await using var ui = await InterviewsPage.CreateAsync();
        await ui.InvokeAsync("SelectAsync", 7);
        await ui.InvokeAsync("StartEditInterview", ui.Interviews.Stored);
        ui.EditForm.InterviewDate = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Unspecified);

        await ui.InvokeAsync("SaveInterviewAsync");

        var sent = ui.Interviews.Updated;
        Assert.NotNull(sent);
        Assert.Equal(new DateTime(2026, 12, 6, 3, 0, 0, DateTimeKind.Utc), sent!.InterviewDate);
        Assert.Equal(DateTimeKind.Utc, sent.InterviewDate!.Value.Kind);
    }

    [Fact]
    public async Task Schedule_ConvertsVietnamWallClockToStoredUtcAndKeepsFormWallClock()
    {
        await using var ui = await InterviewsPage.CreateAsync();
        await ui.InvokeAsync("SelectAsync", 7);
        ui.ScheduleForm.InterviewDate = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Unspecified);
        ui.ScheduleForm.InterviewType = InterviewType.Online;

        await ui.InvokeAsync("ScheduleAsync");

        var sent = ui.Interviews.Created;
        Assert.NotNull(sent);
        Assert.Equal(new DateTime(2026, 12, 7, 2, 0, 0, DateTimeKind.Utc), sent!.InterviewDate);
        Assert.Equal(DateTimeKind.Utc, sent.InterviewDate.Kind);
        // The form keeps the Vietnam wall-clock reading so a retry/redisplay stays in the picker's terms.
        Assert.Equal(new DateTime(2026, 12, 7, 9, 0, 0), ui.ScheduleForm.InterviewDate);
        Assert.Equal(DateTimeKind.Unspecified, ui.ScheduleForm.InterviewDate.Kind);
    }

    private sealed class InterviewsPage(
        ServiceProvider services,
        PageRenderer renderer,
        HtmlRootComponent root,
        PageActivator activator,
        RecordingInterviews interviews) : IAsyncDisposable
    {
        public RecordingInterviews Interviews => interviews;
        private Interviews Page => activator.Page!;

        public CreateInterviewRequest ScheduleForm =>
            (CreateInterviewRequest)typeof(Interviews)
                .GetField("interviewForm", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Page)!;

        public UpdateInterviewRequest EditForm =>
            (UpdateInterviewRequest)typeof(Interviews)
                .GetField("editInterviewForm", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Page)!;

        public static async Task<InterviewsPage> CreateAsync()
        {
            var session = new AuthSession();
            session.SetTokens(new AuthTokens(
                "test-access", DateTime.UtcNow.AddHours(1), "", DateTime.UtcNow,
                "employer-1", "hr@example.com", ["Employer"]));

            var interviews = new RecordingInterviews();
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddAuthorizationCore();
            collection.AddCascadingAuthenticationState();
            collection.AddSingleton(session);
            collection.AddSingleton<hotjob.Services.Authentication.CvDownloadTicketService>(new hotjob.Services.Authentication.CvDownloadTicketService(Microsoft.Extensions.Options.Options.Create(new hotjob.Services.Authentication.JwtOptions { SecretKey = "test-secret-key-at-least-32-chars-long", Issuer = "HotJobTest", Audience = "HotJobTestClient" }), TimeProvider.System));
            collection.AddSingleton<AuthenticationStateProvider>(new TestAuthProvider());
            collection.AddSingleton<IApplicantService>(new FakeApplicants());
            collection.AddSingleton<IInterviewService>(interviews);
            collection.AddSingleton<INotificationService>(new FakeNotifications());
            collection.AddSingleton<IJobService>(new FakeJobs());
            collection.AddSingleton<CircuitDbGate>();
            var activator = new PageActivator();
            collection.AddSingleton<IComponentActivator>(activator);
            var services = collection.BuildServiceProvider();
            var renderer = new PageRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var root = await renderer.Dispatcher.InvokeAsync(
                () => renderer.BeginRenderingComponent(typeof(Interviews), ParameterView.Empty));
            var page = new InterviewsPage(services, renderer, root, activator, interviews);
            await page.SettleAsync();
            return page;
        }

        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        public async Task InvokeAsync(string name, params object?[]? args)
        {
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var method = typeof(Interviews)
                    .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                if (method.Invoke(Page, args) is Task task)
                    await task;
                typeof(ComponentBase)
                    .GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(Page, null);
            });
            await SettleAsync();
        }

        public Task SettleAsync() => root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)renderer).DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class PageActivator : IComponentActivator
    {
        public Interviews? Page { get; private set; }

        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is Interviews page)
                Page = page;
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

    private sealed class TestAuthProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "employer-1"),
                new Claim(ClaimTypes.Role, "Employer")
            ], "test");
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }

    private sealed class RecordingInterviews : IInterviewService
    {
        public InterviewResponse Stored { get; } = new(
            11, 7, 1, StoredUtc, "Room 1", InterviewType.Online, null, InterviewStatus.Scheduled);

        public CreateInterviewRequest? Created { get; private set; }
        public UpdateInterviewRequest? Updated { get; private set; }

        public Task<ServiceResult<InterviewResponse>> CreateAsync(
            string? userId, int applicationId, CreateInterviewRequest request,
            CancellationToken cancellationToken = default)
        {
            Created = request;
            return Task.FromResult(ServiceResult<InterviewResponse>.Ok(
                Stored with { InterviewDate = request.InterviewDate }));
        }

        public Task<ServiceResult<IReadOnlyList<InterviewResponse>>> ListAsync(
            string? userId, int applicationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<IReadOnlyList<InterviewResponse>>.Ok([Stored]));

        public Task<ServiceResult<InterviewResponse>> UpdateAsync(
            string? userId, int interviewId, UpdateInterviewRequest request,
            CancellationToken cancellationToken = default)
        {
            Updated = request;
            return Task.FromResult(ServiceResult<InterviewResponse>.Ok(
                Stored with { InterviewDate = request.InterviewDate ?? Stored.InterviewDate }));
        }

        public Task<ServiceResult<InterviewResponse>> CancelAsync(
            string? userId, int interviewId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<InterviewResponse>.Ok(
                Stored with { Status = InterviewStatus.Cancelled }));
    }

    private sealed class FakeApplicants : IApplicantService
    {
        private static readonly DateTime AppliedAt = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

        public Task<ServiceResult<PagedResult<ApplicantListItemResponse>>> ListAsync(
            string? userId, ApplicantListQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<PagedResult<ApplicantListItemResponse>>.Ok(new PagedResult<ApplicantListItemResponse>
            {
                Items =
                [
                    new ApplicantListItemResponse(7, 3, "Backend Engineer", 5, "Cand One",
                        "cand@example.com", 9, "CV", ApplicationStatus.Shortlisted, AppliedAt)
                ],
                Page = 1,
                PageSize = 15,
                TotalCount = 1,
                TotalPages = 1
            }));

        public Task<ServiceResult<ApplicantDetailResponse>> GetDetailAsync(
            string? userId, int applicationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<ApplicantDetailResponse>.Ok(new ApplicantDetailResponse
            {
                ApplicationId = 7,
                JobPostingId = 3,
                JobTitle = "Backend Engineer",
                CandidateId = 5,
                CandidateFullName = "Cand One",
                CandidateEmail = "cand@example.com",
                ResumeId = 9,
                CurrentStatus = ApplicationStatus.Shortlisted,
                AppliedAt = AppliedAt,
                Resume = new ResumeDetailDto { Id = 9, Title = "CV" }
            }));

        public Task<ServiceResult<ApplicantDetailResponse>> UpdateStatusAsync(
            string? userId, int applicationId, UpdateStatusRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<ApplicantDetailResponse>.Fail(
                ServiceErrorType.Validation, "unused"));
    }

    private sealed class FakeNotifications : INotificationService
    {
        public Task<ServiceResult<NotificationResponse>> NotifyAsync(
            string? userId, int applicationId, SendNotificationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<NotificationResponse>.Fail(
                ServiceErrorType.Validation, "unused"));
    }

    private sealed class FakeJobs : IJobService
    {
        private static ServiceResult<T> Unused<T>() =>
            ServiceResult<T>.Fail(ServiceErrorType.Validation, "unused");

        public Task<ServiceResult<PagedResponse<JobListItemResponse>>> ListAsync(
            string userId, JobStatus? status, string? search, int page, int pageSize,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceResult<PagedResponse<JobListItemResponse>>.Ok(
                new PagedResponse<JobListItemResponse>()));

        public Task<ServiceResult<JobDetailResponse>> CreateAsync(
            string userId, CreateJobRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDetailResponse>());

        public Task<ServiceResult<JobDetailResponse>> UpdateAsync(
            string userId, int id, UpdateJobRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDetailResponse>());

        public Task<ServiceResult<JobDeleteResponse>> DeleteOrCloseAsync(
            string userId, int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDeleteResponse>());

        public Task<ServiceResult<JobDetailResponse>> AssignCategoriesAsync(
            string userId, int id, AssignCategoriesRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDetailResponse>());

        public Task<ServiceResult<JobDetailResponse>> AssignSkillsAsync(
            string userId, int id, AssignSkillsRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDetailResponse>());

        public Task<ServiceResult<IReadOnlyDictionary<JobStatus, int>>> GetStatusCountsAsync(
            string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<IReadOnlyDictionary<JobStatus, int>>());

        public Task<ServiceResult<JobDetailResponse>> GetAsync(
            string userId, int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDetailResponse>());

        public Task<ServiceResult<PagedResponse<PublicJobListItemResponse>>> BrowsePublishedAsync(
            string? keyword, string? city, string? skill, int? companyId, JobType? jobType,
            int? categoryId, decimal? salaryMin, decimal? salaryMax, int page, int pageSize,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<PagedResponse<PublicJobListItemResponse>>());

        public Task<ServiceResult<IReadOnlyList<JobCategoryDto>>> GetCategoriesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<IReadOnlyList<JobCategoryDto>>());

        public Task<ServiceResult<PagedResponse<SkillMatchJobListItemDto>>> GetJobsMatchingResumeAsync(
            string userId, int resumeId, string? city, JobType? jobType, int minSkillMatches,
            int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<PagedResponse<SkillMatchJobListItemDto>>());

        public Task<ServiceResult<JobDetailResponse>> GetPublishedAsync(
            int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<JobDetailResponse>());

        public Task<ServiceResult<PagedResponse<SavedJobDto>>> GetSavedJobsAsync(
            string? userId, int page, int pageSize, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<PagedResponse<SavedJobDto>>());

        public Task<ServiceResult<bool>> IsSavedAsync(
            string? userId, int jobId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<bool>());

        public Task<ServiceResult<bool>> SaveJobAsync(
            string? userId, int jobId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<bool>());

        public Task<ServiceResult<bool>> UnsaveJobAsync(
            string? userId, int jobId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Unused<bool>());
    }
}
