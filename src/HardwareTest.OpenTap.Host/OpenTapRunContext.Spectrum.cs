using System.Text.Json;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Spectra;

namespace HardwareTest.OpenTap.Host;

public sealed partial class OpenTapRunContext
{
    private async Task<OpenTapRunSummary> ApplySpectrumAsync(OpenTapRunSummary summary, IReadOnlyList<SpectrumEnvelopeUse> uses,
        Func<IReadOnlyList<StoredSample>, Task<IReadOnlyList<SpectrumEnvelopeUse>>>? observedSpectrum)
    {
        if (summary.Result is not (RunResult.Passed or RunResult.Failed or RunResult.Unknown))
            return summary with { SpectrumEnvelopes = uses };
        if (observedSpectrum is not null)
        {
            try { uses = [.. uses, .. await observedSpectrum(summary.Samples).ConfigureAwait(false)]; }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException)
            {
                return summary with { Result = RunResult.Error, Verdict = "Error", ErrorMessage = error.Message, SpectrumEnvelopes = uses };
            }
        }
        if (uses.Count == 0) return summary;
        var outcomes = uses.Select(use => SpectrumEnvelopeEvaluator.Evaluate(use.Envelope, summary.Samples, SessionFields)).ToArray();
        var result = outcomes.Any(outcome => outcome.Verdict == "Error") ? RunResult.Error
            : outcomes.Any(outcome => outcome.Verdict == "Fail") ? RunResult.Failed : summary.Result;
        var findings = outcomes.Where(outcome => outcome.Verdict != "Pass").Select(outcome => outcome.Detail).ToArray();
        var steps = outcomes.Select(outcome => new StepResultRecord
        {
            StepId = "spectrum:" + outcome.EnvelopeId,
            StepPath = $"Spectrum acceptance/{outcome.MetricKey} [{outcome.EnvelopeId}]",
            StepType = "Spectrum envelope acceptance",
            Passed = outcome.Verdict == "Pass",
            Message = outcome.Verdict,
            OutcomeDetail = outcome.Detail,
            StartedAt = summary.StartedAt,
            CompletedAt = summary.CompletedAt,
        });
        return summary with
        {
            Result = result,
            Verdict = result switch
            {
                RunResult.Passed => "Pass",
                RunResult.Failed => "Fail",
                RunResult.Error => "Error",
                _ => summary.Verdict,
            },
            ErrorMessage = findings.Length == 0 ? summary.ErrorMessage
                : string.Join(" ", new[] { summary.ErrorMessage }.OfType<string>().Concat(findings)),
            Steps = [.. summary.Steps, .. steps],
            SpectrumEnvelopes = uses,
            SpectrumEnvelopeResults = outcomes,
        };
    }
}
