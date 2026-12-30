using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HardwareTest.OpenTap.Host.Worker;

// Separate, generation-owned control channel. The address is transport metadata only.
// The station permit must still be checked against the Worker's final binding.
internal sealed class PhysicalReadinessChannel : IDisposable
{
    internal const string AddressVariable = "HARDWARETEST_WORKER_READINESS_PIPE";
    private const int MaxFrameBytes = 64 * 1024;
    private readonly NamedPipeServerStream pipe;
    private readonly Task connected;
    private int busy;

    internal PhysicalReadinessChannel()
    {
        Address = "ht-ready-" + Guid.NewGuid().ToString("N");
        // A Unix pipe is a socket file in the temporary folder. The Worker does not inherit TMPDIR, so give it the full path.
        if (!OperatingSystem.IsWindows()) Address = Path.Combine(Path.GetTempPath(), Address);
        pipe = new NamedPipeServerStream(Address, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        connected = pipe.WaitForConnectionAsync();
    }

    internal string Address { get; }

    internal async Task<WorkerPrepareRunResult> ExchangeAsync(WorkerPrepareRunRequest request, CancellationToken token)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0)
            throw new InvalidOperationException("A station readiness exchange is already pending.");
        try
        {
            await connected.WaitAsync(token).ConfigureAwait(false);
            await SendAsync(pipe, request, WorkerJsonContext.Default.WorkerPrepareRunRequest, token).ConfigureAwait(false);
            return await ReadAsync(pipe, WorkerJsonContext.Default.WorkerPrepareRunResult, token).ConfigureAwait(false);
        }
        catch
        {
            // Never let a later request consume a partial or delayed response.
            Dispose();
            throw;
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    public void Dispose() => pipe.Dispose();

    internal static async Task ServeAsync(string address, Func<OpenTapSession> session, CancellationToken token)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", address, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(15000, token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                var request = await ReadAsync(client, WorkerJsonContext.Default.WorkerPrepareRunRequest, token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                WorkerPrepareRunResult response;
                try
                {
                    var current = session();
                    if (request.ControlPermit is { } permit)
                    {
                        current.ReceiveControlPermit(permit);
                        response = new() { Required = true, Accepted = true };
                    }
                    else
                    {
                        response = current.PrepareRunChallenge(request.RunId, request.StepPath, request.IncludeCleanup, request.StepPaths);
                    }
                }
                catch (Exception error)
                {
                    response = new() { Error = error.Message };
                }
                await SendAsync(client, response, WorkerJsonContext.Default.WorkerPrepareRunResult, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException
                                         or ObjectDisposedException or JsonException or InvalidDataException)
        {
            // Closing this pipe denies admission. Ordinary RPC cannot replace it.
        }
    }

    private static async Task SendAsync<T>(Stream stream, T value, JsonTypeInfo<T> type, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type);
        if (bytes.Length is < 1 or > MaxFrameBytes) throw new InvalidDataException("Invalid readiness message size.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<T> ReadAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxFrameBytes) throw new InvalidDataException("Invalid readiness frame size.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(bytes, type) ?? throw new InvalidDataException("Empty readiness frame.");
    }
}
