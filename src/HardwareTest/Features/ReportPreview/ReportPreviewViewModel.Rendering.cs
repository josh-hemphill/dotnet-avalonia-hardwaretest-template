using System.Reactive.Disposables;
using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using HardwareTest.Core.Credentials;
using HardwareTest.Core.Runs;
using HardwareTest.Reporting.Pdf;
using HardwareTest.UiThreading;

namespace HardwareTest.Features.ReportPreview;

public partial class ReportPreviewViewModel
{
    private PreviewState? _activePreview;
    private DisplayedPage? _displayedPage;
    private bool _previewDisposed;

    private async Task<bool> ReplacePreviewAsync(
        string path, string capturedPath, string summary, LoadedSelection selection,
        RunEvidenceSnapshot? working, string kind)
    {
        var snapshot = await Task.Run(
            () => OwnedReportSnapshot.Create(capturedPath, selection.Token), selection.Token).ConfigureAwait(false);
        PreviewState preview;
        try
        {
            preview = new PreviewState(path, summary, snapshot,
                working is null ? null : snapshot.Review(working, kind, path));
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
        return await RenderPageAsync(preview, 1, selection, expectedCount: null).ConfigureAwait(false);
    }

    private bool IsCurrentSelection(LoadedSelection selection)
        => !_previewDisposed && selection.Version == _selectionVersion && !selection.Token.IsCancellationRequested;

    private async Task<bool> RenderPageAsync(PreviewState preview, int number, LoadedSelection selection, int? expectedCount)
    {
        var newDocument = expectedCount is null;
        var entered = false;
        var committed = false;
        DisplayedPage? candidate = null;
        try
        {
            await _previewSwapGate.WaitAsync(selection.Token).ConfigureAwait(false);
            entered = true;
            // Close can release the visible image immediately. Keep the same private file alive
            // until even a renderer that finishes after cancellation has closed its input.
            using var lease = preview.UseSnapshot();
            selection.Token.ThrowIfCancellationRequested();
            candidate = await Task.Run(() => RenderPage(
                preview.Snapshot.Path, number, expectedCount, selection.Token), selection.Token).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                lock (_selectionLock)
                {
                    if (!IsCurrentSelection(selection) || (!newDocument && !ReferenceEquals(_activePreview, preview)))
                        return;
                    var previous = _activePreview;
                    var previousPage = _displayedPage;
                    try
                    {
                        Pages.Clear();
                        if (candidate.Bitmap is not null) Pages.Add(candidate.Bitmap);
                    }
                    catch
                    {
                        Pages.Clear();
                        if (previousPage?.Bitmap is not null) Pages.Add(previousPage.Bitmap);
                        throw;
                    }
                    _activePreview = preview;
                    _displayedPage = candidate;
                    committed = true;
                    try
                    {
                        if (newDocument)
                        {
                            PdfPath = preview.SelectedPath;
                            ReportSummary = preview.Summary;
                            Status = $"Previewing {preview.SelectedPath}.";
                        }
                        NotifyPageChanged();
                    }
                    finally
                    {
                        previousPage?.Dispose();
                        if (newDocument) previous?.Dispose();
                    }
                }
            }).ConfigureAwait(false);
            return committed;
        }
        finally
        {
            // Release a discarded candidate before admitting another decode.
            try
            {
                if (!committed) candidate?.Dispose();
            }
            finally
            {
                if (entered) _ = _previewSwapGate.Release();
                if (!committed && newDocument) preview.Dispose();
            }
        }
    }

    private DisplayedPage RenderPage(string snapshotPath, int number, int? expectedCount, CancellationToken token)
    {
        if (PreviewRenderer is not null)
        {
            // Existing action tests use a synthetic single-page document without a decoder.
            var bitmaps = PreviewRenderer(snapshotPath);
            if (bitmaps.Count == 0) return new DisplayedPage(1, 1, null, null);
            try
            {
                var bitmap = bitmaps.Single();
                var size = bitmap.PixelSize;
                var reservation = ReportDecodedImageBudget.ReservePreview(
                    (long)size.Width * size.Height, ReportWorkerLimits.DecodedBytes(size.Width, size.Height));
                return new DisplayedPage(1, 1, bitmap, reservation);
            }
            catch
            {
                foreach (var bitmap in bitmaps) bitmap.Dispose();
                throw;
            }
        }

        var (count, rendered) = EncodedPreviewRenderer(snapshotPath, number - 1, token);
        token.ThrowIfCancellationRequested();
        if (count < number || count > ReportWorkerLimits.MaxDocumentPages
            || (expectedCount.HasValue && count != expectedCount))
        {
            throw new InvalidDataException("Report preview returned an inconsistent page count.");
        }

        var page = rendered with { PngBytes = [.. rendered.PngBytes] };
        var (pixels, decodedBytes) = ReportPngValidator.Validate(
            page.PngBytes, page.Width, page.Height, ReportWorkerLimits.MaxEncodedPreviewBytes);
        if (pixels > ReportWorkerLimits.MaxPagePixels)
            throw new InvalidDataException("Report preview page exceeds the decoded pixel limit.");

        var budget = ReportDecodedImageBudget.ReservePreview(pixels, decodedBytes);
        Bitmap? decoded = null;
        try
        {
            if (PreviewBitmapDecoder is not null)
            {
                decoded = PreviewBitmapDecoder(page);
            }
            else
            {
                using var stream = new MemoryStream(page.PngBytes, writable: false);
                decoded = new Bitmap(stream);
            }
            if (decoded.PixelSize.Width != page.Width || decoded.PixelSize.Height != page.Height)
                throw new InvalidDataException("Report worker preview dimensions did not match the encoded page.");
            token.ThrowIfCancellationRequested();
            return new DisplayedPage(number, count, decoded, budget);
        }
        catch
        {
            decoded?.Dispose();
            budget.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_selectionLock)
        {
            if (_previewDisposed) return;
            _previewDisposed = true;
            _selectionVersion++;
            _selectionCancellation.Cancel();
            Interlocked.Exchange(ref _viewerEvidence, null)?.Dispose();
            _signingCancellation?.Cancel();
            _printCancellation?.Cancel();
        }
        UiDispatch.Post(() =>
        {
            lock (_selectionLock)
            {
                Pages.Clear();
                _displayedPage?.Dispose();
                _displayedPage = null;
                _activePreview?.Dispose();
                _activePreview = null;
                IsLoadingReport = false;
                IsBusy = false;
                NotifyPageChanged();
            }
        }, UiScheduler);
    }

    private sealed record DisplayedPage(int Number, int Count, Bitmap? Bitmap, IDisposable? Reservation) : IDisposable
    {
        public void Dispose()
        {
            Bitmap?.Dispose();
            Reservation?.Dispose();
        }
    }

    private sealed class PreviewState(string selectedPath, string summary, OwnedReportSnapshot snapshot,
        ReviewedWorkingReport? review) : IDisposable
    {
        private readonly RefCountDisposable _owner = new(snapshot);
        public ReviewedWorkingReport? Review { get; } = review;
        public bool NeedsRefresh { get; private set; }
        public void InvalidateReview() => NeedsRefresh = true;
        public string SelectedPath { get; } = selectedPath;
        public string Summary { get; } = summary;
        public OwnedReportSnapshot Snapshot { get; } = snapshot;
        public IDisposable UseSnapshot() => _owner.GetDisposable();
        public void Dispose() => _owner.Dispose();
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

        public ReviewedWorkingReport Review(RunEvidenceSnapshot evidence, string kind, string path)
            => new(evidence, kind, path, sha256, length);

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
