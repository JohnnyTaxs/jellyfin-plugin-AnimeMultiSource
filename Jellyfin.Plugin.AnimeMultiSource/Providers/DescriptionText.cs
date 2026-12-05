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
    }
}
