using System.IO.Pipes;
using System.Text;

namespace TrainDeck.OpenBve;

internal sealed class OpenBveInputClient : IAsyncDisposable
{
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private NamedPipeClientStream? pipe;
    private StreamReader? reader;
    private StreamWriter? writer;
    private CancellationTokenSource? readCancellation;
    private Task? readTask;
    private long sequence;

    public bool IsConnected => pipe?.IsConnected == true;
    public event Action<OpenBveWireMessage>? MessageReceived;
    public event Action<bool>? ConnectionChanged;

    public async Task<bool> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (IsConnected)
        {
            return true;
        }

        await DisconnectAsync().ConfigureAwait(false);
        var nextPipe = new NamedPipeClientStream(
            ".", OpenBveWireProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(timeout);
        try
        {
            await nextPipe.ConnectAsync(timeoutCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            nextPipe.Dispose();
            return false;
        }
        catch (IOException)
        {
            nextPipe.Dispose();
            return false;
        }

        pipe = nextPipe;
        reader = new StreamReader(nextPipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        writer = new StreamWriter(nextPipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
        readCancellation = new CancellationTokenSource();
        readTask = ReadLoopAsync(nextPipe, reader, readCancellation.Token);
        ConnectionChanged?.Invoke(true);
        return true;
    }

    public Task SendAxisAsync(string control, double value, CancellationToken cancellationToken = default)
        => SendAsync(new OpenBveWireMessage { Type = "axis", Control = control, Value = value }, cancellationToken);

    public Task SendButtonAsync(string control, bool down, CancellationToken cancellationToken = default)
        => SendAsync(new OpenBveWireMessage { Type = "button", Control = control, State = down ? "down" : "up" }, cancellationToken);

    public Task NeutralizeAsync(CancellationToken cancellationToken = default)
        => SendAsync(new OpenBveWireMessage { Type = "neutralize" }, cancellationToken);

    internal async Task SendAsync(OpenBveWireMessage message, CancellationToken cancellationToken = default)
    {
        if (writer is null || !IsConnected)
        {
            throw new IOException("The openBVE TrainDeck plugin is not connected.");
        }

        message.Sequence = Interlocked.Increment(ref sequence);
        string line = OpenBveWireProtocol.Serialize(message);
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        bool wasConnected = IsConnected;
        readCancellation?.Cancel();
        pipe?.Dispose();
        if (readTask is not null)
        {
            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }

        readCancellation?.Dispose();
        readCancellation = null;
        readTask = null;
        reader = null;
        writer = null;
        pipe = null;
        if (wasConnected)
        {
            ConnectionChanged?.Invoke(false);
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream source, StreamReader sourceReader, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && source.IsConnected)
            {
                string? line = await sourceReader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }
                if (OpenBveWireProtocol.TryDeserialize(line, out var message))
                {
                    MessageReceived?.Invoke(message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                ConnectionChanged?.Invoke(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        sendLock.Dispose();
    }
}
