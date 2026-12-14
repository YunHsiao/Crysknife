namespace Crysknife.Tests;

using DiffMatchPatch;

/// <summary>
/// Tests for the Patcher — the core diff/patch engine that drives Crysknife.
/// Exercises: Diff → Serialize → Deserialize → Apply roundtrip,
/// Decorator-based conditional patching, and Merge across IncrementalModes.
/// </summary>
public class PatcherTests : IDisposable
{
    // ──────────── Helpers ────────────

    private const string PluginName = "TestPlugin";

    private static readonly string IntermediateDir = Path.Combine(
        Path.GetDirectoryName(typeof(PatcherTests).Assembly.Location)!,
        "..", "..", "..", "Intermediate");

    private static CommentTagFormat MakeFormat()
    {
        return new CommentTagFormat(PluginName)
        {
            PrefixRegex = "",
            SuffixRegex = "",
            BeginRegex = @"\s*Begin",
            EndRegex = @"\s*End",
            PrefixCtor = "",
            SuffixCtor = "",
            BeginCtor = " Begin",
            EndCtor = " End",
        };
    }

    private Patcher MakePatcher(bool @protected = false, IncrementalMode mode = IncrementalMode.Disabled)
    {
        var patcher = new Patcher(@protected, mode);
        var format = MakeFormat();
        patcher.Injection = new InjectionRegex(format);
        patcher.CommentTag = format.Tag;
        patcher.Packers.Add(new CommentTagPacker(PluginName, format));
        patcher.Variables = new Dictionary<string, string>();
        // Point CurrentPatch to a temp file so Load() inside Generate() won't fail
        var patchBase = Path.Combine(_tempDir, "default_patch_" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(patchBase + patcher.DefaultExtension, "");
        patcher.CurrentPatch = patchBase;
        return patcher;
    }

    private readonly string _tempDir;

    public PatcherTests()
    {
        _tempDir = Path.Combine(IntermediateDir, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
        // Remove Intermediate dir itself if empty
        try { if (Directory.Exists(IntermediateDir) && Directory.GetFileSystemEntries(IntermediateDir).Length == 0) Directory.Delete(IntermediateDir); } catch { }
    }

    /// <summary>
    /// Simulates the full pipeline: original source → inject code → generate patch →
    /// serialize to file → deserialize from file → apply to original → verify.
    /// </summary>
    private string DiffSerializeDeserializeApply(Patcher patcher, string before, string after)
    {
        // Generate needs Load() for history — ensure an empty patch file exists
        var patchBase = GetPatchBase(patcher);
        EnsureEmptyPatchFile(patchBase, patcher.DefaultExtension);

        patcher.CurrentPatch = patchBase;
        var patches = patcher.Generate(before, after);

        // Save (serialize) to file
        patcher.Save(patches);
        var serialized = File.ReadAllText(patchBase + patcher.DefaultExtension);

        // Load (deserialize) from a fresh copy
        var patchBase2 = patchBase + "_rt";
        File.WriteAllText(patchBase2 + patcher.DefaultExtension, serialized);
        patcher.CurrentPatch = patchBase2;
        var deserialized = patcher.Load();

        // Apply to original
        patcher.Apply(deserialized, before, out var patched);
        return patched;
    }

    private string GetPatchBase(Patcher patcher)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        return Path.Combine(_tempDir, $"patch_{id}");
    }

    private static void EnsureEmptyPatchFile(string patchBase, string extension)
    {
        File.WriteAllText(patchBase + extension, "");
    }

    // ──────────── Diff → Apply Roundtrip ────────────

    [Fact]
    public void SingleLineInjection_RoundTrips()
    {
        var patcher = MakePatcher();

        var before = "void Foo() {\n    Original();\n}\n";
        var after = "void Foo() {\n    Original();\n    Added(); // TestPlugin\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);
        Assert.Equal(after, result);
    }

    [Fact]
    public void MultiLineInjection_RoundTrips()
    {
        var patcher = MakePatcher();

        var before = "void Foo() {\n    Original();\n}\n";
        var after = "void Foo() {\n    Original();\n// TestPlugin Begin\n    Line1();\n    Line2();\n// TestPlugin End\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);
        Assert.Equal(after, result);
    }

    [Fact]
    public void NextLineInjection_RoundTrips()
    {
        var patcher = MakePatcher();

        var before = "#include \"header.h\"\nvoid Foo() {}\n";
        var after = "// TestPlugin\n#include \"extra.h\"\n#include \"header.h\"\nvoid Foo() {}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);
        Assert.Equal(after, result);
    }

    [Fact]
    public void EmptyPatch_NoChanges()
    {
        var patcher = MakePatcher();

        var content = "void Foo() {\n    Original();\n}\n";
        // Same before and after = no patches generated
        // Generate() internally calls Load() then Merge(), but with empty history + no diff
        var patches = patcher.Generate(content, content);
        Assert.False(patches.IsValid());
    }

    [Fact]
    public void LargeFile_MultipleInjections_RoundTrips()
    {
        var patcher = MakePatcher();

        // Build a realistic source file (~200 lines)
        var lines = new List<string> { "#include \"pch.h\"", "" };
        for (int i = 0; i < 50; i++)
        {
            lines.Add($"void Function{i}() {{");
            lines.Add($"    DoSomething({i});");
            lines.Add("}");
            lines.Add("");
        }
        var before = string.Join("\n", lines) + "\n";

        // Inject at multiple locations
        var afterLines = new List<string>(lines);
        afterLines.Insert(6, "    Injected1(); // TestPlugin");
        afterLines.Insert(16, "// TestPlugin Begin");
        afterLines.Insert(17, "    InjectedBlock1();");
        afterLines.Insert(18, "    InjectedBlock2();");
        afterLines.Insert(19, "// TestPlugin End");
        var after = string.Join("\n", afterLines) + "\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);
        Assert.Equal(after, result);
    }

    // ──────────── Patch File Types ────────────

    [Fact]
    public void ProtectedMode_UsesDifferentExtension()
    {
        var protectedPatcher = MakePatcher(@protected: true);
        var normalPatcher = MakePatcher(@protected: false);

        Assert.Equal(".protected.patch", protectedPatcher.DefaultExtension);
        Assert.Equal(".patch", normalPatcher.DefaultExtension);
    }

    // ──────────── Apply with offset context ────────────

    [Fact]
    public void Apply_ToleratesMinorContextShift()
    {
        var patcher = MakePatcher();

        // Generate patch against original
        var before = "AAA\nBBB\nCCC\nDDD\nEEE\n";
        var after = "AAA\nBBB\nCCC\nINJECTED(); // TestPlugin\nDDD\nEEE\n";

        var patches = patcher.Generate(before, after);
        patcher.Save(patches);

        // Load and apply to a slightly modified version (extra line at top shifts everything)
        var deserialized = patcher.Load();
        var modified = "ZZZ\nAAA\nBBB\nCCC\nDDD\nEEE\n";
        PatchApplyStatus status = patcher.Apply(deserialized, modified, out string patched);

        Assert.Equal(PatchApplyStatus.Applied, status);
        Assert.Contains("INJECTED", patched);
        Assert.Contains("ZZZ", patched);
    }

    [Fact]
    public void Apply_FailedHunkUsesSurvivingContextAndWritesLiteralSource()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0;
        const string before = "Prefix\nSuffix\n";
        const string incoming = "Prefix\nPatch<T&>(); // TestPlugin\nSuffix\n";
        IPatchBundle patches = patcher.Generate(before, incoming);
        const string moved = "An unrelated header moved the original edit.\nPrefix\n";

        PatchApplyStatus status = patcher.Apply(patches, moved + "Local suffix", out string patched);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Equal(moved + "<<<<<<< HEAD\n=======\n" + incoming + ">>>>>>> Crysknife\nLocal suffix", patched);
    }

