using System.Text.Json;

namespace ModelFit.Core;

public sealed record GateCheckResult(string Status, IReadOnlyList<string> Messages)
{
    public int ExitCode => Status switch { "pass" => 0, "stale" => 2, _ => 1 };
}

public static class GateChecker
{
    private const int GateVersion = 1;

    public static GateCheckResult Check(Workspace workspace, string? deployment = null)
    {
        var gatePath = Path.Combine(workspace.Root, "modelfit.gate.json");
        if (!File.Exists(gatePath))
            return new GateCheckResult("fail", ["There is no gate file yet. Save one from a finished run first."]);

        JsonDocument gateDocument;
        try
        {
            gateDocument = JsonDocument.Parse(File.ReadAllText(gatePath));
        }
        catch (JsonException exception)
        {
            return new GateCheckResult("fail", [$"modelfit.gate.json is not valid JSON: {exception.Message}"]);
        }

        using (gateDocument)
        {
            var gate = gateDocument.RootElement;
            if (gate.ValueKind != JsonValueKind.Object ||
                !gate.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var gateVersion) || gateVersion != GateVersion)
                return new GateCheckResult("fail", [$"Unsupported gate file version {Value(gate, "version")}."]);

            var task = workspace.LoadTask();
            var cases = workspace.LoadCases();
            var normalizedTask = WorkspaceCanonicalizer.NormalizeTask(task);
            var promptHash = PromptHash(task);
            var taskHash = CanonicalJson.Hash(normalizedTask);
            var datasetHash = WorkspaceCanonicalizer.DatasetHash(cases);
            var stale = new List<string>();
            if (promptHash != Value(gate, "prompt_hash"))
                stale.Add("the prompt or output schema changed");
            else if (taskHash != Value(gate, "task_hash"))
                stale.Add("the checks or gate rules changed");
            if (datasetHash != Value(gate, "dataset_hash"))
                stale.Add("the cases changed");
            if (stale.Count > 0)
                return new GateCheckResult("stale",
                    [$"Stale: {string.Join(", ", stale)} since run {Value(gate, "source_run")}. Run Model Fit again."]);

            if (Value(gate, "decision") != "approved")
                return new GateCheckResult("fail", [$"No model is approved for this task: {Value(gate, "reason")}"]);

            var approved = Value(gate, "deployment");
            if (deployment is not null && deployment != approved)
                return new GateCheckResult("fail", [$"This build uses '{deployment}', but the approved deployment is '{approved}'."]);
            return new GateCheckResult("pass", [$"Approved: {Value(gate, "label")} ('{approved}'), from run {Value(gate, "source_run")}."]);
        }
    }

    private static string? Value(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static string PromptHash(JsonElement task)
    {
        var prompt = new System.Text.Json.Nodes.JsonObject
        {
            ["prompt"] = System.Text.Json.Nodes.JsonNode.Parse(task.GetProperty("prompt").GetRawText()),
            ["schema"] = System.Text.Json.Nodes.JsonNode.Parse(task.GetProperty("output_schema").GetRawText())
        };
        return CanonicalJson.Hash(prompt);
    }
}
