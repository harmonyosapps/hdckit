using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using HoKit.WinUI.Models;

namespace HoKit.WinUI.Services.Casting;

/// <summary>
/// scrcpy_server gRPC 协议的最小实现（手写 h2c 帧 + protobuf，无额外依赖）。
/// 注意：该设备端 gRPC 服务对 .NET SocketsHttpHandler 的 h2c 请求特征（等待服务端 SETTINGS 后再发请求）不返回响应头，
/// 因此这里直接基于 TcpClient 发送 HTTP/2 前导帧，避免 HttpClient 的兼容性问题。
/// </summary>
public sealed class H264GrpcClient : IAsyncDisposable
{
    private readonly int _port;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private long _frames;
    private long _bytes;
    private DateTime _lastActivity = DateTime.MinValue;
    private bool _loggedSettings;
    private bool _settingsAcked;
    public bool Connected { get; private set; }
    public volatile bool ServerSeen;
    public long Frames => Interlocked.Read(ref _frames);
    public long Bytes => Interlocked.Read(ref _bytes);
    public DateTime LastActivity => _lastActivity;
    public event Action<byte[]>? Data;
    public event Action? Disconnected;

    public H264GrpcClient(int port) { _port = port; }

    public void StartStream()
    {
        _streamCts = new CancellationTokenSource();
        _streamTask = Task.Run(() => StreamLoopAsync(_streamCts.Token));
    }