    [Theory]
    [InlineData("", 24)]
    [InlineData(" @Crysknife(MatchLength=10)", 10)]
    public void Generate_SavesCompleteLinesAndAppliesWithTheMatchWindow(string decorator, int matchLength)
    {
        Patcher patcher = MakePatcher();
        patcher.PatchContextLength = 5;
        patcher.MatchContentTolerance = 0.01f;
        const string header = "// outside leading context\n";
        const string prefix = "Original leading line ends in an anchor.\n";
        const string suffix = "Following anchor starts the original trailing line.\n";
        const string footer = "// outside trailing context\n";
        string edit = "Added(); // TestPlugin" + decorator + "\n";
        patcher.Save(patcher.Generate(header + prefix + suffix + footer, header + prefix + edit + suffix + footer));
        string path = patcher.CurrentPatch + patcher.DefaultExtension;
        string saved = File.ReadAllText(path);
        Assert.EndsWith(" @@", saved.Split('\n')[0]);
        Assert.Contains(" " + DiffMatchPatch.EncodeUri(prefix) + "\n", saved);
        Assert.Contains(" " + DiffMatchPatch.EncodeUri(suffix) + "\n", saved);
        File.WriteAllText(path, saved.Replace("\n", "\r\n"));
        patcher.PatchContextLength = 250;

        string localPrefix = "Different leading line: " + prefix[^matchLength..];
        string localSuffix = suffix[..matchLength] + "a different trailing line.\n";
        PatchApplyStatus status = patcher.Apply(patcher.Load(), header + localPrefix + localSuffix + footer, out string applied);
        Assert.Equal(PatchApplyStatus.Applied, status);
        Assert.Equal(header + localPrefix + edit + localSuffix + footer, applied);

        string changedAnchor = localPrefix[..^matchLength] + "!" + localPrefix[^(matchLength - 1)..];
        status = patcher.Apply(patcher.Load(), header + changedAnchor + localSuffix + footer, out _);
        Assert.Equal(PatchApplyStatus.Conflicted, status);

        status = patcher.Apply(patcher.Load(), "Completely different source.\n", out string conflicted);
        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Contains("=======\n" + prefix + edit + suffix + ">>>>>>> Crysknife\n", conflicted);
        Assert.DoesNotContain(header, conflicted);
        Assert.DoesNotContain(footer, conflicted);
    }

