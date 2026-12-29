using System.Net;
using System.Text;
using System.Text.Json;
using Kuttab.Core.Services;

partial class Replay
{
    // Same event handling as SpeechRecognitionService: segments, fresh text after a segment, late results.
    public static List<bool> Run(int surah, int ayah, List<string> words, List<(string Type, string Text)> events)
    {
        var r = new Replay { _isActive = true, _wordLookaheadEnabled = true, _wordLookaheadWords = 3 };
        r._pageAyas.Add(new PageAyaData { Surah = surah, AyaNumber = ayah, Words = words, InRange = true, WordStates = words.Select(_ => WordState.Hidden).ToList() });
        bool segmentEnded = false; string last = "";
        r.OnSpeechSegmentStarted(null, EventArgs.Empty);
        foreach (var (type, text) in events)
        {
            if (!r._isActive) break;
            if (type == "partial" && !string.IsNullOrWhiteSpace(text))
            {
                if (segmentEnded && !text.StartsWith(last, StringComparison.Ordinal)) r.OnSpeechSegmentStarted(null, EventArgs.Empty);
                segmentEnded = false; last = text;
                r.ProcessRecognizedText(text, false);
            }
            else if (type == "segment")
            {
                if (!string.IsNullOrWhiteSpace(text)) r.ProcessRecognizedText(text, false);
                segmentEnded = true;
            }
            else if (type == "results" && !string.IsNullOrWhiteSpace(text)) r.ProcessRecognizedText(text, true);
        }
        return r._pageAyas[0].WordStates.Select(s => s == WordState.Revealed).ToList();
    }
}

record Fail(string Reciter, int Surah, int Ayah, int Pos, string Word, string Heard, string Type, string Transcript);

static class Program
{
    const string Silent = "nothing recognized in ayah", NotHeard = "not transcribed", Misheard = "different word heard",
        Spelling = "spelled differently", Joined = "joined or split words", Matcher = "heard correctly, app lost position";

    static double Distance(string a, string b) => (double)QuranWordMatcher.LevenshteinDistance(a, b) / Math.Max(1, Math.Max(a.Length, b.Length));

    // For each expected word: what was heard in its place, allowing two words written as one and vice versa.
    static (string Heard, bool Joined)[] Align(List<string> exp, List<string> heard)
    {
        var e = exp.Select(QuranWordMatcher.Normalize).ToList(); var h = heard.Select(QuranWordMatcher.Normalize).ToList();
        int n = e.Count, m = h.Count; var cost = new double[n + 1, m + 1]; var op = new (int I, int J)[n + 1, m + 1];
        double Pair(int i, int j) => QuranWordMatcher.IsWordMatch(heard[j], exp[i]) ? Distance(e[i], h[j]) * 0.1 : Distance(e[i], h[j]) * 1.15;
        for (int i = 0; i <= n; i++) for (int j = 0; j <= m; j++)
        {
            if (i + j == 0) continue;
            double best = double.MaxValue;
            void Try(int di, int dj, Func<double> c) { if (i < di || j < dj) return; var v = cost[i - di, j - dj] + c(); if (v < best) { best = v; op[i, j] = (di, dj); } }
            Try(1, 1, () => Pair(i - 1, j - 1));
            Try(1, 0, () => 0.6); Try(0, 1, () => 0.6);
            Try(2, 1, () => { var d = Distance(e[i - 2] + e[i - 1], h[j - 1]); return d <= 0.35 ? d + 0.1 : 9; });
            Try(1, 2, () => { var d = Distance(e[i - 1], h[j - 2] + h[j - 1]); return d <= 0.35 ? d + 0.1 : 9; });
            cost[i, j] = best;
        }
        var res = new (string, bool)[n];
        for (int i = n, j = m; i + j > 0;)
        {
            var (di, dj) = op[i, j];
            var text = string.Join(" ", heard.Skip(j - dj).Take(dj));
            for (int k = i - di; k < i; k++) res[k] = (text, di + dj == 3);
            i -= di; j -= dj;
        }
        return res;
    }

    static string Csv(object? o) { var s = o?.ToString() ?? ""; return s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? '"' + s.Replace("\"", "\"\"") + '"' : s; }
    static void Write(string path, string header, IEnumerable<object?[]> rows) =>
        File.WriteAllLines(path, rows.Select(r => string.Join(",", r.Select(Csv))).Prepend(header), new UTF8Encoding(true));
    static string Pct(double a, double b) => b == 0 ? "-" : (100 * a / b).ToString("F1");

