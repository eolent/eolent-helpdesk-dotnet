using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to make an article category (PRD KB1).</summary>
/// <param name="Names">The name per language (a short tag such as <c>en</c>), one to ten, each 1 to 100 characters.</param>
/// <param name="SortOrder">The place among the categories, smallest first; the default is 0.</param>
/// <param name="Visibility">The most open visibility its articles may have; the default is <c>public</c>.</param>
public sealed record CreateArticleCategory(IReadOnlyDictionary<string, string>? Names, int? SortOrder = null, string? Visibility = null);

/// <summary>What a client sends to change a category; an absent property is left alone.</summary>
/// <param name="Names">The new names; they replace the old ones.</param>
/// <param name="SortOrder">The new place.</param>
/// <param name="Visibility">The new visibility; it cannot be less open than an article of the category already is.</param>
public sealed record UpdateArticleCategory(IReadOnlyDictionary<string, string>? Names, int? SortOrder, string? Visibility);

/// <summary>What a client sends to write an article (PRD KB1).</summary>
/// <param name="CategoryId">The category.</param>
/// <param name="Title">The title, 1 to 255 characters.</param>
/// <param name="Body">The text, up to 100 000 characters; plain text or Markdown, never HTML.</param>
/// <param name="Language">A short language tag; the default is <c>en</c>.</param>
/// <param name="Visibility">Who may read it; the default is the category's.</param>
/// <param name="Slug">The address part; made from the title when absent.</param>
public sealed record CreateArticle(Guid? CategoryId, string? Title, string? Body = null, string? Language = null, string? Visibility = null, string? Slug = null);

/// <summary>What a client sends to change an article; an absent property is left alone.</summary>
/// <param name="CategoryId">The new category.</param>
/// <param name="Title">The new title.</param>
/// <param name="Body">The new text; the old file is removed unless a published version uses it.</param>
/// <param name="Language">The new language.</param>
/// <param name="Visibility">The new visibility.</param>
/// <param name="Slug">The new address part.</param>
public sealed record UpdateArticle(Guid? CategoryId, string? Title, string? Body, string? Language, string? Visibility, string? Slug);

/// <summary>What a list of articles asks for.</summary>
/// <param name="Text">The words to look for; every word must be in the published title or text.</param>
/// <param name="Language">The reader's language: its articles come first; the others follow.</param>
/// <param name="CategoryId">One category.</param>
/// <param name="State">One state; only a manager may ask for drafts.</param>
public sealed record ArticleQuery(string? Text, string? Language, Guid? CategoryId, string? State);

/// <summary>The rows a store is asked for: the filter of <see cref="ArticleQuery"/> after the caller's rights are applied.</summary>
/// <param name="Visibilities">The visibilities the caller may read; null for all (a manager).</param>
/// <param name="PublishedOnly">Whether drafts are left out.</param>
/// <param name="Terms">The lower-case words; every one must be in the search text.</param>
/// <param name="PreferredLanguage">The language that comes first.</param>
/// <param name="CategoryId">One category.</param>
/// <param name="State">One state.</param>
public sealed record ArticleFilter(IReadOnlyCollection<string>? Visibilities, bool PublishedOnly, IReadOnlyList<string> Terms, string? PreferredLanguage, Guid? CategoryId, string? State);

/// <summary>An article as a caller sees it: a reader sees the published version, a manager the working copy unless they ask for the published one.</summary>
/// <param name="Article">The article.</param>
/// <param name="Title">The title shown.</param>
/// <param name="Body">The text shown; null in a list.</param>
/// <param name="HasDraftChanges">Whether the working copy differs from the published version; only a manager is told.</param>
public sealed record ArticleView(Article Article, string Title, string? Body, bool HasDraftChanges);

/// <summary>What a reader sends to say whether an article helped (PRD KB4).</summary>
/// <param name="Helpful">Whether it helped.</param>
public sealed record RateArticle(bool? Helpful);

