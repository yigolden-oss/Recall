namespace Recall.Core;

// Offsets refer to UTF-16 code units of the exact stored text. End is exclusive.
public sealed record Section(int Start, int End, string? Heading, int? Page, int[] Breaks);
public sealed record Extracted(string Text, Section[] Sections);
public sealed record Passage(int Start, int End, string? Heading, int? Page, int? FirstLine, int? LastLine, string Text);

public interface IExtractor
{
    string Version { get; }
    bool Supports(string path);
    Extracted Read(string path, byte[] bytes);
}

public interface ITokenCounter
{
    string PassagePrefix => "passage: ";
    int Count(string text);
}

public static class Chunker
{
    public const string Version = "v1-400-50";
    private const int Target = 400;
    private const int Overlap = 50;

    public static string Input(string? heading, string text, ITokenCounter tokens) => tokens.PassagePrefix + (heading is null ? "" : heading + "\n") + text;

    public static string? BudgetHeading(string? heading, ITokenCounter tokens)
        => heading != null && tokens.Count(Input(heading, "", tokens)) > 128
            ? heading[..Fit(heading, 0, heading.Length, s => tokens.Count(Input(s, "", tokens)) <= 128)] : heading;

    public static IEnumerable<Passage> Split(Extracted content, ITokenCounter? tokens = null)
    {
        tokens ??= new Estimate();
        string text = content.Text;
        var lines = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')))
            {
                lines.Add(i + 1);
            }
        }

        int Line(int offset)
        {
            int index = lines.BinarySearch(offset);
            return index < 0 ? ~index : index + 1;
        }

        foreach (Section section in content.Sections)
        {
            int start = section.Start;
            string? heading = BudgetHeading(section.Heading, tokens);

            while (start < section.End)
            {
                while (start < section.End && char.IsWhiteSpace(text[start]))
                {
                    start++;
                }

                if (start == section.End)
                {
                    break;
                }

                bool Fits(string s) => tokens.Count(Input(heading, s, tokens)) <= Target;
                int end = Fit(text, start, section.End, Fits);
                if (end <= start)
                {
                    throw new InvalidDataException("A passage cannot fit the tokenizer budget.");
                }

                if (end < section.End)
                {
                    // Prefer whole paragraphs/blocks. Split inside a single overlong block only as needed.
                    int idx = Array.BinarySearch(section.Breaks, end);
                    int boundary = idx < 0 ? ~idx - 1 : idx;
                    if (boundary >= 0 && section.Breaks[boundary] > start && Fits(text[start..section.Breaks[boundary]]))
                    {
                        end = section.Breaks[boundary];
                    }
                    else
                    {
                        int word = end;
                        while (word > start && !char.IsWhiteSpace(text[word - 1]))
                        {
                            word--;
                        }

                        if (word > start + (end - start) / 2 && Fits(text[start..word]))
                        {
                            end = word;
                        }
                    }
                }

                int last = end;
                while (last > start && char.IsWhiteSpace(text[last - 1]))
                {
                    last--;
                }

                yield return new Passage(start, last, section.Heading, section.Page,
                    section.Page is null ? Line(start) : null, section.Page is null ? Line(last - 1) : null, text[start..last]);
                if (end == section.End)
                {
                    break;
                }

                // Overlap within a long block. Never repeat a whole paragraph or cross a heading/page.
                int next = end;
                if (Array.BinarySearch(section.Breaks, end) < 0)
                {
                    int lo = start, hi = end;
                    while (hi - lo > 1)
                    {
                        int mid = lo + (hi - lo) / 2;
                        if (char.IsLowSurrogate(text[mid]))
                        {
                            mid++;
                        }

                        if (mid == hi)
                        {
                            break;
                        }

                        if (tokens.Count(text[mid..end]) <= Overlap)
                        {
                            hi = mid;
                        }
                        else
                        {
                            lo = mid;
                        }
                    }
                    next = hi;
                }
                start = next;
            }
        }
    }

    // Probe exponentially to avoid tokenizing the entire remaining document for each passage.
    private static int Fit(string text, int start, int stop, Func<string, bool> fits)
    {
        int lo = start, hi = Math.Min(start + 1024, stop);
        while (true)
        {
            if (hi < stop && char.IsLowSurrogate(text[hi]))
            {
                hi++;
            }

            if (!fits(text[start..hi]))
            {
                break;
            }

            if (hi == stop)
            {
                return hi;
            }

            lo = hi;
            hi += Math.Min(hi - start, stop - hi);
        }
        while (hi - lo > 1)
        {
            int mid = lo + (hi - lo) / 2;
            if (char.IsLowSurrogate(text[mid]))
            {
                mid++;
            }

            if (mid == hi)
            {
                break;
            }

            if (fits(text[start..mid]))
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    private sealed class Estimate : ITokenCounter
    {
        public int Count(string text) => (System.Text.Encoding.UTF8.GetByteCount(text) + 3) / 4;
    }
}
