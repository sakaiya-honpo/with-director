using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using UnityEngine;

namespace WithDirectorFM;

[BepInPlugin("sakaiya.withdirector.contractconversation", "with Director Contract Conversation", "1.0.0")]
[BepInDependency("sakaiya.directorjp")]
public sealed class ContractConversationPlugin : BasePlugin
{
    const int Port = 47829;
    internal static ManualLogSource Logger;
    readonly CancellationTokenSource stop = new();
    TcpListener listener;

    public override void Load()
    {
        Logger = Log;
        try
        {
            AddComponent<ContractConversationLoop>();
            listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            _ = Accept();
            Log.LogInfo($"Contract conversation bridge active on loopback port {Port}");
        }
        catch (Exception error) { Log.LogError($"Contract conversation bridge: {error.Message}"); }
    }

    public override bool Unload()
    {
        stop.Cancel();
        listener?.Stop();
        return true;
    }

    async Task Accept()
    {
        try
        {
            while (!stop.IsCancellationRequested)
                _ = Handle(await listener.AcceptTcpClientAsync(stop.Token));
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (!stop.IsCancellationRequested) Log.LogWarning($"Contract conversation bridge: {error.Message}");
        }
    }

    sealed record Request(string player, string choice);

    async Task Handle(TcpClient client)
    {
        using (client)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync().WaitAsync(limit.Token);
                if (line is not { Length: > 0 and <= 1024 }) return;
                var request = JsonSerializer.Deserialize<Request>(line);
                if (request?.player is not { Length: > 0 and <= 100 }) return;
                var snapshot = await ContractConversation.Run(request.player, request.choice);
                await writer.WriteLineAsync(JsonSerializer.Serialize(snapshot)).WaitAsync(limit.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or SocketException)
            {
                if (error is not OperationCanceledException) Log.LogWarning($"Contract conversation request: {error.Message}");
            }
        }
    }
}

public sealed class ContractConversationLoop : MonoBehaviour
{
    public ContractConversationLoop(IntPtr pointer) : base(pointer) { }
    internal static readonly ConcurrentQueue<Action> MainThread = new();

    void Update()
    {
        while (MainThread.TryDequeue(out var work)) work();
    }
}
