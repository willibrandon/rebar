using System.Diagnostics;
using System.Reflection;
using System.Text;
using Scout;

if (args.Length == 1 && args[0] == "--version")
{
    AssemblyInformationalVersionAttribute? info = typeof(RegexAutomaton).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
    Console.WriteLine(info?.InformationalVersion ?? typeof(RegexAutomaton).Assembly.GetName().Version?.ToString() ?? "unknown");
    return;
}

if (args.Length != 0)
{
    throw new InvalidOperationException("Usage: Scout.RebarRunner [--version]");
}

byte[] raw;
using (MemoryStream stdin = new())
{
    Console.OpenStandardInput().CopyTo(stdin);
    raw = stdin.ToArray();
}

Config config = Config.Read(raw);
List<Sample> samples = config.Model switch
{
    "compile" => ModelCompile(config),
    "count" => ModelCount(config),
    "count-spans" => ModelCountSpans(config),
    "count-captures" => ModelCountCaptures(config),
    "grep" => ModelGrep(config),
    "grep-captures" => ModelGrepCaptures(config),
    "regex-redux" => ModelRegexRedux(config),
    _ => throw new InvalidOperationException($"unknown benchmark model '{config.Model}'"),
};

using Stream stdout = Console.OpenStandardOutput();
using StreamWriter writer = new(stdout, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
for (int index = 0; index < samples.Count; index++)
{
    writer.Write(samples[index].DurationNanoseconds);
    writer.Write(',');
    writer.Write(samples[index].Count);
    writer.WriteLine();
}

static List<Sample> ModelCompile(Config config)
{
    return RunAndCount(
        config,
        compiled => CountMatches(compiled, config.Haystack),
        () => Compile(config));
}

static List<Sample> ModelCount(Config config)
{
    CompiledRegex compiled = Compile(config);
    return Run(config, () => CountMatches(compiled, config.Haystack));
}

static List<Sample> ModelCountSpans(Config config)
{
    CompiledRegex compiled = Compile(config);
    return Run(config, () => SumMatchSpans(compiled, config.Haystack));
}

static List<Sample> ModelCountCaptures(Config config)
{
    CompiledCaptures compiled = CompileCaptures(config);
    return Run(config, () => CountCompiledCaptures(compiled, config.Haystack));
}

static List<Sample> ModelGrep(Config config)
{
    CompiledRegex compiled = Compile(config);
    return Run(config, () => GrepCompiled(compiled, config.Haystack));
}

static List<Sample> ModelGrepCaptures(Config config)
{
    if (config.Patterns.Count != 1)
    {
        throw new InvalidOperationException("grep-captures requires exactly one pattern");
    }

    RegexAutomaton regex = CompileOne(config.Patterns[0], config);
    return Run(config, () => GrepCaptures(regex, config.Haystack));
}

static CompiledRegex Compile(Config config)
{
    return config.Patterns.Count switch
    {
        0 => CompiledRegex.Empty,
        1 => new CompiledRegex(CompileOne(config.Patterns[0], config), null),
        _ => new CompiledRegex(null, PatternSet.Compile(
            config.Patterns,
            config.CaseInsensitive,
            multiLine: false,
            dotMatchesNewline: false,
            utf8: false,
            unicodeClasses: config.Unicode)),
    };
}

static RegexAutomaton CompileOne(byte[] pattern, Config config)
{
    return RegexAutomaton.Compile(
        pattern,
        config.CaseInsensitive,
        multiLine: false,
        dotMatchesNewline: false,
        utf8: false,
        unicodeClasses: config.Unicode);
}

static CompiledCaptures CompileCaptures(Config config)
{
    if (config.Patterns.Count == 1)
    {
        return new CompiledCaptures(CompileOne(config.Patterns[0], config), null, null);
    }

    var regexes = new RegexAutomaton[config.Patterns.Count];
    for (int index = 0; index < regexes.Length; index++)
    {
        regexes[index] = CompileOne(config.Patterns[index], config);
    }

    return new CompiledCaptures(null, Compile(config).PatternSet, regexes);
}

static long CountMatches(CompiledRegex compiled, ReadOnlySpan<byte> haystack)
{
    return compiled.Kind switch
    {
        CompiledRegexKind.Empty => 0,
        CompiledRegexKind.One => compiled.Regex!.CountMatches(haystack),
        _ => compiled.PatternSet!.CountMatches(haystack),
    };
}

static long SumMatchSpans(CompiledRegex compiled, ReadOnlySpan<byte> haystack)
{
    return compiled.Kind switch
    {
        CompiledRegexKind.Empty => 0,
        CompiledRegexKind.One => compiled.Regex!.SumMatchSpans(haystack),
        _ => compiled.PatternSet!.SumMatchSpans(haystack),
    };
}

static long CountCaptures(RegexAutomaton regex, ReadOnlySpan<byte> haystack)
{
    return regex.CountCaptures(haystack);
}

static long CountCompiledCaptures(CompiledCaptures compiled, ReadOnlySpan<byte> haystack)
{
    if (compiled.Regex is not null)
    {
        return CountCaptures(compiled.Regex, haystack);
    }

    PatternSet patternSet = compiled.PatternSet!;
    if (patternSet.CanSynthesizeWholePatternCaptures)
    {
        return patternSet.CountCaptures(haystack);
    }

    RegexAutomaton[] regexes = compiled.Regexes!;
    long count = 0;
    int offset = 0;
    while (offset <= haystack.Length)
    {
        PatternSetMatch? match = patternSet.Find(haystack, offset);
        if (match is null)
        {
            return count;
        }

        RegexCaptures? captures = regexes[match.Value.PatternId].FindCaptures(haystack, offset);
        if (captures is null || captures.Match.Start != match.Value.Match.Start)
        {
            throw new InvalidOperationException("pattern-set capture match disagreed with selected pattern");
        }

        count += captures.ParticipatingCount();
        RegexMatch span = match.Value.Match;
        offset = span.Length == 0 ? Math.Min(span.End + 1, haystack.Length + 1) : span.End;
    }

    return count;
}

static long GrepCompiled(CompiledRegex compiled, ReadOnlySpan<byte> haystack)
{
    return compiled.Kind switch
    {
        CompiledRegexKind.Empty => 0,
        CompiledRegexKind.One => compiled.Regex!.CountMatchingLines(haystack),
        _ => Grep(haystack, line => IsMatch(compiled, line)),
    };
}

static long Grep(ReadOnlySpan<byte> haystack, LinePredicate isMatch)
{
    long count = 0;
    ForEachLine(haystack, line =>
    {
        if (isMatch(line))
        {
            count++;
        }
    });
    return count;
}

static long GrepCaptures(RegexAutomaton regex, ReadOnlySpan<byte> haystack)
{
    long count = 0;
    ForEachLine(haystack, line =>
    {
        count += regex.CountCaptures(line);
    });
    return count;
}

static List<Sample> ModelRegexRedux(Config config)
{
    return Run(config, () => RegexRedux(config));
}

static long RegexRedux(Config config)
{
    var result = new StringBuilder();
    byte[] sequence = config.Haystack;
    int initialLength = sequence.Length;

    sequence = RegexReduxReplaceAll(
        sequence,
        CompileRegexReduxPattern(@">[^\n]*\n|\n", config),
        []);
    int cleanedLength = sequence.Length;

    string[] variants =
    [
        @"agggtaaa|tttaccct",
        @"[cgt]gggtaaa|tttaccc[acg]",
        @"a[act]ggtaaa|tttacc[agt]t",
        @"ag[act]gtaaa|tttac[agt]ct",
        @"agg[act]taaa|ttta[agt]cct",
        @"aggg[acg]aaa|ttt[cgt]ccct",
        @"agggt[cgt]aa|tt[acg]accct",
        @"agggta[cgt]a|t[acg]taccct",
        @"agggtaa[cgt]|[acg]ttaccct",
    ];
    for (int index = 0; index < variants.Length; index++)
    {
        string variant = variants[index];
        long count = RegexReduxCount(sequence, CompileRegexReduxPattern(variant, config));
        result.Append(variant);
        result.Append(' ');
        result.AppendLine(count.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    (RegexAutomaton Regex, byte[] Replacement)[] substitutions =
    [
        (CompileRegexReduxPattern(@"tHa[Nt]", config), "<4>"u8.ToArray()),
        (CompileRegexReduxPattern(@"aND|caN|Ha[DS]|WaS", config), "<3>"u8.ToArray()),
        (CompileRegexReduxPattern(@"a[NSt]|BY", config), "<2>"u8.ToArray()),
        (CompileRegexReduxPattern(@"<[^>]*>", config), "|"u8.ToArray()),
        (CompileRegexReduxPattern(@"\|[^|][^|]*\|", config), "-"u8.ToArray()),
    ];
    for (int index = 0; index < substitutions.Length; index++)
    {
        sequence = RegexReduxReplaceAll(sequence, substitutions[index].Regex, substitutions[index].Replacement);
    }

    result.AppendLine();
    result.AppendLine(initialLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
    result.AppendLine(cleanedLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
    result.AppendLine(sequence.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));

    const string expected = """
agggtaaa|tttaccct 6
[cgt]gggtaaa|tttaccc[acg] 26
a[act]ggtaaa|tttacc[agt]t 86
ag[act]gtaaa|tttac[agt]ct 58
agg[act]taaa|ttta[agt]cct 113
aggg[acg]aaa|ttt[cgt]ccct 31
agggt[cgt]aa|tt[acg]accct 31
agggta[cgt]a|t[acg]taccct 32
agggtaa[cgt]|[acg]ttaccct 43

1016745
1000000
547899

""";
    if (result.ToString() != expected)
    {
        throw new InvalidOperationException("regex-redux output did not match expected output:\n" + result);
    }

    return sequence.Length;
}

static RegexAutomaton CompileRegexReduxPattern(string pattern, Config config)
{
    return CompileOne(Encoding.UTF8.GetBytes(pattern), config);
}

static long RegexReduxCount(ReadOnlySpan<byte> haystack, RegexAutomaton regex)
{
    long count = 0;
    int searchAt = 0;
    while (searchAt <= haystack.Length)
    {
        RegexMatch? match = regex.Find(haystack, searchAt);
        if (match is null)
        {
            return count;
        }

        count++;
        searchAt = match.Value.Length == 0
            ? Math.Min(match.Value.End + 1, haystack.Length + 1)
            : match.Value.End;
    }

    return count;
}

static byte[] RegexReduxReplaceAll(ReadOnlySpan<byte> haystack, RegexAutomaton regex, ReadOnlySpan<byte> replacement)
{
    using var output = new MemoryStream(haystack.Length);
    int copyStart = 0;
    int searchAt = 0;
    while (searchAt <= haystack.Length)
    {
        RegexMatch? match = regex.Find(haystack, searchAt);
        if (match is null)
        {
            output.Write(haystack[copyStart..]);
            return output.ToArray();
        }

        output.Write(haystack[copyStart..match.Value.Start]);
        output.Write(replacement);
        copyStart = match.Value.End;
        searchAt = match.Value.Length == 0
            ? Math.Min(match.Value.End + 1, haystack.Length + 1)
            : match.Value.End;
    }

    output.Write(haystack[copyStart..]);
    return output.ToArray();
}

static bool IsMatch(CompiledRegex compiled, ReadOnlySpan<byte> haystack)
{
    return compiled.Kind switch
    {
        CompiledRegexKind.Empty => false,
        CompiledRegexKind.One => compiled.Regex!.IsMatch(haystack),
        _ => compiled.PatternSet!.IsMatch(haystack),
    };
}

static void ForEachLine(ReadOnlySpan<byte> haystack, LineAction onLine)
{
    int position = 0;
    while (position < haystack.Length)
    {
        int lineEnd = haystack[position..].IndexOf((byte)'\n');
        lineEnd = lineEnd < 0 ? haystack.Length : position + lineEnd;
        int contentEnd = lineEnd;
        if (contentEnd > position && haystack[contentEnd - 1] == (byte)'\r')
        {
            contentEnd--;
        }

        onLine(haystack[position..contentEnd]);
        if (lineEnd == haystack.Length)
        {
            return;
        }

        position = lineEnd + 1;
    }
}

static List<Sample> Run(Config config, Func<long> bench)
{
    return RunAndCount(config, count => count, bench);
}

static List<Sample> RunAndCount<T>(Config config, Func<T, long> count, Func<T> bench)
{
    Stopwatch warmup = Stopwatch.StartNew();
    for (int index = 0; index < config.MaxWarmupIters; index++)
    {
        T result = bench();
        _ = count(result);
        if (warmup.Elapsed.TotalNanoseconds >= config.MaxWarmupTime)
        {
            break;
        }
    }

    var samples = new List<Sample>();
    Stopwatch run = Stopwatch.StartNew();
    for (int index = 0; index < config.MaxIters; index++)
    {
        long start = Stopwatch.GetTimestamp();
        T result = bench();
        long elapsed = (long)Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        samples.Add(new Sample(elapsed, count(result)));
        if (run.Elapsed.TotalNanoseconds >= config.MaxTime)
        {
            break;
        }
    }

    return samples;
}

internal sealed class Config
{
    private Config()
    {
    }

    public string Model { get; private set; } = "";

    public List<byte[]> Patterns { get; } = [];

    public bool CaseInsensitive { get; private set; }

    public bool Unicode { get; private set; }

    public byte[] Haystack { get; private set; } = [];

    public int MaxIters { get; private set; }

    public int MaxWarmupIters { get; private set; }

    public long MaxTime { get; private set; }

    public long MaxWarmupTime { get; private set; }

    public static Config Read(ReadOnlySpan<byte> raw)
    {
        var config = new Config();
        while (!raw.IsEmpty)
        {
            OneKlv klv = OneKlv.Read(raw);
            raw = raw[klv.Length..];
            config.Set(klv);
        }

        return config;
    }

    private void Set(OneKlv klv)
    {
        switch (klv.Key)
        {
            case "name":
                break;
            case "model":
                Model = AsString(klv.Value.Span);
                break;
            case "pattern":
                Patterns.Add(klv.Value.ToArray());
                break;
            case "case-insensitive":
                CaseInsensitive = AsString(klv.Value.Span) == "true";
                break;
            case "unicode":
                Unicode = AsString(klv.Value.Span) == "true";
                break;
            case "haystack":
                Haystack = klv.Value.ToArray();
                break;
            case "max-iters":
                MaxIters = int.Parse(AsString(klv.Value.Span), System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "max-warmup-iters":
                MaxWarmupIters = int.Parse(AsString(klv.Value.Span), System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "max-time":
                MaxTime = long.Parse(AsString(klv.Value.Span), System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "max-warmup-time":
                MaxWarmupTime = long.Parse(AsString(klv.Value.Span), System.Globalization.CultureInfo.InvariantCulture);
                break;
            default:
                throw new InvalidOperationException($"unrecognized KLV key '{klv.Key}'");
        }
    }

    private static string AsString(ReadOnlySpan<byte> value)
    {
        return Encoding.UTF8.GetString(value);
    }
}

internal readonly record struct OneKlv(string Key, ReadOnlyMemory<byte> Value, int Length)
{
    public static OneKlv Read(ReadOnlySpan<byte> raw)
    {
        int keyEnd = raw.IndexOf((byte)':');
        if (keyEnd < 0)
        {
            throw new InvalidOperationException("invalid KLV item: missing first ':'");
        }

        string key = Encoding.UTF8.GetString(raw[..keyEnd]);
        raw = raw[(keyEnd + 1)..];

        int valueLenEnd = raw.IndexOf((byte)':');
        if (valueLenEnd < 0)
        {
            throw new InvalidOperationException("invalid KLV item: missing second ':'");
        }

        int valueLength = int.Parse(Encoding.UTF8.GetString(raw[..valueLenEnd]), System.Globalization.CultureInfo.InvariantCulture);
        ReadOnlySpan<byte> value = raw.Slice(valueLenEnd + 1, valueLength);
        if (raw[valueLenEnd + 1 + valueLength] != (byte)'\n')
        {
            throw new InvalidOperationException("invalid KLV item: missing line terminator");
        }

        return new OneKlv(key, value.ToArray(), keyEnd + 1 + valueLenEnd + 1 + valueLength + 1);
    }
}

internal readonly record struct Sample(long DurationNanoseconds, long Count);

internal readonly record struct CompiledRegex(RegexAutomaton? Regex, PatternSet? PatternSet)
{
    public static CompiledRegex Empty { get; } = new(null, null);

    public CompiledRegexKind Kind => Regex is not null
        ? CompiledRegexKind.One
        : PatternSet is not null ? CompiledRegexKind.Many : CompiledRegexKind.Empty;
}

internal readonly record struct CompiledCaptures(RegexAutomaton? Regex, PatternSet? PatternSet, RegexAutomaton[]? Regexes);

internal enum CompiledRegexKind
{
    Empty,
    One,
    Many,
}

internal delegate void LineAction(ReadOnlySpan<byte> line);

internal delegate bool LinePredicate(ReadOnlySpan<byte> line);
