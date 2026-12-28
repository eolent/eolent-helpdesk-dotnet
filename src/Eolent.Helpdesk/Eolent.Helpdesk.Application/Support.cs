using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Eolent.Kernel.Errors;

namespace Eolent.Helpdesk.Application;

/// <summary>The codes of the errors of the module (declared in <c>module.json</c> and the i18n files).</summary>
public static class HelpdeskErrors
{
    /// <summary>The ticket cannot move to that status (PRD T2): 422.</summary>
    public const string TicketStatusInvalid = "Helpdesk.Tickets.StatusInvalid";

    /// <summary>The ticket is closed and takes no more changes (PRD T2, T7): 409.</summary>
    public const string TicketClosed = "Helpdesk.Tickets.Closed";

    /// <summary>A message arrived after the composer was opened (PRD AS5): 409, read it first.</summary>
    public const string MessageCollision = "Helpdesk.Messages.Collision";

    /// <summary>An option value of a list is unknown or inactive: 400.</summary>
    public const string OptionUnknown = "Helpdesk.Options.Unknown";

    /// <summary>An option code is already taken in its list (PRD OL1): 409.</summary>
    public const string OptionCodeTaken = "Helpdesk.Options.CodeTaken";

    /// <summary>The codes of a fixed list (the six statuses) cannot be added or switched off (PRD T3): 422.</summary>
    public const string OptionFixed = "Helpdesk.Options.Fixed";

    /// <summary>Someone else changed the same data at the same moment (PRD X3): 409, repeat the request.</summary>
    public const string Conflict = "Helpdesk.Request.Conflict";

    /// <summary>Two tickets of different requesters cannot be merged (PRD T6): 422.</summary>
    public const string MergeRequesterDiffers = "Helpdesk.Merge.RequesterDiffers";

    /// <summary>A ticket already has the most links (PRD T5): 422.</summary>
    public const string LinksLimit = "Helpdesk.Links.Limit";

    /// <summary>A ticket already has the most tags (PRD T4): 422.</summary>
    public const string TagsLimit = "Helpdesk.Tags.Limit";

    /// <summary>Time is logged by a user, not by an agent or a host (PRD TE1): 422.</summary>
    public const string TimeUserOnly = "Helpdesk.Time.UserOnly";

    /// <summary>The entry is another person's and the caller does not hold <c>Helpdesk.Time.Manage</c> (PRD TE1): 403.</summary>
    public const string TimeNotOwn = "Helpdesk.Time.NotOwn";

    /// <summary>The ticket was never asked for a rating: ratings are off, or it has not been solved (PRD SA1): 409.</summary>
    public const string RatingNotRequested = "Helpdesk.Rating.NotRequested";

    /// <summary>An article's slug is already used in its language (PRD KB1): 409.</summary>
    public const string ArticleSlugTaken = "Helpdesk.Articles.SlugTaken";

    /// <summary>An article is more open than its category allows (PRD KB1): 422.</summary>
    public const string ArticleVisibilityTooOpen = "Helpdesk.Articles.VisibilityTooOpen";

    /// <summary>An article without a text cannot be published (PRD KB1): 422.</summary>
    public const string ArticleNoBody = "Helpdesk.Articles.NoBody";

    /// <summary>The assignee is not an active user (PRD T4): 400.</summary>
    public const string AssigneeInvalid = "Helpdesk.Assignee.Invalid";
}

/// <summary>Small helpers for text that comes from a client.</summary>
public static class HelpdeskText
{
    /// <summary>Trims a text; an empty one is null.</summary>
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// A JSON Merge Patch of text properties (RFC 7396): an absent property is left alone, <c>null</c> clears it, text sets it; any other type is a validation error naming the property.
/// </summary>
public sealed class MergePatch
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

    private MergePatch()
    {
    }

    /// <summary>Reads the named text properties of a JSON object.</summary>
    public static MergePatch Read(JsonElement body, IReadOnlyCollection<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var patch = new MergePatch();
        var problems = new List<ValidationItem>();
        foreach (var name in names)
        {
            if (!body.TryGetProperty(name, out var value))
            {
                continue;
            }

            switch (value.ValueKind)
            {
                case JsonValueKind.Null:
                    patch._values[name] = null;
                    break;
                case JsonValueKind.String:
                    patch._values[name] = value.GetString();
                    break;
                default:
                    problems.Add(ValidationItem.Invalid(name));
                    break;
            }
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        return patch;
    }

    /// <summary>Whether the patch names the property.</summary>
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>The value of the property in the patch, or <paramref name="current"/> when it is not named.</summary>
    public string? Apply(string name, string? current) => _values.TryGetValue(name, out var value) ? value : current;

    /// <summary>Formats a date as the cursors do.</summary>
    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}
