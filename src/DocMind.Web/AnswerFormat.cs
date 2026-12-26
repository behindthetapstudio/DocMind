using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;

namespace DocMind.Web;

/// Turns an answer into HTML: paragraphs, "- " lists, **bold**, and [n] citations as clickable chips.
/// Built element by element (no raw HTML), so nothing in an answer can inject markup into the page.
public static partial class AnswerFormat
{
    public static RenderFragment ToHtml(string text, Action<int> onCite) => b =>
    {
        var lines = text.Replace("\r", "").Split('\n');
        var inList = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var item = ListRx().Match(line);
            if (item.Success && !inList) { b.OpenElement(0, "ul"); inList = true; }
            if (!item.Success && inList) { b.CloseElement(); inList = false; }
            if (line.Length == 0) continue;
            b.OpenElement(1, item.Success ? "li" : "p");
            b.OpenRegion(2);
            Inline(b, item.Success ? item.Groups[1].Value : line, onCite);
            b.CloseRegion();
            b.CloseElement();
        }
        if (inList) b.CloseElement();
    };

    static void Inline(RenderTreeBuilder b, string text, Action<int> onCite)
    {
        foreach (var part in TokenRx().Split(text))
        {
            if (part.Length == 0) continue;
            var cite = CiteRx().Match(part);
            if (cite.Success)
            {
                var n = int.Parse(cite.Groups[1].Value);
                b.OpenElement(0, "button");
                b.AddAttribute(1, "class", "cite");
                b.AddAttribute(2, "onclick", EventCallback.Factory.Create<MouseEventArgs>(new object(), () => onCite(n)));
                b.AddContent(3, n);
                b.CloseElement();
            }
            else if (part.StartsWith("**") && part.EndsWith("**") && part.Length > 4)
            {
                b.OpenElement(4, "strong"); b.AddContent(5, part[2..^2]); b.CloseElement();
            }
            else b.AddContent(6, part);
        }
    }

    [GeneratedRegex(@"^(?:[-*•]|\d+\.)\s+(.*)$")] private static partial Regex ListRx();
    [GeneratedRegex(@"(\[\d+\]|\*\*[^*]+\*\*)")] private static partial Regex TokenRx();
    [GeneratedRegex(@"^\[(\d+)\]$")] private static partial Regex CiteRx();
}
