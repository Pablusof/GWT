using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace GwtLauncher;

public sealed record DiscordPresenceState(
    string? Details = null,
    string? State = null,
    long StartUnixSeconds = 0,
    string? LargeImageUrl = DiscordRpcClient.DefaultBannerUrl,
    string? LargeImageText = "Ground War: Tanks");

/// <summary>
/// Zero-dependency Windows Named Pipe client for Discord Rich Presence IPC (discord-ipc-0..9).
/// Runs asynchronously on a lightweight background thread and automatically reconnects if Discord starts later.
/// </summary>
public sealed class DiscordRpcClient : IDisposable
{
    // Verified official Discord detectable application ID for "Ground War: Tank Battle"
    public const string DefaultClientId = "1442716790676262962";
    public const string DefaultBannerUrl = "https://raw.githubusercontent.com/Pablusof/GWT/main/GwtLauncher/Assets/hero_banner.jpg";

    public const int OpHandshake = 0;
    public const int OpFrame = 1;
    public const int OpClose = 2;
    public const int OpPing = 3;
    public const int OpPong = 4;

    private readonly string _clientId;
    private readonly string _pipePrefix;
    private readonly int _maxPipeSlots;
    private readonly Action<string>? _log;
    private readonly object _sync = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly CancellationTokenSource _cts = new();

    private DiscordPresenceState? _desiredState;
    private DiscordPresenceState? _lastSentState;
    private bool _clearRequested;
    private bool _disposed;
    private Thread? _worker;

    public bool IsConnected { get; private set; }
    public string ClientId => _clientId;

