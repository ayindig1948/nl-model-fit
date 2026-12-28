using System.Text.Json;

namespace ModelFit.Core;

public sealed record ModelSummary(
    string Id,
    string Label,
    int Calls,
    int NiceCases,
    int NaughtyCases,
    int UnstableCases,
    int ErrorCases,
    int BlockedCalls,
    int ErrorCalls,
    int SkippedCalls,
    double PassRate,
    double? Consistency,
    double ErrorRate,
    double? P95LatencyMs,
    double? CostPerCase,
    double CostUsd,
    int CriticalFailures,
    bool Complete,
    bool OnNiceList);

public sealed record JudgeCalibration(string CheckId, int Compared, int AgreementCount, double? Agreement, bool Trusted);
public sealed record RunEvaluation(string RunId, IReadOnlyList<ModelSummary> Models, string? RecommendedModelId,
    IReadOnlyList<JudgeCalibration> JudgeCalibrations);

public static class RunEvaluator
{
    public static RunEvaluation Evaluate(Workspace workspace, string runId)
    {
        var manifest = workspace.LoadRunManifest(runId);
        var task = manifest.GetProperty("task");
        var gate = task.GetProperty("gate");
        var manifestModels = manifest.GetProperty("models").EnumerateArray().ToList();
        var cases = manifest.GetProperty("cases").EnumerateArray().ToDictionary(
            value => value.GetProperty("id").GetString()!, value => value, StringComparer.Ordinal);
        var calls = workspace.LoadCalls(runId).ToList();
        var labels = workspace.LoadLabels();

        var judgeByRep = new Dictionary<(string ModelId, string CaseId, int Rep, string CheckId), (string Verdict, string TargetHash)>();
        var judgeByTarget = new Dictionary<(string CheckId, string TargetHash), string>();
        foreach (var call in calls.Where(call => StringProp(call, "kind") == "judge" && StringProp(call, "status") == "ok"))
        {
            var checkId = StringProp(call, "check_id");
            var targetHash = StringProp(call, "target_hash");
            if (checkId is null || targetHash is null || !TryParseJudge(StringProp(call, "output_text"), out var verdict))
                continue;
            judgeByRep[(StringProp(call, "target_model_id") ?? "", StringProp(call, "case_id") ?? "",
                IntProp(call, "rep"), checkId)] = (verdict, targetHash);
            judgeByTarget.TryAdd((checkId, targetHash), verdict);
        }

        var gateMinLabels = IntProp(gate, "judge_min_labels", 10);
        var gateMinAgreement = DoubleProp(gate, "judge_min_agreement", 0.8);
        var calibrations = new List<JudgeCalibration>();
        var trust = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var check in task.GetProperty("checks").EnumerateArray()
                     .Where(check => StringProp(check, "type") == "judge"))
        {
            var checkId = StringProp(check, "id")!;
            var checkLabels = labels.Where(label => StringProp(label, "check_id") == checkId)
                .GroupBy(label => StringProp(label, "target_hash")!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => StringProp(group.Last(), "verdict")!, StringComparer.Ordinal);
            var pairs = checkLabels.Where(label => judgeByTarget.ContainsKey((checkId, label.Key)))
                .Select(label => (Human: label.Value, Judge: judgeByTarget[(checkId, label.Key)])).ToList();
            var agrees = pairs.Count(pair => pair.Human == pair.Judge);
            double? agreement = pairs.Count == 0 ? null : (double)agrees / pairs.Count;
            var trusted = pairs.Count >= gateMinLabels && agreement >= gateMinAgreement;
            trust[checkId] = trusted;
            calibrations.Add(new JudgeCalibration(checkId, pairs.Count, agrees, agreement, trusted));
        }

        var candidates = calls.Where(call => StringProp(call, "kind") == "candidate").ToList();
        var summaries = new List<ModelSummary>();
        var plannedPerModel = manifestModels.Count == 0 ? 0 : IntProp(manifest, "planned_calls") / manifestModels.Count;
        var repetitions = IntProp(manifest, "repetitions", 1);
        var criticalTag = StringProp(gate, "critical_tag") ?? "critical";

