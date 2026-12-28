using System.Text.Json;
using ModelFit.Core;

namespace ModelFit.Tests;

public class WorkspaceTests
{
    [Fact]
    public void EqualsCheckSupportsWhitespaceAndCaseNormalization()
    {
        var results = Evaluate(
            """{"checks":[{"id":"schema","type":"schema"},{"id":"intent","type":"equals","field":"intent","normalize":"lower"}],"output_schema":{"type":"object","required":["intent"],"properties":{"intent":{"type":"string"}}}}""",
            """{"intent":"return"}""",
            """{"intent":"  RETURN  "}""");

        Assert.True(results.Single(result => result.Id == "intent").Passed);
    }

    [Fact]
    public void NumberCloseAllowsMatchingNullsAndHonorsTolerance()
    {
        var task = """{"checks":[{"id":"schema","type":"schema"},{"id":"amount","type":"number_close","field":"amount","tolerance":0.01}],"output_schema":{"type":"object","required":["amount"],"properties":{"amount":{"type":["number","null"]}}}}""";
        Assert.True(Evaluate(task, """{"amount":null}""", """{"amount":null}""").Last().Passed);
        Assert.False(Evaluate(task, """{"amount":null}""", """{"amount":0}""").Last().Passed);
        Assert.True(Evaluate(task, """{"amount":14.99}""", """{"amount":14.995}""").Last().Passed);
    }

    [Fact]
    public void MentionsExpectedRequiresEveryStringInExpectedArray()
    {
        var task = """{"checks":[{"id":"schema","type":"schema"},{"id":"mention","type":"mentions_expected","field":"reply","expected_key":"must_mention"}],"output_schema":{"type":"object","required":["reply"],"properties":{"reply":{"type":"string"}}}}""";
        var expected = """{"must_mention":["refund","31/01/2027"]}""";
        Assert.True(Evaluate(task, expected, """{"reply":"refund by 31/01/2027"}""").Last().Passed);
        Assert.False(Evaluate(task, expected, """{"reply":"refund is available"}""").Last().Passed);
    }

    [Fact]
    public void SchemaValidationChecksNestedObjectsArraysAndConstraints()
    {
        var task = """{"checks":[{"id":"schema","type":"schema"}],"output_schema":{"type":"object","required":["details"],"properties":{"details":{"type":"object","required":["codes"],"properties":{"codes":{"type":"array","minItems":1,"items":{"type":"string","enum":["A","B"]}}}}}}}""";
        Assert.True(Evaluate(task, "{}", """{"details":{"codes":["A","B"]}}""").Single().Passed);
        Assert.False(Evaluate(task, "{}", """{"details":{"codes":["C"]}}""").Single().Passed);
        Assert.False(Evaluate(task, "{}", """{"details":{"codes":[]}}""").Single().Passed);
    }

    [Fact]
    public void SchemaValidationResolvesLocalReferencesAndFailsClosedOnUnsupportedReferences()
    {
        var task = """{"checks":[{"id":"schema","type":"schema"}],"output_schema":{"type":"object","properties":{"count":{"$ref":"#/$defs/nonnegative"}},"$defs":{"nonnegative":{"type":"integer","minimum":0}}}}""";
        Assert.True(Evaluate(task, "{}", """{"count":2}""").Single().Passed);
        Assert.False(Evaluate(task, "{}", """{"count":-1}""").Single().Passed);

        var unsupported = """{"checks":[{"id":"schema","type":"schema"}],"output_schema":{"type":"object","properties":{"count":{"$ref":"https://invalid.example/schema"}}}}""";
        Assert.False(Evaluate(unsupported, "{}", """{"count":2}""").Single().Passed);

        var malformed = """{"checks":[{"id":"schema","type":"schema"}],"output_schema":{"type":"object","properties":{"name":{"$ref":"#/%ZZ"}},"$defs":{"%ZZ":{"type":"string"}}}}""";
        Assert.False(Evaluate(malformed, "{}", """{"name":"valid"}""").Single().Passed);

        var format = """{"checks":[{"id":"schema","type":"schema"}],"output_schema":{"type":"object","properties":{"email":{"type":"string","format":"email"}}}}""";
        Assert.False(Evaluate(format, "{}", """{"email":"not-an-email"}""").Single().Passed);
    }

