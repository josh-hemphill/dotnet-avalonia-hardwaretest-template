using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using HardwareTest.Reporting.Pdf;
using HardwareTest.UiThreading;
using ReactiveUI;

namespace HardwareTest.Features.ReportPreview;

public partial class ReportPreviewViewModel
{
    private PreviewState? _activePreview;

    private async Task<bool> ReplacePreviewAsync(
        string path, string capturedPath, string summary, LoadedSelection selection)
    {
        await _previewSwapGate.WaitAsync(selection.Token).ConfigureAwait(false);
        try
        {
            selection.Token.ThrowIfCancellationRequested();
            if (selection.Version != _selectionVersion) return false;
            using var snapshotOwner = new SnapshotOwner(
                OwnedReportSnapshot.Create(capturedPath, selection.Token));

            if (PreviewRenderer is not null)
            {
                var testBitmaps = await Task.Run(() => PreviewRenderer(snapshotOwner.Snapshot.Path), selection.Token).ConfigureAwait(false);
                var direct = ReserveDecoded(
                    path, summary, snapshotOwner.Take(), testBitmaps, []);
                return await CommitPreviewAsync(direct, selection).ConfigureAwait(false);
            }

            var rendered = await Task.Run(
                () => EncodedPreviewRenderer?.Invoke(snapshotOwner.Snapshot.Path, selection.Token)
                    ?? ReportWorkerClient.RenderPreview(snapshotOwner.Snapshot.Path, selection.Token),
                selection.Token).ConfigureAwait(false);
            var encoded = rendered.Select(page =>
                new ReportPreviewPage(page.PngBytes.ToArray(), page.Width, page.Height)).ToArray();
            var metadata = ValidateEncodedPages(encoded);
            PreviewState? suspended = null;
            try
            {
                if (!ReportDecodedImageBudget.CanReservePreview(metadata.Pixels, metadata.DecodedBytes))
                {
                    await RunOnUiAsync(() =>
                    {
                        lock (_selectionLock)
                        {
                            selection.Token.ThrowIfCancellationRequested();
                            if (_activePreview is not { EncodedPages.Count: > 0 } previous) return;
                            suspended = previous;
                            _activePreview = null;
                            Pages.Clear();
                            foreach (var bitmap in previous.Bitmaps) bitmap.Dispose();
                            previous.Bitmaps.Clear();
                            previous.Reservation?.Dispose();
                        }
                    }).ConfigureAwait(false);
                }
                selection.Token.ThrowIfCancellationRequested();
                var candidate = DecodePages(path, summary, snapshotOwner.Take(), encoded, metadata);
                var committed = await CommitPreviewAsync(candidate, selection).ConfigureAwait(false);
                if (committed && suspended is not null)
                {
                    suspended.Snapshot.Dispose();
                    suspended = null;
                }
                return committed;
            }
            finally
            {
                if (suspended is not null)
                    await RestorePreviewAsync(suspended).ConfigureAwait(false);
            }
        }
        finally
        {
            _ = _previewSwapGate.Release();
        }
    }

    private bool _previewDisposed;

    private Task RestorePreviewAsync(PreviewState previous)
        => RunOnUiAsync(() =>
        {
            lock (_selectionLock)
            {
                if (_previewDisposed || _activePreview is not null)
                {
                    previous.Snapshot.Dispose();
                    return;
                }
                try
                {
                    _activePreview = DecodePages(previous.SelectedPath, previous.Summary, previous.Snapshot,
                        previous.EncodedPages, new PreviewMetadata(previous.Pixels, previous.DecodedBytes));
                    Pages.Clear();
                    foreach (var bitmap in _activePreview.Bitmaps) Pages.Add(bitmap);
                    PdfPath = previous.SelectedPath;
                    ReportSummary = previous.Summary;
                }
                catch
                {
                    if (_activePreview is not null) ReleasePreview(_activePreview, true);
                    _activePreview = null;
                    Pages.Clear();
                    PdfPath = string.Empty;
                    ReportSummary = string.Empty;
                    Status = "Preview restoration failed. Reopen the report.";
                }
                this.RaisePropertyChanged(nameof(ShowEmptyState));
            }
        });

