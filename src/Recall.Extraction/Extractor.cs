// Local preview interfaces are isolated in this adapter.
#pragma warning disable MEDE0001, EXTEXP0019, CTDE0001
using System.Text;

using CommunityToolkit.DocumentExtraction.PdfPig;

using Markdig;
using Markdig.Syntax;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DocumentExtraction;
using Microsoft.Extensions.Documents;

using Recall.Core;

using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;

namespace Recall.Extraction;

public sealed class Extractor : IExtractor
{
    public string Version => "v2-markdig1.6-pdfpig-preview1";

    // StreamReader changes to a replacement decoder when it detects a byte-order
    // mark. A truncated edit must fail rather than replace the stored revision.
    private static readonly Encoding Utf8 = new UTF8Encoding(true, true);
    private static readonly Encoding[] Encodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true), Utf8
    ];

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        // UTF-32LE starts with the UTF-16LE preamble, so test longer marks first.
        foreach (Encoding encoding in Encodings)
        {
            if (bytes.StartsWith(encoding.Preamble))
            {
                return encoding.GetString(bytes[encoding.Preamble.Length..]);
            }
        }
        return Utf8.GetString(bytes);
    }

    public bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".txt" or ".pdf";

    public Extracted Read(string path, byte[] bytes)
    {
        if (!Supports(path))
        {
            throw new InvalidDataException("Unsupported file. Use Markdown, plain text or PDF.");
        }

        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".pdf")
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return ReadPdf(stream, Path.GetFileName(path));
        }

        string text = Decode(bytes);
        if (text.Contains('\0'))
        {
            throw new InvalidDataException("Unexpected NUL character in text.");
        }

        return extension == ".txt" ? new Extracted(text, [new Section(0, text.Length, null, null, Paragraphs(text))]) : ReadMarkdown(text);
    }

    private static Extracted ReadMarkdown(string text)
    {
        var sections = new List<Section>();
        var breaks = new List<int>();
        var headings = new SortedDictionary<int, string>();
        int start = 0;
        void Finish(int end)
        {
            if (start < end)
            {
                sections.Add(new Section(start, end, headings.Count == 0 ? null : string.Join(" / ", headings.Values), null, [.. breaks]));
            }

            start = end;
            breaks.Clear();
        }

        foreach (Block block in Markdown.Parse(text))
        {
            if (block is HeadingBlock heading)
            {
                Finish(block.Span.Start);
                foreach (int level in headings.Keys.Where(x => x >= heading.Level).ToArray())
                {
                    headings.Remove(level);
                }

                SpanLineEnumerator line = text[block.Span.Start..(block.Span.End + 1)].AsSpan().EnumerateLines();
                if (line.MoveNext())
                {
                    headings[heading.Level] = line.Current.Trim().Trim('#').Trim().ToString();
                }
            }
            // Markdig keeps fenced and indented code together even across blank lines.
            breaks.Add(block.Span.End + 1);
        }
        Finish(text.Length);
        return new Extracted(text, [.. sections]);
    }

    private static int[] Paragraphs(string text)
    {
        var breaks = new List<int>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n'))
            {
                continue;
            }

            if (text.AsSpan(start, i - start).Trim().IsEmpty)
            {
                breaks.Add(start);
            }

            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
            }

            start = i + 1;
        }
        return [.. breaks];
    }

    private static Extracted ReadPdf(Stream stream, string name)
    {
        using DocumentExtractionClient provider = new PdfPigDocumentExtractionClient(pageSegmenter: DocstrumBoundingBoxes.Instance);
        ExtractionDocument document = provider.ExtractAsync(stream, name, "application/pdf").GetAwaiter().GetResult();
        var text = new StringBuilder();
        var sections = new List<Section>();
        foreach (ExtractionDocumentSection page in document.Sections)
        {
            int start = text.Length;
            var breaks = new List<int>();
            foreach (ExtractionDocumentElement element in page.Elements)
            {
                if (element.Content is not TextContent block || string.IsNullOrWhiteSpace(block.Text))
                {
                    continue;
                }

                text.Append(block.Text).Append("\n\n");
                breaks.Add(text.Length);
            }
            sections.Add(new Section(start, text.Length, null, sections.Count + 1, [.. breaks]));
        }
        if (text.Length == 0)
        {
            throw new InvalidDataException("PDF has no extractable text. OCR required.");
        }

        return new Extracted(text.ToString(), [.. sections]);
    }
}
