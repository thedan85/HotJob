using System.Text.RegularExpressions;

namespace hotjob.Tests;

/// <summary>
/// Markup contracts for cross-role UI fixes: failed loads must be recoverable,
/// errors must be visible, and destructive/terminal states must explain themselves.
/// </summary>
public sealed class UiRecoveryAndStateTests
{
    [Theory]
    [InlineData("hotjob/Components/Pages/Jobs.razor")]
    [InlineData("hotjob/Components/Pages/MyApplications.razor")]
    [InlineData("hotjob/Components/Pages/Employer/Jobs.razor")]
    [InlineData("hotjob/Components/Pages/Employer/Candidates.razor")]
    [InlineData("hotjob/Components/Pages/Employer/Interviews.razor")]
    [InlineData("hotjob/Components/Pages/Employer/Billing.razor")]
    public void LoadError_OffersInPageRetry(string file)
    {
        var source = Source(file);
        var at = source.IndexOf("@loadError", StringComparison.Ordinal);
        Assert.True(at > 0, $"{file}: no load error rendered.");
        Assert.Contains("role=\"alert\"", source[Math.Max(0, at - 150)..at]);

        var window = source[at..Math.Min(source.Length, at + 700)];
        Assert.Contains("Try again", window);
        Assert.Contains("LoadAsync", window);
    }

    [Theory]
    [InlineData("AdminApplications.razor")]
    [InlineData("AdminCompanies.razor")]
    [InlineData("AdminEmployers.razor")]
    [InlineData("AdminJobs.razor")]
    [InlineData("AdminReviews.razor")]
    [InlineData("AdminAuditLogs.razor")]
    [InlineData("AdminAccounts.razor")]
    public void FilteredAdminLists_ShowLoadingState(string file)
    {
        var source = Source($"hotjob/Components/Pages/Admin/{file}");
        var at = source.IndexOf("private async Task LoadAsync", StringComparison.Ordinal);
        Assert.True(at > 0, $"{file}: no LoadAsync found.");

        var beforeFetch = source[at..source.IndexOf("try", at)];
        Assert.Contains("isLoading = true;", beforeFetch);
    }

    [Theory]
    [InlineData("AdminApplications.razor")]
    [InlineData("AdminCategories.razor")]
    [InlineData("AdminPayments.razor")]
    [InlineData("AdminPlans.razor")]
    [InlineData("AdminReports.razor")]
    [InlineData("AdminSkills.razor")]
    [InlineData("AdminUserDetail.razor")]
    [InlineData("AdminCompanyDetail.razor")]
    [InlineData("AdminApplicationDetail.razor")]
    public void WideAdminTables_AreKeyboardFocusable(string file)
    {
        var source = Source($"hotjob/Components/Pages/Admin/{file}");
        var regions = Regex.Matches(source, "<div class=\"admin-table-region\"[^>]*>");
        Assert.NotEmpty(regions);
        foreach (Match region in regions)
        {
            Assert.Contains("role=\"region\"", region.Value);
            Assert.Contains("tabindex=\"0\"", region.Value);
        }
    }

    [Fact]
    public void Profile_RendersCvLoadFailure()
    {
        var source = Source("hotjob/Components/Pages/Profile.razor");
        var markup = source[..source.IndexOf("@code", StringComparison.Ordinal)];
        Assert.Contains("@cvError", markup);
    }

    [Fact]
    public void Registration_ConsentLinksAreNotDeadEnds()
    {
        var source = Source("hotjob/Components/Pages/RegisterPage/RegisterPage.razor");
        var at = source.IndexOf("I agree to the", StringComparison.Ordinal);
        Assert.True(at > 0);
        var consent = source[at..(at + 300)];
        Assert.DoesNotContain("href=\"/\"", consent);
    }

    [Fact]
    public void VerificationResend_DoesNotClaimDelivery()
    {
        var source = Source("hotjob/Components/Pages/LoginPage.razor");
        var at = source.IndexOf("@if (verificationRequested)", StringComparison.Ordinal);
        Assert.True(at > 0);
        var notice = source[at..(at + 600)];
        Assert.DoesNotContain("verification-alert--success", notice);
        Assert.Contains("VerificationResendService.Notice", notice);
    }

    [Fact]
    public void TerminalApplication_HidesInterviewScheduling()
    {
        var source = Source("hotjob/Components/Pages/Employer/Interviews.razor");
        var schedule = source.IndexOf("<summary>Schedule an interview</summary>", StringComparison.Ordinal);
        Assert.True(schedule > 0);
        var before = source[..schedule];
        Assert.Contains("selected.CurrentStatus is ApplicationStatus.Pending or ApplicationStatus.Viewed or ApplicationStatus.Shortlisted or ApplicationStatus.Interviewing", before);
    }

    [Fact]
    public void EmployerBusyHandlers_AlwaysReleaseBusyFlag()
    {
        foreach (var file in new[] { "Employer/Jobs.razor", "Employer/Interviews.razor", "Employer/Company.razor" })
        {
            var source = Source($"hotjob/Components/Pages/{file}");
            foreach (var method in new[] { "SaveAsync", "AdvanceStatusAsync", "ScheduleAsync", "SaveInterviewAsync", "RemoveMemberAsync", "TransferOwnershipAsync" })
            {
                var at = source.IndexOf($"private async Task {method}(", StringComparison.Ordinal);
                if (at < 0) continue;
                var end = source.IndexOf("\n    private ", at + 10);
                var body = source[at..(end < 0 ? source.Length : end)];
                Assert.Contains("isActing = false;", body.Replace("isSaving = false;", "isActing = false;"));
                Assert.Contains("finally", body);
            }
        }
    }

    [Fact]
    public void AdminAccountDisable_AsksForConfirmation()
    {
        var source = Source("hotjob/Components/Pages/Admin/AdminAccounts.razor");
        Assert.Contains("<ConfirmDialog", source);
        Assert.Contains("pendingDisableUserId", source);
    }

    [Fact]
    public void BroadcastCompanyPicker_CanSearchBeyondFirstPage()
    {
        var source = Source("hotjob/Components/Pages/Admin/AdminNotifications.razor");
        Assert.Contains("companySearch", source);
        Assert.Contains("ListAsync(1, 100, companySearch", source);
    }

    private static string Source(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "hotjob.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }
}