    [Fact]
    public void Apply_ReplaysCleanHunkWhenLocalChangesAreOutsideItsMatchWindow()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0.01f;
        string prefix = "Original line " + new string('p', 40) + "\n";
        string suffix = new string('s', 40) + " original tail\n";
        const string edit = "Added();\n";
        Patch cleanHunk = new()
        {
            Length1 = prefix.Length + suffix.Length,
            Length2 = prefix.Length + edit.Length + suffix.Length,
            Diffs = new List<Diff> { new(Operation.Equal, prefix), new(Operation.Insert, edit), new(Operation.Equal, suffix) }
        };
        string saved = "@@ -1,8 +1,13 @@\n Missing%0a\n+Lost%0a\n" + cleanHunk;
        File.WriteAllText(patcher.CurrentPatch + patcher.DefaultExtension, saved);
        string localPrefix = prefix.Replace("Original line", "Edited local line");

        PatchApplyStatus status = patcher.Apply(patcher.Load(), prefix + suffix, out string patched, localPrefix + suffix);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Contains("=======\nMissing\nLost\n>>>>>>> Crysknife\n", patched);
        Assert.Contains(localPrefix + edit + suffix, patched);
    }

    [Fact]
    public void Generate_ZeroContextSavesOnlyTheEdit()
    {
        Patcher patcher = MakePatcher();
        patcher.PatchContextLength = 0;
        const string edit = "Added(); // TestPlugin\n";
        patcher.Save(patcher.Generate("Before\nAfter\n", "Before\n" + edit + "After\n"));

        string saved = File.ReadAllText(patcher.CurrentPatch + patcher.DefaultExtension);
        Assert.DoesNotContain("Before", saved);
        Assert.DoesNotContain("After", saved);
        Assert.False(patcher.Save(patcher.Load()));
    }

    [Fact]
    public void Generate_CompletesContextToFileEdgesAcrossUtf16Pairs()
    {
        Patcher patcher = MakePatcher(@protected: true);
        patcher.MatchContentTolerance = 0;
        const string symbol = "\U0001F43E";
        string prefix = "// head +% " + symbol + new string('p', 248) + "\n";
        string suffix = new string('s', 249) + symbol + " tail";
        const string edit = "Added(); // TestPlugin\n";
        patcher.Save(patcher.Generate(prefix + suffix, prefix + edit + suffix));

        IPatchBundle loaded = patcher.Load();
        Assert.False(patcher.Save(loaded));
        PatchApplyStatus status = patcher.Apply(loaded, "Changed", out string conflicted);
        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Contains("=======\n" + prefix + edit + suffix + "\n>>>>>>> Crysknife\n", conflicted);
    }

    [Fact]
    public void Generate_ContextEndingAtNewlinesKeepsAdjacentLinesOutsideTheHunk()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0;
        string line = new string('x', 249) + "\n";
        const string edit = "Added(); // TestPlugin\n";
        string before = "Header\n" + line + line + "Footer\n";
        string after = "Header\n" + line + edit + line + "Footer\n";
        patcher.Save(patcher.Generate(before, after));

        PatchApplyStatus status = patcher.Apply(patcher.Load(), "Changed\n", out string conflicted);
        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Contains("=======\n" + line + edit + line + ">>>>>>> Crysknife\n", conflicted);
    }

    [Fact]
    public void Apply_ConflictIncludesSavedContextOutsideDecoratedMatch()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0;
        string prefix = "// " + new string('a', 90) + "\nOriginalAnchor();\n";
        string suffix = "FollowingStatement();\n// " + new string('z', 90) + "\n";
        const string edit = "Added(); // TestPlugin @Crysknife(MatchContext=Upper,MatchLength=8)\n";
        patcher.Save(patcher.Generate(prefix + suffix, prefix + edit + suffix));

        PatchApplyStatus status = patcher.Apply(patcher.Load(), "LocalEdit();\n" + suffix, out string patched);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Contains("=======\n" + prefix + edit + suffix + ">>>>>>> Crysknife\n", patched);
    }

    [Fact]
    public void Apply_FailedHunksAtSameLocationRetainOrderAndCleanHunksStillApply()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0.01f;
        const string patchText = "@@ -80,6 +80,10 @@\n First%0a\n+One%0a\n" +
            "@@ -90,7 +90,11 @@\n Second%0a\n+Two%0a\n" +
            "@@ -100,5 +100,11 @@\n Last%0a\n+Three%0a\n";
        File.WriteAllText(patcher.CurrentPatch + patcher.DefaultExtension, patchText);

        PatchApplyStatus status = patcher.Apply(patcher.Load(), "Last\n", out string patched);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Equal("Last\nThree\n<<<<<<< HEAD\n=======\nFirst\nOne\n>>>>>>> Crysknife\n" +
            "<<<<<<< HEAD\n=======\nSecond\nTwo\n>>>>>>> Crysknife\n", patched);
    }

    [Fact]
    public void Apply_PartiallyMatchedSplitDeletionPreservesLocalText()
    {
        Patcher patcher = MakePatcher();
        string deleted = new string('a', 64) + new string('b', 32);
        const string incoming = "replacement\n";
        Patch hunk = new()
        {
            Length1 = deleted.Length + 2,
            Length2 = incoming.Length + 2,
            Diffs = new List<Diff>
            {
                new(Operation.Equal, "p"), new(Operation.Delete, deleted), new(Operation.Insert, incoming), new(Operation.Equal, "s")
            }
        };
        File.WriteAllText(patcher.CurrentPatch + patcher.DefaultExtension, hunk.ToString());
        string target = "p" + new string('a', 64) + new string('c', 32) + "s";

        PatchApplyStatus status = patcher.Apply(patcher.Load(), target, out string patched);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Equal("<<<<<<< HEAD\n=======\np" + incoming + "s\n>>>>>>> Crysknife\n" + target, patched);
    }

    [Fact]
    public void Apply_MixedResultPreservesLocalTaggedEdits()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0.01f;
        const string patches = "@@ -1,6 +1,10 @@\n First%0a\n+One%0a\n" +
            "@@ -20,5 +20,11 @@\n Last%0a\n+Three%0a\n";
        File.WriteAllText(patcher.CurrentPatch + patcher.DefaultExtension, patches);
        const string clean = "Changed\nLast\n";
        const string local = "Changed\nKeepMyEdit(); // TestPlugin\nLast\n";

        PatchApplyStatus status = patcher.Apply(patcher.Load(), clean, out string patched, local);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Equal("<<<<<<< HEAD\n=======\nFirst\nOne\n>>>>>>> Crysknife\n" +
            local + "Three\n", patched);
    }

    [Fact]
    public void Apply_AlreadyAppliedTaglessHunkKeepsSubsequentConflictOffset()
    {
        Patcher patcher = MakePatcher();
        patcher.MatchContentTolerance = 0;
        const string patches = "@@ -1,2 +1,10 @@\n A%0a\n+Present%0a\n" +
            "@@ -11,4 +11,8 @@\n Old%0a\n+New%0a\n";
        File.WriteAllText(patcher.CurrentPatch + patcher.DefaultExtension, patches);

        PatchApplyStatus status = patcher.Apply(patcher.Load(), "A\nPresent\n123456\n", out string patched);

        Assert.Equal(PatchApplyStatus.Conflicted, status);
        Assert.Equal("A\nPresent\n<<<<<<< HEAD\n=======\nOld\nNew\n>>>>>>> Crysknife\n123456\n", patched);
    }

    // ──────────── Decorator: IsTruthy conditional skip ────────────

    [Fact]
    public void Decorator_IsTruthy_SkipsWhenFalse()
    {
        var patcher = MakePatcher();
        patcher.Variables = new Dictionary<string, string> { { "FEATURE_ENABLED", "0" } };

        var before = "void Foo() {\n    Original();\n}\n";
        // The decorator @Crysknife(IsTruthy=FEATURE_ENABLED) makes this patch conditional
        var after = "void Foo() {\n    Original();\n    Conditional(); // TestPlugin @Crysknife(IsTruthy=FEATURE_ENABLED)\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);

        // With FEATURE_ENABLED=0, the patch should be skipped
        Assert.DoesNotContain("Conditional", result);
    }

    [Fact]
    public void Decorator_IsTruthy_AppliesWhenTrue()
    {
        var patcher = MakePatcher();
        patcher.Variables = new Dictionary<string, string> { { "FEATURE_ENABLED", "1" } };

        var before = "void Foo() {\n    Original();\n}\n";
        var after = "void Foo() {\n    Original();\n    Conditional(); // TestPlugin @Crysknife(IsTruthy=FEATURE_ENABLED)\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);

        Assert.Contains("Conditional", result);
    }

    [Fact]
    public void Decorator_IsTruthy_NegatedVariable()
    {
        var patcher = MakePatcher();
        patcher.Variables = new Dictionary<string, string> { { "FEATURE_DISABLED", "1" } };

        var before = "void Foo() {\n    Original();\n}\n";
        // !FEATURE_DISABLED means: skip when FEATURE_DISABLED is truthy
        var after = "void Foo() {\n    Original();\n    Conditional(); // TestPlugin @Crysknife(IsTruthy=!FEATURE_DISABLED)\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);

        // FEATURE_DISABLED=1 is truthy, negated → should skip
        Assert.DoesNotContain("Conditional", result);
    }

    // ──────────── Decorator: NewerThan / OlderThan ────────────

    [Fact]
    public void Decorator_NewerThan_SkipsOnOlderEngine()
    {
        Utils.CurrentEngineVersion = EngineVersion.Create("5.2.0");
        var patcher = MakePatcher();

        var before = "void Foo() {\n    Original();\n}\n";
        var after = "void Foo() {\n    Original();\n    NewApi(); // TestPlugin @Crysknife(NewerThan=5.3)\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);

        Assert.DoesNotContain("NewApi", result);

        // Cleanup
        Utils.CurrentEngineVersion = EngineVersion.Create("0.0.0");
    }

    [Fact]
    public void Decorator_NewerThan_AppliesOnNewerEngine()
    {
        Utils.CurrentEngineVersion = EngineVersion.Create("5.4.0");
        var patcher = MakePatcher();

        var before = "void Foo() {\n    Original();\n}\n";
        var after = "void Foo() {\n    Original();\n    NewApi(); // TestPlugin @Crysknife(NewerThan=5.3)\n}\n";

        var result = DiffSerializeDeserializeApply(patcher, before, after);

        Assert.Contains("NewApi", result);

        Utils.CurrentEngineVersion = EngineVersion.Create("0.0.0");
    }

    // ──────────── Merge: IncrementalMode ────────────

    [Fact]
    public void Merge_Disabled_ReplacesAllPatches()
    {
        var patcher = MakePatcher(mode: IncrementalMode.Disabled);

        var original = "AAA\nBBB\nCCC\n";
        var patched1 = "AAA\nBBB\nOLD_INJECT(); // TestPlugin\nCCC\n";

        // Generate first set of patches (simulating history) and save
        var history = patcher.Generate(original, patched1);
        patcher.Save(history);

        // Now generate new patches against the same original, with different injection
        // Generate() internally loads the history and merges
        var patched2 = "AAA\nBBB\nNEW_INJECT(); // TestPlugin\nCCC\n";
        var newPatches = patcher.Generate(original, patched2);
        patcher.Save(newPatches);

        // Load and apply — should contain NEW_INJECT (Disabled mode replaces all)
        var deserialized = patcher.Load();
        patcher.Apply(deserialized, original, out var result);

        Assert.Contains("NEW_INJECT", result);
    }

    [Fact]
    public void Merge_Aggressive_PreservesUnchangedPatchesWhenStart1OrderIsStale()
    {
        var patcher = MakePatcher(mode: IncrementalMode.Aggressive);

        // Two distant injections so sequential apply is sensitive to hunk order.
        var lines = Enumerable.Range(0, 80).Select(i => $"void Func{i}() {{ Call({i}); }}").ToList();
        var before = string.Join("\n", lines) + "\n";

        var afterLines = new List<string>(lines);
        var earlyIdx = afterLines.FindIndex(line => line.Contains("Func10()", StringComparison.Ordinal));
        afterLines.Insert(earlyIdx + 1, "    EarlyInject(); // TestPlugin");
        var lateIdx = afterLines.FindIndex(line => line.Contains("Func60()", StringComparison.Ordinal));
        afterLines.Insert(lateIdx + 1, "    LateInject(); // TestPlugin");
        var after = string.Join("\n", afterLines) + "\n";

        var history = patcher.Generate(before, after);
        Assert.True(history.IsValid());
        patcher.Save(history);

        var patchPath = patcher.CurrentPatch + patcher.DefaultExtension;
        var historyText = File.ReadAllText(patchPath);
        File.WriteAllText(patchPath, InvertPatchHunkOrder(historyText));
        var staleHeaders = GetPatchHeaders(File.ReadAllText(patchPath));

        // Regenerate against identical after content — Aggressive must keep history coords.
        var merged = patcher.Generate(before, after);
        patcher.Save(merged);
        var regeneratedText = File.ReadAllText(patchPath);
        var regeneratedHeaders = GetPatchHeaders(regeneratedText);

        Assert.Equal(staleHeaders, regeneratedHeaders);
        Assert.Contains("EarlyInject", regeneratedText, StringComparison.Ordinal);
        Assert.Contains("LateInject", regeneratedText, StringComparison.Ordinal);
    }

    private static List<string> GetPatchHeaders(string PatchText)
    {
        return PatchText.Split('\n')
            .Where(line => line.StartsWith("@@ ", StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    /// Swap the first two hunks and exchange their start coordinates so the patch list
    /// order no longer matches real file order (stale Start1 after long-lived merges).
    /// </summary>
    private static string InvertPatchHunkOrder(string PatchText)
    {
        var normalized = PatchText.Replace("\r\n", "\n");
        var hunks = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var line in normalized.Split('\n'))
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal) && current.Length > 0)
            {
                hunks.Add(current.ToString().TrimEnd('\n'));
                current.Clear();
            }
            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }
        if (current.Length > 0) hunks.Add(current.ToString().TrimEnd('\n'));

        Assert.True(hunks.Count >= 2, "Expected at least two patch hunks");

        var header = new System.Text.RegularExpressions.Regex(
            @"^@@ -(\d+),(\d+) \+(\d+),(\d+) @@",
            System.Text.RegularExpressions.RegexOptions.Multiline);

        var match0 = header.Match(hunks[0]);
        var match1 = header.Match(hunks[1]);
        Assert.True(match0.Success && match1.Success);

        string SwapHeader(string Hunk, System.Text.RegularExpressions.Match From, System.Text.RegularExpressions.Match To)
        {
            var Replacement = $"@@ -{To.Groups[1].Value},{From.Groups[2].Value} +{To.Groups[3].Value},{From.Groups[4].Value} @@";
            return header.Replace(Hunk, Replacement, 1);
        }

        var swapped0 = SwapHeader(hunks[0], match0, match1);
        var swapped1 = SwapHeader(hunks[1], match1, match0);
        var rest = string.Concat(hunks.Skip(2).Select(hunk => "\n" + hunk));
        return swapped1 + "\n" + swapped0 + rest;
    }

    // ──────────── PatchContextLength ────────────

    [Fact]
    public void PatchContextLength_IsConfigurable()
    {
        var patcher = MakePatcher();
        Assert.Equal(250, patcher.PatchContextLength); // Default

        patcher.PatchContextLength = 100;
        Assert.Equal(100, patcher.PatchContextLength);
    }

    // ──────────── MatchContentTolerance ────────────

    [Fact]
    public void MatchContentTolerance_IsConfigurable()
    {
        var patcher = MakePatcher();
        Assert.Equal(0.4f, patcher.MatchContentTolerance);

        patcher.MatchContentTolerance = 0.6f;
        Assert.Equal(0.6f, patcher.MatchContentTolerance);
    }

    // ──────────── GetSourcePath ────────────

    [Theory]
    [InlineData("Runtime/Foo.cpp.patch", "Runtime/Foo.cpp")]
    [InlineData("Runtime/Foo.cpp.protected.patch", "Runtime/Foo.cpp")]
    [InlineData("Runtime/Foo.cpp", "Runtime/Foo.cpp")]  // Not a patch file
    public void GetSourcePath_StripsExtension(string input, string expected)
    {
        Assert.Equal(expected, Patcher.GetSourcePath(input));
    }
}
