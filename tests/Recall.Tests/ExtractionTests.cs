using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Recall.Core;
using Recall.Extraction;

namespace Recall.Tests;

[TestClass]
public class ExtractionTests
{
    private readonly Extractor _extractor = new();

    private Extracted Pdf(string name) => _extractor.Read(name, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));

    [TestMethod]
    public void PagesAndColumns()
    {
        Extracted pdf = Pdf("pages.pdf");
        Assert.HasCount(3, pdf.Sections);
        Assert.AreEqual(pdf.Sections[1].Start, pdf.Sections[1].End);
        Passage[] chunks = [.. Chunker.Split(pdf)];
        CollectionAssert.AreEqual(new int?[] { 1, 3 }, chunks.Select(x => x.Page).ToArray());
        foreach (string part in new[] { "Left first", "Left second", "Right first", "Right second" })
        {
            StringAssert.Contains(chunks[0].Text, part);
        }

        StringAssert.Contains(chunks[1].Text, "café");
        StringAssert.Contains(chunks[1].Text, "中文");
        StringAssert.Contains(Assert.Throws<InvalidDataException>(() => Pdf("image.pdf")).Message, "OCR");
    }

    [TestMethod]
    public void DetectsByteOrderMarksWithoutReplacingMalformedText()
    {
        const string Original = "Café 海 🌊";
        Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true)];
        foreach (Encoding encoding in encodings)
        {
            byte[] input = [.. encoding.Preamble, .. encoding.GetBytes(Original)];
            Assert.AreEqual(Original, _extractor.Read("file.txt", input).Text);
            Assert.Throws<DecoderFallbackException>(() => _extractor.Read("file.md", input[..^1]));
        }
    }

    [TestMethod]
    public void ReproducibleMarkdownRanges()
    {
        string markdown = "# Root\r\nIntro\r\n\r\n## 例\r\n```csharp\n" + string.Concat(Enumerable.Repeat("🦀 long code;\n", 500)) + "```\n";
        Extracted extracted = _extractor.Read("file.MD", Encoding.UTF8.GetBytes(markdown));
        Assert.AreEqual(markdown, extracted.Text);
        Passage[] chunks = [.. Chunker.Split(extracted)];
        CollectionAssert.AreEqual(chunks, Chunker.Split(extracted).ToArray());
        Assert.IsTrue(chunks.Length > 3);
        Assert.AreEqual("Root", chunks[0].Heading);
        Assert.AreEqual(2, chunks[0].LastLine);
        Assert.AreEqual(4, chunks[1].FirstLine);
        Assert.AreEqual("Root / 例", chunks[^1].Heading);
        Assert.IsTrue(chunks[^1].Start < chunks[^2].End);
        foreach (Passage? c in chunks)
        {
            Assert.AreEqual(markdown[c.Start..c.End], c.Text);
            Assert.AreEqual(c.Text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(c.Text)));
        }
    }

    [TestMethod]
    public void PreservesWholeCodeAndUnicode()
    {
        string code = "```\nline 1\n\nline 2\n```";
        Extracted doc = _extractor.Read("test.md", Encoding.UTF8.GetBytes(new string('a', 1580) + "\n\n" + code));
        Assert.AreEqual(code, Chunker.Split(doc).Last().Text);
        Extracted text = _extractor.Read("test.txt", Encoding.UTF8.GetBytes("🌊海\r\n\r\n" + new string('雲', 3200)));
        var chunks = Chunker.Split(text).ToList();
        Assert.AreEqual(3, chunks[^1].LastLine);
        Assert.AreEqual(text.Text.Length, chunks[^1].End);
        Assert.Throws<DecoderFallbackException>(() => _extractor.Read("bad.txt", [0xff, 0x80]));
    }
}
