using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Snowcloak.API.Dto.User;

namespace Snowcloak.Core.Profiles;

public sealed record FListField(string Group, string Label, string Value);
public sealed record FListInterest(string SourceId, string Name, string Note, ProfilePreferenceRating Rating);
public sealed record FListProfile(Uri Source, string Name, string Title, string Biography,
    IReadOnlyList<FListField> Fields, IReadOnlyList<FListInterest> Interests);

public static partial class FListProfileParser
{
    public static Uri ProfileUrl(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || !IsSite(url) || url.UserInfo.Length != 0 || !url.IsDefaultPort
            || !url.AbsolutePath.StartsWith("/c/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter an F-List profile URL: https://www.f-list.net/c/Character");
        var name = Uri.UnescapeDataString(url.AbsolutePath[3..].TrimEnd('/'));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 160 || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl))
            throw new ArgumentException("The F-List profile URL is invalid.");
        return new Uri("https://www.f-list.net/c/" + Uri.EscapeDataString(name));
    }

    internal static bool IsSite(Uri url) => url.Host.Equals("www.f-list.net", StringComparison.OrdinalIgnoreCase)
        || url.Host.Equals("f-list.net", StringComparison.OrdinalIgnoreCase);

    public static bool IsWarning(string html) => Document(html).GetElementbyId("SplashWarningYes") != null;

    public static FListProfile Parse(Uri source, string html)
    {
        var document = Document(html);
        var info = document.GetElementbyId("Character_InfoBox");
        var biography = document.GetElementbyId("tabs-1")?.Descendants().FirstOrDefault(n => HasClass(n, "FormattedBlock"));
        if (info == null || biography == null || document.GetElementbyId("Character_FetishList") == null)
            throw new InvalidDataException("This profile is private, unavailable, or uses an unsupported page format.");
        var name = Text(info.Descendants().FirstOrDefault(n => HasClass(n, "charname")));
        if (name.Length == 0) throw new InvalidDataException("The F-List profile has no character name.");
        var fields = new List<FListField>();
        foreach (var group in document.GetElementbyId("tabs-2")?.Descendants().Where(n => HasClass(n, "itgroup")) ?? [])
        {
            var groupName = Text(group.Descendants("h3").FirstOrDefault());
            foreach (var label in group.Descendants().Where(n => HasClass(n, "taglabel")))
            {
                var value = new StringBuilder();
                for (var sibling = label.NextSibling; sibling != null && sibling.Name != "br" && !HasClass(sibling, "taglabel"); sibling = sibling.NextSibling)
                    AppendText(sibling, value, true);
                if (value.ToString().Trim() is { Length: > 0 } content)
                    fields.Add(new(groupName, Text(label).TrimEnd(':'), content.Trim()));
            }
        }
        var interests = new List<FListInterest>();
        (string Id, ProfilePreferenceRating Rating)[] columns =
        [
            ("Character_FetishlistFave", ProfilePreferenceRating.Favourite),
            ("Character_FetishlistYes", ProfilePreferenceRating.Yes),
            ("Character_FetishlistMaybe", ProfilePreferenceRating.Maybe),
            ("Character_FetishlistNo", ProfilePreferenceRating.No)
        ];
        foreach (var (id, rating) in columns)
        {
            var column = document.GetElementbyId(id) ?? throw new InvalidDataException("The F-List preference list is incomplete.");
            foreach (var entry in column.Descendants("a").Where(n => HasClass(n, "Character_Fetish")))
            {
                var label = Text(entry);
                if (label.Length == 0) continue;
                var sourceId = entry.GetAttributeValue("id", "");
                if (!sourceId.StartsWith("Character_CustomFetish", StringComparison.Ordinal)
                    && !sourceId.StartsWith("Character_ListedFetish", StringComparison.Ordinal))
                    throw new InvalidDataException("An F-List interest has no source identifier.");
                interests.Add(new(sourceId, label, WebUtility.HtmlDecode(entry.GetAttributeValue("rel", "")).Trim(), rating));
            }
        }
        return new(source, name, Text(info.Descendants().FirstOrDefault(n => HasClass(n, "chartitle"))),
            PlainBiography(Text(biography)), fields, interests.DistinctBy(i => i.SourceId).ToArray());
    }

    private static HtmlDocument Document(string html)
    {
        var document = new HtmlDocument { OptionMaxNestedChildNodes = 128 };
        document.LoadHtml(html);
        return document;
    }

    private static bool HasClass(HtmlNode node, string name) => node.GetAttributeValue("class", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(name);

    private static string Text(HtmlNode? node)
    {
        var text = new StringBuilder();
        if (node != null) AppendText(node, text, false);
        return text.ToString().Replace("\r", "").Trim();
    }

    private static void AppendText(HtmlNode node, StringBuilder text, bool links)
    {
        if (node.NodeType == HtmlNodeType.Text) { text.Append(WebUtility.HtmlDecode(node.InnerText)); return; }
        if (node.Name is "script" or "style") return;
        if (node.Name == "br") { text.Append('\n'); return; }
        foreach (var child in node.ChildNodes) AppendText(child, text, links);
        if (links && node.Name == "a" && Uri.TryCreate(WebUtility.HtmlDecode(node.GetAttributeValue("href", "")), UriKind.Absolute, out var url)
            && url.Scheme is "https" or "http") text.Append(" (").Append(url.AbsoluteUri).Append(')');
    }

    private static string PlainBiography(string text)
    {
        text = PairedTag().Replace(text, match => match.Groups[1].Value.ToLowerInvariant() switch
        {
            "url" => match.Groups[3].Value + (match.Groups[2].Success ? " (" + match.Groups[2].Value + ")" : ""),
            "user" or "icon" => match.Groups[3].Value + " (https://www.f-list.net/c/" + Uri.EscapeDataString(match.Groups[3].Value) + ")",
            "img" => "[Image: " + match.Groups[3].Value + "]",
            _ => match.Groups[3].Value
        });
        text = FormattingTag().Replace(text, match =>
        {
            var tag = match.Groups[1].Value.ToLowerInvariant();
            if (tag == "collapse" && match.Groups[2].Success) return "\n" + match.Groups[2].Value + "\n";
            return tag is "collapse" or "heading" or "row" or "col" or "hr" or "center" or "left" or "right" or "justify" or "quote" ? "\n" : "";
        });
        return ExtraNewlines().Replace(text.Replace("\r", ""), "\n\n").Trim();
    }

    [GeneratedRegex(@"\[(url|user|icon|img|eicon)(?:=([^\]]*))?\]([\s\S]*?)\[/\1\]", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex PairedTag();
    [GeneratedRegex(@"\[/?(b|i|u|s|color|colour|size|big|small|sup|sub|center|left|right|justify|indent|heading|row|col|collapse|quote|hr|noparse)(?:=([^\]]*))?\]", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex FormattingTag();
    [GeneratedRegex(@"\n(?:[ \t]*\n){2,}")]
    private static partial Regex ExtraNewlines();
}