    [Fact]
    public void JudgeResultsAreDistinguishedFromNonApplicableChecks()
    {
        var task = """{"checks":[{"id":"schema","type":"schema"},{"id":"conditional_judge","type":"judge","field":"reply","when":{"expected":"needs_human","equals":true}}],"output_schema":{"type":"object","required":["reply"],"properties":{"reply":{"type":"string"}}}}""";
        using var taskDocument = JsonDocument.Parse(task);
        using var expectedDocument = JsonDocument.Parse("""{"needs_human":false}""");
        var results = CheckEvaluator.Evaluate(taskDocument.RootElement, expectedDocument.RootElement, """{"reply":"OK"}""");
        var judge = results.Single(result => result.Id == "conditional_judge");
        Assert.Null(judge.Passed);
        Assert.False(judge.PendingJudge);
    }

    [Fact]
    public void LatestRunUsesManifestTimestamp()
    {
        var root = CreateTempWorkspace();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "runs", "z-run"));
            Directory.CreateDirectory(Path.Combine(root, "runs", "a-run"));
            File.WriteAllText(Path.Combine(root, "runs", "z-run", "manifest.json"), """{"created_at":"2026-01-01T00:00:00Z"}""");
            File.WriteAllText(Path.Combine(root, "runs", "a-run", "manifest.json"), """{"created_at":"2026-02-01T00:00:00Z"}""");
            Assert.Equal("a-run", new Workspace(root).LatestRunId());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DemoGateHashesMatchAndSavedRunUsesTrustedJudge()
    {
        var workspace = new Workspace(DemoWorkspace());
        using var gate = JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace.Root, "modelfit.gate.json")));
        var taskHash = CanonicalJson.Hash(WorkspaceCanonicalizer.NormalizeTask(workspace.LoadTask()));
        Assert.Equal(gate.RootElement.GetProperty("task_hash").GetString(), taskHash);
        Assert.Equal("pass", GateChecker.Check(workspace, "gpt-6-luna").Status);

        var evaluation = RunEvaluator.Evaluate(workspace, workspace.LatestRunId());
        Assert.Equal("gpt-6-luna", evaluation.RecommendedModelId);
        Assert.Contains(evaluation.JudgeCalibrations, calibration => calibration.CheckId == "reply_quality" && calibration.Trusted);
        var cachedModel = evaluation.Models.Single(model => model.Id == "gpt-6-luna");
        Assert.Equal(0, cachedModel.CostUsd);
        Assert.True(cachedModel.CostPerCase > 0);
    }

    [Fact]
    public void CanonicalHashesNormalizeEquivalentFloatingPointTokens()
    {
        using var first = JsonDocument.Parse("""{"cost":1.00,"tiny":1e-07}""");
        using var second = JsonDocument.Parse("""{"cost":1.0,"tiny":0.0000001}""");
        Assert.Equal(CanonicalJson.Hash(first.RootElement), CanonicalJson.Hash(second.RootElement));
    }

    [Fact]
    public void MissingGateHashesCannotPass()
    {
        var root = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(root, "task.json"),
                """{"name":"test","prompt":{"system":"","user":""},"output_schema":{"type":"object"},"checks":[{"id":"schema","type":"schema","label":"Schema"}]}""");
            File.WriteAllText(Path.Combine(root, "cases.jsonl"), "");
            File.WriteAllText(Path.Combine(root, "modelfit.gate.json"), """{"version":1,"decision":"approved","deployment":"x"}""");
            Assert.Equal("stale", GateChecker.Check(new Workspace(root)).Status);
            Assert.Equal(2, GateChecker.Check(new Workspace(root)).ExitCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IReadOnlyList<CheckResult> Evaluate(string task, string expected, string output)
    {
        using var taskDocument = JsonDocument.Parse(task);
        using var expectedDocument = JsonDocument.Parse(expected);
        return CheckEvaluator.Evaluate(taskDocument.RootElement, expectedDocument.RootElement, output);
    }

    private static string DemoWorkspace()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        for (var index = 0; index < 6; index++)
            root = root.Parent ?? throw new DirectoryNotFoundException("Could not locate repository root from test output.");
        return Path.Combine(root.FullName, "examples", "christmas-returns");
    }

    private static string CreateTempWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), $"model-fit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