    private static byte[] FrameMessage(byte[] payload)
    {
        var buf = new byte[5 + payload.Length];
        buf[0] = 0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, buf, 5, payload.Length);
        return buf;
    }

    private static byte[] H2Frame(byte type, byte flags, int sid, byte[] payload)
    {
        var f = new byte[9 + payload.Length];
        int l = payload.Length;
        f[0] = (byte)(l >> 16); f[1] = (byte)(l >> 8); f[2] = (byte)l;
        f[3] = type; f[4] = flags;
        BinaryPrimitives.WriteInt32BigEndian(f.AsSpan(5, 4), sid);
        Buffer.BlockCopy(payload, 0, f, 9, payload.Length);
        return f;
    }

    private static void HpackLitIdx(MemoryStream ms, int nameIdx, string val)
    {
        var vb = Encoding.ASCII.GetBytes(val);
        if (nameIdx < 15) ms.WriteByte((byte)nameIdx);
        else { ms.WriteByte(0x0F); ms.WriteByte((byte)(nameIdx - 15)); }
        ms.WriteByte((byte)vb.Length);
        ms.Write(vb, 0, vb.Length);
    }

    private static void HpackLitNew(MemoryStream ms, string name, string val)
    {
        var nb = Encoding.ASCII.GetBytes(name); var vb = Encoding.ASCII.GetBytes(val);
        ms.WriteByte(0); ms.WriteByte((byte)nb.Length); ms.Write(nb, 0, nb.Length);
        ms.WriteByte((byte)vb.Length); ms.Write(vb, 0, vb.Length);
    }

    private byte[] BuildRequestHeaderBlock(string path, int contentLength)
    {
        var hp = new MemoryStream();
        hp.WriteByte(0x83); // :method POST
        hp.WriteByte(0x86); // :scheme http
        HpackLitIdx(hp, 1, $"127.0.0.1:{_port}"); // :authority
        HpackLitIdx(hp, 4, path);                 // :path
        HpackLitIdx(hp, 31, "application/grpc");  // content-type
        HpackLitNew(hp, "te", "trailers");
        HpackLitIdx(hp, 28, contentLength.ToString()); // content-length
        return hp.ToArray();
    }

    private async Task WritePrefaceAsync(Stream s, int port, string path, byte[] grpcPayload, CancellationToken ct, bool verbose = true)
    {
        var all = new MemoryStream();
        void Add(byte[] b) => all.Write(b, 0, b.Length);
        Add(Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"));
        // 注意：不能和 preface 一起提前发送 SETTINGS ACK（设备端会返回 grpc-status 14）；
        // 等读到服务端 SETTINGS 后再在接收循环里回 ACK，否则服务端约 60 秒后以 SETTINGS_TIMEOUT GOAWAY 断开。
        Add(H2Frame(4, 0, 0, Array.Empty<byte>()));
        var hp = new MemoryStream();
        hp.WriteByte(0x83); hp.WriteByte(0x86);
        HpackLitIdx(hp, 1, $"127.0.0.1:{port}");
        HpackLitIdx(hp, 4, path);
        HpackLitIdx(hp, 31, "application/grpc");
        HpackLitNew(hp, "te", "trailers");
        var frameMsg = FrameMessage(grpcPayload);
        HpackLitIdx(hp, 28, frameMsg.Length.ToString());
        var hpb = hp.ToArray();
        if (verbose) AppLog.Info("H264Grpc", $"发送 HEADERS hp={Convert.ToHexString(hpb)} payload={Convert.ToHexString(frameMsg)}");
        Add(H2Frame(1, 4, 1, hpb));
        Add(H2Frame(0, 0, 1, frameMsg));
        Add(H2Frame(0, 1, 1, Array.Empty<byte>()));
        // 一次性整包写入（设备端 gRPC 的 HTTP/2 解析器对分片写入敏感）
        await s.WriteAsync(all.ToArray(), ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task StreamLoopAsync(CancellationToken ct)
    {
        try
        {
            AppLog.Info("H264Grpc", $"连接 127.0.0.1:{_port}");
            _tcp = new TcpClient(); // 不用 NoDelay：设备端解析器依赖前导帧与请求帧紧凑到达
            await _tcp.ConnectAsync("127.0.0.1", _port, ct).ConfigureAwait(false);
            AppLog.Info("H264Grpc", "TCP 已连接");
            _stream = _tcp.GetStream();
            await WritePrefaceAsync(_stream, _port, "/ScrcpyService/onStart", Array.Empty<byte>(), ct).ConfigureAwait(false);
            AppLog.Info("H264Grpc", "HTTP/2 onStart 请求已发送");
            Connected = true;

            var pending = new MemoryStream();
            int pendingPos = 0;
            long consumedSinceUpdate = 0;
            var frameHeader = new byte[9];
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(_stream, frameHeader, 9, ct).ConfigureAwait(false)) break;
                int len = (frameHeader[0] << 16) | (frameHeader[1] << 8) | frameHeader[2];
                int type = frameHeader[3], flags = frameHeader[4];
                int sid = BinaryPrimitives.ReadInt32BigEndian(frameHeader.AsSpan(5, 4)) & 0x7FFFFFFF;
                if (len > 32 * 1024 * 1024) break;
                var payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                if (len > 0 && !await ReadExactAsync(_stream, payload, len, ct).ConfigureAwait(false)) break;

                if (type == 4)
                {
                    if (len > 0)
                    {
                        ServerSeen = true;
                        var s4 = Convert.ToHexString(payload, 0, Math.Min(len, 32));
                        if (!_loggedSettings) { _loggedSettings = true; AppLog.Info("H264Grpc", $"服务端 SETTINGS len={len} {s4}"); }
                    }
                    // 必须回复 SETTINGS ACK（flags=1 空载荷）：否则设备端约 60 秒后发 GOAWAY(settings_timeout) 断开视频流
                    if ((flags & 1) == 0 && !_settingsAcked)
                    {
                        _settingsAcked = true;
                        try
                        {
                            await _stream.WriteAsync(H2Frame(4, 1, 0, Array.Empty<byte>()), ct).ConfigureAwait(false);
                            await _stream.FlushAsync(ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) { AppLog.Warn("H264Grpc", "发送 SETTINGS ACK 失败：" + ex.Message); }
                    }
                    continue;
                }
                if (type == 6) // PING
                {
                    if ((flags & 1) == 0 && len == 8)
                        await _stream.WriteAsync(H2Frame(6, 1, 0, payload), ct).ConfigureAwait(false);
                    continue;
                }
                if (type == 3 || type == 7)
                {
                    // GOAWAY payload: last-stream-id(4) + error-code(4) + debug-data；RST_STREAM payload 仅 error-code(4)
                    int code = type == 7
                        ? (payload.Length >= 8 ? BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(4, 4)) : -1)
                        : (payload.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4)) : -1);
                    string debug = "";
                    if (type == 7 && payload.Length > 8)
                        debug = Encoding.UTF8.GetString(payload, 8, Math.Min(payload.Length - 8, 128)).TrimEnd('\0');
                    AppLog.Warn("H264Grpc", $"收到 HTTP/2 {(type == 3 ? "RST_STREAM" : "GOAWAY")} sid={sid} code={code} payloadLen={len} debug=\"{debug}\" hex={Convert.ToHexString(payload, 0, Math.Min(len, 64))}");
                    break;
                } // RST_STREAM / GOAWAY
                if (type != 0 || sid != 1)
                {
                    if (type == 0) AppLog.Info("H264Grpc", $"收到 DATA sid={sid} flags={flags} len={len}");
                    if (type == 1) { AppLog.Info("H264Grpc", $"收到 HEADERS flags={flags} len={len} hex={Convert.ToHexString(payload)}"); AppLog.Info("H264Grpc", "HEADERS ASCII=" + System.Text.RegularExpressions.Regex.Replace(Encoding.ASCII.GetString(payload), @"[^\x20-\x7E]+", "|")); }
                    else if (type != 4 && type != 6 && type != 8) AppLog.Info("H264Grpc", $"收到帧 type={type} flags={flags} sid={sid} len={len}");
                    continue; // 仅处理视频流 DATA
                }

                consumedSinceUpdate += len;
                if (consumedSinceUpdate >= 16384)
                {
                    var inc = (int)Math.Min(consumedSinceUpdate, 0x7FFFFFFF);
                    var wu = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(wu, inc);
                    await _stream.WriteAsync(H2Frame(8, 0, 1, wu), ct).ConfigureAwait(false);
                    await _stream.WriteAsync(H2Frame(8, 0, 0, wu), ct).ConfigureAwait(false);
                    consumedSinceUpdate = 0;
                }

                pending.Position = pending.Length;
                pending.Write(payload, 0, payload.Length);
                var buf = pending.GetBuffer();
                long total = pending.Length;
                while (total - pendingPos >= 5)
                {
                    int msgLen = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pendingPos + 1, 4));
                    if (msgLen < 0 || msgLen > 32 * 1024 * 1024) { pendingPos = (int)total; break; }
                    if (total - pendingPos < 5L + msgLen) break;
                    bool compressed = buf[pendingPos] != 0;
                    var msg = new byte[msgLen];
                    Buffer.BlockCopy(buf, pendingPos + 5, msg, 0, msgLen);
                    pendingPos += 5 + msgLen;
                    if (compressed) continue;
                    var data = DecodeReplyMessage(msg);
                    if (data != null && data.Length > 0)
                    {
                        long n = Interlocked.Increment(ref _frames);
                        Interlocked.Add(ref _bytes, data.Length);
                        _lastActivity = DateTime.UtcNow;
                        if (n == 1) AppLog.Info("H264Grpc", $"已收到首帧 H.264 数据 {data.Length} 字节");
                        try { Data?.Invoke(data); } catch { }
                    }
                }
                if (pendingPos > 4 * 1024 * 1024)
                {
                    int rem = (int)(total - pendingPos);
                    if (rem > 0) Buffer.BlockCopy(buf, pendingPos, buf, 0, rem);
                    pending.SetLength(rem); pendingPos = 0;
                }
            }
        }
        catch (OperationCanceledException ex) { AppLog.Warn("H264Grpc", "gRPC 已取消：" + ex.Message); }
        catch (Exception ex) { AppLog.Warn("H264Grpc", "gRPC 流中断：" + ex); }
        finally
        {
            Connected = false;
            AppLog.Info("H264Grpc", "流循环结束");
            try { _stream?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
            if (!ct.IsCancellationRequested) { try { Disconnected?.Invoke(); } catch { } }
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(got, count - got), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    /// <summary>解析 ReplyMessage → payload["data"].val_bytes（field 5）。</summary>
    public static byte[]? DecodeReplyMessage(byte[] msg)
    {
        int pos = 0;
        while (pos < msg.Length)
        {
            if (!ReadVarint(msg, ref pos, out ulong tag)) break;
            int field = (int)(tag >> 3); int wire = (int)(tag & 7);
            if (!ReadLength(msg, ref pos, wire, out int start, out int len)) break;
            if (field == 3 && wire == 2)
            {
                // map entry: field1 key string, field2 value ParamValue
                int p = start, end = start + len;
                string? key = null; int vStart = -1, vLen = 0;
                while (p < end)
                {
                    if (!ReadVarint(msg, ref p, out ulong t2)) break;
                    int f2 = (int)(t2 >> 3), w2 = (int)(t2 & 7);
                    if (!ReadLength(msg, ref p, w2, out int s2, out int l2)) break;
                    if (f2 == 1 && w2 == 2) key = System.Text.Encoding.UTF8.GetString(msg, s2, l2);
                    else if (f2 == 2 && w2 == 2) { vStart = s2; vLen = l2; }
                    p = s2 + l2;
                }
                if (key == "data" && vStart >= 0)
                {
                    // ParamValue oneof val_bytes = field 5 (wire 2)
                    int pv = vStart, endV = vStart + vLen;
                    while (pv < endV)
                    {
                        if (!ReadVarint(msg, ref pv, out ulong t3)) break;
                        int f3 = (int)(t3 >> 3), w3 = (int)(t3 & 7);
                        if (!ReadLength(msg, ref pv, w3, out int s3, out int l3)) break;
                        if (f3 == 5 && w3 == 2)
                        {
                            var bytes = new byte[l3];
                            Buffer.BlockCopy(msg, s3, bytes, 0, l3);
                            return bytes;
                        }
                        pv = s3 + l3;
                    }
                }
            }
            pos = start + len;
        }
        return null;
    }

    private static bool ReadVarint(byte[] data, ref int pos, out ulong value)
    {
        value = 0; int shift = 0;
        while (pos < data.Length && shift < 64)
        {
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static bool ReadLength(byte[] data, ref int pos, int wire, out int start, out int len)
    {
        start = pos; len = 0;
        switch (wire)
        {
            case 0: // varint
                if (!ReadVarint(data, ref pos, out _)) return false; start = pos; len = 0; return true;
            case 1: pos += 8; start = pos; len = 0; return pos <= data.Length;
            case 2:
                if (!ReadVarint(data, ref pos, out ulong l) || pos + (long)l > data.Length) return false;
                start = pos; len = (int)l; return true;
            case 5: pos += 4; start = pos; len = 0; return pos <= data.Length;
            default: return false;
        }
    }

    public async Task<bool> UnaryAsync(string method, byte[]? payload = null, int timeoutMs = 1000)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync("127.0.0.1", _port, cts.Token).ConfigureAwait(false);
            var s = tcp.GetStream();
            await WritePrefaceAsync(s, _port, "/ScrcpyService/" + method, payload ?? Array.Empty<byte>(), cts.Token, false).ConfigureAwait(false);
            var header = new byte[9];
            bool sawResponse = false;
            while (!cts.IsCancellationRequested)
            {
                if (!await ReadExactAsync(s, header, 9, cts.Token).ConfigureAwait(false)) break;
                int len = (header[0] << 16) | (header[1] << 8) | header[2];
                int type = header[3], flags = header[4];
                if (len > 32 * 1024 * 1024) break;
                if (len > 0)
                {
                    var skip = new byte[len];
                    if (!await ReadExactAsync(s, skip, len, cts.Token).ConfigureAwait(false)) break;
                }
                if (type == 1 || type == 0)
                {
                    sawResponse = true;
                    if ((flags & 1) != 0) return true; // END_STREAM 后再关闭连接，保证服务端 RPC 正常结束
                    continue;
                }
                if (type == 3 || type == 7) break;
            }
            return sawResponse;
        }
        catch { return false; }
    }

    public Task<bool> SignalEndAsync() => UnaryAsync("onEnd", null, 1000);
    public Task<bool> RequestIdrAsync() => UnaryAsync("onRequestIDRFrame", null, 1500);

    public void Stop()
    {
        Connected = false;
        try { _streamCts?.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Close(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { if (_streamTask != null) await Task.WhenAny(_streamTask, Task.Delay(400)).ConfigureAwait(false); } catch { }
    }
}

public sealed class H264CastSession : IAsyncDisposable
{
    private readonly string _serial;
    private DeviceDetails _details;
    private readonly HdcService _hdc = HdcService.Shared;
    private H264GrpcClient? _grpc;
    private int _grpcPort;
    private readonly CancellationTokenSource _cts = new();
    private CastOptions? _lastOptions;
    private long _lastFrameTicks;
    private int _fpsStarted;
    private int _monitorStarted;
    private int _recovering;
    private int _consecutiveFailures;
    private bool _softStimulated;
    private bool _idleLogged;
    private volatile bool _ready;
    private volatile bool _gaveUp;
    public event Action<byte[]>? Data;
    public event Action<string>? StateChanged;
    public event Action? Disconnected;
    public string CurrentSoName { get; private set; } = "";
    public long Frames => Volatile.Read(ref _grpc)?.Frames ?? 0;
    public long Bytes => Volatile.Read(ref _grpc)?.Bytes ?? 0;
    private long _lastFrames; private DateTime _fpsStart = DateTime.UtcNow;
    public double Fps { get; private set; }

    public H264CastSession(string serial, DeviceDetails details) { _serial = serial; _details = details; }

    public async Task StartAsync(CastOptions opt, Action<string>? progress = null)
    {
        _lastOptions = opt;
        _ready = false;
        Interlocked.Exchange(ref _lastFrameTicks, 0);
        await TeardownGrpcAsync();
        var abiDir = UitestClient.MapAbiDir(_details.AbiType);
        var dir = Path.Combine(ToolLocator.SoRoot, abiDir);
        if (!Directory.Exists(dir)) throw new Exception("当前设备 CPU 架构（" + _details.AbiType + "）暂不支持投屏");
        List<string> candidates;
        if (abiDir == "x86_64")
        {
            candidates = Directory.GetFiles(dir, "screencopy*.so").OrderByDescending(f => f).ToList();
        }
        else
        {
            var prefix = _details.ProtocolVersion >= 2 ? "screencopy_v2_" : "screencopy_v1_";
            candidates = Directory.GetFiles(dir, prefix + "*.so")
                .OrderByDescending(f => ParseVersion(Path.GetFileName(f))).ToList();
            if (candidates.Count == 0) candidates = Directory.GetFiles(dir, "screencopy*.so").OrderByDescending(f => ParseVersion(Path.GetFileName(f))).ToList();
        }
        if (candidates.Count == 0) throw new Exception("未找到 scrcpy_server.so 文件（" + abiDir + "）");
        string? preferred = null;
        bool manualMode = !string.IsNullOrWhiteSpace(opt.ScrcpySoVersion) && opt.ScrcpySoVersion != "auto";
        if (manualMode)
        {
            var manual = candidates.FirstOrDefault(c => Path.GetFileName(c).Contains(opt.ScrcpySoVersion!));
            if (manual != null) candidates = new List<string> { manual };
        }
        else
        {
            // 优先尝试该设备上次稳定可用的 so，避免每次都先撞不兼容的版本
            preferred = ScrcpySoCache.Get(_serial);
            if (!string.IsNullOrEmpty(preferred))
            {
                int idx = candidates.FindIndex(c => string.Equals(Path.GetFileName(c), preferred, StringComparison.OrdinalIgnoreCase));
                if (idx > 0)
                {
                    var hit = candidates[idx];
                    candidates.RemoveAt(idx);
                    candidates.Insert(0, hit);
                }
            }
        }
        int bitrate = opt.BitrateMbps * 1024 * 1024;
        int framerate = opt.FrameRate <= 0 ? 120 : opt.FrameRate;
        int scale = opt.Scale > 0 && opt.Scale <= 0.5 ? 2 : 1; // scrcpy 的 -scale 是整数除数：1=原始，2=缩小一半
        string screenParam = opt.ScreenId >= 0 ? " -screenId " + opt.ScreenId : "";
        string parameters = $"-scale {scale} -frameRate {framerate} -bitRate {bitrate} -p 9958{screenParam} -iFrameInterval 2000 -repeatInterval 33";
        // 首次投屏偶发“服务已启动但首帧慢/未出帧”：上次可用的 so 连续重试两次并延长等待首帧的时间；
        // 其它候选版本各尝试一次，避免因一次冷启动抖动把全部版本快速遍历后直接报失败。
        var plan = new List<(string So, int Attempt, int Attempts, int StableMs, int ProcWaitMs)>();
        if (manualMode)
        {
            foreach (var c in candidates) plan.Add((c, 1, 1, 6500, 1800));
        }
        else
        {
            foreach (var c in candidates)
            {
                bool isPreferred = preferred != null && string.Equals(Path.GetFileName(c), preferred, StringComparison.OrdinalIgnoreCase);
                int attempts = isPreferred ? 2 : 1;
                for (int a = 1; a <= attempts; a++)
                    plan.Add((c, a, attempts, isPreferred ? 7500 : 5500, isPreferred ? 2500 : 1500));
            }
        }
        try { await _hdc.ShellAsync(_serial, "power-shell wakeup", 2500); } catch { }
        string lastError = "unknown";
        foreach (var step in plan)
        {
            if (_cts.IsCancellationRequested) break;
            var so = step.So;
            var name = Path.GetFileName(so);
            CurrentSoName = name;
            AppLog.Info("H264Cast", $"尝试 {name}（第 {step.Attempt}/{step.Attempts} 次，等待首帧 {step.StableMs}ms）");
            progress?.Invoke($"正在推送投屏组件 {name}…（{step.Attempt}/{step.Attempts}）");
            try
            {
                await KillScrcpyAsync();
                await Task.Delay(220);
                var bytes = await File.ReadAllBytesAsync(so);
                const string devicePath = "/data/local/tmp/scrcpy_server.so";
                var push = await _hdc.FileSendFromBufferAsync(_serial, bytes, devicePath, 180000);
                if (!push.Success)
                {
                    await _hdc.ShellAsync(_serial, $"rm -f \"{devicePath}\"", 8000);
                    push = await _hdc.FileSendFromBufferAsync(_serial, bytes, devicePath, 180000);
                }
                if (!push.Success) { lastError = "推送失败：" + push.Error; continue; }
                progress?.Invoke("正在启动 H.264 投屏服务…");
                var start = await _hdc.ShellAsync(_serial, $"uitest start-daemon singleness --extension-name scrcpy_server.so {parameters}", 15000);
                bool running = await WaitScrcpyProcessAsync(step.ProcWaitMs);
                if (!running)
                {
                    lastError = "进程启动超时";
                    AppLog.Warn("H264Cast", name + " " + lastError + (string.IsNullOrWhiteSpace(start.Combined) ? "" : "：" + start.Combined[..Math.Min(120, start.Combined.Length)]));
                    await KillScrcpyAsync();
                    await Task.Delay(200);
                    continue;
                }
                // 端口转发
                int port = NetUtil.AllocatePort();
                _grpcPort = port;
                var fwd = _details.ProtocolVersion >= 2
                    ? await _hdc.FportLocalAbstractAsync(_serial, port, "scrcpy_grpc_socket")
                    : await _hdc.FportForwardAsync(_serial, port, 9958);
                if (!fwd.Success) { lastError = "端口转发失败：" + fwd.Error; _grpcPort = 0; await KillScrcpyAsync(); continue; }
                progress?.Invoke("正在连接 H.264 视频流…");
                var grpc = new H264GrpcClient(port);
                HookGrpc(grpc);
                Volatile.Write(ref _grpc, grpc);
                grpc.StartStream();
                bool stable = await WaitStableAsync(grpc, step.StableMs);
                if (!stable)
                {
                    lastError = "gRPC 不可用（未收到视频帧）";
                    AppLog.Warn("H264Cast", $"{name} 启动后 {lastError}（已等待 {step.StableMs}ms）");
                    await TeardownGrpcAsync();
                    await KillScrcpyAsync();
                    await Task.Delay(250);
                    continue;
                }
                AppLog.Info("H264Cast", name + " 启动成功");
                ScrcpySoCache.Remember(_serial, name);
                _ = _hdc.ShellAsync(_serial, $"rm -f \"{devicePath}\"", 8000);
                Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
                _ready = true;
                StateChanged?.Invoke("streaming");
                if (Interlocked.Exchange(ref _fpsStarted, 1) == 0) _ = Task.Run(FpsLoop);
                if (Interlocked.Exchange(ref _monitorStarted, 1) == 0) _ = Task.Run(MonitorLoop);
                return;
            }
            catch (Exception ex) { lastError = ex.Message; AppLog.Warn("H264Cast", "尝试 " + name + " 失败：" + ex.Message); await TeardownGrpcAsync(); await KillScrcpyAsync(); await Task.Delay(200); }
        }
        AppLog.Warn("H264Cast", $"本次投屏启动失败：{lastError}；保留上次可用版本缓存，下次优先重试");
        await KillScrcpyAsync();
        throw new Exception("所有 scrcpy so 文件启动均失败：" + lastError);
    }

    private void HookGrpc(H264GrpcClient grpc)
    {
        grpc.Data += d =>
        {
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            _softStimulated = false;
            _idleLogged = false;
            try { Data?.Invoke(d); } catch { }
        };
        grpc.Disconnected += () => OnGrpcDisconnected(grpc);
    }

    private void OnGrpcDisconnected(H264GrpcClient grpc)
    {
        if (_cts.IsCancellationRequested || !_ready) return;
        if (!ReferenceEquals(Volatile.Read(ref _grpc), grpc)) return;
        AppLog.Warn("H264Cast", "gRPC 视频流连接断开（服务端 GOAWAY/超时），正在自动重连…");
        _ = Task.Run(() => RunRecoveryAsync("gRPC 断开"));
    }

    /// <summary>真正断线后的自动恢复：优先重连 gRPC；只有设备端 scrcpy 进程确实退出时才重启服务。</summary>
    private async Task RunRecoveryAsync(string reason)
    {
        if (_cts.IsCancellationRequested || _gaveUp) return;
        if (Interlocked.CompareExchange(ref _recovering, 1, 0) != 0) return;
        try
        {
            AppLog.Warn("H264Cast", $"开始恢复投屏流（{reason}）…");
            StateChanged?.Invoke("reconnecting");
            bool ok = await ReconnectGrpcAsync(5000);
            if (!ok)
            {
                bool alive = await HasScrcpyProcessAsync();
                if (!alive)
                {
                    AppLog.Warn("H264Cast", "scrcpy 服务端进程已退出，尝试重启设备端投屏服务…");
                    ok = await RestartScrcpyAsync();
                }
                else
                {
                    AppLog.Warn("H264Cast", "gRPC 重连暂未成功，设备端 scrcpy 仍在运行，稍后再重试…");
                    await Task.Delay(1000);
                    if (!_cts.IsCancellationRequested) ok = await ReconnectGrpcAsync(5000);
                }
            }
            if (ok)
            {
                _consecutiveFailures = 0;
                _softStimulated = false;
                _idleLogged = false;
                Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
                AppLog.Info("H264Cast", $"投屏流已恢复（{reason}）");
                StateChanged?.Invoke("streaming");
                // 像原版 wakeUpDeviceWithRetry 一样：唤醒并轻推一格鼠标，促使静止编码器产出新帧；
                // 这一步只在真正断线重连后做，正常静止画面不会触碰设备。
                _ = Task.Run(async () => { try { await _hdc.ShellAsync(_serial, "uinput -M -m 5 5", 2500); } catch { } });
            }
            else
            {
                _consecutiveFailures++;
                AppLog.Warn("H264Cast", $"投屏流恢复失败（第 {_consecutiveFailures} 次，{reason}）");
                if (_consecutiveFailures >= 3)
                {
                    _gaveUp = true;
                    _ready = false;
                    try { Disconnected?.Invoke(); } catch { }
                }
                else
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(2500, _cts.Token);
                            if (!_cts.IsCancellationRequested && !_gaveUp) await RunRecoveryAsync("恢复重试");
                        }
                        catch { }
                    });
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("H264Cast", "自动恢复异常：" + ex.Message); }
        finally { Interlocked.Exchange(ref _recovering, 0); }
    }

    private async Task<bool> ReconnectGrpcAsync(int waitMs)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (_cts.IsCancellationRequested) return false;
            // 先在旧连接仍然有效时通知服务端结束上一路 onStart 流（对齐原版 restartStream 的 onEnd 顺序），
            // 再拆除旧通道并建立新端口转发，避免服务端编码会话一直挂在旧连接上。
            var old = Volatile.Read(ref _grpc);
            if (old != null) { try { await old.SignalEndAsync(); } catch { } }
            await TeardownGrpcAsync();
            await Task.Delay(200 * attempt);
            if (_cts.IsCancellationRequested) return false;
            if (!await HasScrcpyProcessAsync())
            {
                AppLog.Warn("H264Cast", "scrcpy 服务端进程已退出");
                return false;
            }
            try
            {
                int port = NetUtil.AllocatePort();
                _grpcPort = port;
                var fwd = _details.ProtocolVersion >= 2
                    ? await _hdc.FportLocalAbstractAsync(_serial, port, "scrcpy_grpc_socket")
                    : await _hdc.FportForwardAsync(_serial, port, 9958);
                if (!fwd.Success) { AppLog.Warn("H264Cast", "重连端口转发失败：" + fwd.Error); _grpcPort = 0; continue; }
                var grpc = new H264GrpcClient(port);
                HookGrpc(grpc);
                Volatile.Write(ref _grpc, grpc);
                AppLog.Info("H264Cast", $"gRPC 自动重连（第 {attempt} 次）…");
                grpc.StartStream();
                if (await WaitStableAsync(grpc, waitMs))
                {
                    Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
                    _softStimulated = false;
                    _idleLogged = false;
                    AppLog.Info("H264Cast", "gRPC 自动重连成功，已重建 onStart 视频流");
                    return true;
                }
                AppLog.Warn("H264Cast", $"gRPC 重连第 {attempt} 次未能建立视频流");
                await TeardownGrpcAsync();
            }
            catch (Exception ex)
            {
                AppLog.Warn("H264Cast", $"gRPC 重连第 {attempt} 次异常：{ex.Message}");
                await TeardownGrpcAsync();
            }
        }
        return false;
    }

    private async Task<bool> RestartScrcpyAsync()
    {
        if (_lastOptions == null || _cts.IsCancellationRequested) return false;
        try
        {
            await StartAsync(_lastOptions, null);
            return _ready;
        }
        catch (Exception ex)
        {
            AppLog.Warn("H264Cast", "重启投屏服务失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 画面静止时编码器会停止产出新帧，这是正常现象而非断线。原版做法：
    /// 无帧 15 秒只请求 IDR（不微移，避免点亮锁屏），超过 60 秒只标记 idle，绝不因此重连或重启进程。
    /// 真正的断线只由 gRPC 流关闭 / GOAWAY / 进程退出触发。
    /// </summary>
    private async Task MonitorLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(2000, _cts.Token);
                if (_cts.IsCancellationRequested || _gaveUp || !_ready) continue;
                var g = Volatile.Read(ref _grpc);
                if (g == null || !g.Connected) continue; // 断线由 OnGrpcDisconnected 处理
                long last = Interlocked.Read(ref _lastFrameTicks);
                if (last <= 0) continue;
                long idleMs = (DateTime.UtcNow.Ticks - last) / TimeSpan.TicksPerMillisecond;
                if (idleMs >= 15000 && !_softStimulated)
                {
                    _softStimulated = true;
                    AppLog.Info("H264Cast", $"画面已 {idleMs}ms 无变化，请求 IDR 刷新关键帧（保持连接，不重连）");
                    _ = Task.Run(async () => { try { await g.RequestIdrAsync(); } catch { } });
                }
                if (idleMs >= 60000 && !_idleLogged)
                {
                    _idleLogged = true;
                    AppLog.Info("H264Cast", "画面静止超过 60 秒，保持当前连接等待画面变化（不触发重连）");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("H264Cast", "视频流监控异常：" + ex.Message); }
    }

    private static double ParseVersion(string file)
    {
        var m = System.Text.RegularExpressions.Regex.Match(file, @"_(\d+\.\d+)\.so$");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    /// <summary>
    /// 建立 gRPC 流的稳定判定（对齐原版 waitForGrpcStreamStable）：
    /// 收到首帧立即成功；否则只要 350ms 内 TCP/HTTP2 流未断开且已收到服务端 SETTINGS，就认为流已建立——
    /// 画面静止或设备较慢时首帧可能晚几秒才来，不能因暂时没帧就杀掉服务换 so。
    /// 只有流在启动窗口内立刻断开（不兼容 so 的典型表现）或一直连 SETTINGS 都收不到才算失败。
    /// </summary>
    private async Task<bool> WaitStableAsync(H264GrpcClient grpc, int ms)
    {
        var start = DateTime.UtcNow;
        const int acceptWindowMs = 350;
        while ((DateTime.UtcNow - start).TotalMilliseconds < ms)
        {
            double elapsed = (DateTime.UtcNow - start).TotalMilliseconds;
            if (grpc.Frames > 0) return true;
            if (!grpc.Connected)
            {
                if (elapsed > 150) return false;
            }
            else if (grpc.ServerSeen && elapsed >= acceptWindowMs)
            {
                return true;
            }
            await Task.Delay(25);
        }
        return grpc.Frames > 0 || (grpc.Connected && grpc.ServerSeen);
    }

    private async Task<bool> WaitScrcpyProcessAsync(int timeoutMs = 1500)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            if (await HasScrcpyProcessAsync()) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(150);
        }
    }

    private async Task<bool> HasScrcpyProcessAsync()
    {
        var r = await _hdc.ShellAsync(_serial, "ps -ef | grep singleness", 8000);
        return r.Output.Split('\n').Any(IsScrcpyProcessLine);
    }

    private static bool IsScrcpyProcessLine(string line)
    {
        if (!line.Contains("singleness") || line.Contains("grep") || line.Contains("sh -c")) return false;
        return line.Contains("--extension-name") || line.Contains("scrcpy_server") || line.Contains("libscreen_casting");
    }

    public async Task KillScrcpyAsync()
    {
        try
        {
            // 连续清理直到 ps 中不再出现目标进程，避免上一条启动超时的 daemon 残留占用 gRPC socket。
            for (int round = 0; round < 4; round++)
            {
                var r = await _hdc.ShellAsync(_serial, "ps -ef | grep singleness", 8000);
                var pids = new List<string>();
                foreach (var line in r.Output.Split('\n'))
                {
                    if (!IsScrcpyProcessLine(line)) continue;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], out _)) pids.Add(parts[1]);
                }
                if (pids.Count == 0) return;
                AppLog.Info("H264Cast", "清理 scrcpy 进程 PID=" + string.Join(",", pids));
                await _hdc.ShellAsync(_serial, "kill -9 " + string.Join(" ", pids), 8000);
                await Task.Delay(160);
            }
        }
        catch { }
    }

    private async Task TeardownGrpcAsync()
    {
        var g = Interlocked.Exchange(ref _grpc, null);
        if (g != null) { try { await g.DisposeAsync(); } catch { } }
        int port = Interlocked.Exchange(ref _grpcPort, 0);
        if (port > 0)
        {
            try { await _hdc.FportRemoveAsync(_serial, port, _details.ProtocolVersion >= 2 ? "localabstract:scrcpy_grpc_socket" : "tcp:9958"); } catch { }
        }
    }

    private async Task FpsLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(1000, _cts.Token);
                long cur = Frames; var now = DateTime.UtcNow;
                double sec = Math.Max(0.1, (now - _fpsStart).TotalSeconds);
                Fps = (cur - _lastFrames) / sec;
                _lastFrames = cur; _fpsStart = now;
            }
        }
        catch { }
    }

    public Task<bool> RequestIdrAsync() => Volatile.Read(ref _grpc)?.RequestIdrAsync() ?? Task.FromResult(false);

    public async Task StopAsync()
    {
        _ready = false;
        _gaveUp = true;
        try { _cts.Cancel(); } catch { }
        await TeardownGrpcAsync();
        await KillScrcpyAsync();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

/// <summary>记录每台设备上一次成功启动的 scrcpy so 文件名。</summary>
internal static class ScrcpySoCache
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(ToolLocator.DataDir, "scrcpy_so_cache.json");

    public static string? Get(string serial)
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
                return map != null && map.TryGetValue(serial, out var name) ? name : null;
            }
            catch { return null; }
        }
    }

    public static void Remember(string serial, string soName)
    {
        lock (Gate)
        {
            try
            {
                Dictionary<string, string> map = new();
                if (File.Exists(FilePath))
                {
                    try { map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? new(); } catch { map = new(); }
                }
                if (map.TryGetValue(serial, out var old) && old == soName) return;
                map[serial] = soName;
                File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(map));
            }
            catch { }
        }
    }

    public static void Forget(string serial)
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
                if (map == null || !map.Remove(serial)) return;
                File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(map));
            }
            catch { }
        }
    }
}