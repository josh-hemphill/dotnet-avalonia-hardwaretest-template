using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Text;

namespace HardwareTest.Features.Results;

/// Opens one saved result by its ID, for links from other pages.
public partial class ResultsViewModel
{
    // The detail request that asked for a specific run and is still reloading the list.
    private long _openingVersion;

    /// Reloads the run list and selects the matching run when present.
    public async Task OpenRunByIdAsync(string? runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            await RefreshAsync().ConfigureAwait(false);
            return;
        }

        var version = Interlocked.Increment(ref _detailVersion);
        Volatile.Write(ref _openingVersion, version);
        await RefreshAsync().ConfigureAwait(false);
        var found = false;
        await RunOnUiAsync(() =>
        {
            if (Volatile.Read(ref _detailVersion) != version) return;
            Volatile.Write(ref _openingVersion, 0);
            var stored = _allRuns.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
            if (stored is null)
            {
                ApplyOpenedRun(null);
                Status = $"Run '{ShortId.Display(runId)}' not found in history.";
                return;
            }

            if (stored.Result == RunResult.Failed)
            {
                ResultFilter = nameof(RunResult.Failed);
                ApplyFilters();
            }

            var match = Runs.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                WidenFiltersForHiddenRun(stored.Result == RunResult.Failed);
                match = Runs.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.OrdinalIgnoreCase));
            }

            if (match is null)
            {
                ApplyOpenedRun(null);
                Status = $"Run '{ShortId.Display(runId)}' not found in history.";
                return;
            }

            var wasSuppressed = _suppressAutoOpen;
            _suppressAutoOpen = true;
            try { SelectedRun = match; }
            finally { _suppressAutoOpen = wasSuppressed; }
            if (OpenedRun is { } open && !string.Equals(open.RunId, runId, StringComparison.OrdinalIgnoreCase))
                ApplyOpenedRun(null);
            found = true;
        }).ConfigureAwait(false);
        if (found) await OpenAsync(version, runId).ConfigureAwait(false);
    }
}
