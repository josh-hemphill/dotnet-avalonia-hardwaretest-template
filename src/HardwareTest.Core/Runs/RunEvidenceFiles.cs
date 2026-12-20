using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.IO;
using HardwareTest.Core.Serialization;
using Microsoft.Win32.SafeHandles;

namespace HardwareTest.Core.Runs;

public enum RunEvidenceLocation
{
    RunRoot,
    RunTree,
    Issued,
    OpenTapResults,
}

/// <summary>A private copy made from one verified evidence handle.</summary>
public sealed class OwnedEvidenceSnapshot : IDisposable
{
    private readonly string _directory;

    internal OwnedEvidenceSnapshot(string directory, string path)
    {
        _directory = directory;
        Path = path;
    }

    public string Path { get; }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not remove evidence snapshot '{_directory}': {error.Message}");
        }
    }
}

/// <summary>
/// Binds persisted evidence identifiers to one independently known run directory. Files are consumed only
/// through a checked handle, so replacing a pathname after validation cannot change the bytes being used.
/// </summary>
public static class RunEvidenceFiles
{
    internal const int DocumentValidationAttempts = 4;
    private const uint WindowsDirectory = 0x10;
    private const uint WindowsReparsePoint = 0x400;
    private const uint WindowsFileReadAttributes = 0x80;
    private const uint WindowsFileGenericRead = 0x00120089;
    private const uint WindowsSynchronize = 0x00100000;
    private const uint WindowsShareRead = 0x1;
    private const uint WindowsShareWrite = 0x2;
    private const uint WindowsShareDelete = 0x4;
    private const uint WindowsOpenExisting = 0x3;
    private const uint WindowsFileDirectoryFile = 0x1;
    private const uint WindowsFileSynchronousIoNonAlert = 0x20;
    private const uint WindowsFileNonDirectoryFile = 0x40;
    private const uint WindowsFileOpenForBackupIntent = 0x4000;
    private const uint WindowsFileOpenReparsePoint = 0x00200000;
    private const uint WindowsFileFlagBackupSemantics = 0x02000000;
    private const uint WindowsFileFlagOpenReparsePoint = 0x00200000;
    private const uint WindowsObjectCaseInsensitive = 0x40;
    private const ushort UnixFileTypeMask = 0xf000;
    private const ushort UnixDirectory = 0x4000;
    private const ushort UnixRegularFile = 0x8000;

    [ThreadStatic]
    internal static Action<string>? AfterOpenForTesting;
    [ThreadStatic]
    internal static Action<string>? AfterDirectoryOpenForTesting;

    private sealed class OwnedRead(FileStream stream, List<SafeFileHandle> directoryHandles) : IDisposable
    {
        public FileStream Stream { get; } = stream;
        public SafeFileHandle SafeFileHandle => Stream.SafeFileHandle;

        public void Dispose()
        {
            Stream.Dispose();
            for (var index = directoryHandles.Count - 1; index >= 0; index--)
                directoryHandles[index].Dispose();
        }
    }

    // A preview freezes caller data before the asynchronous store read. Capture
    // the published file (or its absence) at the same boundary. A concurrent
    // atomic save must not become the baseline for an already frozen request.
    internal sealed class PreviewSource
    {
        private readonly IRunStore _store;
        private readonly string _runId;
        private readonly string _directory;
        private readonly string _path;
        private readonly OpenedFileIdentity? _initial;

        internal PreviewSource(IRunStore store, string runId)
        {
            _store = store;
            _runId = runId;
            _directory = FileRunStore.DestinationPath(store, runId);
            _path = Path.Combine(_directory, "run.json");
            _initial = ReadRevision();
        }

        private OpenedFileIdentity? ReadRevision()
        {
            if (!File.Exists(_path)) return null;
            if (!TryOpenOwnedRead(_directory, _path, RunEvidenceLocation.RunRoot, out var source)) return null;
            using (source)
                return OpenedFileIdentity.Read(source.SafeFileHandle);
        }

        internal void RequireUnchanged()
        {
            if (_initial != ReadRevision()) throw Changed();
        }

        internal async Task ConfirmAsync(byte[]? expected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RequireUnchanged();
            try
            {
                if (_store is FileRunStore && expected is not null)
                {
                    ConfirmBytes(expected, token);
                }
                else
                {
                    var current = await _store.LoadEvidenceSnapshotAsync(_runId, token).ConfigureAwait(false);
                    if (current is null ? expected is not null : expected is null || !current.Json.AsSpan().SequenceEqual(expected))
                        throw Changed();
                }
            }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                throw Changed();
            }
            RequireUnchanged();
        }

        // The store already provided the exact bytes it parsed. Recheck them in
        // place without retaining a second large document for the preview.
        private void ConfirmBytes(ReadOnlySpan<byte> expected, CancellationToken token)
        {
            using var source = OpenOwnedRead(_directory, _path, RunEvidenceLocation.RunRoot);
            var before = OpenedFileIdentity.Read(source.SafeFileHandle);
            if (before != _initial || before.Length != expected.Length) throw Changed();
            Span<byte> buffer = stackalloc byte[8192];
            while (!expected.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var read = source.Stream.Read(buffer);
                if (read == 0 || read > expected.Length || !buffer[..read].SequenceEqual(expected[..read]))
                    throw Changed();
                expected = expected[read..];
            }
            RequireStable(before, source.SafeFileHandle);
        }

