using System.Text;
using System.Text.RegularExpressions;
using Azure.AI.DocumentIntelligence;
using Azure.Core;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace DocMind.Core;

/// A run of text under one heading, and the page it starts on.
public sealed record Section(string Heading, int Page, string Text);
public sealed record ExtractedDocument(string Extractor, int Pages, IReadOnlyList<Section> Sections, string? Warning = null);

/// Episode 3: getting text out of files. Free, local tools first; Azure AI Document Intelligence only for
/// the files that need it (scans and photos), because its free tier is 500 pages a month.
public sealed class TextExtractor(DocumentIntelligenceClient? documentIntelligence)
{
    public static readonly string[] Supported = [".pdf", ".docx", ".txt", ".md", ".png", ".jpg", ".jpeg"];

    public async Task<ExtractedDocument> ExtractAsync(string fileName, byte[] bytes, CancellationToken ct)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        switch (ext)
        {
            case ".txt" or ".md":
                return FromMarkdown("Text", Encoding.UTF8.GetString(bytes), pages: 1);
            case ".docx":
                return FromWord(bytes);
            case ".pdf":
                var pdf = FromPdf(bytes);
                if (pdf.Sections.Sum(s => s.Text.Length) >= 100 * pdf.Pages / 2) return pdf;   // it has a real text layer
                // A scanned PDF is just pictures of pages: nothing for PdfPig to read.
                return await WithDocumentIntelligence(bytes, pdf.Pages, ct);
            case ".png" or ".jpg" or ".jpeg":
                return await WithDocumentIntelligence(bytes, 1, ct);
            default:
                throw new NotSupportedException($"{ext} files aren't supported. Try {string.Join(", ", Supported)}.");
        }
    }

    // ── PDFs with a text layer: PdfPig, free and local ─────────────────────────────

    static ExtractedDocument FromPdf(byte[] bytes)
    {
        using var pdf = PdfDocument.Open(bytes);
        var sections = new List<Section>();
        var heading = ""; var page = 1; var text = new StringBuilder();

        foreach (var p in pdf.GetPages())
        {
            // Group words into lines by their baseline, then call a line a heading when its letters
            // are clearly bigger than the page's body text.
            var lines = p.GetWords()
                .GroupBy(w => Math.Round(w.BoundingBox.Bottom / 3))
                .OrderByDescending(g => g.Key)
                .Select(g => (Text: JoinWords(g.OrderBy(w => w.BoundingBox.Left).ToList()),
                              Size: g.Max(w => w.Letters.Count > 0 ? w.Letters.Max(l => l.PointSize) : 0)))
                .ToList();
            if (lines.Count == 0) continue;
            var body = lines.Select(l => l.Size).OrderBy(s => s).ElementAt(lines.Count / 2);
            var lastWasHeading = false;

            foreach (var (line, size) in lines)
            {
                if (size >= body * 1.25 && line.Length < 120)
                {
                    if (lastWasHeading && text.Length == 0) { heading += " " + line; continue; }   // a title that wraps onto two lines
                    if (text.Length > 0) sections.Add(new Section(heading, page, text.ToString().Trim()));
                    heading = line; page = p.Number; text.Clear();
                    lastWasHeading = true;
                    continue;
                }
                lastWasHeading = false;
                if (text.Length == 0) page = p.Number;
                text.AppendLine(line);
            }
        }
        if (text.Length > 0) sections.Add(new Section(heading, page, text.ToString().Trim()));
        return new ExtractedDocument("PdfPig", pdf.NumberOfPages, Rejoin(sections));
    }

    /// Words on one line. A wide gap between two words means a new table column: we write the row
    /// as "| a | b |" so the table survives as text instead of melting into one long sentence.
    static string JoinWords(List<UglyToad.PdfPig.Content.Word> words)
    {
        var cells = new List<string> { words[0].Text };
        for (var i = 1; i < words.Count; i++)
        {
            var gap = words[i].BoundingBox.Left - words[i - 1].BoundingBox.Right;
            var em = words[i].Letters.Count > 0 ? words[i].Letters[0].PointSize : 10;
            if (gap > em * 1.5) cells.Add(words[i].Text);
            else cells[^1] += " " + words[i].Text;
        }
        return cells.Count > 1 ? "| " + string.Join(" | ", cells) + " |" : cells[0];
    }

    // ── Word: headings come from the paragraph styles ─────────────────────────────

    static ExtractedDocument FromWord(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        var md = new StringBuilder();
        foreach (var p in doc.MainDocumentPart!.Document!.Body!.Elements<Paragraph>())
        {
            var style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
            var t = p.InnerText.Trim();
            if (t.Length == 0) continue;
            md.AppendLine(style.StartsWith("Heading") || style == "Title" ? $"## {t}" : t);
        }
        var result = FromMarkdown("Word", md.ToString(), pages: 1);
        return result;
    }

    // ── Scans and photos: Azure AI Document Intelligence (prebuilt-layout) ─────────────────────────────

    async Task<ExtractedDocument> WithDocumentIntelligence(byte[] bytes, int pages, CancellationToken ct)
    {
        if (documentIntelligence is null)
            throw new InvalidOperationException(
                "This file has no text layer (it's a scan or a photo). Reading it needs Azure AI Document Intelligence: " +
                "set DocumentIntelligence:Endpoint (Episode 3).");

        // prebuilt-layout returns Markdown: headings, paragraphs and tables, in reading order.
        var op = await documentIntelligence.AnalyzeDocumentAsync(Azure.WaitUntil.Completed,
            new AnalyzeDocumentOptions("prebuilt-layout", BinaryData.FromBytes(bytes)) { OutputContentFormat = DocumentContentFormat.Markdown }, ct);
        var result = op.Value;
        var read = result.Pages.Count;

        // The free tier (F0) only analyses the first two pages of a document. Say so instead of
        // silently indexing half a file.
        var warning = read < pages ? $"Document Intelligence read {read} of {pages} pages (the free tier stops at 2)." : null;
        var md = FromMarkdown("Document Intelligence", result.Content, pages: read);
        return md with { Warning = warning };
    }

    // ── Markdown and plain text ─────────────────────────────

    static ExtractedDocument FromMarkdown(string extractor, string markdown, int pages)
    {
        var sections = new List<Section>();
        var heading = ""; var page = 1; var start = 1; var text = new StringBuilder();
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Contains("<!-- PageBreak -->")) { page++; continue; }
            if (line.StartsWith("<!--")) continue;                       // other Document Intelligence comments
            var m = Regex.Match(line, @"^#{1,4}\s+(.+)$");
            if (m.Success)
            {
                if (text.Length > 0) sections.Add(new Section(heading, start, text.ToString().Trim()));
                heading = m.Groups[1].Value.Trim(); start = page; text.Clear();
            }
            else
            {
                if (text.Length == 0) start = page;
                text.AppendLine(line);
            }
        }
        if (text.Length > 0) sections.Add(new Section(heading, start, text.ToString().Trim()));
        return new ExtractedDocument(extractor, Math.Max(pages, page), Rejoin(sections));
    }

    /// PDF text comes out one line at a time. Join lines back into paragraphs, so a sentence
    /// isn't cut in half when we chunk it later.
    static List<Section> Rejoin(List<Section> sections) => sections
        .Select(s => s with { Text = Regex.Replace(s.Text, @"(?<![.:!?|])\r?\n(?!\r?\n|\s*(?:[-•*|]|\d+\.\s))", " ") })
        .Where(s => s.Text.Length > 0 || s.Heading.Length > 0)
        .ToList();
}
