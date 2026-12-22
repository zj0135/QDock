using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;

namespace QDock.Desktop.Services;

/// <summary>
/// RFB 协议或握手错误。IsFatal 为 true 时（如不支持密码认证）不应自动重试。
/// </summary>
public sealed class RfbProtocolException(string message, bool isFatal = false) : Exception(message)
{
    public bool IsFatal { get; } = isFatal;
}

/// <summary>
/// 纯 C# RFB 3.8/3.3 客户端，直接运行在 ClientWebSocket 二进制流上（零第三方原生依赖）。
/// 支持 SecurityType.None(1)、Raw(0)、CopyRect(1)、Hextile(5)、DesktopSize(-223)、LastRect(-224)，
/// 并采用 32bpp/24-depth 小端 true-color 直接对齐 AwAUI.Graphics.PixelFormat.Bgra8888。
/// 不实现 ServerCutText / ClientCutText 剪贴板同步。
/// </summary>
public sealed class RfbClient : IDisposable
{
    public const int EncodingRaw = 0;
    public const int EncodingCopyRect = 1;
    public const int EncodingHextile = 5;
    public const int EncodingDesktopSize = -223;
    public const int EncodingLastRect = -224;

    public const byte SecurityTypeInvalid = 0;
    public const byte SecurityTypeNone = 1;
    public const byte SecurityTypeVncAuth = 2;

    public const byte ButtonLeft = 0x01;
    public const byte ButtonMiddle = 0x02;
    public const byte ButtonRight = 0x04;
    public const byte ButtonWheelUp = 0x08;
    public const byte ButtonWheelDown = 0x10;
    public const byte ButtonWheelLeft = 0x20;
    public const byte ButtonWheelRight = 0x40;

    public const uint KeysymControlL = 0xFFE3u;
    public const uint KeysymAltL = 0xFFE9u;
    public const uint KeysymDelete = 0xFFFFu;

    // #020617 (R=0x02, G=0x06, B=0x17, A=0xFF) -> little-endian uint32 matching Bgra8888 [17, 06, 02, FF]
    private const uint BackgroundPixel = 0xFF020617u;
    private const int MaxDimension = 8192;
    private const int MaxDesktopNameBytes = 16 * 1024;
    private const long MaxSkipBytes = 16 * 1024 * 1024;
    private const int MaxSubrectsBufferBytes = 256 * 6;

    private static readonly int[] SupportedEncodings =
    [
        EncodingCopyRect,
        EncodingHextile,
        EncodingRaw,
        EncodingDesktopSize,
        EncodingLastRect
    ];

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _frameLock = new();
    private readonly object _inputLock = new();
    private readonly HashSet<uint> _pressedKeysyms = [];
    private readonly Dictionary<PhysicalKey, uint> _physicalToKeysym = [];
    private readonly byte[] _hextileRawBuf = new byte[16 * 16 * 4];
    private readonly byte[] _hextileSubrectBuf = new byte[MaxSubrectsBufferBytes];

    private WebSocket? _socket;
    private uint[] _workBuffer = [];
    private int _workWidth;
    private int _workHeight;
    private bool _hasDirty;
    private bool _sizeChanged;
    private int _dirtyX0;
    private int _dirtyY0;
    private int _dirtyX1;
    private int _dirtyY1;

    private uint[] _presentBuffer = [];
    private int _width;
    private int _height;
    private long _frameVersion;

    private int _lastPointerX;
    private int _lastPointerY;
    private byte _pressedButtons;
    private bool _disposed;

    public event Action<string>? DesktopNameChanged;
    public event Action? Connected;
    public event Action? FrameUpdated;

    public string DesktopName { get; private set; } = string.Empty;

    public int FrameWidth
    {
        get { lock (_frameLock) return _width; }
    }

    public int FrameHeight
    {
        get { lock (_frameLock) return _height; }
    }

    public long FrameVersion
    {
        get { lock (_frameLock) return _frameVersion; }
    }

    public bool HasFrame
    {
        get { lock (_frameLock) return _width > 0 && _height > 0 && _frameVersion > 0; }
    }

    public async Task RunAsync(Uri wsUri, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        await socket.ConnectAsync(wsUri, ct).ConfigureAwait(false);
        await RunOnSocketAsync(socket, ct).ConfigureAwait(false);
    }

    internal async Task RunOnSocketAsync(WebSocket socket, CancellationToken ct)
    {
        _socket = socket;
        using var reader = new RfbReader(socket);
        try
        {
            await PerformHandshakeAsync(socket, reader, ct).ConfigureAwait(false);
            await SendSetPixelFormatAsync(socket, ct).ConfigureAwait(false);
            await SendSetEncodingsAsync(socket, ct).ConfigureAwait(false);

            Connected?.Invoke();

            await SendFramebufferUpdateRequestAsync(socket, incremental: false, 0, 0, (ushort)_workWidth, (ushort)_workHeight, ct)
                .ConfigureAwait(false);

            await ReceiveLoopAsync(socket, reader, ct).ConfigureAwait(false);
        }
        finally
        {
            _socket = null;
            ClearLocalInputState();
        }
    }

