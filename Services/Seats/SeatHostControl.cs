using Microsoft.Win32.SafeHandles;
using OpenStreamMS.Core.Helpers;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Canal de control entre el servicio (sesión 0) y el proceso anfitrión en la consola (TrayApp).
/// Permite al gestor de puestos solicitar la apertura o cierre de un puesto en la consola física.
/// </summary>
public static class SeatHostControl
{
    private const string PipeName = "OpenStreamMS.SeatHostControl";

    // ── Lado del Servicio (sesión 0) ──

    private static NamedPipeServerStream? _serverPipe;
    private static SeatChannel? _serverChannel;
    private static SafeProcessHandle? _serverProcess;
    private static RdpSessionCreator.RdpLogonBinding? _serverBinding;
    private static readonly object _serverLock = new();
    private static volatile bool _serverRunning;

    public static void StartServer(CancellationToken stoppingToken)
    {
        _serverRunning = true;
        _ = Task.Run(() => ServerLoop(stoppingToken), stoppingToken);
    }

    private static async Task ServerLoop(CancellationToken ct)
    {
        while (_serverRunning && !ct.IsCancellationRequested)
        {
            try
            {
                var binding = HandleBroker.CaptureConsole();
                using var server = SeatPipes.CreateServer(PipeName, binding.AccountSid);

                await WaitForConsoleOperation(server.WaitForConnectionAsync(ct), binding, ct);

                // El icono de bandeja arranca en todas las sesiones (también en las de los
                // puestos y las de streaming): solo el de la consola puede ser el presentador.
                int clientPid = LocalCaller.PipeClientPid(server);
                if (!SeatPipes.ClientInSession(server, binding.SessionId))
                {
                    server.Dispose();
                    Logger.Warning($"[Seats] Canal de control de anfitrión: rechazado el proceso {clientPid}, no está en la consola.");
                    await Task.Delay(500, ct);
                    continue;
                }

                HandleBroker.RequireConsole(binding);
                using var process = HandleBroker.BindTray(clientPid, binding);
                if (LocalCaller.PipeClientPid(server) != clientPid || !HandleBroker.IsLivePeer(process, clientPid))
                    throw new UnauthorizedAccessException("Tray control peer changed.");
                lock (_serverLock)
                {
                    _serverProcess = process;
                    _serverBinding = binding;
                    _serverPipe?.Dispose();
                    _serverPipe = server;
                    _serverChannel = new SeatChannel(server);
                }
                Logger.Log("[Seats] TrayApp conectado al canal de control de anfitrión.");

                // This channel is service-to-tray only. Read at most one
                // byte to notice disconnect; no client message is authorized.
                var read = server.ReadAsync(new byte[1].AsMemory(), ct).AsTask();
                await WaitForConsoleOperation(read, binding, ct);
                if (await read != 0) throw new InvalidDataException("Unexpected tray control traffic.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (_serverRunning)
                {
                    Logger.Warning($"[Seats] Canal de control de anfitrión: {ex.Message}");
                    await Task.Delay(1000, ct);
                }
            }
            finally
            {
                lock (_serverLock)
                {
                    _serverProcess = null;
                    _serverBinding = null;
                    _serverChannel?.Dispose();
                    _serverChannel = null;
                    _serverPipe?.Dispose();
                    _serverPipe = null;
                }
            }
        }
    }

    private static async Task WaitForConsoleOperation(Task operation,
        RdpSessionCreator.RdpLogonBinding binding, CancellationToken ct)
    {
        // The caller owns the pipe and disposes it on failure, including an
        // outstanding async accept/read. Observe a later cancellation fault.
        try
        {
            while (!operation.IsCompleted)
            {
                await Task.WhenAny(operation, Task.Delay(1000, ct));
                ct.ThrowIfCancellationRequested();
                HandleBroker.RequireConsole(binding);
            }
            await operation;
            HandleBroker.RequireConsole(binding);
        }
        catch
        {
            _ = operation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    public static bool IsHostConnected
    {
        get
        {
            lock (_serverLock)
            {
                return _serverChannel is not null && _serverPipe is { IsConnected: true };
            }
        }
    }

    /// <summary>
    /// Pide al proceso anfitrión que abra el puesto. Si TrayApp no está conectado,
    /// lanza <c>OpenStreamMS.exe --seat-host &lt;pipeName&gt; &lt;seatId&gt;</c> en la sesión de consola.
    /// </summary>
    internal static SafeProcessHandle RequestOpenSeat(
        Guid seatId,
        string hostPipeName,
        SeatMonitor? monitor,
        string? audioOutId,
        IReadOnlyList<SeatDevice> devices, RdpSessionCreator.RdpLogonBinding binding)
    {
        var msg = new JsonObject
        {
            ["op"] = "open_seat",
            ["seatId"] = seatId.ToString(),
            ["pipeName"] = hostPipeName,
            ["audioOutId"] = audioOutId ?? "",
            ["monitor"] = monitor is not null ? JsonSerializer.SerializeToNode(monitor) : null,
            ["devices"] = JsonSerializer.SerializeToNode(devices)
        };

        lock (_serverLock)
        {
            if (_serverChannel is not null && _serverPipe is { IsConnected: true } &&
                _serverProcess is not null && _serverBinding == binding)
            {
                HandleBroker.RequirePresenter(_serverProcess, binding);
                if (!HandleBroker.IsLivePeer(_serverProcess, LocalCaller.PipeClientPid(_serverPipe)) ||
                    !SeatPipes.ClientInSession(_serverPipe, binding.SessionId))
                    throw new UnauthorizedAccessException("Tray control peer changed.");
                var retained = HandleBroker.Retain(_serverProcess);
                try
                {
                    _serverChannel.SendControlJson(msg);
                    return retained;
                }
                catch { retained.Dispose(); throw; } // Do not launch another host after an ambiguous send.
            }
        }

        HandleBroker.RequireConsole(binding);
        SafeProcessHandle? launched = null;
        try
        {
            new ProcessInSession().LaunchInSession(binding.SessionId, Environment.ProcessPath!,
                $"--seat-host {hostPipeName} {seatId}", expectedAccountSid: binding.AccountSid,
                expectedLogonId: binding.LogonId, retainProcessHandle: h => launched = h);
            var process = launched ?? throw new InvalidOperationException("Presenter process handle was not retained.");
            HandleBroker.RequirePresenter(process, binding);
            return process;
        }
        catch { launched?.Dispose(); throw; }
    }

    public static void RequestCloseSeat(Guid seatId)
    {
        lock (_serverLock)
        {
            if (_serverChannel is not null && _serverPipe is { IsConnected: true } &&
                _serverProcess is not null && _serverBinding is not null)
            {
                try
                {
                    HandleBroker.RequirePresenter(_serverProcess, _serverBinding);
                    _serverChannel.SendControlJson(new JsonObject
                    {
                        ["op"] = "close_seat",
                        ["seatId"] = seatId.ToString()
                    });
                }
                catch { }
            }
        }
        SeatHost.CloseSeat(seatId);
    }

    // ── Lado del Cliente (TrayApp en consola) ──

    public static IDisposable StartClient()
    {
        var cts = new CancellationTokenSource();
        _ = Task.Run(() => ClientLoop(cts.Token), cts.Token);
        return new ActionDisposable(() => cts.Cancel());
    }

    private static async Task ClientLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Fuera de la consola el servicio rechazaría la conexión: ni se intenta, para no
                // quitarle el turno (la tubería admite un solo cliente) al icono de la consola.
                if (!LocalCaller.IsInConsoleSession(Environment.ProcessId))
                {
                    await Task.Delay(5000, ct);
                    continue;
                }

                using var client = SeatPipes.CreateClient(PipeName);
                await client.ConnectAsync(5000, ct);
                SeatPipes.RequireServiceServer(client);
                using var channel = new SeatChannel(client);
                Logger.Log("[TrayApp] Conectado al canal de control de anfitrión de puestos.");

                while (!ct.IsCancellationRequested)
                {
                    var msg = channel.Receive(SeatChannel.ControlHeader);
                    if (msg is null) break;

                    if (msg.Value.Type == SeatMsg.Json)
                    {
                        try
                        {
                            var json = SeatChannel.ParseJson(msg.Value.Data);
                            string? op = json["op"]?.GetValue<string>();
                            if (op == "open_seat")
                            {
                                Guid sid = Guid.Parse(json["seatId"]!.GetValue<string>());
                                string pName = json["pipeName"]!.GetValue<string>();
                                string? aId = json["audioOutId"]?.GetValue<string>();
                                SeatMonitor? mon = json["monitor"] is JsonObject mo
                                    ? JsonSerializer.Deserialize<SeatMonitor>(mo)
                                    : null;
                                var devs = json["devices"] is JsonArray da
                                    ? JsonSerializer.Deserialize<List<SeatDevice>>(da) ?? []
                                    : [];

                                SeatHost.OpenSeat(sid, pName, mon, aId, devs);
                            }
                            else if (op == "close_seat")
                            {
                                Guid sid = Guid.Parse(json["seatId"]!.GetValue<string>());
                                SeatHost.CloseSeat(sid);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"[TrayApp] Error procesando orden de puesto: {ex.Message}");
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // Servicio no iniciado o reconectando
                await Task.Delay(3000, ct);
            }
        }
    }

    private sealed class ActionDisposable(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
