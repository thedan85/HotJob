using System.Globalization;
using hotjob.Models;
using hotjob.Models.Application;

namespace hotjob.Services.Notifications;

/// <summary>Bounds generated notification text; manual/admin input is validated, not truncated.</summary>
internal static class NotificationText
{
    private const int TitleLimit = 200;
    private const int ContentLimit = 2000;
    private const string FullDetails = "Full interview details are available in Applications.";

    public static string Title(string text) => Clamp(text, TitleLimit);

    public static string Content(string text) => Clamp(text, ContentLimit);

    public static string InterviewContent(string kind, string jobTitle, Interview interview)
    {
        var when = interview.InterviewDate.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var type = interview.InterviewType?.ToString() ?? "Unspecified";
        var verb = kind == NotificationKinds.InterviewUpdated ? "updated to" : "scheduled at";
        var core = $"Round {interview.Round}: interview for \"{Shorten(jobTitle, 80)}\" {verb} {when}. Status: {interview.Status}. Type: {type}.";

        var text = Clamp(core, TitleLimit);
        var room = ContentLimit - text.Length;

        var notes = Shorten(interview.Notes?.Trim(), 200);
        if (notes.Length > 0)
        {
            var segment = " Notes: " + notes + ".";
            if (segment.Length <= room)
            {
                text += segment;
                room -= segment.Length;
            }
        }

        var location = interview.LocationOrLink?.Trim();
        if (!string.IsNullOrEmpty(location))
        {
            const string prefix = " Location: ";
            var suffix = " " + FullDetails;
            if (prefix.Length + location.Length + 1 <= room)
            {
                text += prefix + location + ".";
            }
            else
            {
                var previewRoom = room - prefix.Length - suffix.Length - 1;
                if (previewRoom > 0)
                    text += prefix + Clamp(location, previewRoom) + "…" + suffix;
                else if (room >= FullDetails.Length + 1)
                    text += suffix;
            }
        }

        return Content(text);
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

        var cut = max;
        if (char.IsHighSurrogate(text[cut - 1]))
            cut--;

        return text[..cut];
    }
}