        private static InvalidOperationException Changed()
            => new("The saved run changed during report compilation. Reload the run and retry.");
    }

    public static void Validate(TestRunRecord run, string runDirectory)
        => Transform(run, runDirectory, bind: false);

    internal static void BindToRunDirectory(TestRunRecord run, string runDirectory)
        => Transform(run, runDirectory, bind: true);

    internal static TestRunRecord CloneForPersistence(TestRunRecord run, string runDirectory)
    {
        var copy = ReportRevisions.Clone(run);
        MakePathsRelative(copy, runDirectory);
        return copy;
    }

    internal static byte[] SerializeForPersistence(TestRunRecord run, string runDirectory)
        => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(CloneForPersistence(run, runDirectory),
            AppJsonContext.Default.TestRunRecord);

    internal static void MakePathsRelative(TestRunRecord run, string runDirectory)
    {
        foreach (var report in run.Reports)
        {
            var reportLocation = LocationFor(report);
            report.PdfPath = MakeRelative(runDirectory, report.PdfPath, reportLocation);
            report.RunSnapshotPath = MakeRelativeOptional(runDirectory, report.RunSnapshotPath, reportLocation);
        }

        foreach (var stamp in run.Attestations)
        {
            stamp.SidecarPath = MakeRelativeOptional(runDirectory, stamp.SidecarPath, LocationFor(stamp));
        }

        run.EvidenceDirectory = null;
    }

    internal static bool MatchesDocument(string directory, string path, byte[] expected)
    {
        // Atomic publication may unlink the old descriptor while it is being copied.
        // Retry confirmation only for metadata and only against the exact bytes already parsed.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return ReadAllBytes(directory, path, RunEvidenceLocation.RunRoot).AsSpan().SequenceEqual(expected);
            }
            catch (InvalidDataException) when (attempt < DocumentValidationAttempts)
            {
                Thread.Sleep(attempt);
            }
        }
    }

    // On a miss, compare every byte with the reader's input while hashing the owned file.
    // On a hit, stream just the digest. A renamed handle can still have one link, so also
    // confirm the name while the original handle is pinned.
    internal static async ValueTask<string?> TryHashRunDocumentAsync(string directory, string path,
        byte[]? expected, CancellationToken token)
    {
        try
        {
            using var source = OpenOwnedRead(directory, path, RunEvidenceLocation.RunRoot);
            var before = OpenedFileIdentity.Read(source.SafeFileHandle);
            // A filesystem without a usable file ID must pass the full byte comparison.
            if (expected is null && before.FileId == 0) return null;
            if (expected is not null && expected.LongLength != before.Length) return null;
            AfterOpenForTesting?.Invoke(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                var offset = 0L;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var count = await source.Stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    if (count == 0) break;
                    if (count > before.Length - offset) return null;
                    if (expected is not null && !buffer.AsSpan(0, count).SequenceEqual(expected.AsSpan((int)offset, count)))
                        return null;
                    hash.AppendData(buffer, 0, count);
                    offset += count;
                }
                if (offset != before.Length) return null;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            RequireStable(before, source.SafeFileHandle);
            using var current = OpenOwnedRead(directory, path, RunEvidenceLocation.RunRoot);
            if (OpenedFileIdentity.Read(current.SafeFileHandle) != before) return null;
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception error) when (error is FileNotFoundException or InvalidDataException)
        {
            // Replacement or ambiguous identity. The caller must repeat the full read.
            return null;
        }
    }

    internal static void RecheckReportPath(string directory, string path, RunEvidenceLocation location)
        => _ = TransformRequired(directory, path, location, bind: false);

    public static byte[] ReadAllBytes(TestRunRecord run, string sourcePath, RunEvidenceLocation location)
        => ReadAllBytes(RequireBoundDirectory(run), sourcePath, location);

    internal static byte[] ReadAllBytes(string runDirectory, string sourcePath, RunEvidenceLocation location)
    {
        using var source = OpenOwnedRead(runDirectory, sourcePath, location);
        var before = OpenedFileIdentity.Read(source.SafeFileHandle);
        using var output = new MemoryStream();
        source.Stream.CopyTo(output);
        RequireStable(before, source.SafeFileHandle);
        return output.ToArray();
    }

    internal static bool MatchesWorkingPdf(TestRunRecord run, string path, long length,
        ReadOnlySpan<byte> expectedHash, CancellationToken token)
    {
        using var source = OpenOwnedRead(RequireBoundDirectory(run), path, RunEvidenceLocation.RunRoot);
        var before = OpenedFileIdentity.Read(source.SafeFileHandle);
        if (before.Length != length) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        while (length > 0)
        {
            token.ThrowIfCancellationRequested();
            var read = source.Stream.Read(buffer);
            if (read == 0 || read > length) return false;
            hash.AppendData(buffer[..read]);
            length -= read;
        }
        RequireStable(before, source.SafeFileHandle);
        return CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedHash);
    }

    // Keep only a small projection per document. Check the same open handle
    // used for the read, so atomic replacements invalidate even equal-size data.
    internal sealed class DocumentCache<T>(JsonTypeInfo<T> metadata) where T : class
    {
        private readonly ConcurrentDictionary<string, (OpenedFileIdentity Identity, T? Value)> _entries = new();
        internal Action<string>? BeforeReadForTesting { get; set; }

        // Retention can remove a suite and both its documents. Amortize
        // cleanup over a full scan, keeping the primary and possible backup.
        internal void Trim(int observedDocuments)
        {
            if (_entries.Count <= 2L * observedDocuments) return;
            foreach (var path in _entries.Keys)
            {
                if (!File.Exists(path)) _ = _entries.TryRemove(path, out _);
            }
        }

        internal async ValueTask<T?> ReadAsync(string directory, string path, CancellationToken token)
        {
            BeforeReadForTesting?.Invoke(path);
            using var source = OpenOwnedRead(directory, path, RunEvidenceLocation.RunRoot);
            var before = OpenedFileIdentity.Read(source.SafeFileHandle);
            if (_entries.TryGetValue(path, out var entry) && entry.Identity == before) return entry.Value;

            T? value;
            try { value = await JsonSerializer.DeserializeAsync(source.Stream, metadata, token).ConfigureAwait(false); }
            catch (JsonException) { value = null; }
            RequireStable(before, source.SafeFileHandle);
            _entries[path] = (before, value);
            return value;
        }
    }

    public static OwnedEvidenceSnapshot Capture(TestRunRecord run, string sourcePath, RunEvidenceLocation location,
        string? fileName = null)
        => Capture(RequireBoundDirectory(run), sourcePath, location, fileName);

    public static OwnedEvidenceSnapshot Capture(string runDirectory, string sourcePath, RunEvidenceLocation location,
        string? fileName = null)
    {
        fileName ??= "evidence";
        if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Snapshot filename must be a safe filename.", nameof(fileName));
        }

        var directory = Directory.CreateTempSubdirectory("hwtest-evidence-").FullName;
        var destination = Path.Combine(directory, fileName);
        try
        {
            CopyTo(runDirectory, sourcePath, location, destination);
            return new OwnedEvidenceSnapshot(directory, destination);
        }
        catch
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static void CopyTo(string runDirectory, string sourcePath, RunEvidenceLocation location, string destinationPath)
    {
        using var source = OpenOwnedRead(runDirectory, sourcePath, location);
        AfterOpenForTesting?.Invoke(sourcePath);
        // Open validation pins the object. Measure stability across the actual byte copy.
        RequireRegularSingleName(source.SafeFileHandle);
        var before = OpenedFileIdentity.Read(source.SafeFileHandle);
        var destinationCreated = false;
        try
        {
            using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            destinationCreated = true;
            source.Stream.CopyTo(output);
            output.Flush(flushToDisk: true);
            RequireStable(before, source.SafeFileHandle);
        }
        catch
        {
            if (destinationCreated)
            {
                try { File.Delete(destinationPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    internal static void RequireOrdinaryDirectory(string directory)
    {
        using var handle = OpenOwnerDirectory(NormalizeDirectory(directory));
    }

    internal static void RequireRunDocument(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidDataException("A run document must have an owning directory.");
        var resolved = Resolve(directory, path, RunEvidenceLocation.RunRoot, requireExistingFile: false);
        var name = Path.GetFileName(resolved);
        if (!name.EndsWith(".json", PathComparison) && !name.EndsWith(".json.bak", PathComparison))
            throw new InvalidDataException("A run document must be a JSON file.");

        for (var attempt = 0; attempt < DocumentValidationAttempts; attempt++)
        {
            try
            {
                if (!TryOpenOwnedRead(directory, resolved, RunEvidenceLocation.RunRoot, out var first)) return;
                using (first)
                {
                    var firstIdentity = OpenedFileIdentity.Read(first.SafeFileHandle);
                    if (!TryOpenOwnedRead(directory, resolved, RunEvidenceLocation.RunRoot, out var confirmation))
                    {
                        if (attempt + 1 < DocumentValidationAttempts) continue;
                        throw new InvalidDataException("Run document changed while its owned path was being validated.");
                    }
                    using (confirmation)
                    {
                        var confirmedIdentity = OpenedFileIdentity.Read(confirmation.SafeFileHandle);
                        if (firstIdentity.Device == confirmedIdentity.Device
                            && firstIdentity.FileId == confirmedIdentity.FileId)
                        {
                            return;
                        }
                    }
                }
            }
            catch (InvalidDataException) when (attempt + 1 < DocumentValidationAttempts)
            {
                // Atomic replacement can unlink a document between open and stat.
                // Retry the entire checked open. Persistent failures still propagate.
                continue;
            }
        }

        throw new InvalidDataException("Run document changed repeatedly while its owned path was being validated.");
    }

    public static RunEvidenceLocation LocationFor(RunReportArtifact report)
        => ReportArtifactRoles.IsIssued(report.Role) ? RunEvidenceLocation.Issued : RunEvidenceLocation.RunRoot;

    public static RunEvidenceLocation LocationFor(ReportAttestation stamp)
    {
        // Preserve the public overload and named argument. All stamps belong to issued revisions.
        _ = stamp;
        return RunEvidenceLocation.Issued;
    }

    internal static string ExpectedSidecarPath(TestRunRecord run, RunReportArtifact artifact)
    {
        var directory = RequireBoundDirectory(run);
        ValidateArtifactShape(artifact, directory);
        return Path.ChangeExtension(Resolve(directory, artifact.PdfPath, LocationFor(artifact), requireExistingFile: false),
            ".attestation.json");
    }

    internal static string RequireBoundDirectory(TestRunRecord run)
    {
        if (string.IsNullOrWhiteSpace(run.EvidenceDirectory))
            throw new InvalidDataException("Run evidence is not bound to an owning directory.");
        var directory = NormalizeDirectory(run.EvidenceDirectory);
        RequireOrdinaryDirectory(directory);
        return directory;
    }

    // The persistence serializer omits null properties. Check the original
    // object as well as records read from disk before defaults can hide gaps.
    internal static void RequireCompleteEvidence(TestRunRecord run, string? directory = null)
    {
        if (run.ReferenceRules is null || run.ReferenceUses is null || run.ReferenceEvaluations is null
            || run.ReferenceRules.Any(rule => rule is null)
            || run.ReferenceUses.Any(use => use is null || use.Rule is null || use.ReferenceValue is null || use.Context is null)
            || run.ReferenceEvaluations.Any(evaluation => evaluation is null))
        {
            throw new InvalidDataException($"Saved run has incomplete reference evidence: {directory ?? run.RunId}. Preserve the original file and open another run or restore an intact copy.");
        }

        if (run.Reports is null || run.Attestations is null
            || run.Reports.Any(report => report is null || report.Kind is null || (run.IsDiagnosticSelection && report.Role is null))
            || run.Attestations.Any(stamp => stamp is null))
        {
            throw new InvalidDataException("Saved run has incomplete report evidence.");
        }
    }

    private static void Transform(TestRunRecord run, string runDirectory, bool bind)
    {
        ArgumentNullException.ThrowIfNull(run);
        var root = NormalizeDirectory(runDirectory);
        RequireOrdinaryDirectory(root);
        RequireCompleteEvidence(run, runDirectory);

        var issuedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var report in run.Reports)
        {
            ValidateArtifactShape(report, root);
            if (ReportArtifactRoles.IsIssued(report.Role))
            {
                var key = ArtifactKey(report.Kind, report.RevisionId);
                if (!issuedKeys.Add(key))
                    throw new InvalidDataException("Saved run has ambiguous issued report history.");
            }

            var location = LocationFor(report);
            report.PdfPath = TransformRequired(root, report.PdfPath, location, bind);
            report.RunSnapshotPath = TransformOptional(root, report.RunSnapshotPath, location, bind);
        }

        var attestationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stamp in run.Attestations)
        {
            if (string.IsNullOrWhiteSpace(stamp.SidecarPath)) continue;
            var matches = run.Reports.Where(report => ReportArtifactRoles.IsIssued(report.Role)
                && string.Equals(report.Kind, stamp.ReportKind, StringComparison.OrdinalIgnoreCase)
                && string.Equals(report.RevisionId, stamp.RevisionId, StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException("Saved run has an attestation without one unambiguous issued report.");
            if (!attestationKeys.Add(ArtifactKey(stamp.ReportKind, stamp.RevisionId)))
                throw new InvalidDataException("Saved run has ambiguous report attestations.");

            var expected = Path.ChangeExtension(matches[0].PdfPath, ".attestation.json");
            var resolved = Resolve(root, stamp.SidecarPath, LocationFor(stamp), requireExistingFile: false);
            var resolvedExpected = Resolve(root, expected, LocationFor(stamp), requireExistingFile: false);
            if (!PathEquals(resolved, resolvedExpected))
                throw new InvalidDataException("Report attestation sidecar does not match its independently bound revision.");
            stamp.SidecarPath = bind ? resolved : stamp.SidecarPath;
        }

        if (bind) run.EvidenceDirectory = root;
    }

    private static void ValidateArtifactShape(RunReportArtifact report, string runDirectory)
    {
        if (string.IsNullOrWhiteSpace(report.Kind) || PortableFileNames.Sanitize(report.Kind) != report.Kind
            || report.Kind is "." or "..")
        {
            throw new InvalidDataException("Report evidence has an invalid kind.");
        }

        if (string.IsNullOrWhiteSpace(report.PdfPath) || !HasExpectedExtension(report.PdfPath, ".pdf"))
            throw new InvalidDataException("Report evidence must name a PDF file.");

        if (!ReportArtifactRoles.IsIssued(report.Role))
        {
            if (!string.IsNullOrWhiteSpace(report.RunSnapshotPath))
                throw new InvalidDataException("Only issued reports can declare a run snapshot.");
            _ = Resolve(runDirectory, report.PdfPath, RunEvidenceLocation.RunRoot, requireExistingFile: false);
            return;
        }

        var pdf = Resolve(runDirectory, report.PdfPath, RunEvidenceLocation.Issued, requireExistingFile: false);
        var issuedRoot = Path.Combine(NormalizeDirectory(runDirectory), ReportArtifactRoles.DirectoryName);
        if (string.IsNullOrWhiteSpace(report.RevisionId))
        {
            if (!PathEquals(Path.GetDirectoryName(pdf), issuedRoot)
                || !string.Equals(Path.GetFileName(pdf), report.Kind + ".pdf", PathComparison))
            {
                throw new InvalidDataException("Legacy issued report evidence does not match its kind and role.");
            }

            if (!string.IsNullOrWhiteSpace(report.RunSnapshotPath))
                throw new InvalidDataException("Legacy issued report evidence cannot declare revision snapshot files.");
        }
        else
        {
            if (PortableFileNames.Sanitize(report.RevisionId) != report.RevisionId || report.RevisionId is "." or "..")
                throw new InvalidDataException("Issued report evidence has an invalid revision identifier.");
            var revisionRoot = Path.Combine(issuedRoot, report.Kind, report.RevisionId);
            var expectedPdf = Path.Combine(revisionRoot, $"{report.Kind}-{report.RevisionId}.pdf");
            if (!PathEquals(pdf, expectedPdf))
                throw new InvalidDataException("Issued report PDF does not match its kind, revision, and role.");
            if (!string.IsNullOrWhiteSpace(report.RunSnapshotPath))
            {
                var snapshot = Resolve(runDirectory, report.RunSnapshotPath, RunEvidenceLocation.Issued,
                    requireExistingFile: false);
                if (!PathEquals(snapshot, Path.Combine(revisionRoot, "run.snapshot.json")))
                    throw new InvalidDataException("Issued report snapshot does not match its revision.");
            }
        }
    }

    private static string ArtifactKey(string kind, string? revisionId)
        => kind + "\n" + (revisionId ?? "<legacy>");

    private static string TransformRequired(string runDirectory, string path, RunEvidenceLocation location, bool bind)
        => TransformOptional(runDirectory, path, location, bind)
            ?? throw new InvalidDataException("Run evidence has an empty path.");

    private static string? TransformOptional(string runDirectory, string? path, RunEvidenceLocation location, bool bind)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var resolved = Resolve(runDirectory, path, location, requireExistingFile: false);
        if (TryOpenOwnedRead(runDirectory, resolved, location, out var ordinary)) ordinary.Dispose();
        return bind ? resolved : path;
    }

    private static string MakeRelative(string runDirectory, string path, RunEvidenceLocation location)
        => MakeRelativeOptional(runDirectory, path, location) ?? string.Empty;

    private static string? MakeRelativeOptional(string runDirectory, string? path, RunEvidenceLocation location)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var root = NormalizeDirectory(runDirectory);
        var resolved = Resolve(root, path, location, requireExistingFile: false);
        return Path.GetRelativePath(root, resolved).Replace('\\', '/');
    }

    private static bool TryOpenOwnedRead(string runDirectory, string path, RunEvidenceLocation location,
        out OwnedRead source)
    {
        try
        {
            source = OpenOwnedRead(runDirectory, path, location);
            return true;
        }
        catch (FileNotFoundException)
        {
            source = null!;
            return false;
        }
    }

    private static OwnedRead OpenOwnedRead(string runDirectory, string path, RunEvidenceLocation location)
    {
        var root = NormalizeDirectory(runDirectory);
        var full = Resolve(root, path, location, requireExistingFile: false);
        try
        {
            return OperatingSystem.IsWindows()
                ? OpenOwnedReadWindows(root, full)
                : OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
                    ? OpenOwnedReadUnix(root, full)
                    : throw new InvalidDataException("Opened-file identity checks are unsupported on this platform.");
        }
        catch (FileNotFoundException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Run evidence could not be opened as a regular owned file.", error);
        }
    }

    private static OwnedRead OpenOwnedReadUnix(string root, string full)
    {
        var handles = new List<SafeFileHandle> { OpenOwnerDirectory(root) };
        SafeFileHandle? final = null;
        try
        {
            var segments = RelativeSegments(root, full);
            for (var index = 0; index < segments.Length - 1; index++)
            {
                var descriptor = UnixOpenAt(handles[^1].DangerousGetHandle().ToInt32(), segments[index],
                    UnixDirectoryOpenFlags());
                if (descriptor < 0)
                {
                    throw NativeOpenFailure("open an owned evidence directory", full,
                    Marshal.GetLastPInvokeError());
                }

                SafeFileHandle? directory = new(descriptor, ownsHandle: true);
                try
                {
                    var identity = OpenedFileIdentity.Read(directory);
                    if (!identity.IsDirectory)
                        throw new InvalidDataException("Run evidence has a non-directory or linked parent.");
                    handles.Add(directory);
                    directory = null;
                }
                finally { directory?.Dispose(); }
                AfterDirectoryOpenForTesting?.Invoke(Path.Combine(root, Path.Combine(segments[..(index + 1)])));
            }

            var fileDescriptor = UnixOpenAt(handles[^1].DangerousGetHandle().ToInt32(), segments[^1],
                UnixFileOpenFlags());
            if (fileDescriptor < 0)
            {
                throw NativeOpenFailure("open owned run evidence", full,
                Marshal.GetLastPInvokeError());
            }

            final = new SafeFileHandle(fileDescriptor, ownsHandle: true);
            RequireRegularSingleName(final);
            var stream = new FileStream(final, FileAccess.Read, 4096, isAsync: false);
            final = null;
            return new OwnedRead(stream, handles);
        }
        catch
        {
            final?.Dispose();
            for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
            throw;
        }
    }

    private static OwnedRead OpenOwnedReadWindows(string root, string full)
    {
        var handles = new List<SafeFileHandle> { OpenOwnerDirectory(root) };
        SafeFileHandle? final = null;
        try
        {
            var segments = RelativeSegments(root, full);
            for (var index = 0; index < segments.Length - 1; index++)
            {
                SafeFileHandle? directory = WindowsOpenRelative(handles[^1], segments[index], true);
                try
                {
                    var identity = OpenedFileIdentity.Read(directory);
                    if (!identity.IsDirectory)
                        throw new InvalidDataException("Run evidence has a non-directory or linked parent.");
                    handles.Add(directory);
                    directory = null;
                }
                finally { directory?.Dispose(); }
                AfterDirectoryOpenForTesting?.Invoke(Path.Combine(root, Path.Combine(segments[..(index + 1)])));
            }

            final = WindowsOpenRelative(handles[^1], segments[^1], false);
            RequireRegularSingleName(final);
            var stream = new FileStream(final, FileAccess.Read, 4096, isAsync: false);
            final = null;
            return new OwnedRead(stream, handles);
        }
        catch
        {
            final?.Dispose();
            for (var index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenOwnerDirectory(string directory)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
        {
            handle = CreateFile(directory, WindowsFileReadAttributes | WindowsSynchronize,
                WindowsShareRead | WindowsShareWrite | WindowsShareDelete, nint.Zero, WindowsOpenExisting,
                WindowsFileFlagBackupSemantics | WindowsFileFlagOpenReparsePoint, nint.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw NativeOpenFailure("open the run evidence owner directory", directory, error);
            }
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var descriptor = UnixOpen(directory, UnixDirectoryOpenFlags());
            if (descriptor < 0)
            {
                throw NativeOpenFailure("open the run evidence owner directory", directory,
                Marshal.GetLastPInvokeError());
            }

            handle = new SafeFileHandle(descriptor, ownsHandle: true);
        }
        else
        {
            throw new InvalidDataException("Opened-file identity checks are unsupported on this platform.");
        }

        try
        {
            var identity = OpenedFileIdentity.Read(handle);
            if (!identity.IsDirectory || !PathEquals(OpenedFileIdentity.FinalPath(handle), SystemDirectoryPath(directory)))
                throw new InvalidDataException("Run evidence must use its selected ordinary owner directory.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void RequireRegularSingleName(SafeFileHandle handle)
    {
        var identity = OpenedFileIdentity.Read(handle);
        if (!identity.IsRegular || identity.LinkCount != 1)
            throw new InvalidDataException("Run evidence must be a regular non-linked file with one filesystem name.");
    }

    private static string[] RelativeSegments(string root, string full)
    {
        var relative = Path.GetRelativePath(root, full);
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            throw new InvalidDataException("Run evidence has an invalid owned path.");
        return segments;
    }

    private static int UnixDirectoryOpenFlags()
        => OperatingSystem.IsLinux()
            ? 0x10000 /* O_DIRECTORY */ | 0x20000 /* O_NOFOLLOW */ | 0x80000 /* O_CLOEXEC */
            : 0x100000 /* O_DIRECTORY */ | 0x0100 /* O_NOFOLLOW */ | 0x1000000 /* O_CLOEXEC */;

    private static int UnixFileOpenFlags()
        => OperatingSystem.IsLinux()
            ? 0x800 /* O_NONBLOCK */ | 0x20000 /* O_NOFOLLOW */ | 0x80000 /* O_CLOEXEC */
            : 0x0004 /* O_NONBLOCK */ | 0x0100 /* O_NOFOLLOW */ | 0x1000000 /* O_CLOEXEC */;

    private static SafeFileHandle WindowsOpenRelative(SafeFileHandle directory, string name, bool directoryEntry)
    {
        var buffer = Marshal.StringToHGlobalUni(name);
        try
        {
            var unicode = new WindowsUnicodeString
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                Buffer = buffer,
            };
            var attributes = new WindowsObjectAttributes
            {
                Length = Marshal.SizeOf<WindowsObjectAttributes>(),
                RootDirectory = directory.DangerousGetHandle(),
                ObjectName = nint.Zero,
                Attributes = WindowsObjectCaseInsensitive,
            };
            unsafe
            {
                var local = unicode;
                attributes.ObjectName = (nint)(&local);
                var options = WindowsFileSynchronousIoNonAlert | WindowsFileOpenReparsePoint
                    | (directoryEntry ? WindowsFileDirectoryFile | WindowsFileOpenForBackupIntent : WindowsFileNonDirectoryFile);
                var desired = directoryEntry
                    ? WindowsFileReadAttributes | WindowsSynchronize
                    : WindowsFileGenericRead;
                for (var attempt = 0; ; attempt++)
                {
                    var status = NtOpenFile(out var handle, desired, ref attributes, out _,
                        directoryEntry
                            ? WindowsShareRead | WindowsShareWrite | WindowsShareDelete
                            : WindowsShareRead | WindowsShareDelete,
                        options);
                    if (status >= 0) return handle;
                    handle?.Dispose();
                    var error = unchecked((int)RtlNtStatusToDosError(unchecked((uint)status)));
                    // An atomic metadata replacement can briefly hold an incompatible writer.
                    // Retry only sharing violations, keeping this same anchored parent and access mask.
                    if (error == 32 && attempt < 8)
                    {
                        Thread.Sleep(1 << attempt);
                        continue;
                    }
                    throw NativeOpenFailure("open owned run evidence", name, error);
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static Exception NativeOpenFailure(string operation, string path, int error)
    {
        var detail = new Win32Exception(error);
        return error is 2 or 3
            ? new FileNotFoundException($"Cannot {operation}; the selected path does not exist.", path, detail)
            : error is 5 or 13
                ? new UnauthorizedAccessException($"Cannot {operation}; access to the selected path was denied.", detail)
                : new IOException($"Cannot {operation}; the selected path lookup failed.", detail);
    }

    private static void RequireStable(OpenedFileIdentity before, SafeFileHandle handle)
    {
        var after = OpenedFileIdentity.Read(handle);
        if (before.Device != after.Device || before.FileId != after.FileId || before.Length != after.Length
            || before.Modified != after.Modified || before.Changed != after.Changed
            || !after.IsRegular || after.LinkCount != 1)
        {
            throw new InvalidDataException("Run evidence changed while its private snapshot was being captured.");
        }
    }

    private static string Resolve(string runDirectory, string path, RunEvidenceLocation location, bool requireExistingFile)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Run evidence has an empty path.");
        var root = NormalizeDirectory(runDirectory);

        var platformPath = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(platformPath) && !Path.IsPathFullyQualified(platformPath))
            throw new InvalidDataException("Run evidence has a drive-relative path.");
        string full;
        try { full = Path.GetFullPath(platformPath, root); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("Run evidence has an invalid path.", error);
        }
        var expectedRoot = location switch
        {
            RunEvidenceLocation.Issued => Path.Combine(root, ReportArtifactRoles.DirectoryName),
            RunEvidenceLocation.OpenTapResults => Path.Combine(root, "opentap-results"),
            _ => root,
        };
        var expected = location switch
        {
            RunEvidenceLocation.RunRoot => PathEquals(Path.GetDirectoryName(full), root),
            RunEvidenceLocation.RunTree => IsDescendant(root, full),
            RunEvidenceLocation.OpenTapResults => IsDescendant(expectedRoot, full),
            _ => IsDescendant(expectedRoot, full),
        };
        if (!expected)
            throw new InvalidDataException("Run evidence path is outside its role-specific directory.");
        if (requireExistingFile)
        {
            if (!TryOpenOwnedRead(root, full, location, out var source))
                throw new FileNotFoundException("Run evidence file is missing.", full);
            source.Dispose();
        }
        return full;
    }

    private static bool IsDescendant(string directory, string path)
    {
        var relative = Path.GetRelativePath(NormalizeDirectory(directory), Path.GetFullPath(path));
        return relative.Length > 0
            && !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string NormalizeDirectory(string directory)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static bool HasExpectedExtension(string path, string extension)
        => string.Equals(Path.GetExtension(path), extension, PathComparison);

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string SystemDirectoryPath(string path)
    {
        if (!OperatingSystem.IsMacOS()) return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith("/var/", StringComparison.Ordinal) || full.StartsWith("/tmp/", StringComparison.Ordinal)
            ? "/private" + full : full;
    }

    private static bool PathEquals(string? left, string right)
        => left is not null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), PathComparison);

    private readonly record struct OpenedFileIdentity(ulong Device, ulong FileId, uint LinkCount, long Length,
        long Modified, long Changed, bool IsRegular, bool IsDirectory)
    {
        public static OpenedFileIdentity Read(SafeFileHandle handle)
        {
            if (OperatingSystem.IsWindows()) return ReadWindows(handle);
            if (OperatingSystem.IsLinux()) return ReadLinux(handle);
            if (OperatingSystem.IsMacOS()) return ReadMac(handle);
            throw new InvalidDataException("Opened-file identity checks are unsupported on this platform.");
        }

        public static string FinalPath(SafeFileHandle handle)
        {
            if (OperatingSystem.IsWindows()) return WindowsFinalPath(handle);
            if (OperatingSystem.IsLinux()) return LinuxFinalPath(handle);
            if (OperatingSystem.IsMacOS()) return MacFinalPath(handle);
            throw new InvalidDataException("Opened-file path checks are unsupported on this platform.");
        }

        private static OpenedFileIdentity ReadWindows(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw NativeFailure("inspect opened run evidence");
            var fileId = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            var length = (long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow);
            var modified = ((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow;
            var regular = (info.FileAttributes & (WindowsDirectory | WindowsReparsePoint)) == 0;
            var directory = (info.FileAttributes & (WindowsDirectory | WindowsReparsePoint)) == WindowsDirectory;
            var created = ((long)info.CreationTimeHigh << 32) | info.CreationTimeLow;
            return new OpenedFileIdentity(info.VolumeSerialNumber, fileId, info.NumberOfLinks, length, modified,
                created, regular, directory);
        }

        private static OpenedFileIdentity ReadLinux(SafeFileHandle handle)
        {
            var descriptor = handle.DangerousGetHandle().ToInt32();
            if (Statx(descriptor, string.Empty, 0x1000, 0x7ff, out var info) != 0)
                throw NativeFailure("inspect opened run evidence");
            var modified = checked((info.Modified.Seconds * 1_000_000_000L) + info.Modified.Nanoseconds);
            var changed = checked((info.Changed.Seconds * 1_000_000_000L) + info.Changed.Nanoseconds);
            var device = ((ulong)info.DeviceMajor << 32) | info.DeviceMinor;
            return new OpenedFileIdentity(device, info.Inode, info.LinkCount, checked((long)info.Size), modified,
                changed, (info.Mode & UnixFileTypeMask) == UnixRegularFile,
                (info.Mode & UnixFileTypeMask) == UnixDirectory);
        }

        private static OpenedFileIdentity ReadMac(SafeFileHandle handle)
        {
            if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
                throw new InvalidDataException("Opened-file identity checks are unsupported on this macOS architecture.");
            var descriptor = handle.DangerousGetHandle().ToInt32();
            if (MacFStat(descriptor, out var info) != 0) throw NativeFailure("inspect opened run evidence");
            var modified = checked((info.ModifiedSeconds * 1_000_000_000L) + info.ModifiedNanoseconds);
            var changed = checked((info.ChangedSeconds * 1_000_000_000L) + info.ChangedNanoseconds);
            return new OpenedFileIdentity(unchecked((uint)info.Device), info.Inode, info.LinkCount, info.Size, modified,
                changed, (info.Mode & UnixFileTypeMask) == UnixRegularFile,
                (info.Mode & UnixFileTypeMask) == UnixDirectory);
        }

        private static string WindowsFinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(512);
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) throw NativeFailure("resolve opened run evidence");
            if (length >= (uint)buffer.Capacity)
            {
                buffer = new StringBuilder(checked((int)length + 1));
                length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= (uint)buffer.Capacity) throw NativeFailure("resolve opened run evidence");
            }
            var path = buffer.ToString();
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
            return path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ? path[4..] : path;
        }

        private static string LinuxFinalPath(SafeFileHandle handle)
        {
            var descriptor = handle.DangerousGetHandle().ToInt32();
            var buffer = new byte[4096];
            var length = ReadLink($"/proc/self/fd/{descriptor}", buffer, (nuint)buffer.Length);
            if (length < 0 || (nuint)length >= (nuint)buffer.Length) throw NativeFailure("resolve opened run evidence");
            var path = Encoding.UTF8.GetString(buffer, 0, checked((int)length));
            if (path.EndsWith(" (deleted)", StringComparison.Ordinal))
                throw new InvalidDataException("Run evidence changed before its opened identity could be verified.");
            return path;
        }

        private static string MacFinalPath(SafeFileHandle handle)
        {
            var descriptor = handle.DangerousGetHandle().ToInt32();
            var buffer = new byte[1024];
            if (MacFcntlGetPath(descriptor, 50, buffer) == -1) throw NativeFailure("resolve opened run evidence");
            var length = Array.IndexOf(buffer, (byte)0);
            if (length < 0) throw new InvalidDataException("Opened run evidence path was not terminated.");
            return Encoding.UTF8.GetString(buffer, 0, length);
        }

        private static InvalidDataException NativeFailure(string operation)
            => new($"Cannot {operation}; the platform identity check failed.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsIoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxTimestamp
    {
        public long Seconds;
        public uint Nanoseconds;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxStatx
    {
        public uint Mask;
        public uint BlockSize;
        public ulong Attributes;
        public uint LinkCount;
        public uint UserId;
        public uint GroupId;
        public ushort Mode;
        public ushort Spare0;
        public ulong Inode;
        public ulong Size;
        public ulong Blocks;
        public ulong AttributesMask;
        public LinuxTimestamp Accessed;
        public LinuxTimestamp Created;
        public LinuxTimestamp Changed;
        public LinuxTimestamp Modified;
        public uint RDeviceMajor;
        public uint RDeviceMinor;
        public uint DeviceMajor;
        public uint DeviceMinor;
        public ulong Spare1;
        public ulong Spare2;
        public ulong Spare3;
        public ulong Spare4;
        public ulong Spare5;
        public ulong Spare6;
        public ulong Spare7;
        public ulong Spare8;
        public ulong Spare9;
        public ulong Spare10;
        public ulong Spare11;
        public ulong Spare12;
        public ulong Spare13;
        public ulong Spare14;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacStat
    {
        public int Device;
        public ushort Mode;
        public ushort LinkCount;
        public ulong Inode;
        public uint UserId;
        public uint GroupId;
        public int RDevice;
        public long AccessedSeconds;
        public long AccessedNanoseconds;
        public long ModifiedSeconds;
        public long ModifiedNanoseconds;
        public long ChangedSeconds;
        public long ChangedNanoseconds;
        public long CreatedSeconds;
        public long CreatedNanoseconds;
        public long Size;
        public long Blocks;
        public int BlockSize;
        public uint Flags;
        public uint Generation;
        public int Spare;
        public long QSpare1;
        public long QSpare2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directoryDescriptor, string path, int flags, uint mask, out LinuxStatx information);

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadLink(string path, byte[] buffer, nuint bufferSize);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen(string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int UnixOpenAt(int directoryDescriptor, string path, int flags);

    [DllImport("ntdll.dll")]
    private static extern int NtOpenFile(out SafeFileHandle fileHandle, uint desiredAccess,
        ref WindowsObjectAttributes objectAttributes, out WindowsIoStatusBlock ioStatusBlock,
        uint shareAccess, uint openOptions);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(uint status);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacFStat(int descriptor, out MacStat information);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int MacFcntlGetPathX64(int descriptor, int command, [Out] byte[] buffer);

    // Darwin arm64 places the variadic F_GETPATH result pointer on the stack.
    // Reserve the remaining argument registers x2 through x7 before the pointer.
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int MacFcntlGetPathArm64(int descriptor, int command,
        nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, [Out] byte[] buffer);

    private static int MacFcntlGetPath(int descriptor, int command, byte[] buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? MacFcntlGetPathArm64(descriptor, command, 0, 0, 0, 0, 0, 0, buffer)
            : MacFcntlGetPathX64(descriptor, command, buffer);
}
