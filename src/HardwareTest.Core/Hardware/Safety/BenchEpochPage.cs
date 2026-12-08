using System.ComponentModel;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Core.Hardware.Safety;

internal readonly record struct BenchPageResourceFact(BenchPageResource Resource, bool NativeEntered, bool NativeReturned,
    bool NativeSucceeded, Exception? NativeFailure, bool PolicyEntered, bool PolicyReturned, Exception? PolicyFailure, Exception? DeliveryFailure,
    Exception? ObservationFailure = null, Exception? DeliverySetupFailure = null, Exception? DeliveryExitFailure = null,
    Exception? DeliveryRestorationFailure = null);
internal readonly record struct BenchPageRetirement(bool WrapperDisposalsCompleted, Exception? PublicationFailure, IReadOnlyList<Exception> ReleaseFailures,
    BenchOwnedOperationSnapshot? Work = null, bool WorkJoined = false, Exception? ObserverFailure = null, Exception? FinalizationFailure = null,
    Exception? ObservationPublicationFailure = null, IReadOnlyList<BenchPageResourceFact>? Resources = null, int ExpectedResources = 0)
{
    internal bool OwnershipConfirmed
    {
        get
        {
            if (!WrapperDisposalsCompleted || PublicationFailure is not null || ReleaseFailures.Count != 0 || !WorkJoined
                || Work is not { Handoff: BenchOwnedHandoffState.WorkerOwned, ActualEntered: true, ActualReturned: true, SupervisorFailure: null, PublicationFailure: null, ReturnedOwnershipUnresolved: false }
                || ObserverFailure is not null || FinalizationFailure is not null || ObservationPublicationFailure is not null)
            {
                return false;
            }

            if (Resources is not { } resources || ExpectedResources is < 2 or > 3 || resources.Count != ExpectedResources) return false;
            for (var index = 0; index < resources.Count; index++)
            {
                if (resources[index] is not
                    {
                        NativeEntered: true, NativeReturned: true, NativeSucceeded: true, PolicyEntered: true,
                        PolicyReturned: true, NativeFailure: null, PolicyFailure: null, DeliveryFailure: null, ObservationFailure: null
                    }
                    || resources[index].Resource != (BenchPageResource)index)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
public enum BenchPageReleaseStage { NotRequested, WaitingForPins, WaitingForBorrows, Releasing, Terminal }
public enum BenchPageResource { View, Mapping, Backing }
internal interface IBenchPageRelease
{
    BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation);
}
internal sealed class BenchPageReleaseReceipt(object key)
{
    private readonly object _key = key;
    private int _consumed;
    internal bool Consume(object key) => ReferenceEquals(_key, key) && Interlocked.Exchange(ref _consumed, 1) == 0;
}
// The policy receives no raw handle/accessor. It can only invoke this exact
// private, one-use closure inside its actual synchronous delivery boundary.
internal sealed class BenchPageReleaseOperation
{
    private readonly Action _release;
    private readonly object _supervisorKey;
    private readonly object _key = new();
    private readonly BenchPageReleaseReceipt _receipt;
    private int _claimed, _frozen;
    private Exception? _actualFailure, _policyFailure, _deliverySetupFailure, _deliveryExitFailure, _deliveryRestorationFailure, _observationFailure;
    internal BenchPageReleaseOperationObservation Observation { get; }
    private bool _nativeReturned, _policyEntered, _policyReturned;
    internal BenchPageResourceFact Current
    {
        get
        {
            var policyReturned = Volatile.Read(ref _policyReturned); var nativeReturned = Volatile.Read(ref _nativeReturned);
            return new(Resource, nativeReturned || Volatile.Read(ref _claimed) != 0, nativeReturned,
                nativeReturned && Succeeded, nativeReturned ? _actualFailure : null,
                policyReturned || Volatile.Read(ref _policyEntered), policyReturned, policyReturned ? _policyFailure : null, _deliverySetupFailure ?? _deliveryExitFailure ?? _deliveryRestorationFailure,
                _observationFailure, _deliverySetupFailure, _deliveryExitFailure, _deliveryRestorationFailure);
        }
    }
    internal BenchPageResource Resource { get; }
    internal bool Succeeded { get; private set; }
    internal BenchPageReleaseOperation(BenchPageResource resource, Action release, object supervisorKey)
    { Resource = resource; _release = release; _supervisorKey = supervisorKey; _receipt = new(_key); Observation = new(this); }
    internal BenchPageReleaseReceipt Release()
    {
        if (!BenchCallOrigin.IsSynchronousDelivery(_key) || Volatile.Read(ref _frozen) != 0 || Interlocked.Exchange(ref _claimed, 1) != 0)
            throw new InvalidOperationException("Only the exact synchronous owner can release this resource once.");
        try { _release(); Succeeded = true; return _receipt; }
        catch (Exception error) { _actualFailure = error; throw; }
        finally { Volatile.Write(ref _nativeReturned, true); }
    }
    internal void RecordObservationFailure(object supervisorKey, Exception error)
    { if (!ReferenceEquals(supervisorKey, _supervisorKey)) throw new InvalidOperationException("Resource observation has no owner authority."); _observationFailure ??= error; }
    internal void Invoke(object supervisorKey, IBenchPageRelease policy, List<Exception> failures, IBenchOwnedThreadLauncher? launcher = null)
    {
        if (!ReferenceEquals(supervisorKey, _supervisorKey)) throw new InvalidOperationException("Release supervision has no owner authority.");
        BenchPageReleaseReceipt? receipt = null; IDisposable? delivery = null;
        try
        {
            (launcher ?? BenchOwnedThreadLauncher.Instance).BeforePagePolicyEntry(Resource);
            delivery = BenchCallOrigin.EnterDelivery(_key); _policyEntered = true;
            try { receipt = policy.Release(this); }
            catch (Exception error) { _policyFailure = error; }
            finally { Volatile.Write(ref _frozen, 1); Volatile.Write(ref _policyReturned, true); }
        }
        catch (Exception error) { _deliverySetupFailure = error; }
        finally
        {
            try { (launcher ?? BenchOwnedThreadLauncher.Instance).BeforePagePolicyExit(Resource); }
            catch (Exception error) { _deliveryExitFailure = error; }
            finally
            {
                try { delivery?.Dispose(); }
                catch (Exception error) { _deliveryRestorationFailure = error; }
                finally { Volatile.Write(ref _frozen, 1); }
            }
        }
        if (_actualFailure is not null) failures.Add(_actualFailure);
        if (_policyFailure is not null && !ReferenceEquals(_policyFailure, _actualFailure)) failures.Add(_policyFailure);
        if (_policyEntered && _policyFailure is null && (receipt is null || !receipt.Consume(_key) || !Succeeded))
            failures.Add(new InvalidOperationException("Resource release returned no matching completed receipt."));
    }
}

internal sealed class BenchPageReleaseOperationObservation(BenchPageReleaseOperation owner)
{ internal BenchPageResourceFact Current => owner.Current; }
internal readonly record struct BenchPageLifetimeFact(bool Requested, BenchPageReleaseStage Stage, bool PinsDrained, bool BorrowsDrained,
    BenchOwnedOperationSnapshot Work, BenchPageRetirement? Projection);
internal sealed class BenchPageLifetimeObservation(BenchEpochPage owner)
{
    internal BenchPageLifetimeFact Current => owner.LifetimeFact;
    internal IReadOnlyList<BenchPageReleaseOperationObservation> Resources => owner.ResourceObservations;
}

// Kernel-owned backing avoids deleting a stale filesystem name during cleanup.
// Windows uses its named pagefile section; Linux uses a size-sealed anonymous
// memfd, opened by the child through the exact creator's descriptor namespace.
internal sealed unsafe partial class BenchEpochPage : IDisposable
{
    internal const int Size = 4096;
    private const long Magic = 0x485442454e434831;
    private const int EpochOffset = 32;
    private readonly object _sync = new();
    private readonly object _publication = new();
    private readonly object _writerKey = new();
    private readonly object _pinKey = new();
    private readonly object _releaseKey = new();
    private readonly IBenchOwnedThreadLauncher _launcher;
    private readonly BenchOwnedOperation _releaseWork;
    private readonly BenchCallOrigin _releaseObserverOrigin = new(BenchOriginKind.Teardown);
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0052:Remove unread private members",
        Justification = "Retains the exact asynchronous page observer for this page lifetime; its ownership must not be discarded as fire-and-forget work.")]
    private Task? _releaseObserver;
    private bool _releaseWorkJoined;
    private Exception? _releaseObserverFailure, _releaseFinalizationFailure, _releaseObservationPublicationFailure, _releasePreflightFailure;
    private readonly BenchPageResourceFact[] _resourceFacts;
    private readonly IReadOnlyList<BenchPageResourceFact> _resourceFactsView;
    private readonly object _releaseObservationGate = new();

    internal IReadOnlyList<BenchPageReleaseOperationObservation> ResourceObservations { get; } = Array.Empty<BenchPageReleaseOperationObservation>();
    internal BenchPageLifetimeObservation Lifetime { get; }
    internal BenchPageLifetimeFact LifetimeFact
    {
        get
        {
            var projection = _retirement.Task.IsCompletedSuccessfully ? _retirement.Task.GetAwaiter().GetResult() : (BenchPageRetirement?)null;
            var stage = ReleaseStage;
            // Acquire later progress before prerequisite facts. A non-dormant
            // stage implies the one-way request was already committed. A typed
            // negative Terminal may still carry unused/pending actual work.
            var work = _releaseWork.Current;
            return new(stage != BenchPageReleaseStage.NotRequested || RetirementRequested, stage, PinsDrained, BorrowsDrained, work, projection);
        }
    }
    internal BenchOwnedOperationObservation ReleaseWork => _releaseWork.Observation;
    internal bool RetirementRequested => Volatile.Read(ref _releaseQueued) != 0;
    internal bool PinsDrained => _pinsDrained.Task.IsCompleted;
    internal bool BorrowsDrained => _borrowsDrained.Task.IsCompleted;
    private readonly FileStream? _file;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeMemoryMappedViewHandle _handle;
    // Drain signals are private; only the runtime supervisor awaits them, with
    // ConfigureAwait(false). No user continuation runs in a final read/forward
    // boundary when the last access returns its pointer.
    private readonly TaskCompletionSource _pinsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _borrowsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<BenchPageRetirement> _retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Exception> _releaseFailures = new(7);
    // Allocate every bounded immutable diagnostic view before acquiring resources.
    // Reporting an early release error must not allocate and skip later cleanup.
    private readonly ReleaseFailureSnapshots _releaseFailureSnapshots = new();
    private IReadOnlyList<Exception> _observedReleaseFailures = Array.Empty<Exception>();
    private readonly BenchPageReleaseOperation[] _releaseOperations = [];
    private readonly bool _constructed;
    private readonly IBenchPageRelease _resourceRelease;
    private readonly long _offset;
    private readonly bool _writable;
    private int _pins;
    private int _retiring;
    private int _borrows;
    private int _releaseQueued;
    private Exception? _publicationFailure;
    private int _releaseStage;
    internal string Path { get; }
    internal Guid Identity { get; }
    internal int CreatorProcessId { get; private set; }
    internal bool IsRetiring => Volatile.Read(ref _retiring) != 0;
    internal BenchCompletion<BenchPageRetirement> Retirement { get; }
    internal BenchPageReleaseStage ReleaseStage => (BenchPageReleaseStage)Volatile.Read(ref _releaseStage);
    internal IReadOnlyList<Exception> CurrentReleaseFailures => Volatile.Read(ref _observedReleaseFailures);

    private BenchEpochPage(string locator, Guid identity, bool writer, IBenchPageRelease? resourceRelease = null, IBenchOwnedThreadLauncher? launcher = null)
    {
        Retirement = new(_retirement.Task); Lifetime = new(this);
        _launcher = launcher ?? BenchOwnedThreadLauncher.Instance;
        _resourceFacts = new BenchPageResourceFact[OperatingSystem.IsWindows() ? 2 : 3];
        _resourceFactsView = Array.AsReadOnly(_resourceFacts);
        _releaseWork = new(_releaseKey, BenchOwnedWorkKind.MapRelease, ReleaseResources,
            (operation, error) => { /* Work retains its exact phase failure. */ }, BenchOriginKind.Teardown, this, launcher: _launcher);
        _resourceRelease = resourceRelease ?? new NativeResourceRelease();
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("Bench admission requires Windows x64 or Linux x64.");
        Identity = identity; _writable = writer;
        if (OperatingSystem.IsWindows())
        {
            Path = "Local\\HardwareTest.Bench." + identity.ToString("N");
            if (!writer && locator != Path) throw new InvalidDataException("Invalid private admission section name.");
            _mapping = writer ? MemoryMappedFile.CreateNew(Path, Size, MemoryMappedFileAccess.ReadWrite)
                : MemoryMappedFile.OpenExisting(Path, MemoryMappedFileRights.Read);
        }
        else
        {
            if (writer)
            {
                var descriptor = Native.CreateMemfd(319 /* Linux x64 SYS_memfd_create */, "hardwaretest-bench", 3 /* CLOEXEC | ALLOW_SEALING */);
                if (descriptor < 0) throw new PlatformNotSupportedException("Anonymous bench admission backing is unavailable.", new Win32Exception(Marshal.GetLastPInvokeError()));
                var writerHandle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
                try { _file = new FileStream(writerHandle, FileAccess.ReadWrite); }
                catch { writerHandle.Dispose(); throw; }
                try
                {
                    _file.SetLength(Size);
                    if (Native.AddSeals(checked((int)descriptor), 1033 /* F_ADD_SEALS */, 7 /* SEAL | SHRINK | GROW */) != 0)
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot retain fixed admission page bounds.");
                }
                catch (Exception primary) { CollectConstructionCleanup(primary); throw; }
                Path = FormattableString.Invariant($"/proc/{Environment.ProcessId}/fd/{descriptor}");
            }
            else
            {
                var pieces = locator.Split('/');
                if (pieces.Length != 5 || pieces[0] != "" || pieces[1] != "proc" || pieces[3] != "fd"
                    || !int.TryParse(pieces[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 0
                    || !int.TryParse(pieces[4], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var descriptor) || descriptor < 0
                    || locator != $"/proc/{pid}/fd/{descriptor}")
                {
                    throw new InvalidDataException("Invalid private admission descriptor.");
                }

                Path = locator;
                // A stale procfd can name a pipe or device. O_PATH retains only
                // metadata and cannot invoke that target's device open handler.
                var metadataDescriptor = Native.Open(locator, 0x200000 | 0x80000 /* O_PATH | O_CLOEXEC */);
                if (metadataDescriptor < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot retain admission backing metadata.");
                using var metadataHandle = new SafeFileHandle(metadataDescriptor, ownsHandle: true);
                if (Native.Statx(332 /* Linux x64 SYS_statx */, metadataDescriptor, "", 0x1000 | 0x800 /* AT_EMPTY_PATH | AT_NO_AUTOMOUNT */, 1 /* STATX_TYPE */, out var metadata) != 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot inspect admission backing type.");
                if ((metadata.Mask & 1) == 0 || (metadata.Mode & 0xF000) != 0x8000 /* S_IFREG */)
                    throw new InvalidDataException("Admission backing must be a regular sealed memory file.");
                // Reopen the exact retained object, never the original reusable fd.
                var opened = Native.Open(FormattableString.Invariant($"/proc/self/fd/{metadataDescriptor}"), 0x80000 | 0x800 /* O_CLOEXEC | O_NONBLOCK | O_RDONLY */);
                if (opened < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot open admission backing.");
                GC.KeepAlive(metadataHandle);
                var handle = new SafeFileHandle(opened, ownsHandle: true);
                try
                {
                    var seals = Native.GetSeals(opened, 1034 /* F_GET_SEALS */);
                    if (seals < 0 || (seals & 7) != 7 /* SEAL | SHRINK | GROW */)
                        throw new InvalidDataException("Admission backing must have irreversible fixed-size kernel seals.");
                    _file = new FileStream(handle, FileAccess.Read);
                }
                catch { handle.Dispose(); throw; }
            }
            try
            {
                if (_file.Length != Size) throw new InvalidDataException("Invalid bench admission page length.");
                _mapping = MemoryMappedFile.CreateFromFile(_file, null, Size,
                    writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            }
            catch (Exception primary) { CollectConstructionCleanup(primary); throw; }
        }
        try
        {
            _view = _mapping.CreateViewAccessor(0, Size, writer ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
            _handle = _view.SafeMemoryMappedViewHandle;
            _offset = _view.PointerOffset;
            byte* pointer = null;
            var retained = false;
            try
            {
                _handle.AcquirePointer(ref pointer); retained = true; pointer += _offset;
                if (((nuint)(pointer + EpochOffset) & 7) != 0) throw new InvalidDataException("Unaligned bench admission epoch.");
                if (writer)
                {
                    CreatorProcessId = Environment.ProcessId;
                    Unsafe.WriteUnaligned(pointer, Magic);
                    _ = identity.TryWriteBytes(new Span<byte>(pointer + 8, 16));
                    Unsafe.WriteUnaligned(pointer + 24, CreatorProcessId);
                    Volatile.Write(ref Unsafe.AsRef<long>(pointer + EpochOffset), 2);
                }
                else
                {
                    CreatorProcessId = Unsafe.ReadUnaligned<int>(pointer + 24);
                    if (Unsafe.ReadUnaligned<long>(pointer) != Magic || new Guid(new ReadOnlySpan<byte>(pointer + 8, 16)) != identity || CreatorProcessId <= 0)
                        throw new InvalidDataException("Bench admission page identity differs.");
                    if (OperatingSystem.IsLinux() && locator.Split('/')[2] != CreatorProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new InvalidDataException("Bench admission creator differs.");
                }
            }
            finally { if (retained) _handle.ReleasePointer(); }
            _releaseOperations = _file is null
                ? [new(BenchPageResource.View, _view.Dispose, _releaseKey), new(BenchPageResource.Mapping, _mapping.Dispose, _releaseKey)]
                : [new(BenchPageResource.View, _view.Dispose, _releaseKey), new(BenchPageResource.Mapping, _mapping.Dispose, _releaseKey), new(BenchPageResource.Backing, _file.Dispose, _releaseKey)];
            ResourceObservations = Array.AsReadOnly(_releaseOperations.Select(operation => operation.Observation).ToArray());
            _constructed = true;
        }
        catch (Exception primary) { CollectConstructionCleanup(primary); throw; }
    }

    private void CollectConstructionCleanup(Exception primary)
    {
        try { CleanupFailedConstruction(primary, _view, _mapping, _file); }
        finally { _releaseWork.CompleteWithoutStart(_releaseKey); _releaseObserverOrigin.Retire(); }
    }
    private static void CleanupFailedConstruction(Exception primary, IDisposable? view, IDisposable? mapping, IDisposable? backing)
    {
        // Do not allocate before these attempts: the primary itself can be an
        // allocation failure after native acquisition. All three remain owned.
        Exception? viewFailure = null, mappingFailure = null, backingFailure = null;
        try { view?.Dispose(); } catch (Exception error) { viewFailure = error; }
        try { mapping?.Dispose(); } catch (Exception error) { mappingFailure = error; }
        try { backing?.Dispose(); } catch (Exception error) { backingFailure = error; }
        if (viewFailure is null && mappingFailure is null && backingFailure is null) return;
        AggregateException aggregate;
        try
        {
            var failures = new List<Exception>(4) { primary };
            if (viewFailure is not null) failures.Add(viewFailure);
            if (mappingFailure is not null) failures.Add(mappingFailure);
            if (backingFailure is not null) failures.Add(backingFailure);
            aggregate = new("Admission page construction and cleanup failed.", failures);
        }
        catch (OutOfMemoryException)
        {
            // Every release was attempted. With no memory for an aggregate,
            // preserve the original throw at the constructor's catch boundary.
            return;
        }
        throw aggregate;
    }

    internal static BenchEpochPage Create(out WriterAccess writer, IBenchPageRelease? resourceRelease = null, IBenchOwnedThreadLauncher? launcher = null)
    {
        var page = new BenchEpochPage("", Guid.NewGuid(), true, resourceRelease, launcher);
        writer = new(page, page._writerKey);
        return page;
    }
    internal static BenchEpochPage Open(string locator, Guid identity, IBenchOwnedThreadLauncher? launcher = null)
    {
        if (identity == Guid.Empty || string.IsNullOrEmpty(locator)) throw new InvalidDataException("Invalid private admission identity.");
        return new(locator, identity, false, launcher: launcher);
    }
    internal Pin Acquire()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(IsRetiring, this);
            if (_pins == int.MaxValue) throw new InvalidOperationException("Admission page pin limit exceeded.");
            var pin = new Pin(this, _pinKey);
            _pins++;
            return pin;
        }
    }
    private bool TryRead(out long epoch)
    {
        epoch = 0;
        if (!TryAcquireRead(out var access)) return false;
        try { epoch = access.Read(); return !IsRetiring; }
        finally { access.Dispose(); }
    }
    private bool TryAcquireRead(out ReadAccess access)
    {
        access = default;
        if (IsRetiring) return false;
        _ = Interlocked.Increment(ref _borrows);
        byte* pointer = null;
        var retained = false;
        var transferred = false;
        try
        {
            if (IsRetiring) return false;
            _handle.AcquirePointer(ref pointer); retained = true;
            if (IsRetiring) return false;
            access = new(this, pointer + _offset + EpochOffset, _pinKey);
            transferred = true; return true;
        }
        catch (ObjectDisposedException) { return false; }
        finally
        {
            if (!transferred)
            {
                try { if (retained) _handle.ReleasePointer(); }
                finally { FinishBorrow(); }
            }
        }
    }
    private void FinishBorrow()
    {
        if (Interlocked.Decrement(ref _borrows) == 0 && IsRetiring) _ = _borrowsDrained.TrySetResult();
    }
    // Private acquisition above is also exercised through a test-only
    // UnsafeAccessor. The final read path uses this stack-only lease with no
    // callback, allocation, monitor or blocking wait in its access interval.
    internal ref struct ReadAccess
    {
        private BenchEpochPage? _owner;
        private readonly byte* _pointer;
        internal ReadAccess(BenchEpochPage owner, byte* pointer, object key)
        {
            if (!ReferenceEquals(key, owner._pinKey)) throw new InvalidOperationException("Read access has no pointer ownership.");
            _owner = owner; _pointer = pointer;
        }
        internal readonly long Read() => _owner is null ? throw new ObjectDisposedException(nameof(ReadAccess)) : Volatile.Read(ref Unsafe.AsRef<long>(_pointer));
        public void Dispose()
        {
            var owner = _owner; _owner = null;
            if (owner is null) return;
            try { owner._handle.ReleasePointer(); }
            finally { owner.FinishBorrow(); }
        }
    }
    private void Publish(object key, long epoch)
    {
        if (!_writable || !ReferenceEquals(key, _writerKey)) throw new InvalidOperationException("Admission publication has no writer authority.");
        lock (_publication)
        {
            ObjectDisposedException.ThrowIf(IsRetiring, this);
            byte* pointer = null;
            var retained = false;
            try
            {
                _handle.AcquirePointer(ref pointer); retained = true;
                ref var word = ref Unsafe.AsRef<long>(pointer + _offset + EpochOffset);
                var current = Volatile.Read(ref word);
                if (epoch < current || (epoch == current && epoch != long.MaxValue))
                    throw new InvalidOperationException("Admission epochs cannot be reused or reversed.");
                Volatile.Write(ref word, epoch);
            }
            finally { if (retained) _handle.ReleasePointer(); }
        }
    }
    private void Release()
    {
        lock (_sync)
        {
            if (--_pins < 0) throw new InvalidOperationException("Admission page pin imbalance.");
            if (IsRetiring && _pins == 0) _ = _pinsDrained.TrySetResult();
        }
    }
    public void Dispose()
    {
        if (!_constructed) return; // Constructor catch owns untransferred wrappers; never invoke an injected policy for them.
        // Both explicit disposal and either owner's finalizer use this single
        // retirement operation. A writable mapping publishes terminal closure
        // before local retirement or resource release, regardless of GC order.
        try
        {
            lock (_publication)
            {
                if (IsRetiring) return;
                try
                {
                    if (_writable && _handle is not null)
                    {
                        byte* pointer = null;
                        var retained = false;
                        try
                        {
                            _handle.AcquirePointer(ref pointer); retained = true;
                            Volatile.Write(ref Unsafe.AsRef<long>(pointer + _offset + EpochOffset), long.MaxValue);
                        }
                        finally { if (retained) _handle.ReleasePointer(); }
                    }
                }
                catch (Exception error)
                {
                    Volatile.Write(ref _publicationFailure, error);
                    throw;
                }
                finally
                {
                    Volatile.Write(ref _retiring, 1);
                    lock (_sync) if (_pins == 0) _ = _pinsDrained.TrySetResult();
                    if (Volatile.Read(ref _borrows) == 0) _ = _borrowsDrained.TrySetResult();
                }
            }
        }
        finally
        {
            if (IsRetiring) QueueRelease();
            GC.SuppressFinalize(this);
        }
    }
    private void QueueRelease()
    {
        if (Interlocked.Exchange(ref _releaseQueued, 1) != 0) return;
        StartPageRelease();
    }
    private sealed class NativeResourceRelease : IBenchPageRelease
    {
        public BenchPageReleaseReceipt Release(BenchPageReleaseOperation operation) => operation.Release();
    }
    ~BenchEpochPage() { try { Dispose(); } catch { /* Safe handles retain their own finalization fallback. */ } }

    internal sealed class Pin : IDisposable
    {
        private BenchEpochPage? _owner;
        internal Pin(BenchEpochPage owner, object key)
        {
            if (!ReferenceEquals(key, owner._pinKey)) throw new InvalidOperationException("Unregistered admission pin.");
            _owner = owner;
        }
        internal bool IsAvailable => Volatile.Read(ref _owner) is { IsRetiring: false };
        internal bool TryRead(out long epoch)
        {
            var owner = Volatile.Read(ref _owner);
            if (owner is null) { epoch = 0; return false; }
            return owner.TryRead(out epoch) && ReferenceEquals(owner, Volatile.Read(ref _owner)) && !owner.IsRetiring;
        }
        internal long Read() => TryRead(out var epoch) ? epoch : throw new ObjectDisposedException(nameof(Pin));
        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release();
            GC.SuppressFinalize(this);
        }
        ~Pin() { try { Interlocked.Exchange(ref _owner, null)?.Release(); } catch { } }
    }
    // Only creation of a NEW parent mapping yields its private publication key.
    // Opening a reader or retaining a lifetime never yields this capability.
    internal sealed class WriterAccess
    {
        private readonly BenchEpochPage _owner;
        private readonly object _key;
        internal WriterAccess(BenchEpochPage owner, object key) { _owner = owner; _key = key; }
        internal void Publish(long epoch) => _owner.Publish(_key, epoch);
        // Actual raw join is held only by the private writer/supervisor. Public
        // observations use the guarded Retirement completion above.
        internal Task<BenchPageRetirement> JoinOwnedRetirement() => _owner._retirement.Task;
        internal Task<BenchOwnedOperationSnapshot> JoinActualRetirement() => _owner._releaseWork.JoinOwnedCompletion(_owner._releaseKey);
    }
    // Linux statx has a fixed, architecture-independent 256-byte ABI. Only
    // returned type fields are read; no native struct stat layout is assumed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileMetadata
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
    }
    private static partial class Native
    {
        [LibraryImport("libc", EntryPoint = "syscall", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Statx(long number, int descriptor, string path, int flags, uint mask, out FileMetadata metadata);
        [LibraryImport("libc", EntryPoint = "syscall", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial long CreateMemfd(long number, string name, uint flags);
        [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        internal static partial int Open(string path, int flags);
        [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        internal static partial int GetSeals(int descriptor, int command);
        [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        internal static partial int AddSeals(int descriptor, int command, int seals);
    }
}

internal sealed class BenchEpochWriter : IDisposable
{
    private readonly object _sync = new();
    private readonly BenchEpochPage _page;
    private readonly BenchEpochPage.WriterAccess _writer;
    private readonly IBenchOwnedThreadLauncher _launcher;
    private bool _disposed;
    internal BenchEpochWriter(IBenchPageRelease? resourceRelease = null, IBenchOwnedThreadLauncher? launcher = null)
    { _launcher = launcher ?? BenchOwnedThreadLauncher.Instance; _page = BenchEpochPage.Create(out _writer, resourceRelease, _launcher); }
    internal string Path => _page.Path;
    internal Guid Identity => _page.Identity;
    internal Task<BenchPageRetirement> JoinOwnedRetirement() => _writer.JoinOwnedRetirement();
    internal Task<BenchOwnedOperationSnapshot> JoinActualRetirement() => _writer.JoinActualRetirement();
    internal bool RetirementRequested => _page.RetirementRequested;
    internal BenchOwnedOperationObservation ReleaseWork => _page.ReleaseWork;
    internal BenchPageLifetimeObservation PageLifetime => _page.Lifetime;
    internal BenchPageReleaseStage ReleaseStage => _page.ReleaseStage;
    internal BenchEpochPage.Pin RetainLifetime()
    {
        lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); return _page.Acquire(); }
    }
    internal long OpenEpoch
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var pin = _page.Acquire(); var epoch = pin.Read();
                if (epoch <= 0 || (epoch & 1) != 0) throw new InvalidOperationException("Bench admission is closed.");
                return epoch;
            }
        }
    }
    internal void Close()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var pin = _page.Acquire(); var epoch = pin.Read();
            if ((epoch & 1) == 0) _writer.Publish(epoch == long.MaxValue - 1 ? long.MaxValue : checked(epoch + 1));
        }
    }
    internal long Reopen()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var pin = _page.Acquire(); var epoch = pin.Read();
            if ((epoch & 1) == 0) throw new InvalidOperationException("Only a closed admission epoch may reopen.");
            if (epoch is <= 0 or >= (long.MaxValue - 1)) throw new InvalidOperationException("Bench epoch exhausted; no authority may be reissued.");
            _writer.Publish(++epoch);
            return epoch;
        }
    }
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _launcher.BeforePageRetirementRequest(); _page.Dispose(); _launcher.AfterPageRetirementRequest();
            }
            finally { GC.SuppressFinalize(this); }
        }
    }
    ~BenchEpochWriter() { try { Dispose(); } catch { } }
}