/// <summary>The counters of an article (PRD KB4).</summary>
public enum ArticleCounter
{
    /// <summary>The article was opened.</summary>
    Views,

    /// <summary>A reader found it helpful.</summary>
    HelpfulYes,

    /// <summary>A reader did not find it helpful.</summary>
    HelpfulNo,
}

/// <summary>The persistence the knowledge base needs.</summary>
public interface IArticleStore
{
    /// <summary>The categories, by place and then by creation.</summary>
    Task<IReadOnlyList<ArticleCategory>> ListCategoriesAsync(CancellationToken cancellationToken);

    /// <summary>One tracked category, or null.</summary>
    Task<ArticleCategory?> GetCategoryAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether an article of the category is more open than <paramref name="rank"/> (see <see cref="ArticleVisibilities.Rank"/>).</summary>
    Task<bool> HasMoreOpenArticleAsync(Guid categoryId, int rank, CancellationToken cancellationToken);

    /// <summary>Starts tracking a category.</summary>
    void Add(ArticleCategory category);

    /// <summary>The articles that match, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<Article>> ListAsync(ArticleFilter filter, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The published articles with a visibility in <paramref name="visibilities"/> (null for all) whose search text holds at least <paramref name="minMatches"/> of the lower-case <paramref name="terms"/>, the best first
    /// (the <paramref name="preferredLanguage"/>, then the most terms), at most <paramref name="limit"/>. The cut is made after that order, so the best matches are never the ones dropped.
    /// </summary>
    Task<IReadOnlyList<Article>> FindCandidatesAsync(IReadOnlyCollection<string>? visibilities, IReadOnlyList<string> terms, int minMatches, string? preferredLanguage, int limit, CancellationToken cancellationToken);

    /// <summary>Adds one to a counter of the article. A relational store does it in the database in one step, so two readers at once both count and no editor's change conflicts; it needs no commit there.</summary>
    Task CountAsync(Guid articleId, ArticleCounter counter, CancellationToken cancellationToken);

    /// <summary>One tracked article, or null.</summary>
    Task<Article?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>One tracked article by its address, or null.</summary>
    Task<Article?> GetBySlugAsync(string language, string slug, CancellationToken cancellationToken);

    /// <summary>Whether an article has this language and slug, other than <paramref name="exceptId"/>.</summary>
    Task<bool> SlugTakenAsync(string language, string slug, Guid? exceptId, CancellationToken cancellationToken);

    /// <summary>Starts tracking an article.</summary>
    void Add(Article article);

    /// <summary>The versions of an article, newest first.</summary>
    Task<IReadOnlyList<ArticleVersion>> ListVersionsAsync(Guid articleId, CancellationToken cancellationToken);

    /// <summary>One version of an article, or null.</summary>
    Task<ArticleVersion?> GetVersionAsync(Guid articleId, Guid versionId, CancellationToken cancellationToken);

    /// <summary>Whether a version of the article uses the file.</summary>
    Task<bool> IsVersionFileAsync(Guid articleId, Guid fileId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a version.</summary>
    void Add(ArticleVersion version);
}

/// <summary>The texts of articles: each text is a file of the files module (PRD KB1, as for messages in M2). A save adds a new file and never changes one, so a published version keeps its text.</summary>
public sealed class ArticleBodies(IRecordFiles files)
{
    /// <summary>The audit resource type the files of an article belong to.</summary>
    public const string OwnerType = "Helpdesk.Article";

    /// <summary>The name of the file of a text.</summary>
    public const string FileName = "body.txt";

    /// <summary>The most characters of a text.</summary>
    public const int MaxChars = 100_000;

    /// <summary>Stores <paramref name="text"/> as a new file of <paramref name="articleId"/> and returns the file.</summary>
    public async Task<Guid> StoreAsync(Guid articleId, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await using (stream.ConfigureAwait(false))
        {
            var file = await files.AddAsync(new FileOwner(OwnerType, articleId), new FileUpload(FileName, stream), cancellationToken).ConfigureAwait(false);
            return file.Id;
        }
    }

