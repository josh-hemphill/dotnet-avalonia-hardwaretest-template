using System.Reflection;
using HardwareTest.Core.Hardware.Safety;
using HardwareTest.Core.Settings;
using HardwareTest.OpenTap.Host.Worker;
using Serilog;
using Xunit;

namespace HardwareTest.Tests.OpenTap;

[Collection("OpenTapSerial")]
public sealed class BenchEpochPrimitiveTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owned_supervision_reports_entry_or_async_failure_to_its_retained_failure_sink(bool asynchronous)
    {
        var failure = new OutOfMemoryException("preallocated owned-entry failure");
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BenchCallOrigin.QueueOwned(() =>
        {
            Assert.True(BenchSafetyCoordinator.DeniesOrdinaryAuthority);
            if (!asynchronous) throw failure;
            entered.SetResult(); return held.Task;
        }, BenchOriginKind.Teardown, entryFailure: error => observed.TrySetResult(error));
        if (asynchronous)
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(observed.Task.IsCompleted);
            held.SetException(failure);
        }
        Assert.Same(failure, await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Closed_and_reopened_epoch_never_rearm_an_older_forward_grant()
    {
        using var writer = new BenchEpochWriter();
        using var old = BenchForwardGrant.ForParent(writer);
        Assert.True(old.TryCommit());
        var first = writer.OpenEpoch;
        writer.Close(); Assert.False(old.TryCommit());
        _ = Assert.Throws<InvalidOperationException>(() => writer.OpenEpoch);
        var second = writer.Reopen(); Assert.True(second > first);
        Assert.False(old.TryCommit());
        using var fresh = BenchForwardGrant.ForParent(writer);
        Assert.True(fresh.TryCommit());
    }

    [Fact]
    public void A_locally_retired_operation_stays_denied_at_the_same_open_epoch()
    {
        using var writer = new BenchEpochWriter();
        using var grant = BenchForwardGrant.ForParent(writer);
        var epoch = writer.OpenEpoch;
        Assert.True(grant.TryCommit());
        grant.Retire();
        Assert.Equal(epoch, writer.OpenEpoch);
        Assert.False(grant.TryCommit());
        using var other = BenchForwardGrant.ForParent(writer);
        Assert.NotEqual(grant.OperationId, other.OperationId);
        Assert.True(other.TryCommit());
    }

    [Fact]
    public void Separate_reader_observes_closure_and_cannot_write_the_shared_page()
    {
        using var writer = new BenchEpochWriter(); using var export = writer.RetainLifetime();
        using var reader = BenchEpochPage.Open(writer.Path, writer.Identity); using var pin = reader.Acquire();
        Assert.Equal(writer.OpenEpoch, pin.Read());
        using var parent = ParentLifetimeWitness.Open(Environment.ProcessId);
        Assert.False(parent.IsAlive);
        parent.Confirm(Environment.ProcessId, parent.Challenge);
        using var grant = BenchForwardGrant.ForChild(reader, writer.OpenEpoch, parent);
        Assert.True(grant.TryCommit());
        writer.Close();
        Assert.False(grant.TryCommit());
    }

    [Fact]
    public async Task Writer_disposal_closes_authority_and_retains_backing_until_export_drain()
    {
        var writer = new BenchEpochWriter(); var locator = writer.Path; var identity = writer.Identity;
        var export = writer.RetainLifetime();
        var page = (BenchEpochPage)typeof(BenchEpochWriter).GetField("_page", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(writer)!;
        var view = (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor)typeof(BenchEpochPage).GetField("_view", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        var mapping = (System.IO.MemoryMappedFiles.MemoryMappedFile)typeof(BenchEpochPage).GetField("_mapping", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        var viewHandle = view.SafeMemoryMappedViewHandle; var mappingHandle = mapping.SafeMemoryMappedFileHandle;
        using var grant = BenchForwardGrant.ForParent(writer);
        writer.Dispose();
        Assert.False(viewHandle.IsClosed);
        Assert.False(mappingHandle.IsClosed);
        Assert.False(grant.TryCommit());
        using (var reader = BenchEpochPage.Open(locator, identity))
        using (var pin = reader.Acquire()) Assert.Equal(long.MaxValue, pin.Read());
        export.Dispose(); grant.Dispose(); writer.Dispose();
        var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.WrapperDisposalsCompleted); Assert.Null(outcome.PublicationFailure); Assert.Empty(outcome.ReleaseFailures);
        Assert.True(viewHandle.IsClosed);
        Assert.True(mappingHandle.IsClosed);
        _ = Assert.Throws<ObjectDisposedException>(writer.RetainLifetime);
    }

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "TryAcquireRead")]
    private static extern bool AcquireActualRead(BenchEpochPage owner, out BenchEpochPage.ReadAccess access);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.StaticMethod, Name = "CleanupFailedConstruction")]
    private static extern void CleanupFailedConstruction(BenchEpochPage? declaringType, Exception primary, IDisposable? view, IDisposable? mapping, IDisposable? backing);

    [Fact]
    public void Construction_cleanup_attempts_every_resource_and_retains_an_allocation_failure_as_primary()
    {
        var primary = new OutOfMemoryException("construction allocation");
        var view = new IOException("view"); var mapping = new IOException("mapping"); var backing = new IOException("backing");
        var order = new List<string>();
        var result = Assert.Throws<AggregateException>(() => CleanupFailedConstruction(null, primary,
            new FailedConstructionResource("view", view, order), new FailedConstructionResource("mapping", mapping, order), new FailedConstructionResource("backing", backing, order)));
        Assert.Equal(new[] { "view", "mapping", "backing" }, order);
        Assert.Equal(new Exception[] { primary, view, mapping, backing }, result.InnerExceptions);
    }
    private sealed class FailedConstructionResource(string name, Exception failure, List<string> order) : IDisposable
    { public void Dispose() { order.Add(name); throw failure; } }

    [Fact]
    public async Task Actual_pointer_access_outliving_the_last_export_retains_backing_until_ReleasePointer()
    {
        using var page = BenchEpochPage.Create(out _); var pin = page.Acquire();
        RetireWithActualReadHeld(page, pin);
        var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.WrapperDisposalsCompleted); Assert.Empty(outcome.ReleaseFailures);
    }
    private static void RetireWithActualReadHeld(BenchEpochPage page, BenchEpochPage.Pin pin)
    {
        Assert.True(AcquireActualRead(page, out var access));
        try
        {
            page.Dispose(); pin.Dispose();
            Assert.True(SpinWait.SpinUntil(() => page.ReleaseStage == BenchPageReleaseStage.WaitingForBorrows, TimeSpan.FromSeconds(5)));
            Assert.False(page.Retirement.IsCompleted); Assert.Equal(long.MaxValue, access.Read());
            var lifetime = page.Lifetime.Current; Assert.True(lifetime.Requested); Assert.True(lifetime.PinsDrained); Assert.False(lifetime.BorrowsDrained);
            Assert.All(page.Lifetime.Resources, resource => Assert.False(resource.Current.NativeEntered));
        }
        finally { access.Dispose(); pin.Dispose(); }
    }

    [Fact]
    public async Task A_logically_closed_handle_does_not_complete_retirement_before_its_owned_release_returns()
    {
        using var finish = new ManualResetEventSlim(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new HeldRelease(entered, finish); using var page = BenchEpochPage.Create(out var writer, release);
        var view = (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor)typeof(BenchEpochPage).GetField("_view", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        var handle = view.SafeMemoryMappedViewHandle;
        page.Dispose();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(handle.IsClosed); Assert.False(page.Retirement.IsCompleted);
        }
        finally { finish.Set(); }
        var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.WrapperDisposalsCompleted); Assert.Empty(outcome.ReleaseFailures);
    }
    private sealed class HeldRelease(TaskCompletionSource entered, ManualResetEventSlim finish) : IBenchPageRelease
    {
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        {
            var receipt = operation.Release();
            if (operation.Resource == BenchPageResource.View) { entered.SetResult(); Assert.True(finish.Wait(TimeSpan.FromSeconds(5))); }
            return receipt;
        }
    }

    [Fact]
    public async Task A_release_failure_is_visible_while_a_different_owned_release_is_still_running()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); using var finish = new ManualResetEventSlim();
        var policy = new FailedThenHeldRelease(entered, finish); using var page = BenchEpochPage.Create(out var writer, policy);
        page.Dispose(); IReadOnlyList<Exception>? earlySnapshot = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            earlySnapshot = page.CurrentReleaseFailures;
            Assert.Same(policy.Failure, Assert.Single(earlySnapshot)); Assert.False(page.Retirement.IsCompleted);
        }
        finally { finish.Set(); }
        var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.WrapperDisposalsCompleted);
        Assert.Equal(new Exception[] { policy.Failure, policy.MappingFailure }, outcome.ReleaseFailures);
        Assert.NotNull(earlySnapshot); Assert.Same(policy.Failure, Assert.Single(earlySnapshot));
    }
    private sealed class FailedThenHeldRelease(TaskCompletionSource entered, ManualResetEventSlim finish) : IBenchPageRelease
    {
        internal readonly IOException Failure = new("view release policy failed");
        internal readonly OutOfMemoryException MappingFailure = new("mapping release policy allocation");
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        {
            var receipt = operation.Release();
            if (operation.Resource == BenchPageResource.View) throw Failure;
            if (operation.Resource == BenchPageResource.Mapping)
            { entered.SetResult(); Assert.True(finish.Wait(TimeSpan.FromSeconds(5))); throw MappingFailure; }
            return receipt;
        }
    }

    [Fact]
    public async Task A_captured_release_operation_cannot_run_outside_its_exact_synchronous_delivery()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); using var finish = new ManualResetEventSlim();
        var policy = new CapturedRelease(entered, finish); using var page = BenchEpochPage.Create(out var writer, policy); page.Dispose();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = Assert.Throws<InvalidOperationException>(() => policy.Captured!.Release()); Assert.False(page.Retirement.IsCompleted);
            _ = Assert.Throws<InvalidOperationException>(() => policy.Captured!.Invoke(new object(), policy, []));
        }
        finally { finish.Set(); }
        var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.WrapperDisposalsCompleted); Assert.Empty(outcome.ReleaseFailures);
        _ = Assert.Throws<InvalidOperationException>(() => policy.Captured!.Release());
    }
    private sealed class CapturedRelease(TaskCompletionSource entered, ManualResetEventSlim finish) : IBenchPageRelease
    {
        internal BenchPageReleaseOperation? Captured;
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        {
            if (operation.Resource == BenchPageResource.View)
            {
                Captured = operation; entered.SetResult(); Assert.True(finish.Wait(TimeSpan.FromSeconds(5)));
            }
            return operation.Release();
        }
    }

    [Fact]
    public async Task A_foreign_receipt_cannot_report_an_unreleased_resource_as_completed()
    {
        using var page = BenchEpochPage.Create(out _, new ForeignReceiptRelease()); page.Dispose();
        var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(outcome.WrapperDisposalsCompleted); _ = Assert.IsType<InvalidOperationException>(Assert.Single(outcome.ReleaseFailures));
        // Test-only cleanup of the deliberately unreleased known wrapper does
        // not change the immutable failed receipt or automatically retry it.
        var mapping = (System.IO.MemoryMappedFiles.MemoryMappedFile)typeof(BenchEpochPage).GetField("_mapping", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        mapping.Dispose(); Assert.False(outcome.WrapperDisposalsCompleted);
    }
    private sealed class ForeignReceiptRelease : IBenchPageRelease
    {
        private BenchPageReleaseReceipt? _prior;
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
            => operation.Resource == BenchPageResource.Mapping ? _prior! : _prior = operation.Release();
    }

    [Fact]
    public async Task Actual_backing_facts_and_paired_release_failures_are_preserved_independently()
    {
        var release = new FaultingRelease();
        using var page = BenchEpochPage.Create(out _, release);
        page.Dispose(); var outcome = await page.Retirement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.WrapperDisposalsCompleted); Assert.Null(outcome.PublicationFailure);
        Assert.Contains(release.ViewFailure, outcome.ReleaseFailures); Assert.Contains(release.MappingFailure, outcome.ReleaseFailures);
        Assert.Equal(OperatingSystem.IsLinux() ? 3 : 2, outcome.ReleaseFailures.Count);
    }
    private sealed class FaultingRelease : IBenchPageRelease
    {
        internal readonly IOException ViewFailure = new("view release");
        internal readonly IOException MappingFailure = new("mapping release");
        internal readonly IOException BackingFailure = new("backing release");
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation)
        {
            _ = operation.Release();
            throw operation.Resource switch
            {
                BenchPageResource.View => ViewFailure,
                BenchPageResource.Mapping => MappingFailure,
                _ => BackingFailure
            };
        }
    }

    [Fact]
    public void Wrong_map_identity_or_unconfirmed_parent_cannot_create_child_authority()
    {
        using var writer = new BenchEpochWriter();
        _ = Assert.Throws<InvalidDataException>(() => BenchEpochPage.Open(writer.Path, Guid.NewGuid()));
        using var reader = BenchEpochPage.Open(writer.Path, writer.Identity);
        using var witness = ParentLifetimeWitness.Open(Environment.ProcessId);
        _ = Assert.Throws<InvalidOperationException>(() => BenchForwardGrant.ForChild(reader, writer.OpenEpoch, witness));
        _ = Assert.Throws<InvalidDataException>(() => witness.Confirm(Environment.ProcessId, new string('0', 64)));
        witness.Confirm(Environment.ProcessId, witness.Challenge);
        _ = Assert.Throws<InvalidOperationException>(() => witness.Confirm(Environment.ProcessId, witness.Challenge));
        using var grant = BenchForwardGrant.ForChild(reader, writer.OpenEpoch, witness);
        witness.Dispose(); Assert.False(grant.TryCommit());
    }

    [Fact]
    public async Task Kernel_process_exit_is_observed_even_while_an_unrelated_page_remains_readable()
    {
        // This is the stable kernel-object primitive proof. The independent
        // parent/child fresh-challenge protocol needs separate integration qualification.
        using var logger = new LoggerConfiguration().CreateLogger();
        using var process = new OpenTapWorkerProcess(logger);
        await process.StartAsync(new AppSettings { UseMockVisa = true }, CancellationToken.None);
        var child = (System.Diagnostics.Process)typeof(OpenTapWorkerProcess).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(process)!;
        using var writer = new BenchEpochWriter(); using var export = writer.RetainLifetime();
        using var reader = BenchEpochPage.Open(writer.Path, writer.Identity); using var pin = reader.Acquire();
        using var witness = ParentLifetimeWitness.Open(child.Id);
        witness.Confirm(child.Id, witness.Challenge);
        _ = Assert.Throws<InvalidDataException>(() => BenchForwardGrant.ForChild(reader, writer.OpenEpoch, witness));
        var expectedEpoch = writer.OpenEpoch; Assert.Equal(expectedEpoch, pin.Read());
        child.Kill(entireProcessTree: true);
        // Windows managed HasExited/WaitForExitAsync may take an exit-code
        // shortcut before the process object signals. The finite wait on this
        // still-owned Process waits its exact kernel handle, independently of
        // redirected-stream EOF. A timeout/error is never an exit observation.
        Assert.True(child.WaitForExit(milliseconds: 10_000));
        Assert.Equal(expectedEpoch, pin.Read());
        Assert.False(witness.IsAlive);
    }

    [Fact]
    public void A_future_descriptor_never_enrolls_and_reader_retirement_denies_existing_grants()
    {
        using var writer = new BenchEpochWriter(); using var export = writer.RetainLifetime();
        using var reader = BenchEpochPage.Open(writer.Path, writer.Identity);
        using var parent = ParentLifetimeWitness.Open(Environment.ProcessId); parent.Confirm(Environment.ProcessId, parent.Challenge);
        _ = Assert.Throws<InvalidDataException>(() => BenchForwardGrant.ForChild(reader, writer.OpenEpoch + 2, parent));
        using var grant = BenchForwardGrant.ForChild(reader, writer.OpenEpoch, parent);
        reader.Dispose(); Assert.False(grant.TryCommit());
        _ = Assert.Throws<InvalidOperationException>(() => writer.Reopen());
        writer.Close(); _ = writer.Reopen(); Assert.False(grant.TryCommit());
    }

    [Fact]
    public async Task Concurrent_pin_retirement_cannot_read_released_unmanaged_memory()
    {
        using var writer = new BenchEpochWriter();
        var pin = writer.RetainLifetime();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = Task.Run(() =>
        {
            started.SetResult();
            for (int i = 0; i < 10000; i++)
            {
                try { Assert.True(pin.Read() > 0); }
                catch (ObjectDisposedException) { return; }
            }
        });
        await started.Task; pin.Dispose(); writer.Dispose();
        await reads.WaitAsync(TimeSpan.FromSeconds(5));
        _ = Assert.Throws<ObjectDisposedException>(() => pin.Read());
    }
    [Fact]
    public void Linux_reader_refuses_unsealed_same_size_same_identity_backing()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var writer = new BenchEpochWriter();
        var path = System.IO.Path.GetTempFileName();
        try
        {
            using (var source = File.OpenRead(writer.Path))
            using (var target = File.Create(path)) source.CopyTo(target);
            using var substitute = File.OpenRead(path);
            var locator = $"/proc/{Environment.ProcessId}/fd/{substitute.SafeFileHandle.DangerousGetHandle()}";
            _ = Assert.Throws<InvalidDataException>(() => BenchEpochPage.Open(locator, writer.Identity));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Abandoned_writer_closes_an_independently_retained_reader_before_native_release()
    {
        for (var trial = 0; trial < 8; trial++)
        {
            var (abandoned, reader) = CreateAbandonedWriter();
            using (reader)
            using (var pin = reader.Acquire())
            {
                for (var collect = 0; collect < 5 && abandoned.IsAlive; collect++)
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                }
                Assert.False(abandoned.IsAlive);
                Assert.Equal(long.MaxValue, pin.Read());
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Writer, BenchEpochPage Reader) CreateAbandonedWriter()
    {
        var writer = new BenchEpochWriter();
        var reader = BenchEpochPage.Open(writer.Path, writer.Identity);
        return (new WeakReference(writer, trackResurrection: true), reader);
    }

    [Fact]
    public void Linux_reader_refuses_nonregular_descriptor_before_reopening_its_target()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var writer = new BenchEpochWriter();
        // /dev/null is a local synthetic device, never an instrument endpoint.
        using var substitute = File.OpenRead("/dev/null");
        var locator = $"/proc/{Environment.ProcessId}/fd/{substitute.SafeFileHandle.DangerousGetHandle()}";
        var refusal = Assert.Throws<InvalidDataException>(() => BenchEpochPage.Open(locator, writer.Identity));
        Assert.Contains("must be a regular sealed memory file", refusal.Message, StringComparison.Ordinal);
    }

}