    static void Main(string[] args)
    {
        if (args[0] == "trace")
        {
            var tq = File.ReadLines(args[1]).Select(l => l.TrimStart('\uFEFF').Split('|')).Where(p => p.Length >= 3).ToDictionary(p => (int.Parse(p[0]), int.Parse(p[1])), p => p[2]);
            foreach (var line in File.ReadLines(args[2]))
            {
                var j = JsonDocument.Parse(line).RootElement;
                if (j.GetProperty("id").GetString() != args[3]) continue;
                var ev = j.GetProperty("events").EnumerateArray().Select(e => (Type: e[1].GetString()!, Text: e[2].GetString()!)).ToList();
                var pp = args[3].Split('/'); var wds = QuranWordMatcher.TokenizeWords(tq[(int.Parse(pp[1]), int.Parse(pp[2]))]);
                if (args.Length > 4) wds = wds.Skip(int.Parse(args[4])).ToList();
                foreach (var e in ev) Console.Error.WriteLine($"EVENT {e.Type}: {e.Text}");
                var g = Replay.Run(int.Parse(pp[1]), int.Parse(pp[2]), wds, ev);
                for (int i = 0; i < wds.Count; i++) Console.Error.WriteLine($"{i,3} {(g[i] ? "GREEN" : "RED  ")} {wds[i]}");
                return;
            }
            Console.Error.WriteLine("id not found"); return;
        }
        string outDir = args[0], quran = args[1], version = args[2];
        Directory.CreateDirectory(outDir);
        var text = File.ReadLines(quran).Select(l => l.TrimStart('\uFEFF').Split('|')).Where(p => p.Length >= 3).ToDictionary(p => (int.Parse(p[0]), int.Parse(p[1])), p => p[2]);
        var records = new Dictionary<string, JsonElement>();
        foreach (var line in args.Skip(3).SelectMany(File.ReadLines))
            try { var j = JsonDocument.Parse(line).RootElement; records[j.GetProperty("id").GetString()!] = j; } catch (JsonException) { }

        var fails = new List<Fail>(); var broken = new List<object?[]>(); var ayahs = new List<(string R, int S, int A, int Words, int Ok)>();
        var wordTotals = new Dictionary<string, (int N, int Ok)>();
        foreach (var (id, j) in records)
        {
            var p = id.Split('/'); var (rec, s, a) = (p[0], int.Parse(p[1]), int.Parse(p[2]));
            if (j.TryGetProperty("audioError", out var err)) { broken.Add([rec, s, a, "audio file: " + err.GetString()]); continue; }
            var events = j.GetProperty("events").EnumerateArray().Select(e => (Type: e[1].GetString()!, Text: e[2].GetString()!)).ToList();
            if (j.TryGetProperty("infraFail", out var inf) && inf.GetBoolean()) { broken.Add([rec, s, a, "recognizer: " + string.Join(" ", events.Where(e => e.Type is "error" or "timeout" or "exception" or "feed-error").Select(e => e.Type + " " + e.Text))]); continue; }
            var transcript = string.Join(" ", events.Where(e => e.Type is "segment" or "results" && e.Text.Trim() != "").Select(e => e.Text.Trim()));
            var heard = QuranWordMatcher.TokenizeWords(transcript);
            var words = QuranWordMatcher.TokenizeWords(text[(s, a)]);
            var green = Replay.Run(s, a, words, events); int first = 0;
            // The text of ayah 1 includes the basmala, but many recordings don't
            if (a == 1 && s != 1 && s != 9)
            {
                var rest = Replay.Run(s, a, words.Skip(4).ToList(), events);
                var plain = words.Skip(4).ToList();
                double Best(List<string> w) => Align(w, heard).Zip(w).Count(x => x.First.Heard is { Length: > 0 } t && QuranWordMatcher.IsWordMatch(t, x.Second));
                if (Best(words) - Best(plain) < 2) { green = rest; words = plain; first = 4; }
            }
            var al = Align(words, heard); int n = 0, ok = 0;
            for (int i = 0; i < words.Count; i++)
            {
                var norm = QuranWordMatcher.Normalize(words[i]); if (norm == "") continue;
                n++; if (green[i]) ok++;
                var t = wordTotals.GetValueOrDefault(norm); wordTotals[norm] = (t.N + 1, t.Ok + (green[i] ? 1 : 0));
                if (green[i]) continue;
                var (h, joined) = (al[i].Heard ?? "", al[i].Joined);
                var type = heard.Count == 0 ? Silent : h == "" ? NotHeard : joined ? Joined : QuranWordMatcher.IsWordMatch(h, words[i]) ? Matcher : Distance(norm, QuranWordMatcher.Normalize(h)) <= 0.5 ? Spelling : Misheard;
                fails.Add(new(rec, s, a, first + i + 1, words[i], h, type, transcript));
            }
            ayahs.Add((rec, s, a, n, ok));
        }
        fails = fails.OrderBy(f => f.Reciter).ThenBy(f => f.Surah).ThenBy(f => f.Ayah).ThenBy(f => f.Pos).ToList();
        Write(Path.Combine(outDir, "failed_words.csv"), "reciter,surah,ayah,word_no,word,heard,type,full_transcript", fails.Select(f => new object?[] { f.Reciter, f.Surah, f.Ayah, f.Pos, f.Word, f.Heard, f.Type, f.Transcript }));
        Write(Path.Combine(outDir, "not_tested.csv"), "reciter,surah,ayah,reason", broken);
        var byRec = ayahs.GroupBy(x => x.R).Select(g => new object?[] { g.Key, g.Count(), g.Sum(x => x.Words), g.Sum(x => x.Ok), Pct(g.Sum(x => x.Ok), g.Sum(x => x.Words)), g.Count(x => x.Ok == x.Words), fails.Where(f => f.Reciter == g.Key && f.Type == Silent).Select(f => (f.Surah, f.Ayah)).Distinct().Count() }).OrderByDescending(r => double.Parse((string)r[4]!)).ToList();
        Write(Path.Combine(outDir, "by_reciter.csv"), "reciter,ayahs,words,recognized,percent,perfect_ayahs,silent_ayahs", byRec);
        Write(Path.Combine(outDir, "by_surah.csv"), "surah,reciter,words,recognized,percent", ayahs.GroupBy(x => (x.S, x.R)).OrderBy(g => g.Key).Select(g => new object?[] { g.Key.S, g.Key.R, g.Sum(x => x.Words), g.Sum(x => x.Ok), Pct(g.Sum(x => x.Ok), g.Sum(x => x.Words)) }));
        var top = fails.Where(f => f.Type != Silent).GroupBy(f => QuranWordMatcher.Normalize(f.Word)).OrderByDescending(g => g.Count()).Select(g => new object?[] {
            g.First().Word, g.Count(), wordTotals[g.Key].N, Pct(g.Count(), wordTotals[g.Key].N), g.Select(f => f.Reciter).Distinct().Count(), string.Join(" | ", g.GroupBy(f => f.Heard == "" ? "-" : f.Heard).OrderByDescending(x => x.Count()).Take(4).Select(x => $"{x.Key} ×{x.Count()}")), g.GroupBy(f => f.Type).MaxBy(x => x.Count())!.Key }).ToList();
        Write(Path.Combine(outDir, "words_failing_most.csv"), "word,failures,occurrences,failure_percent,reciters,heard_instead,main_type", top);
        var types = fails.GroupBy(f => f.Type).OrderByDescending(g => g.Count()).Select(g => new object?[] { g.Key, g.Count(), Pct(g.Count(), fails.Count) }).ToList();

        string Table(string[] head, IEnumerable<object?[]> rows) => "<table><tr>" + string.Concat(head.Select(h => $"<th>{h}</th>")) + "</tr>" + string.Concat(rows.Select(r => "<tr>" + string.Concat(r.Select(c => $"<td dir=auto>{WebUtility.HtmlEncode(c?.ToString())}</td>")) + "</tr>\n")) + "</table>";
        int W = ayahs.Sum(x => x.Words), O = ayahs.Sum(x => x.Ok);
        File.WriteAllText(Path.Combine(outDir, "report.html"), $"""
            <!doctype html><meta charset=utf-8><title>Hifz recognition test</title>
            <style>body{"{"}font:15px sans-serif;margin:2em;max-width:1200px{"}"}table{"{"}border-collapse:collapse;margin:1em 0{"}"}td,th{"{"}border:1px solid #ccc;padding:4px 9px{"}"}th{"{"}background:#e8f0e8{"}"}</style>
            <h1>Hifz recognition test</h1><p>App code: {version}<br>{ayahs.Count} ayahs, {W} words, <b>{Pct(O, W)}% recognized</b>, {fails.Count} failed words, {broken.Count} ayahs not tested.</p>
            <h2>By reciter</h2>{Table(["Reciter", "Ayahs", "Words", "Recognized", "%", "Perfect ayahs", "Silent ayahs"], byRec)}
            <h2>Why words failed</h2>{Table(["Type", "Words", "%"], types)}
            <h2>Words failing most (silent ayahs excluded)</h2>{Table(["Word", "Failures", "Occurrences", "%", "Reciters", "Heard instead", "Main type"], top.Take(200))}
            <h2>Failed words{(fails.Count > 5000 ? " (first 5000, all in failed_words.csv)" : "")}</h2>{Table(["Reciter", "Surah", "Ayah", "No.", "Word", "Heard", "Type"], fails.Take(5000).Select(f => new object?[] { f.Reciter, f.Surah, f.Ayah, f.Pos, f.Word, f.Heard, f.Type }))}
            """);
        Console.WriteLine($"{ayahs.Count} ayahs, {W} words, {Pct(O, W)}% recognized, {fails.Count} failed words, {broken.Count} ayahs not tested\n");
        foreach (var r in byRec) Console.WriteLine($"  {r[0],-32} ayahs {r[1],5}  words {r[2],6}  {r[4],5}%  silent ayahs {r[6]}");
        Console.WriteLine(); foreach (var t in types) Console.WriteLine($"  {t[0],-38} {t[1],6}  {t[2]}%");
        Console.WriteLine($"\nReport: {Path.GetFullPath(Path.Combine(outDir, "report.html"))}");
    }
}