        foreach (var model in manifestModels)
        {
            var id = StringProp(model, "id")!;
            var modelCalls = candidates.Where(call => StringProp(call, "model_id") == id).ToList();
            var nice = 0;
            var naughty = 0;
            var unstable = 0;
            var errorCases = 0;
            var measuredCases = 0;
            var consistentCases = 0;
            var criticalFailures = 0;

            foreach (var (caseId, caseRecord) in cases)
            {
                var expected = caseRecord.GetProperty("expected");
                var caseCalls = modelCalls.Where(call => StringProp(call, "case_id") == caseId)
                    .OrderBy(call => IntProp(call, "rep")).ToList();
                var outcomes = new List<bool?>();
                foreach (var call in caseCalls)
                {
                    var status = StringProp(call, "status");
                    if (status == "blocked")
                    {
                        var blockedCondition = task.TryGetProperty("blocked_passes_when", out var condition)
                            ? condition
                            : default;
                        var blockedPass = blockedCondition.ValueKind == JsonValueKind.Object &&
                                          expected.TryGetProperty(StringProp(blockedCondition, "expected")!, out var value) &&
                                          CheckEvaluator.JsonElementEquals(value, blockedCondition.GetProperty("equals"));
                        outcomes.Add(blockedPass);
                        continue;
                    }
                    if (status != "ok")
                    {
                        outcomes.Add(null);
                        continue;
                    }

                    var repPassed = true;
                    var judgeMissing = false;
                    foreach (var result in CheckEvaluator.Evaluate(task, expected, StringProp(call, "output_text")))
                    {
                        if (result.Passed == false)
                        {
                            repPassed = false;
                            continue;
                        }
                        if (!result.PendingJudge || !trust.GetValueOrDefault(result.Id))
                            continue;

                        if (judgeByRep.TryGetValue((id, caseId, IntProp(call, "rep"), result.Id), out var judged))
                        {
                            if (judged.Verdict == "naughty")
                                repPassed = false;
                        }
                        else
                        {
                            judgeMissing = true;
                        }
                    }
                    outcomes.Add(judgeMissing ? null : repPassed);
                }

                var valid = outcomes.Where(outcome => outcome.HasValue).Select(outcome => outcome!.Value).ToList();
                var caseVerdict = valid.Count == 0 ? "error" :
                    valid.All(outcome => outcome) ? "nice" :
                    valid.All(outcome => !outcome) ? "naughty" : "unstable";
                switch (caseVerdict)
                {
                    case "nice": nice++; break;
                    case "naughty": naughty++; break;
                    case "unstable": unstable++; break;
                    default: errorCases++; break;
                }
                if (valid.Count >= 2)
                {
                    measuredCases++;
                    if (valid.All(outcome => outcome == valid[0]))
                        consistentCases++;
                }
                if (caseVerdict != "nice" && caseRecord.TryGetProperty("tags", out var tags) &&
                    tags.EnumerateArray().Any(tag => tag.GetString() == criticalTag))
                    criticalFailures++;
            }

            var totalCases = cases.Count;
            var passRate = totalCases == 0 ? 0 : (double)nice / totalCases;
            double? consistency = measuredCases == 0 ? null : (double)consistentCases / measuredCases;
            var errorCalls = modelCalls.Count(call => StringProp(call, "status") == "error");
            var skippedCalls = modelCalls.Count(call => StringProp(call, "status") == "skipped");
            var blockedCalls = modelCalls.Count(call => StringProp(call, "status") == "blocked");
            var attempted = modelCalls.Count(call => StringProp(call, "status") is "ok" or "error");
            var errorRate = attempted == 0 ? 0 : (double)errorCalls / attempted;
            var successfulCalls = modelCalls.Where(call => StringProp(call, "status") == "ok").ToList();
            var latencies = successfulCalls.Where(call => call.TryGetProperty("latency_ms", out _))
                .Select(call => DoubleProp(call, "latency_ms")).Order().ToList();
            var p95 = Percentile(latencies, 95);
            var complete = skippedCalls == 0 && plannedPerModel - modelCalls.Count <= 0;
            var cost = successfulCalls.Where(call => !BoolProp(call, "cache_hit"))
                .Sum(call => DoubleProp(call, "cost_usd"));
            var costPerCase = CostPerNewCase(model, successfulCalls);
            var qualifies = passRate >= DoubleProp(gate, "min_pass_rate", 0.9) &&
                            criticalFailures <= IntProp(gate, "max_critical_failures") &&
                            (consistency is null || consistency >= DoubleProp(gate, "min_consistency", 0.9)) &&
                            errorRate <= DoubleProp(gate, "max_error_rate", 0.02) &&
                            (!gate.TryGetProperty("max_p95_latency_ms", out var maxLatency) ||
                             maxLatency.ValueKind == JsonValueKind.Null ||
                             (p95 is not null && p95 <= maxLatency.GetDouble())) &&
                            complete;

            summaries.Add(new ModelSummary(id, StringProp(model, "label") ?? id, modelCalls.Count,
                nice, naughty, unstable, errorCases, blockedCalls, errorCalls, skippedCalls, passRate,
                consistency, errorRate, p95, costPerCase, cost, criticalFailures, complete, qualifies));
        }

