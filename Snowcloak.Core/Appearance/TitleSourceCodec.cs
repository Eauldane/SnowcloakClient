using System.Text.Json.Nodes;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class TitleSourceCodec
{
    public static TitleBody Decode(string source)
    {
        var root = string.IsNullOrEmpty(source) ? new JsonObject() : OptionalSourceJson.Parse(source, base64: true);
        OptionalSourceJson.Known(root, "Title", "IsPrefix", "IsOriginal", "Color", "Glow", "Color3", "GradientColourSet", "GradientAnimationStyle");
        var glow = root["Glow"] == null ? (System.Numerics.Vector3?)null : OptionalSourceJson.Vector(root["Glow"]);
        var third = root["Color3"] == null ? (System.Numerics.Vector3?)null : OptionalSourceJson.Vector(root["Color3"]);
        int? index = root["GradientColourSet"]?.GetValue<int>(); byte? animation = root["GradientAnimationStyle"]?.GetValue<byte>(); TitlePalette? palette = null;
        if (index is >= 0 and < 16) palette = new RegisteredTitlePalette(1, (ushort)index.Value);
        else if (index == -1 && glow.HasValue && third.HasValue) palette = new ExplicitTitlePalette(TitlePalettes.Dual(glow.Value, third.Value));
        else if (index.HasValue) throw new NotSupportedException("Unsupported title palette or missing gradient colors.");
        return new(root.ContainsKey("Title") ? root["Title"]?.GetValue<string>() : string.Empty, OptionalSourceJson.Bool(root["IsPrefix"]), OptionalSourceJson.Bool(root["IsOriginal"]),
            root["Color"] == null ? null : OptionalSourceJson.Vector(root["Color"]), glow, third,
            index.HasValue || animation.HasValue ? new(animation, palette, index) : null);
    }
    public static string Encode(TitleBody body)
    {
        int? index = null;
        if (body.Gradient is { Palette: { } palette } gradient)
        {
            if (palette is RegisteredTitlePalette registered) { _ = TitlePalettes.Get(registered.Registry, registered.Index); index = registered.Index; }
            else if (palette is ExplicitTitlePalette explicitPalette)
            {
                for (ushort i = 0; i < 16; i++) if (TitlePalettes.Get(1, i).AsSpan().SequenceEqual(explicitPalette.Samples.AsSpan())) { index = i; break; }
                if (body.Glow.HasValue && body.ThirdColor.HasValue && TitlePalettes.Dual(body.Glow.Value, body.ThirdColor.Value).AsSpan().SequenceEqual(explicitPalette.Samples.AsSpan())) index = -1;
                if (!index.HasValue) throw new NotSupportedException("The selected legacy Title provider cannot render this palette.");
            }
            if (gradient.LegacyPaletteIndex.HasValue && gradient.LegacyPaletteIndex != index) throw new NotSupportedException("Title palette does not match its legacy hint.");
        }
        var root = new JsonObject { ["Title"] = body.Text, ["IsPrefix"] = body.IsPrefix, ["IsOriginal"] = body.IsOriginal,
            ["Color"] = body.Color.HasValue ? OptionalSourceJson.Vector(body.Color.Value) : null, ["Glow"] = body.Glow.HasValue ? OptionalSourceJson.Vector(body.Glow.Value) : null,
            ["Color3"] = body.ThirdColor.HasValue ? OptionalSourceJson.Vector(body.ThirdColor.Value) : null, ["GradientColourSet"] = index, ["GradientAnimationStyle"] = body.Gradient?.Animation };
        return OptionalSourceJson.Base64(root.ToJsonString());
    }
}