    /// <summary>
    /// 在 UI 线程安全地将最新已完成帧缓冲复制到目标 Bitmap。
    /// 若远端分辨率变化或目标为空/已释放，将创建新 Bitmap 并通过 updated 返回，由调用方负责释放旧 Bitmap。
    /// </summary>
    public bool TryCopyFrameToBitmap(Bitmap? current, long lastVersion, out Bitmap? updated, out long newVersion)
    {
        Bitmap target;
        lock (_frameLock)
        {
            if (_width <= 0 || _height <= 0 || _frameVersion == 0 || _frameVersion == lastVersion)
            {
                updated = current;
                newVersion = lastVersion;
                return false;
            }

            if (current is null || current.IsDisposed || current.Width != _width || current.Height != _height)
            {
                target = new Bitmap(new PixelSize(_width, _height), PixelFormat.Bgra8888);
            }
            else
            {
                target = current;
            }

            var w = _width;
            var h = _height;
            var src = _presentBuffer.AsSpan(0, w * h);
            var rowBytes = w * 4;
            for (int y = 0; y < h; y++)
            {
                var srcRow = MemoryMarshal.AsBytes(src.Slice(y * w, w));
                var dstRow = target.GetRow(y);
                srcRow.CopyTo(dstRow.Slice(0, rowBytes));
            }

            newVersion = _frameVersion;
        }

        target.Invalidate();
        updated = target;
        return true;
    }

    public (int Width, int Height, uint[] Pixels) CopyPixelBuffer()
    {
        lock (_frameLock)
        {
            var len = _width * _height;
            var copy = len > 0 ? _presentBuffer.AsSpan(0, len).ToArray() : [];
            return (_width, _height, copy);
        }
    }

