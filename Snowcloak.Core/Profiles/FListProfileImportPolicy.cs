using System.Security.Cryptography;
using System.Text;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Profiles;

namespace Snowcloak.Core.Profiles;

public sealed record FListImportOptions(bool Identity, bool Biography, bool Fields, bool Interests,
    ProfileAudience Audience = ProfileAudience.Owner, ProfileContentRating ContentRating = ProfileContentRating.Adult);

public sealed record FListImportResult(CharacterProfileDocumentDto Document, int FieldsAdded, int InterestsAdded, int InterestsKept);

public static class FListProfileImportPolicy
{
    public static FListImportResult Apply(CharacterProfileDocumentDto current, FListProfile source, FListImportOptions options)
    {
        if (!options.Identity && !options.Biography && !options.Fields && !options.Interests)
            throw new ArgumentException("Choose content to import.");
        if (!Enum.IsDefined(options.Audience) || !Enum.IsDefined(options.ContentRating)) throw new ArgumentException("Invalid import visibility or rating.");
        var result = current with { Builder = current.Builder == null
            ? ProfilePresentationPolicy.Change(current, ProfilePresentation.Traditional) : ProfileBuilderPolicy.Clone(current.Builder),
            FieldVisibility = current.FieldVisibility with { } };
        var builder = result.Builder!;
        var prefix = "flist-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Source.AbsoluteUri.ToUpperInvariant())))[..16].ToLowerInvariant();
        string Id(string key) => prefix + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        if (options.Identity)
        {
            if (source.Name.Length > ProfileEditSession.MaxShortTextLength || source.Title.Length > ProfileEditSession.MaxShortTextLength)
                throw new ArgumentException("The imported name or title exceeds 160 characters.");
            result.CharacterName = source.Name;
            result.Title = source.Title;
            result.FieldVisibility.CharacterName = options.Audience;
            result.FieldVisibility.Title = options.Audience;
        }
        var content = new List<ProfileBlockDto>();
        var existingNodes = ProfileBuilderPolicy.Layouts(builder).SelectMany(Flatten).ToArray();
        if (options.Biography && !existingNodes.Any(n => n.Id == Id("biography-0")))
        {
            var offset = 0;
            var part = 0;
            while (offset < source.Biography.Length)
            {
                var length = Math.Min(8000, source.Biography.Length - offset);
                if (offset + length < source.Biography.Length)
                {
                    var newline = source.Biography.LastIndexOf('\n', offset + length - 1, length);
                    if (newline > offset) length = newline - offset + 1;
                    else if (char.IsHighSurrogate(source.Biography[offset + length - 1])) length--;
                }
                content.Add(new() { Id = Id("biography-" + part++), Kind = ProfileBlockKind.RichText,
                    Title = "F-List biography", Text = source.Biography.Substring(offset, length), Audience = options.Audience });
                offset += length;
            }
        }
        var addedFields = new List<ProfileFieldDto>();
        if (options.Fields)
        {
            foreach (var field in source.Fields)
            {
                var id = Id("field-" + field.Group + "-" + field.Label);
                if (builder.Fields.Any(f => f.Id == id || f.Label.Equals(field.Label, StringComparison.OrdinalIgnoreCase) && f.Value == field.Value)) continue;
                var entry = new ProfileFieldDto { Id = id, Group = field.Group, Label = field.Label, Value = field.Value, Audience = options.Audience };
                builder.Fields.Add(entry); addedFields.Add(entry);
            }
            if (addedFields.Count > 0) content.Add(new() { Id = Guid.NewGuid().ToString("N"), Kind = ProfileBlockKind.Fields,
                Title = "F-List character fields", Audience = options.Audience, References = addedFields.Select(f => f.Id).ToList() });
        }
        var addedInterests = 0;
        var keptInterests = 0;
        if (options.Interests)
        {
            if (builder.Preferences.Count == 0) builder.PreferenceAudience = options.Audience;
            foreach (var interest in source.Interests)
            {
                var id = Id(interest.SourceId);
                if (builder.Preferences.Any(p => p.Id == id || InterestName(p).Equals(interest.Name, StringComparison.OrdinalIgnoreCase)))
                { keptInterests++; continue; }
                builder.Preferences.Add(new() { Id = id, Name = interest.Name, Note = interest.Note, Rating = interest.Rating });
                addedInterests++;
            }
            if (addedInterests > 0 && !existingNodes.Any(n => n.Kind == ProfileBlockKind.Preferences)) content.Add(new() { Id = Id("interests"), Kind = ProfileBlockKind.Preferences,
                Title = "Interests", Audience = builder.PreferenceAudience });
        }
        content.Add(new() { Id = Id("source"), Kind = ProfileBlockKind.Link, Title = "F-List",
            Text = source.Source.AbsoluteUri, Audience = options.Audience });
        List<ProfileBlockDto> layout;
        if (builder.Version == 2)
        {
            var page = builder.Pages.FirstOrDefault(p => p.Id == Id("page"));
            if (page == null)
            {
                page = new() { Id = Id("page"), Title = "F-List", Audience = options.Audience };
                builder.Pages.Add(page);
            }
            layout = page.Layout;
        }
        else layout = builder.Layout;
        var existingIds = existingNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var block in content.Where(b => !existingIds.Contains(b.Id)))
        {
            if (builder.LayoutMode == ProfileLayoutMode.Canvas)
            {
                block.X = 0; block.Y = layout.Select(n => n.Y + n.Height).DefaultIfEmpty(-16).Max() + 16;
                block.Width = Math.Min(builder.CanvasWidth, 960); block.Height = block.Kind == ProfileBlockKind.Link ? 80 : 240;
                builder.CanvasHeight = Math.Max(builder.CanvasHeight, block.Y + block.Height);
            }
            layout.Add(block);
        }
        result.ContentRating = (ProfileContentRating)Math.Max((int)result.ContentRating, (int)options.ContentRating);
        if (options.Audience == ProfileAudience.Public || addedInterests > 0 && builder.PreferenceAudience == ProfileAudience.Public)
            result.PublicContentRating = (ProfileContentRating)Math.Max((int)result.PublicContentRating, (int)options.ContentRating);
        try { ProfileBuilderPolicy.Validate(builder, allowIncomplete: true); }
        catch (ArgumentException error) { throw new ArgumentException("The import exceeds a profile limit or contains an unsupported value. " + error.Message, error); }
        return new(result, addedFields.Count, addedInterests, keptInterests);
    }

    private static string InterestName(ProfilePreferenceDto preference) => !string.IsNullOrEmpty(preference.Name) ? preference.Name
        : ProfilePreferenceCatalogue.ById.GetValueOrDefault(preference.CatalogueId ?? "")?.Name ?? "";

    private static IEnumerable<ProfileBlockDto> Flatten(IEnumerable<ProfileBlockDto> blocks)
    {
        foreach (var block in blocks)
        {
            yield return block;
            foreach (var child in Flatten(block.Children)) yield return child;
        }
    }
}