    public DiscordRpcClient(
        string? clientId = null,
        Action<string>? log = null,
        string pipePrefix = "discord-ipc-",
        int maxPipeSlots = 10)
    {
        _clientId = string.IsNullOrWhiteSpace(clientId) ? DefaultClientId : clientId.Trim();
        _log = log;
        _pipePrefix = string.IsNullOrWhiteSpace(pipePrefix) ? "discord-ipc-" : pipePrefix;
        _maxPipeSlots = Math.Clamp(maxPipeSlots, 1, 10);
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _worker != null) return;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "GwtDiscordRpc",
            };
            _worker.Start();
        }
    }

    public void UpdatePresence(DiscordPresenceState state)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (Equals(_desiredState, state) && !_clearRequested)
                return;
            _desiredState = state;
            _clearRequested = false;
        }
        _signal.Set();
    }

    public void ClearPresence()
    {
        lock (_sync)
        {
            if (_disposed) return;
            // Already cleared and nothing active/pending — avoid waking the worker every poll tick
            if (_desiredState == null && _lastSentState == null && !_clearRequested)
                return;
            _desiredState = null;
            _clearRequested = true;
        }
        _signal.Set();
    }

    public static byte[] EncodeFrame(int opcode, string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] buf = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, buf, 8, payload.Length);
        return buf;
    }

    public static bool TryReadFrame(Stream stream, out int opcode, out string json)
    {
        opcode = 0;
        json = string.Empty;

        Span<byte> header = stackalloc byte[8];
        if (!ReadExact(stream, header))
            return false;

        opcode = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(0, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
        if (len < 0 || len > 1024 * 1024)
            return false;

        if (len == 0)
            return true;

        byte[] body = new byte[len];
        if (!ReadExact(stream, body))
            return false;

        json = Encoding.UTF8.GetString(body);
        return true;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer.Slice(offset));
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    public static string BuildHandshakeJson(string clientId) =>
        JsonSerializer.Serialize(new
        {
            v = 1,
            client_id = clientId,
        });

    private static readonly JsonSerializerOptions OmitNullJsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BuildSetActivityJson(int pid, DiscordPresenceState? state, string? nonce = null)
    {
        nonce ??= Guid.NewGuid().ToString("N");
        if (state == null)
        {
            return JsonSerializer.Serialize(new
            {
                cmd = "SET_ACTIVITY",
                args = new
                {
                    pid,
                    activity = (object?)null,
                },
                nonce,
            });
        }

        object? assets = null;
        if (!string.IsNullOrWhiteSpace(state.LargeImageUrl) || !string.IsNullOrWhiteSpace(state.LargeImageText))
        {
            assets = new
            {
                large_image = string.IsNullOrWhiteSpace(state.LargeImageUrl) ? null : state.LargeImageUrl,
                large_text = string.IsNullOrWhiteSpace(state.LargeImageText) ? null : state.LargeImageText,
            };
        }

        return JsonSerializer.Serialize(new
        {
            cmd = "SET_ACTIVITY",
            args = new
            {
                pid,
                activity = new
                {
                    type = 0,
                    details = string.IsNullOrWhiteSpace(state.Details) ? null : state.Details,
                    state = string.IsNullOrWhiteSpace(state.State) ? null : state.State,
                    timestamps = state.StartUnixSeconds > 0
                        ? new { start = state.StartUnixSeconds }
                        : null,
                    assets,
                },
            },
            nonce,
        }, OmitNullJsonOpts);
    }

    /// <summary>
    /// Connects once to a specific named pipe, completes the Discord IPC handshake, optionally sends an activity
    /// and reads back the response. Useful for automated verification and diagnostics.
    /// </summary>
    public static bool TryHandshakeAndSendOnce(
        string pipeName,
        string clientId,
        DiscordPresenceState? activity,
        out string? readyJson,
        out string? activityResponseJson,
        int connectTimeoutMs = 1000)
    {
        readyJson = null;
        activityResponseJson = null;

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(connectTimeoutMs);

        byte[] hs = EncodeFrame(OpHandshake, BuildHandshakeJson(clientId));
        pipe.Write(hs, 0, hs.Length);
        pipe.Flush();

        if (!TryReadFrameWithTimeout(pipe, 2500, out int hsOp, out string hsResp))
            return false;
        readyJson = hsResp;
        if (hsOp == OpClose)
            return false;

        if (activity != null)
        {
            byte[] act = EncodeFrame(OpFrame, BuildSetActivityJson(Environment.ProcessId, activity));
            pipe.Write(act, 0, act.Length);
            pipe.Flush();

            if (!TryReadFrameWithTimeout(pipe, 2500, out int actOp, out string actResp))
                return false;
            activityResponseJson = actResp;
            if (actOp == OpClose)
                return false;

            // Clean up immediately so test calls don't linger in Discord status
            byte[] clr = EncodeFrame(OpFrame, BuildSetActivityJson(Environment.ProcessId, null));
            pipe.Write(clr, 0, clr.Length);
            pipe.Flush();
        }

        byte[] close = EncodeFrame(OpClose, "{}");
        try { pipe.Write(close, 0, close.Length); pipe.Flush(); } catch { }
        return true;
    }

    private static bool TryReadFrameWithTimeout(NamedPipeClientStream pipe, int timeoutMs, out int opcode, out string json)
    {
        opcode = 0;
        json = string.Empty;
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            byte[] header = new byte[8];
            if (!ReadExactAsync(pipe, header, cts.Token))
                return false;

            opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
            if (len < 0 || len > 1024 * 1024)
                return false;
            if (len == 0)
                return true;

            byte[] body = new byte[len];
            if (!ReadExactAsync(pipe, body, cts.Token))
                return false;

            json = Encoding.UTF8.GetString(body);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.ReadAsync(buffer, offset, buffer.Length - offset, ct).GetAwaiter().GetResult();
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private void WorkerLoop()
    {
        var token = _cts.Token;
        bool loggedConnected = false;

        while (!token.IsCancellationRequested)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = TryConnectAnyPipe(out int slot);
                if (pipe == null)
                {
                    IsConnected = false;
                    WaitHandle.WaitAny(new WaitHandle[] { _signal, token.WaitHandle }, 8000);
                    continue;
                }

                // Handshake
                byte[] hs = EncodeFrame(OpHandshake, BuildHandshakeJson(_clientId));
                pipe.Write(hs, 0, hs.Length);
                pipe.Flush();

                if (!TryReadFrameWithTimeout(pipe, 4000, out int op, out string readyJson) || op == OpClose)
                {
                    pipe.Dispose();
                    IsConnected = false;
                    WaitHandle.WaitAny(new WaitHandle[] { _signal, token.WaitHandle }, 8000);
                    continue;
                }

                IsConnected = true;
                lock (_sync) { _lastSentState = null; } // Force sending current state right after (re)connect

                if (!loggedConnected)
                {
                    loggedConnected = true;
                    _log?.Invoke($"[Discord] Rich Presence подключён (pipe #{slot}, app={_clientId})");
                }

                // Connected session loop
                while (!token.IsCancellationRequested && pipe.IsConnected)
                {
                    DiscordPresenceState? toSend = null;
                    bool shouldSend = false;

                    lock (_sync)
                    {
                        if (_clearRequested)
                        {
                            toSend = null;
                            shouldSend = true;
                            _clearRequested = false;
                            _lastSentState = null;
                        }
                        else if (_desiredState != null && !Equals(_desiredState, _lastSentState))
                        {
                            toSend = _desiredState;
                            shouldSend = true;
                            _lastSentState = _desiredState;
                        }
                    }

                    if (shouldSend)
                    {
                        byte[] frame = EncodeFrame(OpFrame, BuildSetActivityJson(Environment.ProcessId, toSend));
                        pipe.Write(frame, 0, frame.Length);
                        pipe.Flush();

                        // Read Discord's reply frame (non-fatal if timed out, disconnects if Close/EOF)
                        if (TryReadFrameWithTimeout(pipe, 2000, out int respOp, out string respJson))
                        {
                            if (respOp == OpClose)
                                break;
                            if (respOp == OpPing)
                            {
                                byte[] pong = EncodeFrame(OpPong, respJson);
                                pipe.Write(pong, 0, pong.Length);
                                pipe.Flush();
                            }
                        }
                    }

                    // Sleep until next state update, shutdown, or periodic keepalive check (15s)
                    int signalled = WaitHandle.WaitAny(new WaitHandle[] { _signal, token.WaitHandle }, 15000);
                    if (signalled == 1 || token.IsCancellationRequested)
                        break;

                    if (signalled == WaitHandle.WaitTimeout)
                    {
                        // Lightweight liveness ping to detect Discord restart promptly
                        byte[] ping = EncodeFrame(OpPing, "{}");
                        pipe.Write(ping, 0, ping.Length);
                        pipe.Flush();
                        if (!TryReadFrameWithTimeout(pipe, 2000, out int pongOp, out _) || pongOp == OpClose)
                            break;
                    }
                }

                // Cleanly clear activity on graceful shutdown
                if (token.IsCancellationRequested && pipe.IsConnected)
                {
                    try
                    {
                        byte[] clearFrame = EncodeFrame(OpFrame, BuildSetActivityJson(Environment.ProcessId, null));
                        pipe.Write(clearFrame, 0, clearFrame.Length);
                        byte[] closeFrame = EncodeFrame(OpClose, "{}");
                        pipe.Write(closeFrame, 0, closeFrame.Length);
                        pipe.Flush();
                    }
                    catch { }
                }
            }
            catch
            {
                // Discord closed, restarted, or pipe busy — retry silently after backoff
            }
            finally
            {
                IsConnected = false;
                try { pipe?.Dispose(); } catch { }
            }

            if (!token.IsCancellationRequested)
            {
                WaitHandle.WaitAny(new WaitHandle[] { _signal, token.WaitHandle }, 6000);
            }
        }
    }

    private NamedPipeClientStream? TryConnectAnyPipe(out int connectedSlot)
    {
        connectedSlot = -1;
        for (int i = 0; i < _maxPipeSlots; i++)
        {
            if (_cts.IsCancellationRequested) return null;
            var pipe = new NamedPipeClientStream(".", $"{_pipePrefix}{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(200);
                connectedSlot = i;
                return pipe;
            }
            catch
            {
                pipe.Dispose();
            }
        }
        return null;
    }

    public void Dispose()
    {
        Thread? workerToJoin;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            workerToJoin = _worker;
        }

        try { _cts.Cancel(); } catch { }
        try { _signal.Set(); } catch { }
        try { workerToJoin?.Join(350); } catch { }
        try { _signal.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
