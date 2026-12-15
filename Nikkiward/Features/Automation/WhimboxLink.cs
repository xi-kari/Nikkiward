using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Nikkiward.Features.Automation;

/// <summary>A text-message connection, so the protocol can be exercised without a network.</summary>
internal interface IRpcSocket : IAsyncDisposable
{
    Task SendAsync(string text, CancellationToken cancellationToken);

    /// <summary>The next text message, or null once the other side has closed.</summary>
    Task<string?> ReceiveAsync(CancellationToken cancellationToken);
}

internal sealed class WebSocketRpcSocket : IRpcSocket
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private WebSocketRpcSocket(ClientWebSocket socket) => _socket = socket;

    internal static async Task<IRpcSocket> ConnectAsync(Uri endpoint, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        // The address is this computer's loopback; a system or environment proxy must not see it.
        socket.Options.Proxy = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(endpoint, deadline.Token);
            return new WebSocketRpcSocket(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task SendAsync(string text, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var chunk = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(chunk.AsMemory(), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (message.Length + result.Count > MaxMessageBytes) throw new InvalidDataException("奇想盒发来的消息过大。");
            message.Write(chunk, 0, result.Count);
            if (!result.EndOfMessage) continue;
            if (result.MessageType == WebSocketMessageType.Text)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
        }
        _socket.Dispose();
    }
}

/// <summary>
/// JSON-RPC 2.0 over one socket: numbered requests, and notifications handed to the owner. The reading
/// loop owns the socket: whatever ends it — the other side leaving, an unreadable message, a request
/// left unanswered, or disposal — closes the socket and tells the owner once.
/// </summary>
internal sealed class JsonRpcConnection : IAsyncDisposable
{
    private readonly IRpcSocket _socket;
    private readonly Action<JsonRpcConnection, string, JsonElement> _notify;
    private readonly Action<JsonRpcConnection> _closed;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;
    private long _nextId;
    private volatile bool _isClosed;

    internal JsonRpcConnection(IRpcSocket socket, Action<JsonRpcConnection, string, JsonElement> notify, Action<JsonRpcConnection> closed)
    {
        _socket = socket;
        _notify = notify;
        _closed = closed;
        _reader = Task.Run(ReadAsync);
    }

    internal bool IsClosed => _isClosed;

    internal async Task<JsonElement> CallAsync(string method, object? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            deadline.CancelAfter(timeout);
            await using var _ = deadline.Token.Register(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    reply.TrySetCanceled(cancellationToken);
                    return;
                }

                // A backend that stopped answering is not shown as connected any longer.
                var silent = !_lifetime.IsCancellationRequested;
                if (reply.TrySetException(new AutomationException(silent ? "奇想盒没有在限定时间内答复。" : "奇想盒的连接已断开。")) && silent)
                    _lifetime.Cancel();
            });
            await _socket.SendAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }), deadline.Token);
            return await reply.Task;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException ||
            (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AutomationException("奇想盒的连接已断开。");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _socket.ReceiveAsync(_lifetime.Token) is { } text)
            {
                using var document = JsonDocument.Parse(text);
                var message = document.RootElement.Clone();
                if (message.ValueKind != JsonValueKind.Object) continue;
                if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                    id.TryGetInt64(out var number) && _pending.TryGetValue(number, out var reply))
                {
                    if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                        reply.TrySetException(new AutomationException(ErrorText(error)));
                    else
                        reply.TrySetResult(message.TryGetProperty("result", out var result) ? result : default);
                }
                else if (message.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
                {
                    _notify(this, method.GetString()!, message.TryGetProperty("params", out var parameters) ? parameters : default);
                }
            }
        }
        catch (Exception)
        {
            // Nothing the other side sends may take the application down; a message this loop cannot
            // read ends the connection, like the other side leaving does.
        }

        _isClosed = true;
        _lifetime.Cancel();
        foreach (var reply in _pending.Values)
            reply.TrySetException(new AutomationException("奇想盒的连接已断开。"));
        await _socket.DisposeAsync();
        _closed(this);
    }

    private static string ErrorText(JsonElement error)
    {
        var detail = error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("detail", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        var message = error.TryGetProperty("message", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        return "奇想盒拒绝了请求：" + (string.IsNullOrWhiteSpace(detail) ? message ?? "未知原因" : detail);
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _reader;
    }
}

internal sealed record WhimboxTool(string Id, string Name, string Description, bool NeedsInput);

internal sealed record WhimboxRun(string TaskId, string ToolId, string Phase);

internal sealed record WhimboxSnapshot(
    bool Connected,
    IReadOnlyList<WhimboxTool> Tools,
    WhimboxRun? Run,
    bool SessionBusy,
    IReadOnlyList<string> Log)
{
    internal static readonly WhimboxSnapshot Offline = new(false, [], null, false, []);
}

/// <summary>
/// Talks to the Whimbox backend the user already has running, over the JSON-RPC service it opens
/// on this computer. Nikkiward starts and stops tools there; what a tool does is Whimbox's own.
/// </summary>
internal sealed class WhimboxLink : IAsyncDisposable
{
    internal const string OneDragon = "nikki.all_in_one";
    internal static readonly Uri Endpoint = new("ws://127.0.0.1:8350");
    private const int LogLines = 200;
    private const int MaxTools = 300;
    private const int MaxHeardWhileJoining = 256;
    private const int MaxStatesKept = 16;
    private readonly Func<CancellationToken, Task<IRpcSocket>> _connect;
    private readonly TimeSpan _reply;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _gate = new();
    private readonly Queue<string> _log = new();
    private readonly Queue<string> _ended = new();
    private JsonRpcConnection? _rpc;
    // What the backend announced while a connection was still asking its first questions, oldest first.
    // Not null only during that time.
    private Queue<(string Method, JsonElement Parameters)>? _heardWhileJoining;
    // The session states announced lately, numbered in the order they came. An answer about the sessions can
    // be older than a state announced after its question went out, whichever of the two arrived first.
    private readonly Queue<(long Order, JsonElement State)> _statesAnnounced = new();
    private long _lastStateOrder;
    private WhimboxTool[] _tools = [];
    private WhimboxRun? _run;
    private string? _sessionId;
    private bool _sessionBusy, _disposed;

    /// <param name="reply">How long the backend may take to answer one request before it counts as gone.</param>
    internal WhimboxLink(Func<CancellationToken, Task<IRpcSocket>>? connect = null, TimeSpan? reply = null)
    {
        _connect = connect ?? (token => WebSocketRpcSocket.ConnectAsync(Endpoint, TimeSpan.FromMilliseconds(1500), token));
        _reply = reply ?? TimeSpan.FromSeconds(8);
    }

    /// <summary>Raised from a background thread whenever the snapshot changed.</summary>
    internal event Action? Changed;

    internal WhimboxSnapshot Snapshot()
    {
        lock (_gate)
            return _rpc is null ? WhimboxSnapshot.Offline with { Log = _log.ToArray() }
                : new(true, _tools, _run, _sessionBusy, _log.ToArray());
    }

    /// <summary>Connects if the backend is there. Returns false, without throwing, when it is not.</summary>
    internal async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_rpc is not null) return true;
            if (_disposed) return false;
        }

        if (!await _connectGate.WaitAsync(0, cancellationToken)) return false;
        try
        {
            JsonRpcConnection? rpc = null;
            try
            {
                lock (_gate) _heardWhileJoining = new();
                rpc = new JsonRpcConnection(await _connect(cancellationToken), Notified, Closed);
                await rpc.CallAsync("health", null, _reply, cancellationToken);
                var tools = ParseTools(await rpc.CallAsync("plugin.list", null, _reply, cancellationToken));
                var (session, busy) = ParseSessions(await rpc.CallAsync("session.list", null, _reply, cancellationToken));
                lock (_gate)
                {
                    // The backend can leave, or this link be released, while the last answer is still on its way here.
                    if (rpc.IsClosed || _disposed) return false;
                    (_rpc, _tools, _sessionId, _sessionBusy, _run) = (rpc, tools, session, busy, null);
                    // A session that changed while those answers were on their way announced it only once.
                    // Read in order after the answers, those words leave the state as it is now.
                    foreach (var (method, parameters) in _heardWhileJoining!) Apply(method, parameters);
                    _heardWhileJoining = null;
                    rpc = null;
                }

                Changed?.Invoke();
                return true;
            }
            catch (Exception ex) when (ex is AutomationException or WebSocketException or IOException
                or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException or InvalidOperationException ||
                (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return false;
            }
            finally
            {
                lock (_gate) _heardWhileJoining = null;
                if (rpc is not null) await rpc.DisposeAsync();
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    internal async Task RunAsync(string toolId, CancellationToken cancellationToken = default)
    {
        JsonRpcConnection rpc;
        string? session;
        long asked;
        lock (_gate)
        {
            rpc = _rpc ?? throw new AutomationException("奇想盒还没有运行。");
            if (_run is not null || _sessionBusy) throw new AutomationException("奇想盒正在执行别的任务。");
            if (!_tools.Any(tool => tool.Id == toolId && !tool.NeedsInput))
                throw new AutomationException("这个功能需要在奇想盒里填写参数后运行。");
            (session, asked) = (_sessionId, _lastStateOrder);
        }

        if (session is null)
        {
            // Creating a session is the Whimbox program's own first step, and may start its one-dragon
            // run by the user's setting there. Nikkiward only joins a session that already exists.
            var (found, busy) = ParseSessions(await rpc.CallAsync("session.list", null, _reply, cancellationToken));
            lock (_gate)
            {
                if (_rpc != rpc) throw new AutomationException("奇想盒的连接已断开。");
                (_sessionId, _sessionBusy) = (found, busy);
                // Read again after the answer, what was announced since the question went out leaves the
                // session as it is now: free again, or closed and not there to run in.
                foreach (var (order, state) in _statesAnnounced)
                    if (order > asked) Apply("event.session.state", state);
                if (_sessionId != found) found = null;
                busy = _sessionBusy;
            }

            session = found ?? throw new AutomationException("奇想盒还没准备好。请先等它的主窗口出现。");
            if (busy) throw new AutomationException("奇想盒正在执行别的任务。");
        }

        var result = await rpc.CallAsync("task.run", new { session_id = session, tool_id = toolId, input = new { } },
            _reply, cancellationToken);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("task_id", out var id) ||
            id.ValueKind != JsonValueKind.String) return;
        lock (_gate)
        {
            // A short task can announce its end before this answer is handled; it must not come back as running.
            if (_rpc == rpc && !_ended.Contains(id.GetString()!)) _run ??= new(id.GetString()!, toolId, "started");
        }

        Changed?.Invoke();
    }

    /// <summary>Stops the task the page showed. A task that already gave way to another is left alone.</summary>
    internal async Task StopAsync(string taskId, CancellationToken cancellationToken = default)
    {
        JsonRpcConnection rpc;
        lock (_gate)
        {
            rpc = _rpc ?? throw new AutomationException("奇想盒还没有运行。");
            if (_run?.TaskId != taskId) throw new AutomationException("这个任务已经结束了。");
        }

        await rpc.CallAsync("task.stop", new { task_id = taskId }, _reply, cancellationToken);
    }

    internal static WhimboxTool[] ParseTools(JsonElement result)
    {
        var tools = new List<WhimboxTool>();
        var seen = new HashSet<string>();
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("plugins", out var plugins) ||
            plugins.ValueKind != JsonValueKind.Array) return [];
        foreach (var plugin in plugins.EnumerateArray())
        {
            if (plugin.ValueKind != JsonValueKind.Object || !plugin.TryGetProperty("tools", out var list) ||
                list.ValueKind != JsonValueKind.Array) continue;
            foreach (var tool in list.EnumerateArray())
            {
                if (tools.Count == MaxTools) return [.. tools];
                if (tool.ValueKind != JsonValueKind.Object || Text(tool, "id") is not { Length: > 0 } id || !seen.Add(id)) continue;
                var needsInput = tool.TryGetProperty("input_schema", out var schema) && schema.ValueKind == JsonValueKind.Object &&
                    schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array &&
                    required.GetArrayLength() > 0;
                tools.Add(new(id, Clip(Text(tool, "name") ?? id, 60), Clip(Text(tool, "description") ?? "", 200), needsInput));
            }
        }
        return [.. tools];
    }

    private static (string? Session, bool Busy) ParseSessions(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array) return (null, false);
        var sessions = result.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
            Text(item, "session_id") is { Length: > 0 } && Text(item, "state") != "CLOSED").ToArray();
        var chosen = sessions.FirstOrDefault(item => Text(item, "name") == "default" && Text(item, "profile") == "default");
        if (chosen.ValueKind != JsonValueKind.Object) chosen = sessions.FirstOrDefault();
        return chosen.ValueKind == JsonValueKind.Object
            ? (Text(chosen, "session_id"), Text(chosen, "state") == "RUNNING") : (null, false);
    }

    private void Notified(JsonRpcConnection connection, string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return;
        lock (_gate)
        {
            // Only the published connection speaks for the backend.
            if (_rpc != connection)
            {
                // The one still joining is heard out once it is published. Only one joins at a time, and
                // the connection before it has stopped reading by then.
                if (_rpc is null && _heardWhileJoining is { } heard)
                {
                    if (heard.Count == MaxHeardWhileJoining) heard.Dequeue();
                    heard.Enqueue((method, parameters));
                }
                return;
            }

            if (method == "event.session.state")
            {
                _statesAnnounced.Enqueue((++_lastStateOrder, parameters));
                if (_statesAnnounced.Count > MaxStatesKept) _statesAnnounced.Dequeue();
            }

            if (!Apply(method, parameters)) return;
        }
        Changed?.Invoke();
    }

    /// <summary>Takes in one announcement. Called with the gate held; false when it changed nothing.</summary>
    private bool Apply(string method, JsonElement parameters)
    {
        // Only about the session this page joined.
        var session = Text(parameters, "session_id");
        if (_sessionId is not null && session is not null && session != _sessionId) return false;
        switch (method)
        {
            case "event.run.log":
                if (Text(parameters, "message") is not { Length: > 0 } line) return false;
                Append(line);
                return true;
            case "event.error":
                if (Text(parameters, "message") is not { Length: > 0 } failure) return false;
                Append("出错：" + failure);
                return true;
            case "event.session.state" when session is not null:
                var closed = Text(parameters, "state") == "CLOSED";
                if (closed && _sessionId is null) return false;
                (_sessionId, _sessionBusy) = closed ? (null, false) : (session, Text(parameters, "state") == "RUNNING");
                return true;
            case "event.run.status" when Text(parameters, "source") == "task":
                if ((Text(parameters, "task_id") ?? Text(parameters, "run_id")) is not { Length: > 0 } task || _ended.Contains(task)) return false;
                var phase = Text(parameters, "phase") ?? "";
                if (phase is "completed" or "cancelled" or "error")
                {
                    _ended.Enqueue(task);
                    while (_ended.Count > 16) _ended.Dequeue();
                    if (_run is null || _run.TaskId == task) _run = null;
                    Append(phase switch
                    {
                        "completed" => "任务已完成。",
                        "cancelled" => "任务已停止。",
                        _ => "任务出错：" + (Text(parameters, "error") ?? "奇想盒没有给出原因"),
                    });
                }
                else
                {
                    _run = new(task, Text(parameters, "tool_id") ?? _run?.ToolId ?? "", phase);
                }
                return true;
            default:
                return false;
        }
    }

    private void Closed(JsonRpcConnection connection)
    {
        lock (_gate)
        {
            if (_rpc != connection) return;
            (_rpc, _run, _sessionId, _sessionBusy) = (null, null, null, false);
        }
        Changed?.Invoke();
    }

    private void Append(string line)
    {
        foreach (var part in line.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            _log.Enqueue(Clip(part, 300));
            while (_log.Count > LogLines) _log.Dequeue();
        }
    }

    private static string Clip(string value, int length) => value.Length <= length ? value : value[..length] + "…";

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        JsonRpcConnection? rpc;
        lock (_gate)
        {
            _disposed = true;
            (rpc, _rpc, _run) = (_rpc, null, null);
        }
        if (rpc is not null) await rpc.DisposeAsync();
    }
}
