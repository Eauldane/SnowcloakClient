namespace Snowcloak.Core.BbCode;

using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

public static partial class BbCodeParser
{
    private const int MaxInputLength = 200_000;
    private const int MaxElements = 4_000;
    private const int MaxImages = 24;
    private const int MaxStyleDepth = 64;
    private const int MaxListDepth = 32;

    private static readonly BbCodeStyle DefaultStyle = new();
    private enum ListKind
    {
        Unordered,
        Decimal,
        LowerAlpha,
        UpperAlpha,
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct ListContext(ListKind Kind, int Counter);
    
    public static IReadOnlyList<BbCodeElement> Parse(string input, ISet<string> knownEmotes)
    {
        List<BbCodeElement> elements = [];
        var truncatedInput = input.Length > MaxInputLength ? input[..MaxInputLength] : input;
        var sanitizedInput = truncatedInput.Replace("\r", string.Empty);
        var styleStack = new Stack<(string Tag, BbCodeStyle Style)>();
        styleStack.Push((string.Empty, DefaultStyle));

        var listStack = new Stack<ListContext>();
        var imageCount = 0;

        var span = sanitizedInput.AsSpan();
        var currentIndex = 0;
        while (currentIndex < span.Length)
        {
            if (elements.Count >= MaxElements)
            {
                break;
            }

            var match = TagRegex().Match(sanitizedInput, currentIndex);
            if (!match.Success)
            {
                AddText(span[currentIndex..].ToString(), styleStack.Peek().Style, knownEmotes, elements);
                break;
            }

            if (match.Index > currentIndex)
            {
                AddText(span[currentIndex..match.Index].ToString(), styleStack.Peek().Style, knownEmotes, elements);
            }

            var tagName = match.Groups[2].Value.ToLowerInvariant();
            if (tagName == "colour") tagName = "color";
            var tagArgument = match.Groups[3].Value;
            var isClosingTag = !string.IsNullOrEmpty(match.Groups[1].Value);
            currentIndex = match.Index + match.Length;

            if (isClosingTag)
            {
                if (styleStack.Count > 1 && styleStack.Peek().Tag == tagName)
                {
                    if (IsListTag(tagName)) listStack.Pop();
                    styleStack.Pop();
                }
                else
                    AddText(match.Value, styleStack.Peek().Style, knownEmotes, elements);
                continue;
            }

            if (IsStyleTag(tagName) && (styleStack.Count >= MaxStyleDepth
                || IsListTag(tagName) && listStack.Count >= MaxListDepth))
            {
                var end = IndexAfterBalancedClosingTag(sanitizedInput, currentIndex, tagName);
                AddText(sanitizedInput[match.Index..end], styleStack.Peek().Style, knownEmotes, elements);
                currentIndex = end;
                continue;
            }

            switch (tagName)
            {
                case "b":
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Bold = true });
                    break;
                case "i":
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Italic = true });
                    break;
                case "u":
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Underline = true });
                    break;
                case "color":
                case "colour":
                    if (TryParseColor(tagArgument, out var color))
                    {
                        PushStyle(styleStack, tagName, styleStack.Peek().Style with { Color = color });
                    }
                    else
                    {
                        PushStyle(styleStack, tagName, styleStack.Peek().Style);
                    }
                    break;
                case "size":
                    if (TryParseSize(tagArgument, out var sizePx, out var scale))
                    {
                        PushStyle(styleStack, tagName, styleStack.Peek().Style with { FontSize = sizePx, FontScale = scale });
                    }
                    else
                    {
                        PushStyle(styleStack, tagName, styleStack.Peek().Style);
                    }

                    break;
                case "center":
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Alignment = BbCodeAlignment.Center });
                    break;
                case "right":
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Alignment = BbCodeAlignment.Right });
                    break;
                case "align":
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Alignment = ParseAlignment(tagArgument) });
                    break;
                case "url":
                    var url = string.IsNullOrWhiteSpace(tagArgument) ? null : tagArgument.Trim();
                    PushStyle(styleStack, tagName, styleStack.Peek().Style with { Url = url, UseTextAsUrl = string.IsNullOrWhiteSpace(url), Underline = true });
                    break;
                case "img":
                    var closingIndex = IndexOfClosingTag(sanitizedInput, currentIndex, "img");
                    if (closingIndex >= 0)
                    {
                        if (imageCount >= MaxImages)
                        {
                            AddText(sanitizedInput[match.Index..(closingIndex + "[/img]".Length)], styleStack.Peek().Style, knownEmotes, elements);
                            currentIndex = closingIndex + "[/img]".Length;
                            break;
                        }

                        var source = sanitizedInput[currentIndex..closingIndex];
                        elements.Add(new BbCodeImageElement(source.Trim(), styleStack.Peek().Style));
                        imageCount++;
                        currentIndex = closingIndex + "[/img]".Length;
                    }
                    else
                    {
                        AddText(match.Value, styleStack.Peek().Style, knownEmotes, elements);
                    }
                    break;
                case "list":
                    PushList(listStack, ParseListContext(tagArgument));
                    PushStyle(styleStack, tagName, styleStack.Peek().Style);
                    break;
                case "ul":
                    PushList(listStack, new ListContext(ListKind.Unordered, 1));
                    PushStyle(styleStack, tagName, styleStack.Peek().Style);
                    break;
                case "ol":
                    PushList(listStack, ParseListContext(tagArgument, ListKind.Decimal));
                    PushStyle(styleStack, tagName, styleStack.Peek().Style);
                    break;
                case "*":
                    if (listStack.Count == 0)
                    {
                        AddText(match.Value, styleStack.Peek().Style, knownEmotes, elements);
                        break;
                    }

                    AddListItem(elements, styleStack.Peek().Style, listStack);
                    break;
                default:
                    AddText(match.Value, styleStack.Peek().Style, knownEmotes, elements);
                    break;
            }
        }

        return elements;
    }

    private static void PushStyle(Stack<(string Tag, BbCodeStyle Style)> styleStack, string tag, BbCodeStyle style)
        => styleStack.Push((tag, style));

    private static void PushList(Stack<ListContext> listStack, ListContext context)
        => listStack.Push(context);

    private static bool IsStyleTag(string tag)
        => tag is "b" or "i" or "u" or "color" or "size" or "center" or "right" or "align" or "url" or "list" or "ul" or "ol";

    private static int IndexAfterBalancedClosingTag(string input, int start, string tag)
    {
        var depth = 1;
        for (var match = TagRegex().Match(input, start); match.Success; match = match.NextMatch())
        {
            var name = match.Groups[2].Value.ToLowerInvariant();
            if (name == "colour") name = "color";
            if (name != tag) continue;
            depth += match.Groups[1].Length > 0 ? -1 : 1;
            if (depth == 0) return match.Index + match.Length;
        }
        return input.Length;
    }

    private static void AddText(string text, BbCodeStyle style, ISet<string> knownEmotes, List<BbCodeElement> elements)
    {
        if (string.IsNullOrEmpty(text)) return;

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                elements.Add(new BbCodeNewLineElement());
            }

            var line = lines[i];
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var matches = EmoteRegex().Matches(line);
            var cursor = 0;
            foreach (Match match in matches)
            {
                if (match.Index > cursor)
                {
                    elements.Add(new BbCodeTextElement(line[cursor..match.Index], style));
                }

                var emoteName = match.Groups[1].Value;
                if (knownEmotes.Contains(emoteName))
                {
                    elements.Add(new BbCodeEmoteElement(emoteName, style));
                }
                else
                {
                    elements.Add(new BbCodeTextElement(match.Value, style));
                }

                cursor = match.Index + match.Length;
            }

            if (cursor < line.Length)
            {
                elements.Add(new BbCodeTextElement(line[cursor..], style));
            }
        }
    }

    private static int IndexOfClosingTag(string input, int startIndex, string tagName)
    {
        return input.IndexOf($"[/{tagName}]", startIndex, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddListItem(List<BbCodeElement> elements, BbCodeStyle style, Stack<ListContext> listStack)
    {
        if (listStack.Count == 0) return;

        var context = listStack.Pop();
        var marker = GetListMarker(context);
        context = context with { Counter = context.Counter + 1 };
        listStack.Push(context);

        if (elements.Count > 0 && elements[^1] is not BbCodeNewLineElement)
        {
            elements.Add(new BbCodeNewLineElement());
        }

        var indentLevel = Math.Max(0, listStack.Count - 1);
        var indent = new string(' ', indentLevel * 2);
        elements.Add(new BbCodeTextElement($"{indent}{marker} ", style));
    }

    private static bool TryParseColor(string? input, out Vector4 color)
    {
        color = Vector4.Zero;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var trimmed = input.Trim().TrimStart('#');
        if (trimmed.Length == 6 && int.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            var r = (byte)((hex & 0xFF0000) >> 16) / 255f;
            var g = (byte)((hex & 0x00FF00) >> 8) / 255f;
            var b = (byte)(hex & 0x0000FF) / 255f;
            color = new Vector4(r, g, b, 1f);
            return true;
        }

        return false;
    }
    private static bool TryParseSize(string? input, out float? sizePx, out float? scale)
    {
        sizePx = null;
        scale = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var trimmed = input.Trim();
        if (trimmed.EndsWith("%", StringComparison.Ordinal) &&
            float.TryParse(trimmed.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var percentValue))
        {
            scale = percentValue / 100f;
            return scale > 0;
        }

        if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var numericValue) && numericValue > 0)
        {
            if (numericValue <= 5f)
            {
                scale = numericValue;
            }
            else
            {
                sizePx = numericValue;
            }

            return true;
        }

        return false;
    }
    
    private static BbCodeAlignment ParseAlignment(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return BbCodeAlignment.Left;

        var trimmed = input.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "center" or "centre" => BbCodeAlignment.Center,
            "right" => BbCodeAlignment.Right,
            _ => BbCodeAlignment.Left,
        };
    }

    private static ListContext ParseListContext(string? input, ListKind defaultKind = ListKind.Unordered)
    {
        if (string.IsNullOrWhiteSpace(input)) return new ListContext(defaultKind, 1);
        
        var trimmed = input.Trim();
        if (int.TryParse(trimmed, out var numeric) && numeric > 0)
        {
            return new ListContext(ListKind.Decimal, numeric);
        }

        if (trimmed is "A" or "A+") return new ListContext(ListKind.UpperAlpha, 1);
        return trimmed.ToLowerInvariant() switch
        {
            "a" => new ListContext(ListKind.LowerAlpha, 1),
            "a+" => new ListContext(ListKind.LowerAlpha, 1),
            _ => new ListContext(defaultKind, 1),
            
        };
    }

    private static bool IsListTag(string tagName)
    {
        return tagName is "list" or "ul" or "ol";
    }
    
    private static string GetListMarker(ListContext context)
    {
        return context.Kind switch
        {
            ListKind.Unordered => "•",
            ListKind.Decimal => context.Counter.ToString(CultureInfo.InvariantCulture),
            ListKind.LowerAlpha => ((char)('a' + (context.Counter - 1) % 26)).ToString(),
            ListKind.UpperAlpha => ((char)('A' + (context.Counter - 1) % 26)).ToString(),
            _ => "•",
        };
    }

    [GeneratedRegex(@"\[(/?)(\w+|\*)(?:=([^\]]+))?\]", RegexOptions.Compiled, matchTimeoutMilliseconds: 2500)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@":([a-zA-Z0-9_]+):", RegexOptions.Compiled, matchTimeoutMilliseconds: 2500)]
    private static partial Regex EmoteRegex();
}