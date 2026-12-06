using System.Globalization;
using hotjob.Models;
using hotjob.Models.Application;
using hotjob.Services.Common;

namespace hotjob.Services.Notifications;

/// <summary>Bounds generated notification text; manual/admin input is validated, not truncated.</summary>
internal static class NotificationText
{
    private const int TitleLimit = 200;
    private const int ContentLimit = 2000;
    private const string FullDetails = "Full interview details are available in Applications.";
    private const string NotesPrefix = " Notes: ";
    private const string LocationPrefix = " Location: ";

    public static string Title(string text) => Shorten(text, TitleLimit);

    public static string Content(string text) => Clamp(text, ContentLimit);

    public static string InterviewContent(string kind, string jobTitle, Interview interview)
    {
        var when = VietnamTime.ToVietnam(interview.InterviewDate)
            .ToString("yyyy-MM-dd HH:mm 'Vietnam time (UTC+7)'", CultureInfo.InvariantCulture);
        var type = interview.InterviewType?.ToString() ?? "Unspecified";
        var verb = kind == NotificationKinds.InterviewUpdated ? "updated to" : "scheduled at";
        var prefix = $"Round {interview.Round}: interview for \"";
        var suffix = $"\" {verb} {when}. Status: {interview.Status}. Type: {type}.";
        var notes = interview.Notes?.Trim() ?? "";
        var location = interview.LocationOrLink?.Trim() ?? "";
        var fullLocation = location.Length == 0 ? "" : LocationPrefix + location + ".";

        // Complete stored text always wins when it fits.
        var complete = prefix + jobTitle + suffix
            + (notes.Length == 0 ? "" : NotesPrefix + notes + ".")
            + fullLocation;
        if (complete.Length <= ContentLimit)
            return Content(complete);

        // Reduce optional notes before touching the job label or location.
        var notesRoom = ContentLimit - prefix.Length - jobTitle.Length - suffix.Length
            - NotesPrefix.Length - 1 - fullLocation.Length;
        if (notes.Length > 0 && notesRoom > 0)
            return Content(prefix + jobTitle + suffix + NotesPrefix
                + Shorten(notes, notesRoom) + "." + fullLocation);

        // Keep the full location by shortening the label before previewing it.
        var labelRoom = ContentLimit - prefix.Length - suffix.Length - fullLocation.Length;
        if (labelRoom > 0)
            return Content(prefix + Shorten(jobTitle, labelRoom) + suffix + fullLocation);

        // Location alone is too large: reserve the exact full-details sentence.
        var details = " " + FullDetails;
        var previewBudget = ContentLimit - prefix.Length - suffix.Length
            - LocationPrefix.Length - 1 - details.Length;
        var label = Shorten(jobTitle, Math.Max(0, previewBudget - 1));
        var previewRoom = previewBudget - label.Length;
        var preview = previewRoom > 0 ? Clamp(location, previewRoom) + "…" : "";
        return Content(prefix + label + suffix + LocationPrefix + preview + details);
    }

    private static string Shorten(string? value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max
            ? value ?? string.Empty
            : Clamp(value, max - 1) + "…";

    // Drop one code unit when a surrogate pair would straddle the limit.
    private static string Clamp(string text, int max)
    {
        if (text.Length <= max)
            return text;
        if (max <= 0)
            return string.Empty;

        var cut = max;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;

        return text[..cut];
    }
}
