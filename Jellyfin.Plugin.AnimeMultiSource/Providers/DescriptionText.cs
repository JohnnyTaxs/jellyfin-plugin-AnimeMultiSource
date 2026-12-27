using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    /// <summary>
    /// Cleans provider descriptions (AniList, AnimeSchedule) that carry HTML before they become an overview.
    /// </summary>
    internal static class DescriptionText
    {
        /// <summary>
        /// Turns <c>&lt;br&gt;</c> into newlines, removes tags and decodes HTML entities.
        /// </summary>
        /// <param name="input">The raw description.</param>
        /// <returns>The plain text.</returns>
        internal static string StripHtml(string input)
        {
            var text = Regex.Replace(input, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, "<.*?>", string.Empty);
            return System.Net.WebUtility.HtmlDecode(text).Trim();
        }

        /// <summary>
        /// Same as <see cref="StripHtml(string)"/> but passes null through.
        /// </summary>
        /// <param name="input">The raw description, or null.</param>
        /// <returns>The plain text, or null.</returns>
        internal static string? StripHtmlOrNull(string? input) => input == null ? null : StripHtml(input);

        /// <summary>
        /// Removes the "[Written by MAL Rewrite]" that closes most MyAnimeList synopses. "(Source: ...)" stays: it names
        /// whose text it is.
        /// </summary>
        /// <param name="synopsis">MyAnimeList's synopsis, or null.</param>
        /// <returns>The synopsis, or null when nothing else is in it, so that the next source is used.</returns>
        internal static string? StripMalCredit(string? synopsis)
        {
            var text = Regex.Replace(synopsis ?? string.Empty, @"\s*\[\s*Written by MAL Rewrite\s*\]\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
            return text.Length == 0 ? null : text;
        }
    }
}
