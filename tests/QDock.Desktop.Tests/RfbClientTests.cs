using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.UI;
using QDock.Desktop;
using QDock.Desktop.Components;
using QDock.Desktop.Models;
using QDock.Desktop.Services;
using Xunit;

namespace QDock.Desktop.Tests;

public sealed class RfbClientTests
{
    private static readonly object InitLock = new();
    private static bool _controlsRegistered;

    private static void EnsureControlsRegistered()
    {
        lock (InitLock)
        {
            if (_controlsRegistered) return;
            var store = new WorkspaceStore(new BackendHostService());
            try
            {
                new QDockDesktopApplication(store).Initialize();
            }
            finally
            {
                store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            _controlsRegistered = true;
        }
    }

    private static uint Bgra(byte r, byte g, byte b) =>
        0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;

    private static byte[] BgraBytes(byte r, byte g, byte b, byte a = 0x00) => [b, g, r, a];

    private static byte[] BuildServerInit(ushort width, ushort height, string desktopName)
    {
        var nameBytes = Encoding.UTF8.GetBytes(desktopName);
        var buf = new byte[24 + nameBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), width);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), height);
        // server pixel format (arbitrary 32bpp placeholder)
        buf[4] = 32;
        buf[5] = 24;
        buf[6] = 0;
        buf[7] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 255);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 255);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 255);
        buf[14] = 16;
        buf[15] = 8;
        buf[16] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), (uint)nameBytes.Length);
        nameBytes.CopyTo(buf.AsSpan(24));
        return buf;
    }

    private static byte[] BuildRfb38Handshake(ushort width, ushort height, string desktopName)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        ms.WriteByte(1); // 1 security type
        ms.WriteByte(RfbClient.SecurityTypeNone);
        ms.Write(new byte[4]); // SecurityResult = 0 (OK)
        ms.Write(BuildServerInit(width, height, desktopName));
        return ms.ToArray();
    }

    private static void WriteRectHeader(Stream ms, ushort x, ushort y, ushort w, ushort h, int encoding)
    {
        Span<byte> hdr = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(0, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(2, 2), y);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(4, 2), w);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.Slice(6, 2), h);
        BinaryPrimitives.WriteInt32BigEndian(hdr.Slice(8, 4), encoding);
        ms.Write(hdr);
    }

    private static void WriteFramebufferUpdateHeader(Stream ms, ushort numRects)
    {
        ms.WriteByte(0); // FramebufferUpdate
        ms.WriteByte(0); // padding
        Span<byte> count = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(count, numRects);
        ms.Write(count);
    }

    private static async Task<byte[]> ReadSentStreamAsync(FakeWebSocket socket, int expectedMinBytes)
    {
        var all = new List<byte>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (all.Count < expectedMinBytes && DateTime.UtcNow < deadline)
        {
            while (socket.SentFrames.TryDequeue(out var frame))
            {
                all.AddRange(frame);
            }
            if (all.Count < expectedMinBytes)
            {
                await Task.Delay(5);
            }
        }
        return [.. all];
    }

    [Fact]
    public async Task Handshake_Rfb38_NoneSecurity_And_ServerInit_AcrossFragmentedChunks()
    {
        using var socket = new FakeWebSocket();
        // 拆成极碎的 1~3 字节分片，并在中间穿插 Text 帧以验证忽略逻辑
        var handshake = BuildRfb38Handshake(4, 3, "QDock Test VM");
        socket.EnqueueBinaryChunked(handshake, chunkSizes: [1, 2, 3, 1, 2, 5]);
        socket.EnqueueText("ignored");

        using var client = new RfbClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? observedName = null;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DesktopNameChanged += n => observedName = n;
        client.Connected += () => connected.TrySetResult();

        var runTask = client.RunOnSocketAsync(socket, cts.Token);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 12 (version) + 1 (secType) + 1 (clientInit) + 20 (SetPixelFormat) + 24 (SetEncodings) + 10 (FBUR) = 68 bytes
        var sent = await ReadSentStreamAsync(socket, 68);
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        Assert.Equal("QDock Test VM", observedName);
        Assert.Equal("QDock Test VM", client.DesktopName);
        Assert.Equal(4, client.FrameWidth);
        Assert.Equal(3, client.FrameHeight);

        Assert.Equal("RFB 003.008\n", Encoding.ASCII.GetString(sent, 0, 12));
        Assert.Equal(RfbClient.SecurityTypeNone, sent[12]);
        Assert.Equal(1, sent[13]); // shared = 1

        // SetPixelFormat: 32bpp, depth 24, LE, true-color, R@16 G@8 B@0
        Assert.Equal(0, sent[14]);
        Assert.Equal(32, sent[18]);
        Assert.Equal(24, sent[19]);
        Assert.Equal(0, sent[20]);
        Assert.Equal(1, sent[21]);
        Assert.Equal(255, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(22, 2)));
        Assert.Equal(255, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(24, 2)));
        Assert.Equal(255, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(26, 2)));
        Assert.Equal(16, sent[28]);
        Assert.Equal(8, sent[29]);
        Assert.Equal(0, sent[30]);

        // SetEncodings: 5 encodings
        Assert.Equal(2, sent[34]);
        Assert.Equal(5, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(36, 2)));
        int[] expectedEncs =
        [
            RfbClient.EncodingCopyRect,
            RfbClient.EncodingHextile,
            RfbClient.EncodingRaw,
            RfbClient.EncodingDesktopSize,
            RfbClient.EncodingLastRect
        ];
        for (int i = 0; i < expectedEncs.Length; i++)
        {
            Assert.Equal(expectedEncs[i], BinaryPrimitives.ReadInt32BigEndian(sent.AsSpan(38 + i * 4, 4)));
        }

        // Initial FramebufferUpdateRequest (non-incremental, 0, 0, 4, 3)
        Assert.Equal(3, sent[58]);
        Assert.Equal(0, sent[59]);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(60, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(62, 2)));
        Assert.Equal(4, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(64, 2)));
        Assert.Equal(3, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(66, 2)));
    }

    [Fact]
    public async Task Handshake_Rfb33_NoneSecurity_CompletesWithoutSecurityResult()
    {
        using var socket = new FakeWebSocket();
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("RFB 003.003\n"));
        Span<byte> sec = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(sec, RfbClient.SecurityTypeNone);
        ms.Write(sec);
        ms.Write(BuildServerInit(2, 2, "Legacy 3.3"));
        socket.EnqueueBinaryChunked(ms.ToArray(), chunkSizes: [4, 3, 2]);

        using var client = new RfbClient();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connected += () => connected.TrySetResult();
        var runTask = client.RunOnSocketAsync(socket, CancellationToken.None);

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var sent = await ReadSentStreamAsync(socket, 13);
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        Assert.Equal("RFB 003.003\n", Encoding.ASCII.GetString(sent, 0, 12));
        Assert.Equal(1, sent[12]); // ClientInit directly (no security type byte reply in 3.3)
        Assert.Equal("Legacy 3.3", client.DesktopName);
    }

    [Fact]
    public async Task Handshake_PasswordSecurity_ThrowsFatalProtocolException()
    {
        using var socket = new FakeWebSocket();
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("RFB 003.008\n"));
        ms.WriteByte(1);
        ms.WriteByte(RfbClient.SecurityTypeVncAuth);
        socket.EnqueueBinaryChunked(ms.ToArray(), chunkSizes: [5]);

        using var client = new RfbClient();
        var ex = await Assert.ThrowsAsync<RfbProtocolException>(() =>
            client.RunOnSocketAsync(socket, CancellationToken.None));

        Assert.True(ex.IsFatal);
        Assert.Contains("认证", ex.Message);
        Assert.Contains("SecurityType.None", ex.Message);
    }

    [Fact]
    public async Task Decode_Raw_SetsOpaqueBgra8888AndUpdatesBitmap()
    {
        using var socket = new FakeWebSocket();
        using var ms = new MemoryStream();
        ms.Write(BuildRfb38Handshake(2, 2, "raw-test"));
        WriteFramebufferUpdateHeader(ms, 1);
        WriteRectHeader(ms, 0, 0, 2, 2, RfbClient.EncodingRaw);
        // Server sends alpha byte = 0x00; client must force 0xFF and preserve B,G,R layout
        ms.Write(BgraBytes(0xFF, 0x00, 0x00, 0x00)); // red
        ms.Write(BgraBytes(0x00, 0xFF, 0x00, 0x00)); // green
        ms.Write(BgraBytes(0x00, 0x00, 0xFF, 0x00)); // blue
        ms.Write(BgraBytes(0x11, 0x22, 0x33, 0x00)); // custom
        socket.EnqueueBinaryChunked(ms.ToArray(), chunkSizes: [7, 3, 2, 1]);

        using var client = new RfbClient();
        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () => frameReady.TrySetResult();

        var runTask = client.RunOnSocketAsync(socket, CancellationToken.None);
        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        var (w, h, pixels) = client.CopyPixelBuffer();
        Assert.Equal(2, w);
        Assert.Equal(2, h);
        Assert.Equal(Bgra(0xFF, 0x00, 0x00), pixels[0]);
        Assert.Equal(Bgra(0x00, 0xFF, 0x00), pixels[1]);
        Assert.Equal(Bgra(0x00, 0x00, 0xFF), pixels[2]);
        Assert.Equal(Bgra(0x11, 0x22, 0x33), pixels[3]);

        // 验证复制到 AwAUI.Graphics.Bitmap (PixelFormat.Bgra8888) 的像素字节顺序与颜色完全一致
        Assert.True(client.TryCopyFrameToBitmap(null, 0, out var bitmap, out var version));
        Assert.NotNull(bitmap);
        Assert.Equal(1, version);
        using (bitmap)
        {
            Assert.Equal(PixelFormat.Bgra8888, bitmap.Format);
            var row0 = bitmap.GetRow(0);
            Assert.Equal([0x00, 0x00, 0xFF, 0xFF], row0.Slice(0, 4).ToArray()); // red in BGRA
            Assert.Equal([0x00, 0xFF, 0x00, 0xFF], row0.Slice(4, 4).ToArray()); // green in BGRA
            var row1 = bitmap.GetRow(1);
            Assert.Equal([0xFF, 0x00, 0x00, 0xFF], row1.Slice(0, 4).ToArray()); // blue in BGRA
            Assert.Equal([0x33, 0x22, 0x11, 0xFF], row1.Slice(4, 4).ToArray()); // custom in BGRA
        }
    }

    [Fact]
    public async Task Decode_CopyRect_HandlesOverlappingDownwardAndRightwardCopies()
    {
        using var socket = new FakeWebSocket();
        using var ms = new MemoryStream();
        ms.Write(BuildRfb38Handshake(4, 4, "copy-test"));
        WriteFramebufferUpdateHeader(ms, 3);

        // Rect 0: 2x2 raw block at (0, 0)
        WriteRectHeader(ms, 0, 0, 2, 2, RfbClient.EncodingRaw);
        ms.Write(BgraBytes(0xAA, 0, 0)); // (0,0)
        ms.Write(BgraBytes(0, 0xBB, 0)); // (1,0)
        ms.Write(BgraBytes(0, 0, 0xCC)); // (0,1)
        ms.Write(BgraBytes(0xDD, 0xDD, 0)); // (1,1)

        // Rect 1: CopyRect (0,0) -> (1,1) (overlapping downward & rightward)
        WriteRectHeader(ms, 1, 1, 2, 2, RfbClient.EncodingCopyRect);
        ms.Write([0, 0, 0, 0]); // srcX=0, srcY=0

        // Rect 2: CopyRect (1,1) -> (2,1) (horizontal rightward overlap on same row)
        WriteRectHeader(ms, 2, 1, 2, 1, RfbClient.EncodingCopyRect);
        ms.Write([0, 1, 0, 1]); // srcX=1, srcY=1

        socket.EnqueueBinaryChunked(ms.ToArray(), chunkSizes: [11]);

        using var client = new RfbClient();
        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () => frameReady.TrySetResult();

        var runTask = client.RunOnSocketAsync(socket, CancellationToken.None);
        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        var (_, _, px) = client.CopyPixelBuffer();
        // Original (0,0) intact
        Assert.Equal(Bgra(0xAA, 0, 0), px[0]);
        // Copied to (1,1) and then row shifted to (2,1)
        Assert.Equal(Bgra(0xAA, 0, 0), px[1 * 4 + 1]);
        Assert.Equal(Bgra(0xAA, 0, 0), px[1 * 4 + 2]);
        Assert.Equal(Bgra(0, 0xBB, 0), px[1 * 4 + 3]);
        Assert.Equal(Bgra(0, 0, 0xCC), px[2 * 4 + 1]);
        Assert.Equal(Bgra(0xDD, 0xDD, 0), px[2 * 4 + 2]);
    }

    [Fact]
    public async Task Decode_Hextile_HandlesBgFgSubrectsColouredRawAndStateCarryOver()
    {
        using var socket = new FakeWebSocket();
        using var ms = new MemoryStream();
        // 20x4 -> 2 tiles: tile0=(0,0,16,4), tile1=(16,0,4,4)
        ms.Write(BuildRfb38Handshake(20, 4, "hextile-test"));
        WriteFramebufferUpdateHeader(ms, 2);

        // Rect 0: Hextile covering (0,0,20,4)
        WriteRectHeader(ms, 0, 0, 20, 4, RfbClient.EncodingHextile);
        // Tile 0 (16x4): bg=red, fg=green, 1 monochrome subrect at (2,1) size 3x2
        ms.WriteByte(0x02 | 0x04 | 0x08);
        ms.Write(BgraBytes(0xFF, 0x00, 0x00)); // bg red
        ms.Write(BgraBytes(0x00, 0xFF, 0x00)); // fg green
        ms.WriteByte(1); // 1 subrect
        ms.WriteByte((2 << 4) | 1); // x=2, y=1
        ms.WriteByte((2 << 4) | 1); // w=3, h=2

        // Tile 1 (4x4): inherits bg=red, adds 1 coloured subrect (blue) at (1,1) size 2x2
        ms.WriteByte(0x08 | 0x10);
        ms.WriteByte(1);
        ms.Write(BgraBytes(0x00, 0x00, 0xFF)); // coloured blue
        ms.WriteByte((1 << 4) | 1); // x=1, y=1
        ms.WriteByte((1 << 4) | 1); // w=2, h=2

        // Rect 1: Hextile Raw tile (2x2 at 0,0) with extra flag bits set (must be ignored!)
        WriteRectHeader(ms, 0, 0, 2, 2, RfbClient.EncodingHextile);
        ms.WriteByte(0x01 | 0x02 | 0x08);
        ms.Write(BgraBytes(0x10, 0x20, 0x30));
        ms.Write(BgraBytes(0x40, 0x50, 0x60));
        ms.Write(BgraBytes(0x70, 0x80, 0x90));
        ms.Write(BgraBytes(0xAA, 0xBB, 0xCC));

        socket.EnqueueBinaryChunked(ms.ToArray(), chunkSizes: [5, 2, 1]);

        using var client = new RfbClient();
        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () => frameReady.TrySetResult();

        var runTask = client.RunOnSocketAsync(socket, CancellationToken.None);
        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        var (w, _, px) = client.CopyPixelBuffer();
        // Raw tile overlay at (0,0)-(1,1)
        Assert.Equal(Bgra(0x10, 0x20, 0x30), px[0]);
        Assert.Equal(Bgra(0xAA, 0xBB, 0xCC), px[1 * w + 1]);
        // Tile 0 bg (red) at (10,0) and fg (green) subrect at (2,1)-(4,2)
        Assert.Equal(Bgra(0xFF, 0x00, 0x00), px[10]);
        Assert.Equal(Bgra(0x00, 0xFF, 0x00), px[1 * w + 2]);
        Assert.Equal(Bgra(0x00, 0xFF, 0x00), px[2 * w + 4]);
        // Tile 1 inherited bg (red) at (16,0) and coloured subrect (blue) at (17,1)-(18,2)
        Assert.Equal(Bgra(0xFF, 0x00, 0x00), px[16]);
        Assert.Equal(Bgra(0x00, 0x00, 0xFF), px[1 * w + 17]);
        Assert.Equal(Bgra(0x00, 0x00, 0xFF), px[2 * w + 18]);
    }

    [Fact]
    public async Task Decode_DesktopSize_LastRect_And_ServerCutText_StaySynchronized()
    {
        using var socket = new FakeWebSocket();
        using var ms = new MemoryStream();
        ms.Write(BuildRfb38Handshake(4, 4, "resize-test"));

        // ServerCutText (must be drained and ignored)
        ms.Write([3, 0, 0, 0]);
        var cutText = Encoding.Latin1.GetBytes("hello clipboard");
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)cutText.Length);
        ms.Write(lenBytes);
        ms.Write(cutText);

        // FramebufferUpdate with numRects=5: DesktopSize(8x6) + LastRect (stops before remaining 3!)
        WriteFramebufferUpdateHeader(ms, 5);
        WriteRectHeader(ms, 0, 0, 8, 6, RfbClient.EncodingDesktopSize);
        WriteRectHeader(ms, 0, 0, 0, 0, RfbClient.EncodingLastRect);

        socket.EnqueueBinaryChunked(ms.ToArray(), chunkSizes: [9]);

        using var client = new RfbClient();
        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () => frameReady.TrySetResult();

        var runTask = client.RunOnSocketAsync(socket, CancellationToken.None);
        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 握手 68 字节 + 收到 DesktopSize 后的全量 FramebufferUpdateRequest (10 字节) = 78 字节
        var sent = await ReadSentStreamAsync(socket, 78);
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        Assert.Equal(8, client.FrameWidth);
        Assert.Equal(6, client.FrameHeight);
        // Second FBUR must be non-incremental (0) with new size 8x6
        Assert.Equal(3, sent[68]);
        Assert.Equal(0, sent[69]);
        Assert.Equal(8, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(74, 2)));
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(sent.AsSpan(76, 2)));
    }

    [Fact]
    public void VncSurface_ComputeFitRect_And_CoordinateMapping_Boundaries()
    {
        // 宽视口：左右黑边居中
        var wideFit = VncSurface.ComputeFitRect(new Rect(0, 0, 1200, 600), 800, 600);
        Assert.Equal(200f, wideFit.X, 2);
        Assert.Equal(0f, wideFit.Y, 2);
        Assert.Equal(800f, wideFit.Width, 2);
        Assert.Equal(600f, wideFit.Height, 2);

        // 窄视口：上下黑边居中
        var tallFit = VncSurface.ComputeFitRect(new Rect(0, 0, 800, 1000), 1600, 800);
        Assert.Equal(0f, tallFit.X, 2);
        Assert.Equal(300f, tallFit.Y, 2);
        Assert.Equal(800f, tallFit.Width, 2);
        Assert.Equal(400f, tallFit.Height, 2);

        // 黑边区域不触发未钳制点击，但拖拽钳制模式下映射到边缘
        Assert.False(VncSurface.TryMapToRemote(new Point(100, 300), wideFit, 800, 600, clamp: false, out _, out _));
        Assert.True(VncSurface.TryMapToRemote(new Point(100, 300), wideFit, 800, 600, clamp: true, out var cx, out var cy));
        Assert.Equal(0, cx);
        Assert.Equal(300, cy);

        // 边界像素映射
        Assert.True(VncSurface.TryMapToRemote(new Point(200, 0), wideFit, 800, 600, clamp: false, out var rx0, out var ry0));
        Assert.Equal((0, 0), (rx0, ry0));

        Assert.True(VncSurface.TryMapToRemote(new Point(1000, 600), wideFit, 800, 600, clamp: false, out var rx1, out var ry1));
        Assert.Equal((799, 599), (rx1, ry1));

        // 双向换算往返一致
        var local = VncSurface.MapToLocal(512, 237, tallFit, 1600, 800);
        Assert.True(VncSurface.TryMapToRemote(local, tallFit, 1600, 800, clamp: false, out var rrx, out var rry));
        Assert.Equal((512, 237), (rrx, rry));

        // RFB 鼠标掩码：中键=0x02、右键=0x04（与 AwAUI PointerButtons 枚举位序不同）
        Assert.Equal(RfbClient.ButtonLeft, VncSurface.ToRfbButtonMask(PointerButtons.Left));
        Assert.Equal(RfbClient.ButtonMiddle, VncSurface.ToRfbButtonMask(PointerButtons.Middle));
        Assert.Equal(RfbClient.ButtonRight, VncSurface.ToRfbButtonMask(PointerButtons.Right));
        Assert.Equal((byte)(RfbClient.ButtonLeft | RfbClient.ButtonRight), VncSurface.ToRfbButtonMask(PointerButtons.Left | PointerButtons.Right));
    }

    [Fact]
    public async Task KeyEvent_KeysymMapping_CtrlAltDel_And_StickyShiftRelease()
    {
        // 基础按键映射
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Enter, "Enter", KeyModifiers.None, out var sym));
        Assert.Equal(0xFF0Du, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Tab, "Tab", KeyModifiers.None, out sym));
        Assert.Equal(0xFF09u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Backspace, "Backspace", KeyModifiers.None, out sym));
        Assert.Equal(0xFF08u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Escape, "Escape", KeyModifiers.None, out sym));
        Assert.Equal(0xFF1Bu, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Delete, "Delete", KeyModifiers.None, out sym));
        Assert.Equal(0xFFFFu, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Insert, "Insert", KeyModifiers.None, out sym));
        Assert.Equal(0xFF63u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.ArrowLeft, "ArrowLeft", KeyModifiers.None, out sym));
        Assert.Equal(0xFF51u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Home, "Home", KeyModifiers.None, out sym));
        Assert.Equal(0xFF50u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.End, "End", KeyModifiers.None, out sym));
        Assert.Equal(0xFF57u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.PageUp, "PageUp", KeyModifiers.None, out sym));
        Assert.Equal(0xFF55u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.PageDown, "PageDown", KeyModifiers.None, out sym));
        Assert.Equal(0xFF56u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.F1, "F1", KeyModifiers.None, out sym));
        Assert.Equal(0xFFBEu, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.F12, "F12", KeyModifiers.None, out sym));
        Assert.Equal(0xFFC9u, sym);
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.MetaLeft, "Meta", KeyModifiers.None, out sym));
        Assert.Equal(0xFFEBu, sym);
        // Ctrl+C 控制字符回退到 US 物理键 'c'
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.KeyC, "\u0003", KeyModifiers.Control, out sym));
        Assert.Equal((uint)'c', sym);
        // Unicode 字符编码
        Assert.True(RfbKeyMap.TryMapKey(PhysicalKey.Unknown, "中", KeyModifiers.None, out sym));
        Assert.Equal(0x01004E2Du, sym);

        // Ctrl+Alt+Del 48 字节编码校验
        var cad = RfbClient.BuildCtrlAltDelPacket();
        Assert.Equal(48, cad.Length);
        (bool down, uint keysym)[] expected =
        [
            (true, RfbClient.KeysymControlL),
            (true, RfbClient.KeysymAltL),
            (true, RfbClient.KeysymDelete),
            (false, RfbClient.KeysymDelete),
            (false, RfbClient.KeysymAltL),
            (false, RfbClient.KeysymControlL)
        ];
        for (int i = 0; i < expected.Length; i++)
        {
            var span = cad.AsSpan(i * 8, 8);
            Assert.Equal(4, span[0]);
            Assert.Equal(expected[i].down ? 1 : 0, span[1]);
            Assert.Equal(expected[i].keysym, BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4)));
        }

        // Shift+A 按下后先松开 Shift 再松开 A：KeyUp 必须发送原先的 'A' (0x41) 而非 'a' (0x61)
        using var socket = new FakeWebSocket();
        socket.EnqueueBinaryChunked(BuildRfb38Handshake(4, 4, "keys-test"), chunkSizes: [64]);
        using var client = new RfbClient();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connected += () => connected.TrySetResult();
        var runTask = client.RunOnSocketAsync(socket, CancellationToken.None);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        _ = await ReadSentStreamAsync(socket, 68);

        client.SendKeyEvent(PhysicalKey.KeyA, "A", KeyModifiers.Shift, isDown: true);
        client.SendKeyEvent(PhysicalKey.KeyA, "a", KeyModifiers.None, isDown: false);

        var sentAfter = await ReadSentStreamAsync(socket, 16);
        socket.EnqueueClose();
        await Assert.ThrowsAsync<EndOfStreamException>(() => runTask);

        var downKey = sentAfter.AsSpan(0, 8);
        var upKey = sentAfter.AsSpan(8, 8);
        Assert.Equal(1, downKey[1]);
        Assert.Equal((uint)'A', BinaryPrimitives.ReadUInt32BigEndian(downKey.Slice(4, 4)));
        Assert.Equal(0, upKey[1]);
        Assert.Equal((uint)'A', BinaryPrimitives.ReadUInt32BigEndian(upKey.Slice(4, 4)));
    }

    [Fact]
    public async Task DesktopPanel_MountsInHeadlessHost_WithVncSurfaceAndNoWebView()
    {
        EnsureControlsRegistered();
        var platform = new HeadlessPlatform();
        var window = platform.CreateWindow(new WindowOptions { Title = "QDock Desktop Test", Size = new Size(1024, 720) });
        using var backend = new SoftwareRenderBackend();
        var textEngine = new TestTextEngine();
        var host = new UIHost(window, backend, textEngine);
        ArcTheme.Attach(host.Root);

        await using var store = new WorkspaceStore(new BackendHostService());
        using var session = new DesktopHostSession(store);
        store.Instances.Value =
        [
            new InstanceDto(
                "inst-desk-1",
                "arm64-desktop",
                "tpl-arm64-desktop",
                RuntimeMode.SystemModeDesktop,
                "arm64",
                InstanceStatus.Stopped,
                ContainerId: null,
                SshHostPort: null,
                VncHostPort: null,
                QmpHostPort: null,
                CpuCores: 2,
                MemoryMb: 2048,
                LastActiveAt: DateTimeOffset.UtcNow,
                LastError: null,
                CreatedAt: DateTimeOffset.UtcNow,
                ArtifactHostPath: Path.Combine("artifacts", "inst-desk-1"),
                Template: null)
        ];
        store.ActiveInstanceId.Value = "inst-desk-1";

        host.Root.Mount(new DesktopPanel { Store = store, Session = session });
        platform.RunFrame();

        var elements = new List<Element>();
        var components = new List<Component>();
        var visitedComponents = new HashSet<Component>();
        CollectTree(host.Root.RootElement, elements, visitedComponents, components);

        Assert.Contains(components, c => c is VncSurface);
        Assert.DoesNotContain(components, c => c.GetType().Name.Contains("WebView", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(elements, e => e.Tag.Contains("webview", StringComparison.OrdinalIgnoreCase));

        var surface = Assert.Single(elements.OfType<DrawingSurfaceElement>());
        Assert.True(surface.LastContentBox.Width > 500, $"Expected DrawingSurface width > 500, got {surface.LastContentBox.Width}");
        Assert.True(surface.LastContentBox.Height > 400, $"Expected DrawingSurface height > 400, got {surface.LastContentBox.Height}");

        var allText = host.Root.RootElement?.TextContent ?? string.Empty;
        Assert.Contains("创建快照", allText);
        Assert.Contains("重置差分盘", allText);
        Assert.Contains("Ctrl+Alt+Del", allText);
        Assert.Contains("重连桌面", allText);

        host.Root.Unmount();
    }

    [Fact]
    public void HeadlessInput_PointerPositionIsViewportRelative_And_WheelDownSignMatchesVncSurface()
    {
        EnsureControlsRegistered();
        var platform = new HeadlessPlatform();
        var window = platform.CreateWindow(new WindowOptions { Title = "Coord Test", Size = new Size(800, 600) });
        using var backend = new SoftwareRenderBackend();
        var host = new UIHost(window, backend, new TestTextEngine());

        Point? receivedPos = null;
        Rect? surfaceBounds = null;
        float? wheelDownDeltaY = null;

        host.Root.Mount(new Div
        {
            Style = "width: 800px; height: 600px; padding-left: 120px; padding-top: 80px; display: flex; flex-direction: column;",
            Children =
            [
                new DrawingSurface
                {
                    Style = "flex: 1; width: 100%; height: 100%; min-height: 0;",
                    Measure = ctx => new Size(
                        float.IsFinite(ctx.AvailableWidth) ? ctx.AvailableWidth : 0f,
                        float.IsFinite(ctx.AvailableHeight) ? ctx.AvailableHeight : 0f),
                    Draw = _ => { },
                    OnPointerDown = e =>
                    {
                        receivedPos = e.Position;
                        surfaceBounds = e.CurrentTarget?.GetBoundingClientRect();
                    },
                    OnWheel = e => wheelDownDeltaY = e.DeltaY
                }
            ]
        });
        platform.RunFrame();

        var hw = (HeadlessWindow)window;
        var rawDown = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            new Point(220, 180),
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.Zero,
            pressure: 1f,
            wheelDeltaX: 0f,
            wheelDeltaY: 0f,
            preciseWheel: false);
        hw.SendPointer(in rawDown);
        hw.WheelNotches(new Point(220, 180), down: 1f, right: 0f);

        Assert.NotNull(receivedPos);
        Assert.NotNull(surfaceBounds);
        Assert.Equal(220f, receivedPos.Value.X, 1);
        Assert.Equal(180f, receivedPos.Value.Y, 1);
        Assert.Equal(120f, surfaceBounds.Value.X, 1);
        Assert.Equal(80f, surfaceBounds.Value.Y, 1);
        Assert.NotNull(wheelDownDeltaY);
        Assert.True(wheelDownDeltaY.Value > 0f, $"Expected positive DeltaY when scrolling down, got {wheelDownDeltaY.Value}");

        host.Root.Unmount();
    }

    private static void CollectTree(Element? el, List<Element> elements, HashSet<Component> visited, List<Component> components)
    {
        if (el is null) return;
        elements.Add(el);
        if (el.Owner is { } owner && visited.Add(owner))
        {
            components.Add(owner);
        }
        foreach (var child in el.Children)
        {
            CollectTree(child, elements, visited, components);
        }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly record struct InboundFrame(WebSocketMessageType Type, byte[] Data);

        private readonly ConcurrentQueue<InboundFrame> _inbound = new();
        private readonly SemaphoreSlim _inboundSignal = new(0);
        private WebSocketState _state = WebSocketState.Open;

        public ConcurrentQueue<byte[]> SentFrames { get; } = new();

        public void EnqueueBinaryChunked(byte[] data, int[] chunkSizes)
        {
            var offset = 0;
            var idx = 0;
            while (offset < data.Length)
            {
                var size = Math.Min(chunkSizes[idx % chunkSizes.Length], data.Length - offset);
                _inbound.Enqueue(new InboundFrame(WebSocketMessageType.Binary, data.AsSpan(offset, size).ToArray()));
                _inboundSignal.Release();
                offset += size;
                idx++;
            }
        }

        public void EnqueueText(string text)
        {
            _inbound.Enqueue(new InboundFrame(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(text)));
            _inboundSignal.Release();
        }

        public void EnqueueClose()
        {
            _inbound.Enqueue(new InboundFrame(WebSocketMessageType.Close, []));
            _inboundSignal.Release();
        }

        public override WebSocketCloseStatus? CloseStatus => _state == WebSocketState.Closed ? WebSocketCloseStatus.NormalClosure : null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            while (true)
            {
                await _inboundSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!_inbound.TryDequeue(out var frame)) continue;

                if (frame.Type == WebSocketMessageType.Close)
                {
                    _state = WebSocketState.CloseReceived;
                    return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true);
                }

                if (frame.Data.Length > buffer.Length)
                {
                    frame.Data.AsSpan(0, buffer.Length).CopyTo(buffer.Span);
                    // Re-queue remainder at front? Tests always use buffers >= frame size.
                    throw new InvalidOperationException("FakeWebSocket frame exceeded receive buffer.");
                }

                frame.Data.CopyTo(buffer);
                return new ValueWebSocketReceiveResult(frame.Data.Length, frame.Type, endOfMessage: true);
            }
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentFrames.Enqueue(buffer.ToArray());
            return Task.CompletedTask;
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SentFrames.Enqueue(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override void Dispose()
        {
            _state = WebSocketState.Closed;
            _inboundSignal.Dispose();
        }
    }
}