    private async Task<bool> CommitPreviewAsync(PreviewState candidate, LoadedSelection selection)
    {
        var committed = false;
        try
        {
            await RunOnUiAsync(() =>
            {
                PreviewState? previous;
                lock (_selectionLock)
                {
                    if (_previewDisposed || selection.Version != _selectionVersion || selection.Token.IsCancellationRequested)
                        return;
                    previous = _activePreview;
                    try
                    {
                        Pages.Clear();
                        foreach (var bitmap in candidate.Bitmaps) Pages.Add(bitmap);
                        PdfPath = candidate.SelectedPath;
                        ReportSummary = candidate.Summary;
                        Status = $"Previewing {candidate.SelectedPath} ({candidate.Bitmaps.Count} page(s) shown).";
                        this.RaisePropertyChanged(nameof(ShowEmptyState));
                    }
                    catch
                    {
                        Pages.Clear();
                        if (previous is not null)
                            foreach (var bitmap in previous.Bitmaps) Pages.Add(bitmap);
                        throw;
                    }
                    _activePreview = candidate;
                    committed = true;
                }
                if (previous is not null && !ReferenceEquals(previous, candidate))
                    ReleasePreview(previous, clearCollection: false);
            }).ConfigureAwait(false);
            return committed;
        }
        finally
        {
            if (!committed) ReleasePreview(candidate, clearCollection: false);
        }
    }

    private static PreviewMetadata ValidateEncodedPages(IReadOnlyList<ReportPreviewPage> pages)
    {
        if (pages.Count is < 1 or > ReportWorkerLimits.MaxPreviewPages)
            throw new InvalidDataException("Report preview returned an invalid page count.");
        long pixels = 0;
        long decodedBytes = 0;
        long encodedBytes = 0;
        foreach (var page in pages)
        {
            var validated = ReportPngValidator.Validate(
                page.PngBytes, page.Width, page.Height, ReportWorkerLimits.MaxEncodedPreviewBytes);
            if (validated.Pixels > ReportWorkerLimits.MaxPagePixels)
                throw new InvalidDataException("Report preview page exceeds the decoded pixel limit.");
            pixels = checked(pixels + validated.Pixels);
            decodedBytes = checked(decodedBytes + validated.DecodedBytes);
            encodedBytes = checked(encodedBytes + page.PngBytes.LongLength);
        }
        if (pixels > ReportWorkerLimits.MaxPreviewPixels
            || decodedBytes > ReportWorkerLimits.MaxPreviewPixels * 4
            || encodedBytes > ReportWorkerLimits.MaxEncodedPreviewBytes)
        {
            throw new InvalidDataException("Report preview exceeds its cumulative image limit.");
        }
        return new PreviewMetadata(pixels, decodedBytes);
    }

