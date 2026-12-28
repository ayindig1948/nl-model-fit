using System.Globalization;
using ModelFit.Core;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: model-fit-dotnet report <workspace> [--run <run-id>] | check <workspace> --deployment <name>");
    return 1;
}

var command = args[0];
if (args.Length < 2)
{
    Console.Error.WriteLine("A workspace path is required.");
    return 1;
}

var workspace = new Workspace(args[1]);
try
{
    if (command == "report")
    {
        var runId = GetOption(args, "--run") ?? workspace.LatestRunId();
        var evaluation = RunEvaluator.Evaluate(workspace, runId);
        Console.WriteLine($"Run {evaluation.RunId}");
        Console.WriteLine();
        Console.WriteLine("Model                 Nice  Naughty  Unstable  Error  Pass     Cost");
        foreach (var model in evaluation.Models
                     .OrderBy(m => m.CostPerCase ?? double.PositiveInfinity))
        {
            Console.WriteLine($"{model.Label,-21} {model.NiceCases,4}  {model.NaughtyCases,7}  {model.UnstableCases,8}  " +
                              $"{model.ErrorCases,5}  {model.PassRate.ToString("P0", CultureInfo.InvariantCulture),6}  " +
                              $"${model.CostUsd:F2}");
            if (!model.OnNiceList)
                Console.WriteLine($"  Gate: failed (complete={model.Complete}, critical failures={model.CriticalFailures}, " +
                                  $"error rate={model.ErrorRate:P1}, consistency={model.Consistency?.ToString("P0", CultureInfo.InvariantCulture) ?? "n/a"})");
        }
        foreach (var calibration in evaluation.JudgeCalibrations)
            Console.WriteLine($"Judge {calibration.CheckId}: {(calibration.Trusted ? "trusted" : "advisory")} " +
                              $"({calibration.AgreementCount}/{calibration.Compared} agreement)");
        Console.WriteLine();
        Console.WriteLine(evaluation.RecommendedModelId is null
            ? "No model met every gate rule."
            : $"Recommended: {evaluation.Models.First(m => m.Id == evaluation.RecommendedModelId).Label}");
        return 0;
    }

    if (command == "check")
    {
        var deployment = GetOption(args, "--deployment");
        var result = GateChecker.Check(workspace, deployment);
        foreach (var message in result.Messages)
            Console.WriteLine(message);
        return result.ExitCode;
    }

    Console.Error.WriteLine($"Unknown command: {command}");
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

static string? GetOption(string[] arguments, string name)
{
    var index = Array.FindIndex(arguments, argument => argument == name);
    return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
}