    /// <summary>The text of a file of the article, or null when there is none.</summary>
    public async Task<string?> ReadAsync(Guid articleId, Guid? fileId, CancellationToken cancellationToken)
    {
        if (fileId is not { } id)
        {
            return null;
        }

        var opened = await files.OpenAsync(new FileOwner(OwnerType, articleId), id, cancellationToken).ConfigureAwait(false);
        if (opened is null)
        {
            return null;
        }

        await using (opened.ConfigureAwait(false))
        {
            using var reader = new StreamReader(opened.Content, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes a file of the article in the caller's unit of work.</summary>
    public Task RemoveAsync(Guid articleId, Guid fileId, CancellationToken cancellationToken)
        => files.RemoveAsync(new FileOwner(OwnerType, articleId), fileId, cancellationToken);
}

/// <summary>The knowledge base use cases (PRD KB1, KB2): who writes, what is published, and who may read what.</summary>
public sealed partial class ArticleService(
    IArticleStore store,
    ArticleBodies bodies,
    ICallerAccessor callers,
    IPermissionChecker permissions,
    IUnitOfWork unit,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    /// <summary>The most articles one list returns.</summary>
    public const int ListLimit = 100;

    private const string Module = "helpdesk";
    private const string Manage = "Helpdesk.Articles.Manage";
    private const int TitleLength = 255;
    private const int SlugLength = 150;
    private const int SearchChars = 4000;
    private const int MaxTerms = 8;
    private const int SuggestTerms = 12;
    private const int SuggestCandidates = 200;
    private const int MaxSuggested = 5;
    private const int SuggestTextChars = 2000;
    private const int SuggestSubjectChars = 500;
    private const int MaxNames = 10;
    private const int NameLength = 100;
    private const int NamesColumn = 2000;

    // A support user is anyone who holds one of these; a requester holds Helpdesk.Requester (PRD KB2).
    private static readonly string[] SupportPermissions = ["Helpdesk.Tickets.Read", "Helpdesk.Tickets.Create", "Helpdesk.Tickets.Update", "Helpdesk.Tickets.Reply", Manage];

    // Words that say nothing about a problem; a suggestion looks for the others (PRD KB3).
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "that", "this", "have", "has", "are", "was", "were", "not", "you", "your", "can", "how", "what", "from", "but", "when", "why", "does", "did", "will", "please", "hello", "thanks",
        "jak", "pro", "aby", "nebo", "ale", "ten", "tato", "tento", "byl", "byla", "jsem", "jsme", "mám", "mam", "nemohu", "není", "neni", "když", "kdyz", "proč", "proc", "dobrý", "den", "děkuji", "prosím", "prosim",
    };

    // Not escaping non-ASCII keeps the stored names short (a name is at most 100 characters, so ten names fit the column).
    private static readonly JsonSerializerOptions NamesJson = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex("^[a-z]{2,3}(-[a-z0-9]{2,8})?$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LanguageTag();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WordPattern();

    private sealed record Access(bool Manager, IReadOnlyCollection<string>? Visibilities);

    /// <summary>The categories the caller may see: a manager all, a reader those whose visibility they may read.</summary>
    public async Task<IReadOnlyList<ArticleCategory>> ListCategoriesAsync(CancellationToken cancellationToken)
    {
        var access = await AccessAsync(cancellationToken).ConfigureAwait(false);
        var categories = await store.ListCategoriesAsync(cancellationToken).ConfigureAwait(false);
        return access.Visibilities is null ? categories : [.. categories.Where(c => access.Visibilities.Contains(c.Visibility))];
    }

    /// <summary>One tracked category, or a not found error (also for a category the caller may not see).</summary>
    public async Task<ArticleCategory> GetCategoryAsync(Guid id, CancellationToken cancellationToken)
    {
        var access = await AccessAsync(cancellationToken).ConfigureAwait(false);
        var category = await store.GetCategoryAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return access.Visibilities is null || access.Visibilities.Contains(category.Visibility) ? category : throw EolentException.NotFound();
    }

    /// <summary>Makes a category and commits.</summary>
    public async Task<ArticleCategory> CreateCategoryAsync(CreateArticleCategory request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var category = new ArticleCategory
        {
            Id = ids.NewId(),
            Names = CheckNames(request.Names),
            SortOrder = request.SortOrder ?? 0,
            Visibility = request.Visibility is null ? ArticleVisibilities.Public : CheckVisibility(request.Visibility),
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Add(category);
        audit.RecordAction(Module, "ArticleCategory", category.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return category;
    }

    /// <summary>Changes a category and commits.</summary>
    public async Task UpdateCategoryAsync(ArticleCategory category, UpdateArticleCategory request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Names is not null)
        {
            category.Names = CheckNames(request.Names);
        }

        if (request.SortOrder is { } order)
        {
            category.SortOrder = order;
        }

        if (request.Visibility is not null)
        {
            var visibility = CheckVisibility(request.Visibility);
            if (await store.HasMoreOpenArticleAsync(category.Id, ArticleVisibilities.Rank(visibility), cancellationToken).ConfigureAwait(false))
            {
                throw EolentException.Of(HelpdeskErrors.ArticleVisibilityTooOpen, 422);
            }

            category.Visibility = visibility;
        }

        category.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, "ArticleCategory", category.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The articles the caller may read that match the query, the reader's language first.</summary>
    public async Task<IReadOnlyList<ArticleView>> ListAsync(ArticleQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var access = await AccessAsync(cancellationToken).ConfigureAwait(false);
        var state = HelpdeskText.Clean(query.State);
        if (state is not null && state != ArticleStates.Draft && state != ArticleStates.Published)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("state")]);
        }

        var terms = (HelpdeskText.Clean(query.Text) ?? string.Empty).ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length > MaxTerms)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("q")]);
        }

