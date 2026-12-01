using System.Globalization;

namespace GseTechPro.Core.Speech;

/// <summary>
/// Turns English number words in a transcript into digits ("two thousand three hundred psi" → "2300 psi",
/// "twelve point four volts" → "12.4 volts") so a spoken reading can be parsed (Phase 7.5d: on the CF-33 the tablet model
/// wrote "2300 psi" as words). Deterministic and strict: a run of number words that could mean more than one number
/// ("twelve four", "two three hundred", "thirty forty") is left exactly as heard, so the phrase is not a reading and the
/// technician types it instead. Plain digits are never changed. The result is still read back and confirmed before it is
/// saved.
/// </summary>
public static class SpokenNumbers
{
    private static readonly Dictionary<string, int> Small = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7,
        ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19,
    };

    private static readonly Dictionary<string, int> Tens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80,
        ["ninety"] = 90,
    };

    private enum Last { None, Zero, Unit, Teen, Tens, Digits, Hundred, Thousand, And }

    private readonly record struct Token(string Word, int Source);

    /// <summary>The text with every unambiguous run of number words replaced by digits; anything else unchanged.</summary>
    public static string ToDigits(string? text)
    {
        string[] source = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Hyphenated words ("twenty-three") become separate tokens that remember their source word.
        var tokens = new List<Token>();
        for (int s = 0; s < source.Length; s++)
        {
            string w = source[s].TrimEnd(',');
            string[] parts = w.Split('-');
            if (parts.Length > 1 && parts.All(p => Small.ContainsKey(p) || Tens.ContainsKey(p) || p.Equals("hundred", StringComparison.OrdinalIgnoreCase) || p.Equals("thousand", StringComparison.OrdinalIgnoreCase)))
                foreach (string p in parts)
                    tokens.Add(new Token(p, s));
            else
                tokens.Add(new Token(w, s));
        }

        var output = new List<string>();
        int i = 0;
        while (i < tokens.Count)
        {
            var (end, digits) = ReadNumber(tokens, i);
            if (end > i)
            {
                int firstSource = tokens[i].Source, lastSource = tokens[end - 1].Source;
                if (digits is not null)
                    output.Add(digits);
                else
                    for (int s = firstSource; s <= lastSource; s++)
                        output.Add(source[s]); // ambiguous: keep exactly what was heard
                while (end < tokens.Count && tokens[end].Source == lastSource)
                    end++;
                i = end;
            }
            else
            {
                output.Add(source[tokens[i].Source]);
                int src = tokens[i].Source;
                while (i < tokens.Count && tokens[i].Source == src)
                    i++;
            }
        }
        return string.Join(" ", output);
    }

    // Reads one number starting at tokens[start]. Returns (end, digits): end == start when nothing number-like starts here;
    // digits == null when the run is ambiguous (the caller keeps the words as heard).
    private static (int End, string? Digits) ReadNumber(List<Token> tokens, int start)
    {
        int j = start;
        bool negative = false;
        if (IsWord(tokens, j, "minus", "negative") && StartsNumber(tokens, j + 1))
        {
            negative = true;
            j++;
        }

        long total = 0, current = 0;
        bool any = false, anyWord = false, hadHundred = false;
        string? fraction = null;
        var last = Last.None;

        while (j < tokens.Count)
        {
            string w = tokens[j].Word;
            if (Small.TryGetValue(w, out int v))
            {
                bool allowed = v == 0
                    ? !any
                    : v < 10
                        ? !any || last is Last.Tens or Last.Hundred or Last.Thousand or Last.And
                        : !any || last is Last.Hundred or Last.Thousand or Last.And;
                if (!allowed)
                    return (j + 1, null);
                current += v;
                last = v == 0 ? Last.Zero : v < 10 ? Last.Unit : Last.Teen;
            }
            else if (Tens.TryGetValue(w, out v))
            {
                if (any && last is not (Last.Hundred or Last.Thousand or Last.And))
                    return (j + 1, null);
                current += v;
                last = Last.Tens;
            }
            else if (IsDigits(w, out long d))
            {
                // Digits join words only in "23 hundred", "2 thousand 300", "300 and five" style runs.
                bool allowed = !any ? d < 1000 : (last is Last.Thousand && d < 1000) || (last is Last.Hundred or Last.And && d < 100);
                if (!allowed)
                    return any ? (j + 1, null) : (start, null);
                current += d;
                last = Last.Digits;
                any = true;
                j++;
                continue;
            }
            else if (w.Equals("a", StringComparison.OrdinalIgnoreCase) && !any && IsWord(tokens, j + 1, "hundred", "thousand"))
            {
                current = 1;
                last = Last.Unit;
            }
            else if (w.Equals("hundred", StringComparison.OrdinalIgnoreCase))
            {
                if (!any)
                    break;
                if (hadHundred || current < 1 || current >= 100 || last is Last.And or Last.Zero)
                    return (j + 1, null);
                current *= 100;
                hadHundred = true;
                last = Last.Hundred;
            }
            else if (w.Equals("thousand", StringComparison.OrdinalIgnoreCase))
            {
                if (!any)
                    break;
                if (total != 0 || current < 1 || current > 999 || last is Last.And or Last.Zero)
                    return (j + 1, null);
                total = current * 1000;
                current = 0;
                hadHundred = false;
                last = Last.Thousand;
            }
            else if (w.Equals("and", StringComparison.OrdinalIgnoreCase))
            {
                if (last is not (Last.Hundred or Last.Thousand) || !StartsNumber(tokens, j + 1))
                    break;
                last = Last.And;
            }
            else if (w.Equals("point", StringComparison.OrdinalIgnoreCase))
            {
                int k = j + 1;
                var sb = new System.Text.StringBuilder();
                while (k < tokens.Count)
                {
                    string f = tokens[k].Word;
                    if (Small.TryGetValue(f, out int fd) && fd < 10)
                        sb.Append((char)('0' + fd));
                    else if (f.Equals("oh", StringComparison.OrdinalIgnoreCase) || f.Equals("o", StringComparison.OrdinalIgnoreCase))
                        sb.Append('0');
                    else if (f.All(char.IsAsciiDigit) && f.Length > 0)
                        sb.Append(f);
                    else
                        break;
                    k++;
                }
                if (sb.Length == 0 || last is Last.Hundred or Last.Thousand or Last.And)
                    break;
                fraction = sb.ToString();
                anyWord = true;
                any = true;
                j = k;
                break;
            }
            else
            {
                break;
            }

            any = true;
            anyWord = true;
            j++;
        }

        if (last == Last.And)
            j--; // a trailing "and" is not part of the number
        if (!any || !anyWord)
            return (start, null);
        string digits = (total + current).ToString(CultureInfo.InvariantCulture);
        if (fraction is not null)
            digits += "." + fraction;
        return (j, (negative ? "-" : "") + digits);
    }

    private static bool IsWord(List<Token> tokens, int j, params string[] words) =>
        j < tokens.Count && words.Any(w => tokens[j].Word.Equals(w, StringComparison.OrdinalIgnoreCase));

    private static bool StartsNumber(List<Token> tokens, int j) =>
        j < tokens.Count && (Small.ContainsKey(tokens[j].Word) || Tens.ContainsKey(tokens[j].Word)
                             || IsDigits(tokens[j].Word, out _) || IsWord(tokens, j, "point", "a"));

    private static bool IsDigits(string w, out long value)
    {
        value = 0;
        return w.Length is > 0 and <= 9 && w.All(char.IsAsciiDigit) && long.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