    private PreviewState DecodePages(
        string path,
        string summary,
        OwnedReportSnapshot snapshot,
        IReadOnlyList<ReportPreviewPage> encoded,
        PreviewMetadata metadata)
    {
        IDisposable? reservation = null;
        var bitmaps = new List<Bitmap>(encoded.Count);
        try
        {
            reservation = ReportDecodedImageBudget.ReservePreview(metadata.Pixels, metadata.DecodedBytes);
            foreach (var page in encoded)
            {
                Bitmap bitmap;
                if (PreviewBitmapDecoder is not null)
                {
                    bitmap = PreviewBitmapDecoder(page);
                }
                else
                {
                    using var stream = new MemoryStream(page.PngBytes, writable: false);
                    bitmap = new Bitmap(stream);
                }
                if (bitmap.PixelSize.Width != page.Width || bitmap.PixelSize.Height != page.Height)
                {
                    bitmap.Dispose();
                    throw new InvalidDataException("Report worker preview dimensions did not match the encoded page.");
                }
                bitmaps.Add(bitmap);
            }
            return new PreviewState(
                path, summary, snapshot, bitmaps, encoded, reservation, metadata.Pixels, metadata.DecodedBytes);
        }
        catch
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
            reservation?.Dispose();
            snapshot.Dispose();
            throw;
        }
    }

    private static PreviewState ReserveDecoded(
        string path,
        string summary,
        OwnedReportSnapshot snapshot,
        List<Bitmap> bitmaps,
        IReadOnlyList<ReportPreviewPage> encoded)
    {
        if (bitmaps.Count == 0)
            return new PreviewState(path, summary, snapshot, bitmaps, encoded, null, 0, 0);
        long pixels = 0;
        long bytes = 0;
        try
        {
            foreach (var bitmap in bitmaps)
            {
                var pagePixels = checked((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height);
                pixels = checked(pixels + pagePixels);
                bytes = checked(bytes + ReportWorkerLimits.DecodedBytes(
                    bitmap.PixelSize.Width, bitmap.PixelSize.Height));
            }
            if (pixels > ReportWorkerLimits.MaxPreviewPixels)
                throw new InvalidDataException("Report preview exceeds its cumulative image limit.");
            return new PreviewState(path, summary, snapshot, bitmaps, encoded,
                ReportDecodedImageBudget.ReservePreview(pixels, bytes), pixels, bytes);
        }
        catch
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
            snapshot.Dispose();
            throw;
        }
    }

    private void ReleasePreview(PreviewState preview, bool clearCollection)
    {
        if (preview.Released) return;
        preview.Released = true;
        if (clearCollection) Pages.Clear();
        foreach (var bitmap in preview.Bitmaps) bitmap.Dispose();
        preview.Reservation?.Dispose();
        preview.Snapshot.Dispose();
    }

    public void Dispose()
    {
        lock (_selectionLock)
        {
            _previewDisposed = true;
            _selectionCancellation.Cancel();
            Interlocked.Exchange(ref _viewerEvidence, null)?.Dispose();
            _signingCancellation?.Cancel();
            _printCancellation?.Cancel();
        }
        UiDispatch.Post(() =>
        {
            if (_activePreview is not null)
            {
                ReleasePreview(_activePreview, clearCollection: true);
                _activePreview = null;
            }
        }, UiScheduler);
    }

    private sealed record PreviewMetadata(long Pixels, long DecodedBytes);

    private sealed class PreviewState(
        string selectedPath,
        string summary,
        OwnedReportSnapshot snapshot,
        List<Bitmap> bitmaps,
        IReadOnlyList<ReportPreviewPage> encodedPages,
        IDisposable? reservation,
        long pixels,
        long decodedBytes)
    {
        public string SelectedPath { get; } = selectedPath;
        public string Summary { get; } = summary;
        public OwnedReportSnapshot Snapshot { get; } = snapshot;
        public List<Bitmap> Bitmaps { get; } = bitmaps;
        public IReadOnlyList<ReportPreviewPage> EncodedPages { get; } = encodedPages;
        public IDisposable? Reservation { get; } = reservation;
        public long Pixels { get; } = pixels;
        public long DecodedBytes { get; } = decodedBytes;
        public bool Released { get; set; }
    }

    private sealed class SnapshotOwner(OwnedReportSnapshot snapshot) : IDisposable
    {
        public OwnedReportSnapshot Snapshot { get; private set; } = snapshot;
        private bool transferred;

        public OwnedReportSnapshot Take()
        {
            if (transferred) throw new InvalidOperationException("The report snapshot is already owned by a preview.");
            transferred = true;
            return Snapshot;
        }

        public void Dispose()
        {
            if (!transferred) Snapshot.Dispose();
        }
    }

    private sealed class OwnedReportSnapshot : IDisposable
    {
        private readonly string directory;
        private readonly byte[] sha256;
        private readonly long length;
        private int disposed;

        private OwnedReportSnapshot(string directory, string path, byte[] sha256, long length)
        {
            this.directory = directory;
            Path = path;
            this.sha256 = sha256;
            this.length = length;
        }

        public string Path { get; }

        public static OwnedReportSnapshot Create(string sourcePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Directory.CreateTempSubdirectory("hardwaretest-preview-").FullName;
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                var fileName = System.IO.Path.GetFileName(sourcePath);
                if (string.IsNullOrWhiteSpace(fileName)) fileName = "report.pdf";
                var snapshotPath = System.IO.Path.Combine(directory, fileName);
                var (hash, copied) = CopyAndHash(sourcePath, snapshotPath, cancellationToken);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(snapshotPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return new OwnedReportSnapshot(directory, snapshotPath, hash, copied);
            }
            catch
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                throw;
            }
        }

        public bool MatchesSelectedFile(string sourcePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            if (source.Length != length || source.Length is < 1 or > ReportWorkerLimits.MaxInputPdfBytes)
                return false;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
            }
            var current = hash.GetHashAndReset();
            return CryptographicOperations.FixedTimeEquals(current, sha256);
        }

        private static (byte[] Hash, long Length) CopyAndHash(
            string sourcePath,
            string destinationPath,
            CancellationToken cancellationToken)
        {
            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            if (source.Length is < 1 or > ReportWorkerLimits.MaxInputPdfBytes)
                throw new InvalidDataException("PDF exceeds the 64 MiB preview input limit.");
            using var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long copied = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                copied = checked(copied + read);
                if (copied > ReportWorkerLimits.MaxInputPdfBytes)
                    throw new InvalidDataException("PDF exceeds the 64 MiB preview input limit.");
                hash.AppendData(buffer, 0, read);
                destination.Write(buffer, 0, read);
            }
            if (copied < 1) throw new InvalidDataException("The selected PDF is empty.");
            return (hash.GetHashAndReset(), copied);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
