using System;
using System.Collections.Generic;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>Who may read an article (PRD KB1, KB2). The order is the openness: <c>internal</c> is the least open, <c>public</c> the most.</summary>
public static class ArticleVisibilities
{
    /// <summary>Only people who read tickets.</summary>
    public const string Internal = "internal";

    /// <summary>Signed-in requesters and every support user.</summary>
    public const string SignedIn = "signedIn";

    /// <summary>Everyone.</summary>
    public const string Public = "public";

    /// <summary>The codes, least open first.</summary>
    public static readonly IReadOnlyList<string> All = [Internal, SignedIn, Public];

    /// <summary>How open a visibility is: 0 for <c>internal</c>, 2 for <c>public</c>; -1 for a code that is none of them.</summary>
    public static int Rank(string? visibility) => visibility switch
    {
        Internal => 0,
        SignedIn => 1,
        Public => 2,
        _ => -1,
    };
}

/// <summary>The state of an article (PRD KB1).</summary>
public static class ArticleStates
{
    /// <summary>Written, not shown to readers.</summary>
    public const string Draft = "draft";

    /// <summary>Shown to readers who may see its visibility.</summary>
    public const string Published = "published";
}

/// <summary>A group of articles (PRD KB1, ERD ArticleCategory).</summary>
public sealed class ArticleCategory : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The names per language, a JSON object such as <c>{"en":"Billing","cs":"Fakturace"}</c>.</summary>
    public string Names { get; set; } = "{}";

    /// <summary>The place among the categories, smallest first.</summary>
    public int SortOrder { get; set; }

    /// <summary>The most open visibility an article of the category may have.</summary>
    public string Visibility { get; set; } = ArticleVisibilities.Public;

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the category was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// An article of the knowledge base (PRD KB1, ERD Article). The working copy is <see cref="Title"/> and <see cref="BodyFileId"/>; what readers see is the published version, copied to the
/// <c>Published*</c> columns so that a list needs no join.
/// </summary>
public sealed class Article : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The category.</summary>
    public Guid CategoryId { get; set; }

    /// <summary>The address part, lower-case letters, digits and hyphens; unique per tenant and language.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>The language, a short tag such as <c>en</c> or <c>cs</c>.</summary>
    public string Language { get; set; } = "en";

    /// <summary>Who may read it: an <see cref="ArticleVisibilities"/> code.</summary>
    public string Visibility { get; set; } = ArticleVisibilities.Internal;

    /// <summary>An <see cref="ArticleStates"/> code.</summary>
    public string State { get; set; } = ArticleStates.Draft;

    /// <summary>The title of the working copy.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The file of the working copy's text (a file of the files module); null while there is none.</summary>
    public Guid? BodyFileId { get; set; }

    /// <summary>The published version; null while the article is a draft.</summary>
    public Guid? PublishedVersionId { get; set; }

    /// <summary>The title of the published version.</summary>
    public string? PublishedTitle { get; set; }

    /// <summary>The file of the published version's text.</summary>
    public Guid? PublishedBodyFileId { get; set; }

    /// <summary>When the published version was published.</summary>
    public DateTimeOffset? PublishedAt { get; set; }

    /// <summary>Who published it.</summary>
    public Guid? PublishedBy { get; set; }

    /// <summary>The lower-case title and the start of the text of the published version, what a search looks in.</summary>
    [AuditIgnore]
    public string? SearchText { get; set; }

    /// <summary>How often readers opened the published article (PRD KB4); counted by the store, never by a change of the row.</summary>
    [AuditIgnore]
    public int Views { get; set; }

    /// <summary>How many readers found it helpful (PRD KB4).</summary>
    [AuditIgnore]
    public int HelpfulYes { get; set; }

    /// <summary>How many readers did not find it helpful (PRD KB4).</summary>
    [AuditIgnore]
    public int HelpfulNo { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the article was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One published version of an article, written once (PRD KB1, ERD ArticleVersion).</summary>
public sealed class ArticleVersion : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The article.</summary>
    public Guid ArticleId { get; set; }

    /// <summary>The title when it was published.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The file of the text when it was published; the article never changes this file, it adds a new one.</summary>
    public Guid BodyFileId { get; set; }

    /// <summary>When it was published.</summary>
    public DateTimeOffset PublishedAt { get; set; }

    /// <summary>Who published it.</summary>
    public Guid PublishedBy { get; set; }
}
