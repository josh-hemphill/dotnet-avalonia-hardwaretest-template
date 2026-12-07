namespace HardwareTest.Core.Hardware.Safety;

// Async supervision is outside the unsafe pointer-access declaration. Only
// supported exported pins and private read borrows can retain these handles.
// Policies receive opaque release operations, never raw handles. The supervisor
// observes each actual synchronous Dispose return; IsClosed is not a completion
// or an OS-success oracle. This result describes owned runtime wrappers only.
internal sealed partial class BenchEpochPage
{
    private sealed class ReleaseFailureSnapshots
    {
        internal readonly Exception[][] Arrays = CreateReleaseFailureArrays();
        internal readonly IReadOnlyList<Exception>[] Views;
        internal ReleaseFailureSnapshots() => Views = Arrays.Select(Array.AsReadOnly).Cast<IReadOnlyList<Exception>>().ToArray();
    }
    private static Exception[][] CreateReleaseFailureArrays()
    {
        var arrays = new Exception[8][];
        for (var count = 0; count < arrays.Length; count++) arrays[count] = new Exception[count];
        return arrays;
    }
    private void PublishReleaseFailures()
    {
        var count = _releaseFailures.Count;
        if (count == _observedReleaseFailures.Count) return;
        // The list and all snapshots are bounded: at most two failures from each
        // of three operations, plus one supervisor failure. Each prefix is
        // populated once, before publication, then never changed.
        var snapshot = _releaseFailureSnapshots.Views[count];
        _releaseFailures.CopyTo(_releaseFailureSnapshots.Arrays[count]);
        Volatile.Write(ref _observedReleaseFailures, snapshot);
    }
    private void StartPageRelease()
    {
        try
        {
            _launcher.BeforeObserverRegistration(BenchOwnedWorkKind.MapRelease);
            var observer = BenchCallOrigin.PrepareObserver(() => _releaseObserver = ObservePageRelease());
            if (observer.IsCompleted) throw _releaseObserverFailure ?? (Exception?)observer.Exception ?? new InvalidOperationException("Page observer failed before dispatch.");
        }
        catch (Exception error)
        {
            _releasePreflightFailure = error;
            try { PublishPageRetirement(); }
            finally
            {
                _releaseWork.CompleteWithoutStart(_releaseKey); Volatile.Write(ref _releaseWorkJoined, true);
                _releaseObserverOrigin.Retire();
            }
            return;
        }
        _releaseWork.Start(_releaseKey);
    }
    private void PublishPageRetirement()
    {
        using var publication = BenchCallOrigin.EnterPublication();
        try { _launcher.BeforeObservationPublication(BenchOwnedWorkKind.MapRelease); CommitPageRetirement(); }
        catch (Exception error) { _releaseObservationPublicationFailure = error; CommitPageRetirement(); }
    }
    private void CommitPageRetirement()
    {
        lock (_releaseObservationGate)
        {
            if (_retirement.Task.IsCompleted) return;
            // Freeze each preallocated data slot only once. A later diagnostic
            // has its own live work/observer field, never mutates this array.
            var disposed = _releaseOperations.Length != 0;
            for (var index = 0; index < _releaseOperations.Length; index++)
            { _resourceFacts[index] = _releaseOperations[index].Current; disposed &= _resourceFacts[index].NativeSucceeded; }
            var work = _releaseWork.Current;
            var result = new BenchPageRetirement(disposed, Volatile.Read(ref _publicationFailure), CurrentReleaseFailures, work,
                Volatile.Read(ref _releaseWorkJoined), _releaseObserverFailure ?? _releasePreflightFailure, _releaseFinalizationFailure,
                _releaseObservationPublicationFailure, _resourceFactsView, _releaseOperations.Length);
            Volatile.Write(ref _releaseStage, (int)BenchPageReleaseStage.Terminal);
            _ = _retirement.TrySetResult(result);
        }
    }
    private async Task ObservePageRelease()
    {
        IDisposable? flowed = null;
        try
        {
            await _releaseWork.JoinOwnedCompletion(_releaseKey).ConfigureAwait(false);
            Volatile.Write(ref _releaseWorkJoined, true);
            using var publication = BenchCallOrigin.EnterPublication();
            _launcher.BeforeObserverEntry(BenchOwnedWorkKind.MapRelease);
            flowed = _releaseObserverOrigin.EnterFlowed();
        }
        catch (Exception error)
        {
            using var publication = BenchCallOrigin.EnterPublication();
            _releaseObserverFailure = error;
            if (_releaseWork.Current.Handoff == BenchOwnedHandoffState.Prepared) return;
        }
        finally
        {
            using var publication = BenchCallOrigin.EnterPublication();
            try { _launcher.BeforeObserverExit(BenchOwnedWorkKind.MapRelease); }
            catch (Exception error) { _releaseFinalizationFailure = error; }
            finally
            {
                try { flowed?.Dispose(); }
                catch (Exception error)
                { _releaseFinalizationFailure = _releaseFinalizationFailure is null ? error : new AggregateException(_releaseFinalizationFailure, error); }
                finally { _releaseObserverOrigin.Retire(); }
            }
        }
        PublishPageRetirement();
    }
    private async Task ReleaseResources(BenchOwnedOperation operation)
    {
        Volatile.Write(ref _releaseStage, (int)BenchPageReleaseStage.WaitingForPins);
        await _pinsDrained.Task.ConfigureAwait(false);
        Volatile.Write(ref _releaseStage, (int)BenchPageReleaseStage.WaitingForBorrows);
        await _borrowsDrained.Task.ConfigureAwait(false);
        using var physical = operation.EnterResumedPhysical(_releaseKey);
        operation.RecordActualEntry(_releaseKey);
        Volatile.Write(ref _releaseStage, (int)BenchPageReleaseStage.Releasing);
        foreach (var resource in _releaseOperations)
        {
            try { resource.Invoke(_releaseKey, _resourceRelease, _releaseFailures, _launcher); }
            catch (Exception error) { resource.RecordObservationFailure(_releaseKey, error); }
            PublishReleaseFailures();
        }
        operation.RecordActualReturn(_releaseKey, null);
    }
}
