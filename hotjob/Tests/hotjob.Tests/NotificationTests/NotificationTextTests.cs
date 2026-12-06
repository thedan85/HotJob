using hotjob.DTOs.Common;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Services.Notifications;

namespace hotjob.Tests.NotificationTests;

/// <summary>Bounded generated text and normalized validation used by notification producers.</summary>
public sealed class NotificationTextTests
{
    [Fact]
    public void Interview_ContainsRequiredDetailsInVietnamTime()
    {
        var interview = new Interview
        {
            Round = 3,
            InterviewDate = new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Utc),
            LocationOrLink = "https://example.test/room",
            InterviewType = InterviewType.Online,
            Notes = "Bring portfolio",
            Status = InterviewStatus.Scheduled
        };

        var content = NotificationText.InterviewContent(
            NotificationKinds.InterviewUpdated, "Senior Engineer", interview);

        Assert.Contains("Round 3", content);
        Assert.Contains("Senior Engineer", content);
        Assert.Contains("2026-11-30 16:30 Vietnam time (UTC+7)", content);
        Assert.Contains("Online", content);
        Assert.Contains("Scheduled", content);
        Assert.Contains("https://example.test/room", content);
        Assert.Contains("Bring portfolio", content);
    }

    [Fact]
    public void Interview_MaximumFieldsHaveBoundedPreview()
    {
        var jobTitle = new string('J', 200);
        var interview = new Interview
        {
            Round = 100,
            InterviewDate = new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Utc),
            LocationOrLink = new string('L', 2048),
            InterviewType = InterviewType.Onsite,
            Notes = new string('n', 2000),
            Status = InterviewStatus.Scheduled
        };

        var content = NotificationText.InterviewContent(
            NotificationKinds.InterviewUpdated, jobTitle, interview);

        Assert.InRange(content.Length, 1, 2000);
        Assert.Contains("Full interview details are available in Applications.", content);
        Assert.Contains("Round 100", content);
        Assert.Contains("2026-11-30 16:30 Vietnam time (UTC+7)", content);
        Assert.Contains("Onsite", content);
        Assert.Contains("Scheduled", content);
        Assert.Equal(new string('L', 2048), interview.LocationOrLink);
        Assert.Equal(new string('n', 2000), interview.Notes);
        Assert.Equal(200, jobTitle.Length);
    }

    [Fact]
    public void Interview_RoomyContentKeepsFullJobTitleAndNotes()
    {
        var jobTitle = new string('J', 200);
        var notes = new string('n', 1000);
        var interview = new Interview
        {
            Round = 3,
            InterviewDate = new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Utc),
            InterviewType = InterviewType.Online,
            Notes = notes,
            Status = InterviewStatus.Scheduled
        };

        var content = NotificationText.InterviewContent(
            NotificationKinds.InterviewUpdated, jobTitle, interview);

        Assert.Contains(jobTitle, content);
        Assert.Contains(notes, content);
        Assert.DoesNotContain("…", content);
        Assert.Equal(notes, interview.Notes);
    }

    [Fact]
    public void Interview_NotesYieldToNearBoundaryLocation()
    {
        var location = new string('L', 1750);
        var interview = new Interview
        {
            Round = 3,
            InterviewDate = new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Utc),
            LocationOrLink = location,
            InterviewType = InterviewType.Online,
            Notes = new string('n', 200),
            Status = InterviewStatus.Scheduled
        };

        var content = NotificationText.InterviewContent(
            NotificationKinds.InterviewUpdated, "Engineer", interview);

        Assert.Contains(location, content);
        Assert.InRange(content.Length, 1, 2000);
        Assert.Equal(location, interview.LocationOrLink);
    }

    [Fact]
    public void Interview_LabelShortensBeforeLocationPreview()
    {
        var jobTitle = new string('J', 200);
        var location = new string('L', 1820);
        var interview = new Interview
        {
            Round = 3,
            InterviewDate = new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Utc),
            LocationOrLink = location,
            InterviewType = InterviewType.Online,
            Status = InterviewStatus.Scheduled
        };

        var content = NotificationText.InterviewContent(
            NotificationKinds.InterviewUpdated, jobTitle, interview);

        Assert.Contains(location, content);
        Assert.DoesNotContain(jobTitle, content);
        Assert.DoesNotContain("Full interview details are available in Applications.", content);
        Assert.InRange(content.Length, 1, 2000);
    }

    [Fact]
    public void GeneratedText_DoesNotSplitSurrogatePairs()
    {
        var title = NotificationText.Title(new string('a', 199) + "😀");
        var content = NotificationText.Content(new string('a', 1999) + "😀");

        Assert.False(HasIsolatedSurrogate(title));
        Assert.False(HasIsolatedSurrogate(content));
    }

    [Fact]
    public void Title_ShowsEllipsisOnlyWhenItShortens()
    {
        var exact = new string('x', 200);
        var shortened = NotificationText.Title(new string('x', 250));

        Assert.Equal(exact, NotificationText.Title(exact));
        Assert.InRange(shortened.Length, 1, 200);
        Assert.EndsWith("…", shortened);
        Assert.Equal(new string('x', 199) + "…", shortened);
    }

    [Fact]
    public void Title_DoesNotSplitSurrogatePairsWhenShortening()
    {
        var title = NotificationText.Title(new string('a', 198) + "😀" + new string('b', 10));

        Assert.InRange(title.Length, 1, 200);
        Assert.False(HasIsolatedSurrogate(title));
    }

    [Fact]
    public void TitlesAndLegacyKind_AreBoundedAndStable()
    {
        Assert.Equal("JobAlert", NotificationKinds.JobAlert);
        Assert.Equal(200, NotificationText.Title(new string('x', 250)).Length);
        Assert.Equal(2000, NotificationText.Content(new string('x', 2500)).Length);
    }

    [Fact]
    public void AllKindConstants_MatchSpecNames()
    {
        Assert.Equal("ApplicationSubmitted", NotificationKinds.ApplicationSubmitted);
        Assert.Equal("ApplicationStatusChanged", NotificationKinds.ApplicationStatusChanged);
        Assert.Equal("InterviewScheduled", NotificationKinds.InterviewScheduled);
        Assert.Equal("InterviewUpdated", NotificationKinds.InterviewUpdated);
        Assert.Equal("InterviewCancelled", NotificationKinds.InterviewCancelled);
        Assert.Equal("EmployerMessage", NotificationKinds.EmployerMessage);
        Assert.Equal("CompanyApproved", NotificationKinds.CompanyApproved);
        Assert.Equal("CompanyRejected", NotificationKinds.CompanyRejected);
        Assert.Equal("CompanySuspended", NotificationKinds.CompanySuspended);
        Assert.Equal("CompanyReactivated", NotificationKinds.CompanyReactivated);
        Assert.Equal("MembershipApproved", NotificationKinds.MembershipApproved);
        Assert.Equal("MembershipRejected", NotificationKinds.MembershipRejected);
        Assert.Equal("AdminBroadcast", NotificationKinds.AdminBroadcast);
    }

    [Fact]
    public void TrimmedMaxLength_ValidatesNormalizedLength()
    {
        var attribute = new TrimmedMaxLengthAttribute(200);
        Assert.True(attribute.IsValid(new string('a', 200) + " "));
        Assert.False(attribute.IsValid(" " + new string('a', 201) + " "));
        Assert.True(attribute.IsValid(null));

        var body = new TrimmedMaxLengthAttribute(2000);
        Assert.True(body.IsValid(new string('a', 2000) + " "));
        Assert.False(body.IsValid(" " + new string('a', 2001) + " "));

        var holder = new TextHolder { Title = new string('a', 200) + " " };
        Assert.True(attribute.IsValid(holder.Title));
        Assert.Equal(new string('a', 200) + " ", holder.Title);
    }

    private static bool HasIsolatedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsHighSurrogate(text[i]) || char.IsLowSurrogate(text[i]))
                return true;
        }

        return false;
    }

    private sealed class TextHolder
    {
        public string Title { get; set; } = default!;
    }
}
