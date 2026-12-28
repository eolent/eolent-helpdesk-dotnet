using System;
using System.Collections.Generic;
using System.Linq;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// The words of the e-mails the module writes itself (the languages plan, step L6): today the request to rate a solved ticket (PRD SA1). What an agent writes in an answer is the agent's own text and is never translated.
/// The twelve languages of the platform are here; English and Czech are the texts in use, the other ten are machine drafts by Claude that no native speaker has read yet (the list of languages of the hub says so). The mail has no legal
/// meaning, so no language is held back. A ticket does not store the language of its requester; the language is the tenant setting <see cref="HelpdeskSettings.MailLanguage"/>, and a language that is not one of the twelve gets English.
/// </summary>
public static class HelpdeskMailText
{
    /// <summary>The text of the rating request for <paramref name="language"/> (a language tag, matched like a browser language), with the ticket number and the portal link in place.</summary>
    public static string RatingRequest(string? language, long number, string portalLink)
    {
        ArgumentNullException.ThrowIfNull(portalLink);
        return Rating[Supported(language) ?? "en"].Replace("{number}", number.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal).Replace("{link}", portalLink, StringComparison.Ordinal);
    }

    /// <summary>The language of the list that <paramref name="tag"/> names, or null: the part before a dash, <c>pt</c> and every <c>pt-*</c> is <c>pt-BR</c>, <c>zh</c> and <c>zh-CN</c>, <c>zh-SG</c>, <c>zh-Hans</c> are <c>zh-Hans</c>, Traditional Chinese (<c>zh-TW</c>, <c>zh-HK</c>, <c>zh-MO</c>, <c>zh-Hant</c>) is none, and a script wins over a region (<c>zh-Hans-HK</c> is <c>zh-Hans</c>).</summary>
    public static string? Supported(string? tag)
    {
        var parts = (tag ?? string.Empty).Trim().Replace('_', '-').ToLowerInvariant().Split('-');
        var language = parts[0];
        if (language == "zh")
        {
            // The script decides before the region: zh-Hans-HK is Simplified, zh-Hant and zh-TW are Traditional.
            var rest = parts.Skip(1).ToList();
            return rest.Contains("hans") ? "zh-Hans" : rest.Any(static p => p is "hant" or "tw" or "hk" or "mo") ? null : "zh-Hans";
        }

        if (language == "pt")
        {
            return "pt-BR";
        }

        return Rating.Keys.FirstOrDefault(k => k == language);
    }

    /// <summary>The rating request in every language of the list, with <c>{number}</c> and <c>{link}</c> in the place of the ticket number and the portal link.</summary>
    public static readonly IReadOnlyDictionary<string, string> Rating = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["en"] = "Your request #{number} was marked as solved. How did we do? You can rate it here: {link}",
        ["cs"] = "Váš požadavek č. {number} byl označen jako vyřešený. Jak jsme dopadli? Ohodnotit ho můžete zde: {link}",
        ["de"] = "Ihre Anfrage Nr. {number} wurde als gelöst markiert. Wie haben wir das gemacht? Sie können sie hier bewerten: {link}",
        ["es"] = "Su solicitud n.º {number} se ha marcado como resuelta. ¿Cómo lo hemos hecho? Puede valorarla aquí: {link}",
        ["fr"] = "Votre demande n° {number} a été marquée comme résolue. Comment avons-nous fait ? Vous pouvez l'évaluer ici : {link}",
        ["it"] = "La sua richiesta n. {number} è stata contrassegnata come risolta. Come ce la siamo cavata? Può valutarla qui: {link}",
        ["pt-BR"] = "Sua solicitação n.º {number} foi marcada como resolvida. Como nos saímos? Você pode avaliá-la aqui: {link}",
        ["pl"] = "Państwa zgłoszenie nr {number} zostało oznaczone jako rozwiązane. Jak nam poszło? Można je ocenić tutaj: {link}",
        ["nl"] = "Uw verzoek nr. {number} is als opgelost gemarkeerd. Hoe hebben wij het gedaan? U kunt het hier beoordelen: {link}",
        ["sk"] = "Vaša požiadavka č. {number} bola označená ako vyriešená. Ako sme dopadli? Ohodnotiť ju môžete tu: {link}",
        ["ja"] = "お問い合わせ（#{number}）は解決済みとして処理されました。いかがでしたか？こちらから評価をお寄せください：{link}",
        ["zh-Hans"] = "您的请求 #{number} 已标记为已解决。我们做得如何？您可以在此处评分：{link}",
    };
}
