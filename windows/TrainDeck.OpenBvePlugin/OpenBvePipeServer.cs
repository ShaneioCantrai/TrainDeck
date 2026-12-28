using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TrainDeck.OpenBve;

namespace TrainDeck.OpenBvePlugin;

internal sealed class OpenBvePipeServer : IDisposable
{
    private readonly ConcurrentQueue<OpenBveWireMessage> inbound = new();
    private readonly ConcurrentQueue<OpenBveWireMessage> outbound = new();
    private readonly object pipeLock = new();
    private Thread? thread;
    private NamedPipeServerStream? activePipe;
    private volatile bool stopping;

    public bool IsConnected
    {
        get
        {
            lock (pipeLock)
            {
                return activePipe?.IsConnected == true;
            }
        }
    }

    public void Start()
    {
        if (thread != null)
        {
            return;
        }

        stopping = false;
        thread = new Thread(Run) { IsBackground = true, Name = "TrainDeck openBVE IPC" };
        thread.Start();
        PluginLog.Write("IPC server thread started.");
    }

    public bool TryRead(out OpenBveWireMessage message) => inbound.TryDequeue(out message!);

    public void Send(OpenBveWireMessage message)
    {
        while (outbound.Count >= 128 && outbound.TryDequeue(out _))
        {
        }
        outbound.Enqueue(message);
    }

    private void Run()
    {
        while (!stopping)
        {
            try
            {
                using var pipe = CreatePipe();
                lock (pipeLock)
                {
                    activePipe = pipe;
                }
                pipe.WaitForConnection();
                if (stopping)
                {
                    return;
                }

                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
                inbound.Enqueue(new OpenBveWireMessage { Type = "connected" });
                Send(new OpenBveWireMessage { Type = "hello", Message = "TrainDeck openBVE plugin connected" });
                Task<string?> pendingRead = reader.ReadLineAsync();
                while (!stopping && pipe.IsConnected)
                {
                    while (outbound.TryDequeue(out var outgoing))
                    {
                        writer.WriteLine(OpenBveWireProtocol.Serialize(outgoing));
                    }

                    if (!pendingRead.Wait(20))
                    {
                        continue;
                    }

                    string? line = pendingRead.Result;
                    if (line is null)
                    {
                        break;
                    }
                    if (OpenBveWireProtocol.TryDeserialize(line, out var message))
                    {
                        inbound.Enqueue(message);
                    }
                    pendingRead = reader.ReadLineAsync();
                }
            }
            catch (AggregateException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                PluginLog.Write($"IPC server error: {ex.GetType().Name}: {ex.Message}");
                Thread.Sleep(500);
            }
            finally
            {
                lock (pipeLock)
                {
                    activePipe = null;
                }
                while (outbound.TryDequeue(out _))
                {
                }
                inbound.Enqueue(new OpenBveWireMessage { Type = "neutralize" });
            }
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        SecurityIdentifier? user = WindowsIdentity.GetCurrent().User;
        if (user != null)
        {
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        return new NamedPipeServerStream(
            OpenBveWireProtocol.PipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096,
            security);
    }

    public void Dispose()
    {
        stopping = true;
        lock (pipeLock)
        {
            activePipe?.Dispose();
        }
        if (thread != null && thread.IsAlive)
        {
            thread.Join(1000);
        }
        thread = null;
    }
}
