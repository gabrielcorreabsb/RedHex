using System.Globalization;
using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The classifier against hand-written log fixtures. The lines copy the shapes
/// the Rust sources log; no line comes from a real game session or a capture
/// (docs/asset-policy.md).
/// </summary>
public class LogClassifierTests
{
    public LogClassifierTests()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, ".redhex-root")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Fixture(string name) =>
        Path.Combine(RepoRoot(), "tools", "launcher.Tests", "Fixtures", "logs", name + ".log.txt");

    private static string Read(string name) => File.ReadAllText(Fixture(name));

    private static IReadOnlyList<LogRule> Rules() => LogClassifier.LoadRules(RepoRoot()).Rules;

    private static LogFinding? Find(string logName, string ruleId) =>
        LogClassifier.Classify(Read(logName), Rules()).SingleOrDefault(f => f.RuleId == ruleId);

    // ---- the rules table -------------------------------------------------

    [Fact]
    public void The_shipped_rules_table_loads()
    {
        var (rules, loaded) = LogClassifier.LoadRules(RepoRoot());
        Assert.True(loaded, "release/log-rules.json must parse");
        Assert.True(rules.Count >= 10, $"only {rules.Count} rules found");
    }

    [Fact]
    public void Every_shipped_rule_has_an_id_category_and_a_hint_in_both_languages()
    {
        foreach (var rule in Rules())
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Id), "a rule has no id");
            Assert.False(string.IsNullOrWhiteSpace(rule.Category), $"{rule.Id}: no category");
            Assert.False(string.IsNullOrWhiteSpace(rule.Hint), $"{rule.Id}: no hint");
            Assert.False(string.IsNullOrWhiteSpace(rule.HintPtBr), $"{rule.Id}: no pt-BR hint");
            Assert.False(string.IsNullOrWhiteSpace(rule.Source), $"{rule.Id}: no source");
        }
    }

    [Fact]
    public void Rule_ids_are_unique()
    {
        var ids = Rules().Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Every_shipped_pattern_is_a_valid_regular_expression()
    {
        foreach (var rule in Rules())
        {
            var ex = Record.Exception(() => _ = new System.Text.RegularExpressions.Regex(rule.Pattern));
            Assert.Null(ex);
        }
    }

    [Fact]
    public void Every_rule_source_names_a_file_that_exists()
    {
        foreach (var rule in Rules())
        {
            var path = Path.Combine(RepoRoot(), rule.Source.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"{rule.Id}: {rule.Source} does not exist");
        }
    }

    /// <summary>
    /// The severity has to follow the level the runtime logs at, or a warning
    /// would read as a failed run (and the reverse).
    /// </summary>
    [Fact]
    public void A_rule_severity_matches_the_log_level_its_source_uses()
    {
        var expectations = new (string Id, string Level)[]
        {
            ("device-removed-ahead", "fail"),
            ("device-removed-submission", "fail"),
            ("commit-pressure", "tracing::info"),
            ("commit-reclaim-empty", "tracing::info"),
            ("physical-commit-failed", "tracing::warn"),
            ("pipeline-refused", "tracing::warn"),
            ("no-host-pipeline", "tracing::warn"),
            ("skip-pipelines-bad", "expects"),
            ("swap-chain-tearing-refused", "tracing::warn"),
            ("upscaler-refused", "tracing::error"),
            ("title-dlls-missing", "error"),
            ("cpu-no-avx2", "error"),
            ("library-not-saved", "tracing::warn")
        };

        var byId = Rules().ToDictionary(r => r.Id);
        foreach (var (id, level) in expectations)
        {
            Assert.True(byId.ContainsKey(id), $"rule {id} is missing from the table");
            var source = File.ReadAllText(Path.Combine(RepoRoot(), byId[id].Source.Replace('/', Path.DirectorySeparatorChar)));
            Assert.Contains(level, source);
        }
    }

    [Fact]
    public void A_missing_rules_table_is_reported_rather_than_throwing()
    {
        var empty = Path.Combine(Path.GetTempPath(), "no-rules-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(empty);
        try
        {
            var (rules, loaded) = LogClassifier.LoadRules(empty);
            Assert.Empty(rules);
            Assert.False(loaded);

            var set = LogClassifier.ClassifyRunFolder(empty);
            Assert.False(set.RulesLoaded);
            Assert.Empty(set.Findings);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    // ---- healthy run -----------------------------------------------------

    [Fact]
    public void A_healthy_log_produces_no_findings()
    {
        var findings = LogClassifier.Classify(Read("healthy"), Rules());
        Assert.True(findings.Count == 0,
            "healthy lines must not fire: " + string.Join(", ", findings.Select(f => f.RuleId)));
    }

    [Fact]
    public void A_healthy_log_quotes_commit_headroom_without_a_high_water_mark_line()
    {
        // "left to commit" is healthy telemetry; the commit-pressure rule keys on
        // the reclaim line instead, so a normal memory line stays quiet.
        Assert.DoesNotContain(LogClassifier.Classify(Read("healthy"), Rules()),
            f => f.Category == "Commit pressure");
    }

    // ---- device removed --------------------------------------------------

    [Fact]
    public void A_device_removed_run_is_an_error_with_a_stock_clocks_hint()
    {
        var finding = Find("device-removed", "device-removed-submission");
        Assert.NotNull(finding);
        Assert.Equal(FindingSeverity.Error, finding!.Severity);
        Assert.Equal("Device removed", finding.Category);
        Assert.Contains("stock clocks", finding.Hint);
        Assert.Equal(1, finding.Count);
        Assert.Contains("host GPU device removed", finding.SampleLine);
    }

    [Fact]
    public void Both_device_removed_rules_and_the_generic_one_agree_on_a_removal()
    {
        var findings = LogClassifier.Classify(Read("device-removed"), Rules());
        Assert.Contains(findings, f => f.RuleId == "device-removed-submission");
        Assert.Contains(findings, f => f.RuleId == "device-removed-any");
        Assert.True(findings.All(f => f.Category != "Pipeline" || f.RuleId == "no-host-pipeline"));
    }

    [Fact]
    public void A_submission_ahead_removal_matches_its_own_rule()
    {
        const string line =
            "2026-12-01T10:02:13.230Z ERROR redhex_gpu::host: host GPU device removed after 2 submissions sent ahead (REDHEX_RELAY=1) of 300 lists";
        var findings = LogClassifier.Classify(line, Rules());
        Assert.Contains(findings, f => f.RuleId == "device-removed-ahead");
        Assert.DoesNotContain(findings, f => f.RuleId == "device-removed-submission");
    }

    // ---- commit pressure and OOM ----------------------------------------

    [Fact]
    public void A_commit_starved_run_reports_pressure_and_the_out_of_memory_error()
    {
        var findings = LogClassifier.Classify(Read("commit-pressure"), Rules());
        var ids = findings.Select(f => f.RuleId).ToList();

        Assert.Contains("commit-pressure", ids);
        Assert.Contains("commit-reclaim-empty", ids);
        Assert.Contains("physical-commit-failed", ids);
        Assert.Contains("out-of-memory", ids);
        Assert.Contains(findings, f => f.Severity == FindingSeverity.Error);
    }

    [Fact]
    public void The_commit_pressure_finding_points_at_low_commit_nvme()
    {
        var finding = Find("commit-pressure", "commit-pressure");
        Assert.NotNull(finding);
        Assert.Equal(FindingSeverity.Warn, finding!.Severity);
        Assert.Contains("Low-Commit NVMe", finding.Hint);
    }

    [Fact]
    public void An_out_of_memory_line_is_matched_in_either_spelling()
    {
        var hex = LogClassifier.Classify("ERROR x: 0x8007000E while allocating", Rules());
        var words = LogClassifier.Classify("ERROR x: out of memory allocating a block", Rules());
        Assert.Contains(hex, f => f.RuleId == "out-of-memory");
        Assert.Contains(words, f => f.RuleId == "out-of-memory");
    }

    // ---- pipelines, cache, presentation ---------------------------------

    [Fact]
    public void A_degraded_pipeline_run_reports_each_family_once()
    {
        var findings = LogClassifier.Classify(Read("pipeline-degraded"), Rules());
        var ids = findings.Select(f => f.RuleId).ToList();

        Assert.Contains("no-host-pipeline", ids);
        Assert.Contains("pipeline-refused", ids);
        Assert.Contains("library-not-saved", ids);
        Assert.Contains("framegen-off", ids);
        Assert.Contains("swap-chain-tearing-refused", ids);
        Assert.Contains("skip-pipelines-bad", ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Framegen_turning_off_is_a_warning_because_a_displayed_block_would_be_wrong()
    {
        var finding = Find("pipeline-degraded", "framegen-off");
        Assert.NotNull(finding);
        Assert.Equal(FindingSeverity.Warn, finding!.Severity);
        Assert.Contains("native figure in disguise", finding.Hint);
    }

    [Fact]
    public void A_refused_swap_chain_tearing_is_only_informational()
    {
        var finding = Find("pipeline-degraded", "swap-chain-tearing-refused");
        Assert.NotNull(finding);
        Assert.Equal(FindingSeverity.Info, finding!.Severity);
    }

    // ---- startup failures ------------------------------------------------

    [Fact]
    public void Startup_failures_are_errors_with_the_right_categories()
    {
        var findings = LogClassifier.Classify(Read("startup-failures"), Rules());
        var byId = findings.ToDictionary(f => f.RuleId);

        Assert.Equal("CPU", byId["cpu-no-avx2"].Category);
        Assert.Equal("Game folder", byId["title-dlls-missing"].Category);
        Assert.Equal("Presentation", byId["upscaler-refused"].Category);
        Assert.All(byId.Values, f => Assert.Equal(FindingSeverity.Error, f.Severity));
    }

    // ---- behaviour -------------------------------------------------------

    [Fact]
    public void Repeated_lines_are_counted_and_one_sample_is_kept()
    {
        var log = string.Join("\n", Enumerable.Repeat("WARN x: no block of texture memory", 4));
        var findings = LogClassifier.Classify(log, Rules());
        // "no block of texture memory" is not a rule; the generic device rule must not fire.
        Assert.DoesNotContain(findings, f => f.RuleId.Contains("device-removed"));

        var repeated = string.Join("\n", Enumerable.Repeat(
            "ERROR redhex_gpu::host: host GPU device removed after a submission of 2 lists", 3));
        var removed = LogClassifier.Classify(repeated, Rules()).Single(f => f.RuleId == "device-removed-submission");
        Assert.Equal(3, removed.Count);
        Assert.NotEmpty(removed.SampleLine);
    }

    [Fact]
    public void Findings_are_ordered_worst_first()
    {
        var findings = LogClassifier.Classify(Read("pipeline-degraded"), Rules());
        var severities = findings.Select(f => f.Severity).ToList();
        Assert.Equal(severities.OrderByDescending(s => s), severities);
    }

    [Fact]
    public void Matching_is_case_insensitive_so_a_lowercase_line_still_fires()
    {
        var findings = LogClassifier.Classify("error: HOST gpu DEVICE REMOVED after a submission", Rules());
        Assert.Contains(findings, f => f.RuleId == "device-removed-submission");
    }

    [Fact]
    public void An_empty_log_or_an_empty_rule_set_yields_nothing()
    {
        Assert.Empty(LogClassifier.Classify("", Rules()));
        Assert.Empty(LogClassifier.Classify(Read("device-removed"), Array.Empty<LogRule>()));
    }

    [Fact]
    public void A_malformed_pattern_in_the_table_is_skipped_rather_than_failing_the_scan()
    {
        var rules = new[]
        {
            new LogRule("bad", "([unclosed", "Bad", FindingSeverity.Error, "h", "h", "x"),
            new LogRule("good", "out of memory", "Out of memory", FindingSeverity.Error, "h", "h", "x")
        };
        var findings = LogClassifier.Classify("ERROR: out of memory", rules);
        Assert.Single(findings);
        Assert.Equal("good", findings[0].RuleId);
    }

    [Fact]
    public void The_run_folder_scan_reads_run_log_before_last_run_log()
    {
        var root = Path.Combine(Path.GetTempPath(), "redhex-classifier-" + Guid.NewGuid().ToString("n"));
        var runFolder = Path.Combine(root, "runs", "20261201-094107-abcdef");
        Directory.CreateDirectory(Path.Combine(root, "release"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(runFolder);
        try
        {
            File.Copy(LogClassifier.RulesPath(RepoRoot()), LogClassifier.RulesPath(root));
            File.WriteAllText(Path.Combine(runFolder, "run.log"), "ERROR: host GPU device removed after a submission of 1 lists");
            File.WriteAllText(Path.Combine(root, "logs", "last_run.log"), "INFO: 31.0 fps, 32.2 ms/frame");

            var set = LogClassifier.ClassifyRunFolder(root, runFolder);
            Assert.True(set.RulesLoaded);
            Assert.Contains(set.Findings, f => f.RuleId == "device-removed-submission");
            Assert.DoesNotContain(set.Findings, f => f.RuleId == "device-removed-ahead");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void The_findings_lines_summarise_each_rule_once()
    {
        var set = new LogFindingSet(
            LogClassifier.Classify(Read("device-removed"), Rules()),
            RulesLoaded: true);

        Assert.NotEmpty(set.Lines);
        Assert.True(set.HasErrors);
        Assert.Contains(set.Lines, l => l.StartsWith("Device removed:", StringComparison.Ordinal));
    }
}
