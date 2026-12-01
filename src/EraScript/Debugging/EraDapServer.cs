using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EraScript.Debugging;

/// <summary>
/// 标准 Debug Adapter Protocol (DAP) 会话适配器（单一职责）：
/// 支持通过任意双向 <see cref="Stream"/>（Stdio 或本地 TCP）对接 VS Code / JetBrains Rider，
/// 将 DAP JSON 请求桥接至协议无关的 <see cref="EraDebugger"/> 内核。
/// </summary>
public sealed class EraDapSession : IDisposable
{
    private readonly EraDebugger _debugger;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _seq;

    public EraDapSession(EraDebugger debugger, Stream input, Stream output)
    {
        _debugger = debugger ?? throw new ArgumentNullException(nameof(debugger));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _debugger.Stopped += OnDebuggerStopped;
    }

    /// <summary>启动本地回环 TCP DAP 监听并服务单次调试会话（供 <c>ers dap --port 4711</c> 或宿主嵌入使用）。</summary>
    public static async Task RunTcpSingleSessionAsync(EraDebugger debugger, int port, CancellationToken ct = default)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        await using var stream = client.GetStream();
        using var session = new EraDapSession(debugger, stream, stream);
        await session.RunLoopAsync(ct).ConfigureAwait(false);
    }

    public async Task RunLoopAsync(CancellationToken ct = default)
    {
        _debugger.AttachClient();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await ReadDapMessageAsync(_input, ct).ConfigureAwait(false);
                if (msg is null) break;

                if (string.Equals(msg["type"]?.GetValue<string>(), "request", StringComparison.Ordinal))
                {
                    bool shouldDisconnect = await HandleRequestAsync(msg.AsObject(), ct).ConfigureAwait(false);
                    if (shouldDisconnect) break;
                }
            }
        }
        finally
        {
            // IDE 断开或连接关闭时自动解除挂起并切回 no-op，严防卡死宿主线程
            _debugger.DetachClient();
        }
    }

    public async Task<JsonObject> ProcessRequestObjectAsync(JsonObject request, CancellationToken ct = default)
    {
        int reqSeq = request["seq"]?.GetValue<int>() ?? 1;
        string cmd = request["command"]?.GetValue<string>() ?? "";
        var args = request["arguments"] as JsonObject;
        var body = ExecuteCommand(cmd, args, out bool disconnect);
        if (disconnect) _debugger.DetachClient();

        await Task.CompletedTask;
        return BuildResponse(reqSeq, cmd, success: true, body);
    }

    private async Task<bool> HandleRequestAsync(JsonObject req, CancellationToken ct)
    {
        int reqSeq = req["seq"]?.GetValue<int>() ?? 1;
        string cmd = req["command"]?.GetValue<string>() ?? "";
        var args = req["arguments"] as JsonObject;

        var body = ExecuteCommand(cmd, args, out bool disconnect);
        var resp = BuildResponse(reqSeq, cmd, success: true, body);
        await WriteDapMessageAsync(resp, ct).ConfigureAwait(false);

        if (cmd == "initialize")
        {
            await WriteDapMessageAsync(BuildEvent("initialized", null), ct).ConfigureAwait(false);
        }

        return disconnect;
    }

    private JsonObject? ExecuteCommand(string command, JsonObject? args, out bool disconnect)
    {
        disconnect = false;
        switch (command)
        {
            case "initialize":
                _debugger.AttachClient();
                return new JsonObject
                {
                    ["supportsConfigurationDoneRequest"] = true,
                    ["supportsConditionalBreakpoints"] = true,
                };

            case "launch":
            case "attach":
            case "configurationDone":
                return new JsonObject();

            case "setBreakpoints":
            {
                string path = args?["source"]?["path"]?.GetValue<string>() ?? "";
                var bpNodes = args?["breakpoints"] as JsonArray;
                var list = new List<EraBreakpoint>();
                if (bpNodes is not null)
                {
                    foreach (var item in bpNodes)
                    {
                        if (item is JsonObject bo && bo["line"] is not null)
                        {
                            list.Add(new EraBreakpoint(bo["line"]!.GetValue<int>(), bo["condition"]?.GetValue<string>()));
                        }
                    }
                }

                var verifiedLines = _debugger.SetBreakpoints(path, list);
                var respArr = new JsonArray();
                foreach (int ln in verifiedLines)
                {
                    respArr.Add(new JsonObject { ["verified"] = true, ["line"] = ln });
                }

                return new JsonObject { ["breakpoints"] = respArr };
            }

            case "threads":
                return new JsonObject
                {
                    ["threads"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "EraScript Main" }),
                };

            case "stackTrace":
            {
                var frames = new JsonArray();
                foreach (var f in _debugger.GetCallStack())
                {
                    frames.Add(new JsonObject
                    {
                        ["id"] = f.Id,
                        ["name"] = f.FunctionName,
                        ["line"] = f.Line,
                        ["column"] = 1,
                        ["source"] = new JsonObject
                        {
                            ["name"] = Path.GetFileName(f.SourcePath),
                            ["path"] = f.SourcePath,
                        },
                    });
                }

                return new JsonObject
                {
                    ["stackFrames"] = frames,
                    ["totalFrames"] = frames.Count,
                };
            }

            case "scopes":
            {
                int frameId = args?["frameId"]?.GetValue<int>() ?? 0;
                return new JsonObject
                {
                    ["scopes"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "Locals",
                        ["variablesReference"] = Math.Max(1, frameId),
                        ["expensive"] = false,
                    }),
                };
            }

            case "variables":
            {
                int varRef = args?["variablesReference"]?.GetValue<int>() ?? 0;
                var frame = _debugger.GetCallStack().FirstOrDefault(f => f.Id == varRef)
                            ?? _debugger.GetCallStack().FirstOrDefault();
                var vars = new JsonArray();
                if (frame is not null)
                {
                    foreach (var (k, v) in frame.Locals)
                    {
                        vars.Add(new JsonObject
                        {
                            ["name"] = k,
                            ["value"] = v?.ToString() ?? "null",
                            ["type"] = v?.GetType().Name ?? "null",
                            ["variablesReference"] = 0,
                        });
                    }
                }

                return new JsonObject { ["variables"] = vars };
            }

            case "continue":
                _debugger.Continue();
                return new JsonObject { ["allThreadsContinued"] = true };

            case "next":
                _debugger.StepOver();
                return new JsonObject();

            case "stepIn":
                _debugger.StepIn();
                return new JsonObject();

            case "stepOut":
                _debugger.StepOut();
                return new JsonObject();

            case "pause":
                _debugger.RequestPause();
                return new JsonObject();

            case "disconnect":
                disconnect = true;
                return new JsonObject();

            default:
                return new JsonObject();
        }
    }

    private void OnDebuggerStopped(EraDebugStopEvent evt)
    {
        var body = new JsonObject
        {
            ["reason"] = evt.Reason,
            ["threadId"] = 1,
            ["allThreadsStopped"] = true,
        };
        _ = WriteDapMessageAsync(BuildEvent("stopped", body), CancellationToken.None);
    }

    private JsonObject BuildResponse(int requestSeq, string command, bool success, JsonObject? body)
    {
        var obj = new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref _seq),
            ["type"] = "response",
            ["request_seq"] = requestSeq,
            ["success"] = success,
            ["command"] = command,
        };
        if (body is not null) obj["body"] = body;
        return obj;
    }

    private JsonObject BuildEvent(string eventName, JsonObject? body)
    {
        var obj = new JsonObject
        {
            ["seq"] = Interlocked.Increment(ref _seq),
            ["type"] = "event",
            ["event"] = eventName,
        };
        if (body is not null) obj["body"] = body;
        return obj;
    }

    public static async Task<JsonNode?> ReadDapMessageAsync(Stream stream, CancellationToken ct = default)
    {
        int contentLength = -1;
        var headerLine = new StringBuilder();

        while (true)
        {
            var oneByte = new byte[1];
            int read = await stream.ReadAsync(oneByte.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) return null;

            char ch = (char)oneByte[0];
            headerLine.Append(ch);
            if (headerLine.Length >= 2 && headerLine[^2] == '\r' && headerLine[^1] == '\n')
            {
                string line = headerLine.ToString(0, headerLine.Length - 2);
                headerLine.Clear();
                if (line.Length == 0) break;
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line["Content-Length:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
                }
            }
        }

        if (contentLength <= 0) return null;

        byte[] payload = new byte[contentLength];
        int offset = 0;
        while (offset < contentLength)
        {
            int n = await stream.ReadAsync(payload.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (n == 0) return null;
            offset += n;
        }

        return JsonNode.Parse(payload);
    }

    public async Task WriteDapMessageAsync(JsonObject message, CancellationToken ct = default)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        byte[] headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            await _output.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
            await _output.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _debugger.Stopped -= OnDebuggerStopped;
        _writeLock.Dispose();
    }
}