        var language = HelpdeskText.Clean(query.Language)?.ToLowerInvariant();
        if (language is not null && !LanguageTag().IsMatch(language))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("language")]);
        }

        // A search looks in what readers can see, so it only finds published articles; a reader never gets a draft.
        var publishedOnly = !access.Manager || terms.Length > 0 || state == ArticleStates.Published;
        if (!access.Manager && state == ArticleStates.Draft)
        {
            return [];
        }

        var filter = new ArticleFilter(access.Visibilities, publishedOnly, terms, language, query.CategoryId, access.Manager ? state : null);
        var articles = await store.ListAsync(filter, ListLimit, cancellationToken).ConfigureAwait(false);
        return [.. articles.Select(a => Show(a, access.Manager, publishedView: !access.Manager, body: null))];
    }

    /// <summary>One article the caller may read, with its text, or a not found error.</summary>
    /// <param name="id">The article.</param>
    /// <param name="publishedView">For a manager: whether to show the published version instead of the working copy.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<ArticleView> GetAsync(Guid id, bool publishedView, CancellationToken cancellationToken)
    {
        var article = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        return await ViewAsync(article, publishedView, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One article by language and slug, with its text, or a not found error.</summary>
    public async Task<ArticleView> GetBySlugAsync(string language, string slug, bool publishedView, CancellationToken cancellationToken)
    {
        var article = await store.GetBySlugAsync(language, slug, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return await ViewAsync(article, publishedView, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One tracked article the caller may read, or a not found error (also for one they may not read).</summary>
    public async Task<Article> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
    {
        var article = await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var access = await AccessAsync(cancellationToken).ConfigureAwait(false);
        return CanRead(article, access) ? article : throw EolentException.NotFound();
    }

    /// <summary>Writes a draft article and commits.</summary>
    public async Task<ArticleView> CreateAsync(CreateArticle request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var category = request.CategoryId is { } categoryId
            ? await store.GetCategoryAsync(categoryId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([ValidationItem.Invalid("categoryId")])
            : throw new EolentValidationException([ValidationItem.Invalid("categoryId")]);
        var title = CheckTitle(request.Title);
        var language = CheckLanguage(request.Language ?? "en");
        var visibility = request.Visibility is null ? category.Visibility : CheckVisibility(request.Visibility);
        RequireNotMoreOpen(visibility, category);
        var slug = request.Slug is null ? await FreeSlugAsync(title, language, cancellationToken).ConfigureAwait(false) : CheckSlug(request.Slug);
        if (await store.SlugTakenAsync(language, slug, null, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.ArticleSlugTaken, 409);
        }

        var now = time.GetUtcNow();
        var article = new Article { Id = ids.NewId(), CategoryId = category.Id, Slug = slug, Language = language, Visibility = visibility, Title = title, CreatedAt = now, UpdatedAt = now };
        string? text = null;
        if (request.Body is not null)
        {
            text = CheckBody(request.Body);
            article.BodyFileId = await bodies.StoreAsync(article.Id, text, cancellationToken).ConfigureAwait(false);
        }

        store.Add(article);
        audit.RecordAction(Module, "Article", article.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ArticleView(article, article.Title, text, false);
    }

    /// <summary>Changes the working copy of an article and commits.</summary>
    public async Task<ArticleView> UpdateAsync(Article article, UpdateArticle request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        ArgumentNullException.ThrowIfNull(request);
        var category = await store.GetCategoryAsync(request.CategoryId ?? article.CategoryId, cancellationToken).ConfigureAwait(false);
        if (category is null)
        {
            throw new EolentValidationException([ValidationItem.Invalid("categoryId")]);
        }

        var language = request.Language is null ? article.Language : CheckLanguage(request.Language);
        var visibility = request.Visibility is null ? article.Visibility : CheckVisibility(request.Visibility);
        var slug = request.Slug is null ? article.Slug : CheckSlug(request.Slug);
        if ((request.CategoryId is not null || request.Visibility is not null) && (category.Id != article.CategoryId || visibility != article.Visibility))
        {
            RequireNotMoreOpen(visibility, category);
        }

        if ((language != article.Language || slug != article.Slug) && await store.SlugTakenAsync(language, slug, article.Id, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.ArticleSlugTaken, 409);
        }

        string? text = null;
        if (request.Body is not null)
        {
            text = CheckBody(request.Body);
            var old = article.BodyFileId;
            article.BodyFileId = await bodies.StoreAsync(article.Id, text, cancellationToken).ConfigureAwait(false);
            if (old is { } oldFile && oldFile != article.PublishedBodyFileId && !await store.IsVersionFileAsync(article.Id, oldFile, cancellationToken).ConfigureAwait(false))
            {
                await bodies.RemoveAsync(article.Id, oldFile, cancellationToken).ConfigureAwait(false);
            }
        }

        article.CategoryId = category.Id;
        article.Language = language;
        article.Visibility = visibility;
        article.Slug = slug;
        if (request.Title is not null)
        {
            article.Title = CheckTitle(request.Title);
        }

        article.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, "Article", article.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ArticleView(article, article.Title, text ?? await bodies.ReadAsync(article.Id, article.BodyFileId, cancellationToken).ConfigureAwait(false), HasDraftChanges(article));
    }

    /// <summary>Publishes the working copy as a new version and commits; with nothing changed since the last version nothing is written.</summary>
    public async Task PublishAsync(Article article, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        if (article.BodyFileId is not { } fileId)
        {
            throw EolentException.Of(HelpdeskErrors.ArticleNoBody, 422);
        }

        if (article.State == ArticleStates.Published && !HasDraftChanges(article))
        {
            return;
        }

        var text = await bodies.ReadAsync(article.Id, fileId, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw EolentException.Of(HelpdeskErrors.ArticleNoBody, 422);
        }

        var now = time.GetUtcNow();
        var by = callers.Current?.Id ?? throw EolentException.NotFound();
        var version = new ArticleVersion { Id = ids.NewId(), ArticleId = article.Id, Title = article.Title, BodyFileId = fileId, PublishedAt = now, PublishedBy = by };
        store.Add(version);
        article.State = ArticleStates.Published;
        article.PublishedVersionId = version.Id;
        article.PublishedTitle = article.Title;
        article.PublishedBodyFileId = fileId;
        article.PublishedAt = now;
        article.PublishedBy = by;
        article.SearchText = SearchText(article.Title, text);
        article.UpdatedAt = now;
        audit.RecordAction(Module, "Article", article.Id.ToString(), "publish");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes an article back to a draft and commits; the versions stay.</summary>
    public async Task UnpublishAsync(Article article, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        if (article.State != ArticleStates.Published)
        {
            return;
        }

        article.State = ArticleStates.Draft;
        article.PublishedVersionId = null;
        article.PublishedTitle = null;
        article.PublishedBodyFileId = null;
        article.PublishedAt = null;
        article.PublishedBy = null;
        article.SearchText = null;
        article.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, "Article", article.Id.ToString(), "unpublish");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The published versions of an article, newest first.</summary>
    public async Task<IReadOnlyList<ArticleVersion>> ListVersionsAsync(Article article, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        return await store.ListVersionsAsync(article.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One version with its text, or a not found error.</summary>
    public async Task<(ArticleVersion Version, string? Body)> GetVersionAsync(Article article, Guid versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        var version = await store.GetVersionAsync(article.Id, versionId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return (version, await bodies.ReadAsync(article.Id, version.BodyFileId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Up to five articles the caller may read that fit a ticket's <paramref name="subject"/> and first message <paramref name="text"/> (PRD KB3): published articles that hold the words of the text, the best fit first,
    /// the reader's <paramref name="language"/> before the others. A word that is very common (a small list of English and Czech ones) and one shorter than three letters is left out, and when the text has two words or more
    /// an article must hold at least two of them. The text is read as far as 2000 characters. Nothing is stored.
    /// </summary>
    public async Task<IReadOnlyList<ArticleView>> SuggestAsync(string? subject, string? text, string? language, CancellationToken cancellationToken)
    {
        var access = await AccessAsync(cancellationToken).ConfigureAwait(false);
        var preferred = HelpdeskText.Clean(language)?.ToLowerInvariant();
        if (preferred is not null && !LanguageTag().IsMatch(preferred))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("language")]);
        }

        var all = (subject is { Length: > SuggestSubjectChars } ? subject[..SuggestSubjectChars] : subject ?? string.Empty) + " " + (text is { Length: > SuggestTextChars } ? text[..SuggestTextChars] : text ?? string.Empty);
        var terms = WordPattern().Split(all.ToLowerInvariant())
            .Where(static w => w.Length is >= 3 and <= 40 && !StopWords.Contains(w))
            .Distinct(StringComparer.Ordinal)
            .Take(SuggestTerms)
            .ToList();
        if (terms.Count == 0)
        {
            return [];
        }

        var candidates = await store.FindCandidatesAsync(access.Visibilities, terms, Math.Min(2, terms.Count), preferred, SuggestCandidates, cancellationToken).ConfigureAwait(false);
        return [.. candidates
            .Select(a => (Article: a, Score: Score(a, terms)))
            .OrderBy(x => x.Article.Language == preferred ? 0 : 1)
            .ThenByDescending(static x => x.Score)
            .ThenBy(static x => x.Article.PublishedTitle, StringComparer.Ordinal)
            .ThenBy(static x => x.Article.Id)
            .Take(MaxSuggested)
            .Select(x => Show(x.Article, access.Manager, publishedView: true, body: null))];
    }

    /// <summary>Counts that a reader opened a published article (PRD KB4); a draft, or an article the caller may not read, is not found. It changes nothing else of the article.</summary>
    public async Task CountOpenedAsync(Article article, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        await CountAsync(article, ArticleCounter.Views, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Counts a reader's answer to "was this helpful?" (PRD KB4); a draft, or an article the caller may not read, is not found. A reader who answers twice counts twice: the counters are a signal, not a vote.</summary>
    public async Task RateAsync(Article article, bool helpful, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(article);
        await CountAsync(article, helpful ? ArticleCounter.HelpfulYes : ArticleCounter.HelpfulNo, cancellationToken).ConfigureAwait(false);
    }

    private async Task CountAsync(Article article, ArticleCounter counter, CancellationToken cancellationToken)
    {
        if (article.State != ArticleStates.Published)
        {
            throw EolentException.NotFound();
        }

        await store.CountAsync(article.Id, counter, cancellationToken).ConfigureAwait(false);
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int Score(Article article, List<string> terms)
    {
        // The search text starts with the title, so a word of the title counts once, as every other word; the title only breaks a tie between equal counts (a second look at the same words, scaled below one word).
        var search = article.SearchText ?? string.Empty;
        var title = (article.PublishedTitle ?? string.Empty).ToLowerInvariant();
        return (terms.Count(t => search.Contains(t, StringComparison.Ordinal)) * 100) + terms.Count(t => title.Contains(t, StringComparison.Ordinal));
    }

    /// <summary>Whether the caller holds <c>Helpdesk.Articles.Manage</c>.</summary>
    public async Task<bool> IsManagerAsync(CancellationToken cancellationToken) => (await AccessAsync(cancellationToken).ConfigureAwait(false)).Manager;

    private static bool HasDraftChanges(Article article) => article.State == ArticleStates.Published && (article.BodyFileId != article.PublishedBodyFileId || article.Title != article.PublishedTitle);

    private static bool CanRead(Article article, Access access)
        => access.Manager || (article.State == ArticleStates.Published && access.Visibilities!.Contains(article.Visibility));

    private static ArticleView Show(Article article, bool manager, bool publishedView, string? body)
        => manager && !publishedView
            ? new ArticleView(article, article.Title, body, HasDraftChanges(article))
            : new ArticleView(article, article.PublishedTitle ?? article.Title, body, manager && HasDraftChanges(article));

    private static string SearchText(string title, string body)
    {
        var text = title + " " + (body.Length > SearchChars ? body[..SearchChars] : body);
        return text.ToLowerInvariant();
    }

    private static void RequireNotMoreOpen(string visibility, ArticleCategory category)
    {
        if (ArticleVisibilities.Rank(visibility) > ArticleVisibilities.Rank(category.Visibility))
        {
            throw EolentException.Of(HelpdeskErrors.ArticleVisibilityTooOpen, 422);
        }
    }

    private static string CheckVisibility(string? visibility)
        => visibility is not null && ArticleVisibilities.All.Contains(visibility) ? visibility : throw new EolentValidationException([ValidationItem.Invalid("visibility")]);

    private static string CheckTitle(string? title)
    {
        var clean = HelpdeskText.Clean(title);
        return clean is null || clean.Length > TitleLength ? throw new EolentValidationException([ValidationItem.Invalid("title")]) : clean;
    }

    private static string CheckBody(string? body)
        => body is null || body.Length > ArticleBodies.MaxChars ? throw new EolentValidationException([ValidationItem.Invalid("body")]) : body;

    private static string CheckLanguage(string? language)
    {
        var clean = HelpdeskText.Clean(language)?.ToLowerInvariant();
        return clean is not null && LanguageTag().IsMatch(clean) ? clean : throw new EolentValidationException([ValidationItem.Invalid("language")]);
    }

    private static string CheckSlug(string? slug)
    {
        var clean = HelpdeskText.Clean(slug);
        return clean is not null && clean.Length <= SlugLength && SlugPattern().IsMatch(clean) ? clean : throw new EolentValidationException([ValidationItem.Invalid("slug")]);
    }

    private static string CheckNames(IReadOnlyDictionary<string, string>? names)
    {
        if (names is null || names.Count is 0 or > MaxNames)
        {
            throw new EolentValidationException([ValidationItem.Invalid("names")]);
        }

        var clean = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (language, name) in names)
        {
            var key = language.ToLowerInvariant();
            var value = HelpdeskText.Clean(name);
            if (!LanguageTag().IsMatch(key) || value is null || value.Length > NameLength || !clean.TryAdd(key, value))
            {
                throw new EolentValidationException([ValidationItem.Invalid("names")]);
            }
        }

        // Quotes, backslashes and control characters grow when they are written as JSON, so the stored text is what must fit the column.
        var json = JsonSerializer.Serialize(clean, NamesJson);
        return json.Length > NamesColumn ? throw new EolentValidationException([ValidationItem.Invalid("names")]) : json;
    }

    /// <summary>The names of a category per language, from the stored JSON.</summary>
    public static IReadOnlyDictionary<string, string> ShowNames(string stored)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stored, NamesJson) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>Makes a slug from a title: lower-case letters and digits, hyphens between words, without accents.</summary>
    public static string Slugify(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var builder = new StringBuilder();
        foreach (var c in title.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(c);
            if (lower is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                builder.Append(lower);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > SlugLength - 5)
        {
            slug = slug[..(SlugLength - 5)].Trim('-');
        }

        return slug.Length == 0 ? "article" : slug;
    }

    private async Task<string> FreeSlugAsync(string title, string language, CancellationToken cancellationToken)
    {
        var baseSlug = Slugify(title);
        var slug = baseSlug;
        for (var n = 2; n < 50 && await store.SlugTakenAsync(language, slug, null, cancellationToken).ConfigureAwait(false); n++)
        {
            slug = baseSlug + "-" + n.ToString(CultureInfo.InvariantCulture);
        }

        return slug;
    }

    private async Task<ArticleView> ViewAsync(Article article, bool publishedView, CancellationToken cancellationToken)
    {
        var access = await AccessAsync(cancellationToken).ConfigureAwait(false);
        if (!CanRead(article, access))
        {
            throw EolentException.NotFound();
        }

        var view = Show(article, access.Manager, publishedView, body: null);
        var file = access.Manager && !publishedView ? article.BodyFileId : article.PublishedBodyFileId;
        return view with { Body = await bodies.ReadAsync(article.Id, file, cancellationToken).ConfigureAwait(false) };
    }

    private async Task<Access> AccessAsync(CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.NotFound();
        if (await permissions.HasAsync(caller, Manage, cancellationToken).ConfigureAwait(false))
        {
            return new Access(true, null);
        }

        var visibilities = new List<string> { ArticleVisibilities.Public };
        var support = false;
        var readsTickets = false;
        foreach (var permission in SupportPermissions)
        {
            if (await permissions.HasAsync(caller, permission, cancellationToken).ConfigureAwait(false))
            {
                support = true;
                readsTickets = permission == "Helpdesk.Tickets.Read";
                break;
            }
        }

        if (support || await permissions.HasAsync(caller, "Helpdesk.Requester", cancellationToken).ConfigureAwait(false))
        {
            visibilities.Add(ArticleVisibilities.SignedIn);
        }

        // The loop stops at the first permission, so ask for the one that opens internal articles unless that was the one found.
        if (support && (readsTickets || await permissions.HasAsync(caller, "Helpdesk.Tickets.Read", cancellationToken).ConfigureAwait(false)))
        {
            visibilities.Add(ArticleVisibilities.Internal);
        }

        return new Access(false, visibilities);
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // Two requests took the same slug or changed the same row at once: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