    public void SendPointerEvent(int x, int y, byte buttonMask)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open) return;

        int width, height;
        lock (_frameLock)
        {
            width = _width;
            height = _height;
        }
        if (width <= 0 || height <= 0) return;

        var cx = Math.Clamp(x, 0, width - 1);
        var cy = Math.Clamp(y, 0, height - 1);
        lock (_inputLock)
        {
            _lastPointerX = cx;
            _lastPointerY = cy;
            _pressedButtons = buttonMask;
        }

        var msg = new byte[6];
        WritePointerEvent(msg, cx, cy, buttonMask);
        _ = SendBestEffortAsync(socket, msg);
    }

    public void SendWheelEvent(int x, int y, byte wheelMask)
    {
        if (wheelMask == 0) return;
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open) return;

        int width, height;
        lock (_frameLock)
        {
            width = _width;
            height = _height;
        }
        if (width <= 0 || height <= 0) return;

        var cx = Math.Clamp(x, 0, width - 1);
        var cy = Math.Clamp(y, 0, height - 1);
        byte heldButtons;
        lock (_inputLock)
        {
            _lastPointerX = cx;
            _lastPointerY = cy;
            heldButtons = _pressedButtons;
        }

        // 按下+释放合并为单次有序发送，防止滚轮状态粘滞
        var msg = new byte[12];
        WritePointerEvent(msg.AsSpan(0, 6), cx, cy, (byte)(heldButtons | wheelMask));
        WritePointerEvent(msg.AsSpan(6, 6), cx, cy, heldButtons);
        _ = SendBestEffortAsync(socket, msg);
    }

    public void SendKeyEvent(PhysicalKey physicalKey, string key, KeyModifiers modifiers, bool isDown)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open) return;

        uint keysym;
        if (isDown)
        {
            if (!RfbKeyMap.TryMapKey(physicalKey, key, modifiers, out keysym))
            {
                return;
            }

            lock (_inputLock)
            {
                if (physicalKey != PhysicalKey.Unknown)
                {
                    _physicalToKeysym[physicalKey] = keysym;
                }
                _pressedKeysyms.Add(keysym);
            }
        }
        else
        {
            lock (_inputLock)
            {
                if (physicalKey != PhysicalKey.Unknown && _physicalToKeysym.Remove(physicalKey, out var recorded))
                {
                    keysym = recorded;
                }
                else if (!RfbKeyMap.TryMapKey(physicalKey, key, modifiers, out keysym))
                {
                    return;
                }
                _pressedKeysyms.Remove(keysym);
            }
        }

        var msg = new byte[8];
        WriteKeyEvent(msg, isDown, keysym);
        _ = SendBestEffortAsync(socket, msg);
    }

    public void SendCtrlAltDel()
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open) return;

        _ = SendBestEffortAsync(socket, BuildCtrlAltDelPacket());
    }

    public void ReleaseAllInput()
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            ClearLocalInputState();
            return;
        }

        var packet = DrainHeldInputReleasePacket();
        if (packet.Length > 0)
        {
            _ = SendBestEffortAsync(socket, packet);
        }
    }

    public async Task ReleaseAllInputAsync(CancellationToken ct)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            ClearLocalInputState();
            return;
        }

        var packet = DrainHeldInputReleasePacket();
        if (packet.Length > 0)
        {
            try
            {
                await SendSerializedAsync(socket, packet, ct).ConfigureAwait(false);
            }
            catch
            {
                // 断开过程中忽略释放帧发送失败
            }
        }
    }

    private byte[] DrainHeldInputReleasePacket()
    {
        uint[] keys;
        byte buttons;
        int lastX, lastY;
        lock (_inputLock)
        {
            keys = _pressedKeysyms.Count > 0 ? [.. _pressedKeysyms] : [];
            buttons = _pressedButtons;
            lastX = _lastPointerX;
            lastY = _lastPointerY;
            _pressedKeysyms.Clear();
            _physicalToKeysym.Clear();
            _pressedButtons = 0;
        }

        var size = keys.Length * 8 + (buttons != 0 ? 6 : 0);
        if (size == 0) return [];

        var msg = new byte[size];
        var offset = 0;
        foreach (var sym in keys)
        {
            WriteKeyEvent(msg.AsSpan(offset, 8), isDown: false, sym);
            offset += 8;
        }
        if (buttons != 0)
        {
            WritePointerEvent(msg.AsSpan(offset, 6), lastX, lastY, 0);
        }
        return msg;
    }

    private void ClearLocalInputState()
    {
        lock (_inputLock)
        {
            _pressedKeysyms.Clear();
            _physicalToKeysym.Clear();
            _pressedButtons = 0;
        }
    }

    internal static byte[] BuildCtrlAltDelPacket()
    {
        var msg = new byte[48];
        WriteKeyEvent(msg.AsSpan(0, 8), true, KeysymControlL);
        WriteKeyEvent(msg.AsSpan(8, 8), true, KeysymAltL);
        WriteKeyEvent(msg.AsSpan(16, 8), true, KeysymDelete);
        WriteKeyEvent(msg.AsSpan(24, 8), false, KeysymDelete);
        WriteKeyEvent(msg.AsSpan(32, 8), false, KeysymAltL);
        WriteKeyEvent(msg.AsSpan(40, 8), false, KeysymControlL);
        return msg;
    }

    internal static void WriteKeyEvent(Span<byte> dest, bool isDown, uint keysym)
    {
        dest[0] = 4;
        dest[1] = isDown ? (byte)1 : (byte)0;
        dest[2] = 0;
        dest[3] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(4, 4), keysym);
    }

    internal static void WritePointerEvent(Span<byte> dest, int x, int y, byte buttonMask)
    {
        dest[0] = 5;
        dest[1] = buttonMask;
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(2, 2), (ushort)Math.Clamp(x, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(4, 2), (ushort)Math.Clamp(y, 0, ushort.MaxValue));
    }

    private async Task PerformHandshakeAsync(WebSocket socket, RfbReader reader, CancellationToken ct)
    {
        var versionBuf = new byte[12];
        await reader.ReadExactAsync(versionBuf, ct).ConfigureAwait(false);
        var versionText = Encoding.ASCII.GetString(versionBuf);

        if (!versionText.StartsWith("RFB ", StringComparison.Ordinal) ||
            !int.TryParse(versionText.AsSpan(4, 3), out var major) ||
            !int.TryParse(versionText.AsSpan(8, 3), out var minor))
        {
            throw new RfbProtocolException($"无效的 RFB 协议版本头：{versionText.TrimEnd('\r', '\n')}", isFatal: true);
        }

        int effectiveMinor;
        if (major > 3 || (major == 3 && minor >= 8))
        {
            effectiveMinor = 8;
        }
        else if (major == 3 && minor >= 7)
        {
            effectiveMinor = 7;
        }
        else if (major == 3 && minor >= 3)
        {
            effectiveMinor = 3;
        }
        else
        {
            throw new RfbProtocolException($"不支持的 RFB 协议版本：{major}.{minor}", isFatal: true);
        }

        var clientVersion = Encoding.ASCII.GetBytes($"RFB 003.00{effectiveMinor}\n");
        await SendSerializedAsync(socket, clientVersion, ct).ConfigureAwait(false);

        if (effectiveMinor >= 7)
        {
            var count = await reader.ReadByteAsync(ct).ConfigureAwait(false);
            if (count == 0)
            {
                var reason = await reader.ReadReasonStringAsync(ct).ConfigureAwait(false);
                throw new RfbProtocolException($"VNC 服务端拒绝连接：{reason}", isFatal: true);
            }

            var types = new byte[count];
            await reader.ReadExactAsync(types, ct).ConfigureAwait(false);

            var hasNone = false;
            foreach (var t in types)
            {
                if (t == SecurityTypeNone) { hasNone = true; break; }
            }
            if (!hasNone)
            {
                var desc = FormatSecurityTypes(types);
                throw new RfbProtocolException($"VNC 服务端要求认证（不支持 SecurityType.None），当前提供：{desc}。", isFatal: true);
            }

            await SendSerializedAsync(socket, new[] { SecurityTypeNone }, ct).ConfigureAwait(false);

            if (effectiveMinor >= 8)
            {
                var secResult = await reader.ReadUInt32BEAsync(ct).ConfigureAwait(false);
                if (secResult != 0)
                {
                    var reason = await reader.ReadReasonStringAsync(ct).ConfigureAwait(false);
                    throw new RfbProtocolException($"VNC 安全握手失败：{reason}", isFatal: true);
                }
            }
        }
        else
        {
            // RFB 3.3：服务端直接下发 u32 securityType，且 None 之后无 SecurityResult
            var secType = await reader.ReadUInt32BEAsync(ct).ConfigureAwait(false);
            if (secType == SecurityTypeInvalid)
            {
                var reason = await reader.ReadReasonStringAsync(ct).ConfigureAwait(false);
                throw new RfbProtocolException($"VNC 服务端拒绝连接：{reason}", isFatal: true);
            }
            if (secType != SecurityTypeNone)
            {
                var label = DescribeSecurityType(secType);
                throw new RfbProtocolException($"VNC 服务端要求不支持的安全类型：{label}（仅支持无认证 SecurityType.None）。", isFatal: true);
            }
        }

        // ClientInit (shared = 1)
        await SendSerializedAsync(socket, new byte[] { 1 }, ct).ConfigureAwait(false);

        // ServerInit: u16 width, u16 height, 16-byte PixelFormat, u32 nameLen, name
        var initHeader = new byte[24];
        await reader.ReadExactAsync(initHeader, ct).ConfigureAwait(false);
        var width = BinaryPrimitives.ReadUInt16BigEndian(initHeader.AsSpan(0, 2));
        var height = BinaryPrimitives.ReadUInt16BigEndian(initHeader.AsSpan(2, 2));
        var nameLen = BinaryPrimitives.ReadUInt32BigEndian(initHeader.AsSpan(20, 4));

        ValidateDimensions(width, height);
        if (nameLen > MaxDesktopNameBytes)
        {
            throw new RfbProtocolException($"桌面名称长度异常：{nameLen}", isFatal: true);
        }

        var name = string.Empty;
        if (nameLen > 0)
        {
            var nameBytes = new byte[nameLen];
            await reader.ReadExactAsync(nameBytes, ct).ConfigureAwait(false);
            name = Encoding.UTF8.GetString(nameBytes);
        }

        AllocateWorkBuffer(width, height);
        lock (_frameLock)
        {
            _width = width;
            _height = height;
            _presentBuffer = new uint[width * height];
            Array.Fill(_presentBuffer, BackgroundPixel);
            _frameVersion = 0;
        }

        DesktopName = name;
        DesktopNameChanged?.Invoke(name);
    }

    private Task SendSetPixelFormatAsync(WebSocket socket, CancellationToken ct)
    {
        // 32bpp, depth 24, little-endian, true-color, R@16 G@8 B@0 -> 直接对齐 Bgra8888 [B, G, R, A]
        var msg = new byte[20];
        msg[0] = 0; // SetPixelFormat
        msg[4] = 32; // bits-per-pixel
        msg[5] = 24; // depth
        msg[6] = 0; // big-endian-flag (little-endian)
        msg[7] = 1; // true-color-flag
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), 255);  // red-max
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(10, 2), 255); // green-max
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(12, 2), 255); // blue-max
        msg[14] = 16; // red-shift
        msg[15] = 8;  // green-shift
        msg[16] = 0;  // blue-shift
        return SendSerializedAsync(socket, msg, ct);
    }

    private Task SendSetEncodingsAsync(WebSocket socket, CancellationToken ct)
    {
        var msg = new byte[4 + SupportedEncodings.Length * 4];
        msg[0] = 2; // SetEncodings
        msg[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)SupportedEncodings.Length);
        for (int i = 0; i < SupportedEncodings.Length; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4 + i * 4, 4), SupportedEncodings[i]);
        }
        return SendSerializedAsync(socket, msg, ct);
    }

    private Task SendFramebufferUpdateRequestAsync(
        WebSocket socket,
        bool incremental,
        ushort x,
        ushort y,
        ushort width,
        ushort height,
        CancellationToken ct)
    {
        var msg = new byte[10];
        msg[0] = 3; // FramebufferUpdateRequest
        msg[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), y);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(6, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), height);
        return SendSerializedAsync(socket, msg, ct);
    }

    private async Task ReceiveLoopAsync(WebSocket socket, RfbReader reader, CancellationToken ct)
    {
        var rectHeader = new byte[12];
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var msgType = await reader.ReadByteAsync(ct).ConfigureAwait(false);
            switch (msgType)
            {
                case 0: // FramebufferUpdate
                {
                    await reader.ReadByteAsync(ct).ConfigureAwait(false); // padding
                    var numRects = await reader.ReadUInt16BEAsync(ct).ConfigureAwait(false);
                    var needsFullUpdate = false;

                    ResetDirty();
                    for (int i = 0; i < numRects; i++)
                    {
                        await reader.ReadExactAsync(rectHeader, ct).ConfigureAwait(false);
                        var rx = BinaryPrimitives.ReadUInt16BigEndian(rectHeader.AsSpan(0, 2));
                        var ry = BinaryPrimitives.ReadUInt16BigEndian(rectHeader.AsSpan(2, 2));
                        var rw = BinaryPrimitives.ReadUInt16BigEndian(rectHeader.AsSpan(4, 2));
                        var rh = BinaryPrimitives.ReadUInt16BigEndian(rectHeader.AsSpan(6, 2));
                        var enc = BinaryPrimitives.ReadInt32BigEndian(rectHeader.AsSpan(8, 4));

                        if (enc == EncodingLastRect)
                        {
                            break;
                        }

                        switch (enc)
                        {
                            case EncodingDesktopSize:
                                ValidateDimensions(rw, rh);
                                AllocateWorkBuffer(rw, rh);
                                _sizeChanged = true;
                                _hasDirty = true;
                                needsFullUpdate = true;
                                break;
                            case EncodingRaw:
                                await DecodeRawRectAsync(reader, rx, ry, rw, rh, ct).ConfigureAwait(false);
                                break;
                            case EncodingCopyRect:
                                await DecodeCopyRectAsync(reader, rx, ry, rw, rh, ct).ConfigureAwait(false);
                                break;
                            case EncodingHextile:
                                await DecodeHextileRectAsync(reader, rx, ry, rw, rh, ct).ConfigureAwait(false);
                                break;
                            default:
                                throw new RfbProtocolException($"服务端返回未协商的 RFB 编码类型：{enc}", isFatal: true);
                        }
                    }

                    if (_hasDirty)
                    {
                        PublishFrame();
                        FrameUpdated?.Invoke();
                    }

                    await SendFramebufferUpdateRequestAsync(
                            socket,
                            incremental: !needsFullUpdate,
                            0,
                            0,
                            (ushort)_workWidth,
                            (ushort)_workHeight,
                            ct)
                        .ConfigureAwait(false);
                    break;
                }

                case 1: // SetColorMapEntries（真彩色模式下跳过）
                {
                    await reader.ReadByteAsync(ct).ConfigureAwait(false);
                    _ = await reader.ReadUInt16BEAsync(ct).ConfigureAwait(false);
                    var numColors = await reader.ReadUInt16BEAsync(ct).ConfigureAwait(false);
                    await reader.SkipAsync((long)numColors * 6, ct).ConfigureAwait(false);
                    break;
                }

                case 2: // Bell（忽略）
                    break;

                case 3: // ServerCutText（不做剪贴板同步，仅排空字节保证流对齐）
                {
                    await reader.SkipAsync(3, ct).ConfigureAwait(false);
                    var length = await reader.ReadUInt32BEAsync(ct).ConfigureAwait(false);
                    await reader.SkipAsync(length, ct).ConfigureAwait(false);
                    break;
                }

                default:
                    throw new RfbProtocolException($"未知的 RFB 服务端消息类型：{msgType}", isFatal: true);
            }
        }
    }

    private async Task DecodeRawRectAsync(RfbReader reader, int x, int y, int w, int h, CancellationToken ct)
    {
        if (w == 0 || h == 0) return;

        var rowByteLen = w * 4;
        var rowBuf = ArrayPool<byte>.Shared.Rent(rowByteLen);
        try
        {
            for (int row = 0; row < h; row++)
            {
                await reader.ReadExactAsync(rowBuf.AsMemory(0, rowByteLen), ct).ConfigureAwait(false);
                var dstY = y + row;
                if (dstY >= _workHeight || x >= _workWidth) continue;

                var copyW = Math.Min(w, _workWidth - x);
                var dstSpan = _workBuffer.AsSpan(dstY * _workWidth + x, copyW);
                WritePixelsToSpan(rowBuf.AsSpan(0, copyW * 4), dstSpan);
            }
            MarkDirty(x, y, w, h);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBuf);
        }
    }

    private async Task DecodeCopyRectAsync(RfbReader reader, int x, int y, int w, int h, CancellationToken ct)
    {
        var srcX = await reader.ReadUInt16BEAsync(ct).ConfigureAwait(false);
        var srcY = await reader.ReadUInt16BEAsync(ct).ConfigureAwait(false);
        if (w == 0 || h == 0) return;
        if (x >= _workWidth || y >= _workHeight || srcX >= _workWidth || srcY >= _workHeight) return;

        var copyW = Math.Min(w, Math.Min(_workWidth - x, _workWidth - srcX));
        var copyH = Math.Min(h, Math.Min(_workHeight - y, _workHeight - srcY));
        if (copyW <= 0 || copyH <= 0) return;

        // 垂直向下重叠拷贝时必须自底向上逐行复制；水平重叠由 Span.CopyTo (memmove) 安全处理。
        if (y > srcY)
        {
            for (int row = copyH - 1; row >= 0; row--)
            {
                var srcRow = _workBuffer.AsSpan((srcY + row) * _workWidth + srcX, copyW);
                var dstRow = _workBuffer.AsSpan((y + row) * _workWidth + x, copyW);
                srcRow.CopyTo(dstRow);
            }
        }
        else
        {
            for (int row = 0; row < copyH; row++)
            {
                var srcRow = _workBuffer.AsSpan((srcY + row) * _workWidth + srcX, copyW);
                var dstRow = _workBuffer.AsSpan((y + row) * _workWidth + x, copyW);
                srcRow.CopyTo(dstRow);
            }
        }

        MarkDirty(x, y, copyW, copyH);
    }

    private async Task DecodeHextileRectAsync(RfbReader reader, int x, int y, int w, int h, CancellationToken ct)
    {
        if (w == 0 || h == 0) return;

        var bg = 0xFF000000u;
        var fg = 0xFF000000u;
        var colorBuf = new byte[4];

        for (int ty = y; ty < y + h; ty += 16)
        {
            var th = Math.Min(16, y + h - ty);
            for (int tx = x; tx < x + w; tx += 16)
            {
                var tw = Math.Min(16, x + w - tx);
                var subenc = await reader.ReadByteAsync(ct).ConfigureAwait(false);

                if ((subenc & 0x01) != 0)
                {
                    // Raw 瓦片：忽略其余标志位，也不更新 bg/fg 状态
                    var rawBytes = tw * th * 4;
                    await reader.ReadExactAsync(_hextileRawBuf.AsMemory(0, rawBytes), ct).ConfigureAwait(false);

                    for (int row = 0; row < th; row++)
                    {
                        var dstY = ty + row;
                        if (dstY >= _workHeight || tx >= _workWidth) continue;
                        var copyW = Math.Min(tw, _workWidth - tx);
                        var dstSpan = _workBuffer.AsSpan(dstY * _workWidth + tx, copyW);
                        WritePixelsToSpan(_hextileRawBuf.AsSpan(row * tw * 4, copyW * 4), dstSpan);
                    }
                    continue;
                }

                if ((subenc & 0x02) != 0)
                {
                    await reader.ReadExactAsync(colorBuf, ct).ConfigureAwait(false);
                    bg = BinaryPrimitives.ReadUInt32LittleEndian(colorBuf) | 0xFF000000u;
                }

                FillWorkRect(tx, ty, tw, th, bg);

                if ((subenc & 0x04) != 0)
                {
                    await reader.ReadExactAsync(colorBuf, ct).ConfigureAwait(false);
                    fg = BinaryPrimitives.ReadUInt32LittleEndian(colorBuf) | 0xFF000000u;
                }

                if ((subenc & 0x08) == 0) continue;

                var numSubrects = await reader.ReadByteAsync(ct).ConfigureAwait(false);
                var coloured = (subenc & 0x10) != 0;
                var stride = coloured ? 6 : 2;
                var totalBytes = numSubrects * stride;
                await reader.ReadExactAsync(_hextileSubrectBuf.AsMemory(0, totalBytes), ct).ConfigureAwait(false);

                var offset = 0;
                for (int s = 0; s < numSubrects; s++)
                {
                    var color = fg;
                    if (coloured)
                    {
                        color = BinaryPrimitives.ReadUInt32LittleEndian(_hextileSubrectBuf.AsSpan(offset, 4)) | 0xFF000000u;
                        offset += 4;
                    }

                    var xy = _hextileSubrectBuf[offset];
                    var wh = _hextileSubrectBuf[offset + 1];
                    offset += 2;

                    var sx = (xy >> 4) & 0x0F;
                    var sy = xy & 0x0F;
                    var sw = ((wh >> 4) & 0x0F) + 1;
                    var sh = (wh & 0x0F) + 1;

                    // 裁剪至当前瓦片范围，防止异常子矩形越界覆盖相邻瓦片
                    var maxW = tw - sx;
                    var maxH = th - sy;
                    if (maxW <= 0 || maxH <= 0) continue;
                    FillWorkRect(tx + sx, ty + sy, Math.Min(sw, maxW), Math.Min(sh, maxH), color);
                }
            }
        }

        MarkDirty(x, y, w, h);
    }

    private void FillWorkRect(int x, int y, int w, int h, uint pixel)
    {
        if (w <= 0 || h <= 0 || x >= _workWidth || y >= _workHeight) return;
        var x0 = Math.Max(0, x);
        var y0 = Math.Max(0, y);
        var x1 = Math.Min(_workWidth, x + w);
        var y1 = Math.Min(_workHeight, y + h);
        var spanW = x1 - x0;
        if (spanW <= 0 || y1 <= y0) return;

        for (int row = y0; row < y1; row++)
        {
            _workBuffer.AsSpan(row * _workWidth + x0, spanW).Fill(pixel);
        }
    }

    private static void WritePixelsToSpan(ReadOnlySpan<byte> srcBytes, Span<uint> dstPixels)
    {
        if (BitConverter.IsLittleEndian)
        {
            var srcU32 = MemoryMarshal.Cast<byte, uint>(srcBytes);
            for (int i = 0; i < dstPixels.Length; i++)
            {
                dstPixels[i] = srcU32[i] | 0xFF000000u;
            }
        }
        else
        {
            for (int i = 0; i < dstPixels.Length; i++)
            {
                dstPixels[i] = BinaryPrimitives.ReadUInt32LittleEndian(srcBytes.Slice(i * 4, 4)) | 0xFF000000u;
            }
        }
    }

    private void AllocateWorkBuffer(int width, int height)
    {
        _workWidth = width;
        _workHeight = height;
        _workBuffer = new uint[width * height];
        Array.Fill(_workBuffer, BackgroundPixel);
    }

    private void ResetDirty()
    {
        _hasDirty = false;
        _sizeChanged = false;
        _dirtyX0 = int.MaxValue;
        _dirtyY0 = int.MaxValue;
        _dirtyX1 = 0;
        _dirtyY1 = 0;
    }

    private void MarkDirty(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0 || x >= _workWidth || y >= _workHeight) return;
        var x0 = Math.Max(0, x);
        var y0 = Math.Max(0, y);
        var x1 = Math.Min(_workWidth, x + w);
        var y1 = Math.Min(_workHeight, y + h);
        if (x1 <= x0 || y1 <= y0) return;

        _hasDirty = true;
        if (x0 < _dirtyX0) _dirtyX0 = x0;
        if (y0 < _dirtyY0) _dirtyY0 = y0;
        if (x1 > _dirtyX1) _dirtyX1 = x1;
        if (y1 > _dirtyY1) _dirtyY1 = y1;
    }

    private void PublishFrame()
    {
        lock (_frameLock)
        {
            if (_sizeChanged || _presentBuffer.Length != _workBuffer.Length)
            {
                _presentBuffer = new uint[_workBuffer.Length];
                _width = _workWidth;
                _height = _workHeight;
                _workBuffer.AsSpan().CopyTo(_presentBuffer);
            }
            else
            {
                var spanW = _dirtyX1 - _dirtyX0;
                for (int row = _dirtyY0; row < _dirtyY1; row++)
                {
                    var offset = row * _workWidth + _dirtyX0;
                    _workBuffer.AsSpan(offset, spanW).CopyTo(_presentBuffer.AsSpan(offset, spanW));
                }
            }

            _frameVersion++;
        }
    }

    private async Task SendSerializedAsync(WebSocket socket, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendBestEffortAsync(WebSocket socket, byte[] payload)
    {
        if (_disposed || socket.State != WebSocketState.Open) return;
        try
        {
            await SendSerializedAsync(socket, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 连接断开过程中的瞬时发送失败由接收循环统一上报
        }
    }

    private static void ValidateDimensions(int width, int height)
    {
        if (width is <= 0 or > MaxDimension || height is <= 0 or > MaxDimension)
        {
            throw new RfbProtocolException($"无效的远端桌面分辨率：{width}×{height}", isFatal: true);
        }
    }

    private static string FormatSecurityTypes(byte[] types)
    {
        var names = new string[types.Length];
        for (int i = 0; i < types.Length; i++)
        {
            names[i] = DescribeSecurityType(types[i]);
        }
        return string.Join("、", names);
    }

    private static string DescribeSecurityType(uint type) => type switch
    {
        0 => "Invalid(0)",
        1 => "None(1)",
        2 => "VNC 密码认证(2)",
        16 => "Tight(16)",
        18 => "TLS(18)",
        19 => "VeNCrypt(19)",
        _ => $"Unknown({type})"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sendLock.Dispose();
    }

    /// <summary>
    /// 基于 ArrayPool&lt;byte&gt; 的 WebSocket 二进制分片缓冲读取器，透明处理拆包/粘包。
    /// </summary>
    private sealed class RfbReader(WebSocket socket) : IDisposable
    {
        private readonly byte[] _scratch = new byte[8];
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        private int _offset;
        private int _count;
        private bool _disposed;

        public async ValueTask ReadExactAsync(Memory<byte> dest, CancellationToken ct)
        {
            while (!dest.IsEmpty)
            {
                if (_count > 0)
                {
                    var take = Math.Min(_count, dest.Length);
                    _buffer.AsSpan(_offset, take).CopyTo(dest.Span);
                    _offset += take;
                    _count -= take;
                    dest = dest[take..];
                    continue;
                }

                _offset = 0;
                if (dest.Length >= _buffer.Length)
                {
                    var direct = await socket.ReceiveAsync(dest, ct).ConfigureAwait(false);
                    if (direct.MessageType == WebSocketMessageType.Close)
                    {
                        throw new EndOfStreamException("VNC 服务端已关闭连接。");
                    }
                    if (direct.MessageType == WebSocketMessageType.Binary)
                    {
                        dest = dest[direct.Count..];
                    }
                    continue;
                }

                var result = await socket.ReceiveAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new EndOfStreamException("VNC 服务端已关闭连接。");
                }
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    _count = result.Count;
                }
            }
        }

        public async ValueTask<byte> ReadByteAsync(CancellationToken ct)
        {
            await ReadExactAsync(_scratch.AsMemory(0, 1), ct).ConfigureAwait(false);
            return _scratch[0];
        }

        public async ValueTask<ushort> ReadUInt16BEAsync(CancellationToken ct)
        {
            await ReadExactAsync(_scratch.AsMemory(0, 2), ct).ConfigureAwait(false);
            return BinaryPrimitives.ReadUInt16BigEndian(_scratch.AsSpan(0, 2));
        }

        public async ValueTask<uint> ReadUInt32BEAsync(CancellationToken ct)
        {
            await ReadExactAsync(_scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
            return BinaryPrimitives.ReadUInt32BigEndian(_scratch.AsSpan(0, 4));
        }

        public async ValueTask<string> ReadReasonStringAsync(CancellationToken ct)
        {
            var len = await ReadUInt32BEAsync(ct).ConfigureAwait(false);
            if (len == 0) return "未知原因";
            if (len > MaxDesktopNameBytes)
            {
                await SkipAsync(len, ct).ConfigureAwait(false);
                return "原因描述过长已忽略";
            }

            var bytes = new byte[len];
            await ReadExactAsync(bytes, ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        public async ValueTask SkipAsync(long count, CancellationToken ct)
        {
            if (count < 0 || count > MaxSkipBytes)
            {
                throw new RfbProtocolException($"待跳过数据长度异常：{count}", isFatal: true);
            }

            while (count > 0)
            {
                if (_count > 0)
                {
                    var take = (int)Math.Min(_count, count);
                    _offset += take;
                    _count -= take;
                    count -= take;
                    continue;
                }

                _offset = 0;
                var result = await socket.ReceiveAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new EndOfStreamException("VNC 服务端已关闭连接。");
                }
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    _count = result.Count;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }
}

/// <summary>
/// AwAUI 键盘事件到 X11 keysym 的纯 C# 映射表。
/// </summary>
internal static class RfbKeyMap
{
    public static bool TryMapKey(PhysicalKey physicalKey, string? key, KeyModifiers modifiers, out uint keysym)
    {
        // 1. 控制键、修饰键、功能键、方向键与小键盘优先按物理键映射，保证跨布局与组合键准确
        if (TryMapSpecialPhysicalKey(physicalKey, out keysym))
        {
            return true;
        }

        // 2. 若 Key 为单个可打印字符（含 ASCII / Latin-1 / Unicode），直接按 X11 规范编码
        if (!string.IsNullOrEmpty(key) && Rune.TryGetRuneAt(key, 0, out var rune) && rune.Utf16SequenceLength == key.Length)
        {
            var cp = (uint)rune.Value;
            if (cp is >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF)
            {
                keysym = cp;
                return true;
            }
            if (cp > 0xFF)
            {
                keysym = 0x01000000u | cp;
                return true;
            }
        }

        // 3. 回退到 US 物理键布局（解决 Ctrl+C / Ctrl+Alt+F2 等场景下 Key 为控制字符或空值）
        return TryMapUsPhysicalCharacter(physicalKey, (modifiers & KeyModifiers.Shift) != 0, out keysym);
    }

    private static bool TryMapSpecialPhysicalKey(PhysicalKey key, out uint keysym)
    {
        keysym = key switch
        {
            PhysicalKey.Enter => 0xFF0Du,
            PhysicalKey.Tab => 0xFF09u,
            PhysicalKey.Backspace => 0xFF08u,
            PhysicalKey.Escape => 0xFF1Bu,
            PhysicalKey.Delete => 0xFFFFu,
            PhysicalKey.Insert => 0xFF63u,
            PhysicalKey.Home => 0xFF50u,
            PhysicalKey.End => 0xFF57u,
            PhysicalKey.PageUp => 0xFF55u,
            PhysicalKey.PageDown => 0xFF56u,
            PhysicalKey.ArrowLeft => 0xFF51u,
            PhysicalKey.ArrowUp => 0xFF52u,
            PhysicalKey.ArrowRight => 0xFF53u,
            PhysicalKey.ArrowDown => 0xFF54u,
            PhysicalKey.ShiftLeft => 0xFFE1u,
            PhysicalKey.ShiftRight => 0xFFE2u,
            PhysicalKey.ControlLeft => 0xFFE3u,
            PhysicalKey.ControlRight => 0xFFE4u,
            PhysicalKey.CapsLock => 0xFFE5u,
            PhysicalKey.AltLeft => 0xFFE9u,
            PhysicalKey.AltRight => 0xFFEAu,
            PhysicalKey.MetaLeft => 0xFFEBu,
            PhysicalKey.MetaRight => 0xFFECu,
            PhysicalKey.ContextMenu => 0xFF67u,
            PhysicalKey.NumLock => 0xFF7Fu,
            PhysicalKey.ScrollLock => 0xFF14u,
            PhysicalKey.Pause => 0xFF13u,
            PhysicalKey.PrintScreen => 0xFF61u,
            PhysicalKey.F1 => 0xFFBEu,
            PhysicalKey.F2 => 0xFFBFu,
            PhysicalKey.F3 => 0xFFC0u,
            PhysicalKey.F4 => 0xFFC1u,
            PhysicalKey.F5 => 0xFFC2u,
            PhysicalKey.F6 => 0xFFC3u,
            PhysicalKey.F7 => 0xFFC4u,
            PhysicalKey.F8 => 0xFFC5u,
            PhysicalKey.F9 => 0xFFC6u,
            PhysicalKey.F10 => 0xFFC7u,
            PhysicalKey.F11 => 0xFFC8u,
            PhysicalKey.F12 => 0xFFC9u,
            PhysicalKey.F13 => 0xFFCAu,
            PhysicalKey.F14 => 0xFFCBu,
            PhysicalKey.F15 => 0xFFCCu,
            PhysicalKey.F16 => 0xFFCDu,
            PhysicalKey.F17 => 0xFFCEu,
            PhysicalKey.F18 => 0xFFCFu,
            PhysicalKey.F19 => 0xFFD0u,
            PhysicalKey.F20 => 0xFFD1u,
            PhysicalKey.F21 => 0xFFD2u,
            PhysicalKey.F22 => 0xFFD3u,
            PhysicalKey.F23 => 0xFFD4u,
            PhysicalKey.F24 => 0xFFD5u,
            PhysicalKey.Numpad0 => 0xFFB0u,
            PhysicalKey.Numpad1 => 0xFFB1u,
            PhysicalKey.Numpad2 => 0xFFB2u,
            PhysicalKey.Numpad3 => 0xFFB3u,
            PhysicalKey.Numpad4 => 0xFFB4u,
            PhysicalKey.Numpad5 => 0xFFB5u,
            PhysicalKey.Numpad6 => 0xFFB6u,
            PhysicalKey.Numpad7 => 0xFFB7u,
            PhysicalKey.Numpad8 => 0xFFB8u,
            PhysicalKey.Numpad9 => 0xFFB9u,
            PhysicalKey.NumpadMultiply => 0xFFAAu,
            PhysicalKey.NumpadAdd => 0xFFABu,
            PhysicalKey.NumpadComma => 0xFFACu,
            PhysicalKey.NumpadSubtract => 0xFFADu,
            PhysicalKey.NumpadDecimal => 0xFFAEu,
            PhysicalKey.NumpadDivide => 0xFFAFu,
            PhysicalKey.NumpadEnter => 0xFF8Du,
            PhysicalKey.NumpadEqual => 0xFFBDu,
            _ => 0u
        };
        return keysym != 0;
    }

    private static bool TryMapUsPhysicalCharacter(PhysicalKey key, bool shift, out uint keysym)
    {
        if (key is >= PhysicalKey.KeyA and <= PhysicalKey.KeyZ)
        {
            var offset = key - PhysicalKey.KeyA;
            keysym = (uint)((shift ? 'A' : 'a') + offset);
            return true;
        }

        keysym = key switch
        {
            PhysicalKey.Space => ' ',
            PhysicalKey.Digit0 => shift ? ')' : '0',
            PhysicalKey.Digit1 => shift ? '!' : '1',
            PhysicalKey.Digit2 => shift ? '@' : '2',
            PhysicalKey.Digit3 => shift ? '#' : '3',
            PhysicalKey.Digit4 => shift ? '$' : '4',
            PhysicalKey.Digit5 => shift ? '%' : '5',
            PhysicalKey.Digit6 => shift ? '^' : '6',
            PhysicalKey.Digit7 => shift ? '&' : '7',
            PhysicalKey.Digit8 => shift ? '*' : '8',
            PhysicalKey.Digit9 => shift ? '(' : '9',
            PhysicalKey.Minus => shift ? '_' : '-',
            PhysicalKey.Equal => shift ? '+' : '=',
            PhysicalKey.BracketLeft => shift ? '{' : '[',
            PhysicalKey.BracketRight => shift ? '}' : ']',
            PhysicalKey.Backslash => shift ? '|' : '\\',
            PhysicalKey.Semicolon => shift ? ':' : ';',
            PhysicalKey.Quote => shift ? '"' : '\'',
            PhysicalKey.Backquote => shift ? '~' : '`',
            PhysicalKey.Comma => shift ? '<' : ',',
            PhysicalKey.Period => shift ? '>' : '.',
            PhysicalKey.Slash => shift ? '?' : '/',
            _ => 0u
        };
        return keysym != 0;
    }
}