        var selected = summaries.Where(summary => summary.OnNiceList && summary.CostPerCase.HasValue)
            .OrderBy(summary => summary.CostPerCase)
            .ThenBy(summary => summary.P95LatencyMs ?? double.PositiveInfinity)
            .FirstOrDefault();
        return new RunEvaluation(runId, summaries, selected?.Id, calibrations);
    }

    private static double? CostPerNewCase(JsonElement model, IReadOnlyList<JsonElement> calls)
    {
        if (calls.Count == 0)
            return null;
        var cachedInputByCase = calls.Where(call => IntProp(call, "rep") == 1)
            .ToDictionary(call => StringProp(call, "case_id")!, call => IntProp(call.GetProperty("usage"), "cached_input_tokens"));
        var inputPrice = DoubleProp(model, "input_per_million");
        var cachedPrice = model.TryGetProperty("cached_input_per_million", out var cached) && cached.ValueKind == JsonValueKind.Number
            ? cached.GetDouble()
            : inputPrice;
        var outputPrice = DoubleProp(model, "output_per_million");
        var cost = calls.Sum(call =>
        {
            var usage = call.GetProperty("usage");
            var inputTokens = IntProp(usage, "input_tokens");
            var cachedTokens = Math.Min(inputTokens, cachedInputByCase.GetValueOrDefault(StringProp(call, "case_id")!));
            var outputTokens = IntProp(usage, "output_tokens");
            return ((inputTokens - cachedTokens) * inputPrice + cachedTokens * cachedPrice + outputTokens * outputPrice) / 1_000_000d;
        });
        return cost / calls.Count;
    }

    private static double? Percentile(IReadOnlyList<double> values, int percent)
    {
        if (values.Count == 0)
            return null;
        var rank = Math.Max(1, (int)Math.Ceiling(percent / 100d * values.Count));
        return values[rank - 1];
    }

    private static bool TryParseJudge(string? output, out string verdict)
    {
        verdict = "";
        try
        {
            using var document = JsonDocument.Parse(output ?? "");
            var root = document.RootElement;
            if (StringProp(root, "verdict") is not ("nice" or "naughty") || !root.TryGetProperty("reason", out _))
                return false;
            verdict = StringProp(root, "verdict")!;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? StringProp(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var result) &&
        result.ValueKind == JsonValueKind.String ? result.GetString() : null;

    private static int IntProp(JsonElement value, string property, int fallback = 0) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var result) &&
        result.TryGetInt32(out var number) ? number : fallback;

    private static double DoubleProp(JsonElement value, string property, double fallback = 0) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var result) &&
        result.TryGetDouble(out var number) ? number : fallback;

    private static bool BoolProp(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var result) &&
        result.ValueKind == JsonValueKind.True;
}
