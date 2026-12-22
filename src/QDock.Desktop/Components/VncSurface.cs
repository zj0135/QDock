using System;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using QDock.Desktop.Services;

namespace QDock.Desktop.Components;

/// <summary>
/// 基于 AwAUI.UI.DrawingSurface 的纯 C# VNC 视口组件。
/// 按远端分辨率等比缩放居中绘制，无原生 WebView 空域穿模问题；
/// 切离桌面标签页时仅卸载视图并释放本地 Bitmap，不中断 DesktopHostSession。
/// </summary>
public sealed class VncSurface : Component
{
    private static readonly Color BackdropColor = Color.FromRgb(2, 6, 23); // #020617

    private readonly Ref<Element> _surfaceRef = new();
    private Bitmap? _bitmap;
    private long _lastBitmapVersion;
    private Rect _lastContentBox = Rect.Empty;
    private Rect _lastRenderRect = Rect.Empty;
    private int _remoteWidth;
    private int _remoteHeight;
    private long? _capturedPointerId;
    private byte _buttonMask;
    private DesktopHostSession? _subscribedSession;

    public DesktopHostSession Session { get; set; } = null!;

    protected override void OnMount()
    {
        Subscribe(Session);
        InvalidateSurface();
    }

    protected override void OnUnmount()
    {
        Unsubscribe();
        Session?.ReleaseAllInput();
        _capturedPointerId = null;
        _buttonMask = 0;
        _bitmap?.Dispose();
        _bitmap = null;
        _lastBitmapVersion = 0;
    }

    protected override Node Build()
    {
        if (!ReferenceEquals(_subscribedSession, Session))
        {
            Unsubscribe();
            Subscribe(Session);
        }

        return new DrawingSurface
        {
            Ref = _surfaceRef,
            TabIndex = 0,
            Class = "min-h-0 flex-1 h-full w-full outline-none select-none cursor-default",
            Style = "flex: 1; width: 100%; height: 100%; min-height: 0;",
            ClipToBounds = true,
            AlwaysRepaint = false,
            Measure = OnMeasure,
            Draw = OnDraw,
            OnContentBoxChanged = OnContentBoxChanged,
            OnPointerDown = HandlePointerDown,
            OnPointerMove = HandlePointerMove,
            OnPointerUp = HandlePointerUp,
            OnPointerCancel = HandlePointerCancel,
            OnWheel = HandleWheel,
            OnKeyDown = HandleKeyDown,
            OnKeyUp = HandleKeyUp,
            OnBlur = HandleBlur
        };
    }

    private void Subscribe(DesktopHostSession session)
    {
        _subscribedSession = session;
        session.FrameUpdated += OnSessionFrameUpdated;
        session.FocusRequested += OnFocusRequested;
    }

    private void Unsubscribe()
    {
        if (_subscribedSession is null) return;
        _subscribedSession.FrameUpdated -= OnSessionFrameUpdated;
        _subscribedSession.FocusRequested -= OnFocusRequested;
        _subscribedSession = null;
    }

    private void OnSessionFrameUpdated() => InvalidateSurface();

    private void OnFocusRequested() => _surfaceRef.Current?.Focus();

    private void InvalidateSurface() => (_surfaceRef.Current as DrawingSurfaceElement)?.InvalidatePaint();

    private static Size OnMeasure(DrawingSurfaceMeasureContext ctx)
    {
        var w = float.IsFinite(ctx.AvailableWidth) ? Math.Max(0f, ctx.AvailableWidth) : 0f;
        var h = float.IsFinite(ctx.AvailableHeight) ? Math.Max(0f, ctx.AvailableHeight) : 0f;
        return new Size(w, h);
    }

    private void OnContentBoxChanged(Rect contentBox, float scale)
    {
        _lastContentBox = contentBox;
        UpdateRenderRect();
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        // DrawingContext 由框架托管，严禁调用 Finish() / Reset() / Dispose()
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        _lastContentBox = box;

        dc.FillRect(box, BackdropColor);

        var client = Session.Client;
        if (client is null)
        {
            _lastRenderRect = Rect.Empty;
            _remoteWidth = 0;
            _remoteHeight = 0;
            return;
        }

        if (client.TryCopyFrameToBitmap(_bitmap, _lastBitmapVersion, out var updated, out var newVersion))
        {
            if (_bitmap is not null && !ReferenceEquals(_bitmap, updated))
            {
                _bitmap.Dispose();
            }
            _bitmap = updated;
            _lastBitmapVersion = newVersion;
        }

        if (_bitmap is null || _bitmap.IsDisposed || _bitmap.Width <= 0 || _bitmap.Height <= 0)
        {
            _lastRenderRect = Rect.Empty;
            _remoteWidth = 0;
            _remoteHeight = 0;
            return;
        }

        _remoteWidth = _bitmap.Width;
        _remoteHeight = _bitmap.Height;
        _lastRenderRect = ComputeFitRect(box, _remoteWidth, _remoteHeight);
        if (_lastRenderRect.IsEmpty) return;

        var srcRect = new Rect(0, 0, _remoteWidth, _remoteHeight);
        var isOneToOne = MathF.Abs(_lastRenderRect.Width - _remoteWidth) < 0.5f &&
                         MathF.Abs(_lastRenderRect.Height - _remoteHeight) < 0.5f;
        dc.DrawImage(
            _bitmap,
            srcRect,
            _lastRenderRect,
            isOneToOne ? ImageSampling.Nearest : ImageSampling.Linear,
            1f);
    }

    private void UpdateRenderRect()
    {
        if (_remoteWidth > 0 && _remoteHeight > 0 && !_lastContentBox.IsEmpty)
        {
            _lastRenderRect = ComputeFitRect(_lastContentBox, _remoteWidth, _remoteHeight);
        }
        else
        {
            _lastRenderRect = Rect.Empty;
        }
    }

    private void HandlePointerDown(PointerEvent e)
    {
        e.CurrentTarget?.Focus();
        if (Session.IsViewOnly) return;

        var local = ToLocalPoint(e);
        if (!TryMapToRemote(local, _lastRenderRect, _remoteWidth, _remoteHeight, clamp: false, out var rx, out var ry))
        {
            return;
        }

        _buttonMask = ToRfbButtonMask(e.Buttons | e.Button);
        _capturedPointerId = e.PointerId;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        Session.SendPointerEvent(rx, ry, _buttonMask);
        e.PreventDefault();
    }

    private void HandlePointerMove(PointerEvent e)
    {
        if (Session.IsViewOnly) return;

        var dragging = _buttonMask != 0 || _capturedPointerId == e.PointerId;
        var local = ToLocalPoint(e);
        if (!TryMapToRemote(local, _lastRenderRect, _remoteWidth, _remoteHeight, clamp: dragging, out var rx, out var ry))
        {
            return;
        }

        var nextButtons = ToRfbButtonMask(e.Buttons);
        _buttonMask = nextButtons;
        Session.SendPointerEvent(rx, ry, nextButtons);
    }

    private void HandlePointerUp(PointerEvent e)
    {
        if (_capturedPointerId == e.PointerId)
        {
            e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
            _capturedPointerId = null;
        }

        if (Session.IsViewOnly)
        {
            _buttonMask = 0;
            return;
        }

        var local = ToLocalPoint(e);
        var nextButtons = ToRfbButtonMask(e.Buttons & ~e.Button);
        _buttonMask = nextButtons;
        if (TryMapToRemote(local, _lastRenderRect, _remoteWidth, _remoteHeight, clamp: true, out var rx, out var ry))
        {
            Session.SendPointerEvent(rx, ry, nextButtons);
        }
        e.PreventDefault();
    }

    private void HandlePointerCancel(PointerEvent e)
    {
        if (_capturedPointerId == e.PointerId)
        {
            e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
            _capturedPointerId = null;
        }
        _buttonMask = 0;
        Session.ReleaseAllInput();
    }

    private void HandleWheel(WheelEvent e)
    {
        if (Session.IsViewOnly) return;

        var local = ToLocalPoint(e);
        if (!TryMapToRemote(local, _lastRenderRect, _remoteWidth, _remoteHeight, clamp: false, out var rx, out var ry))
        {
            return;
        }

        byte wheelMask = 0;
        if (e.DeltaY < 0) wheelMask |= RfbClient.ButtonWheelUp;
        else if (e.DeltaY > 0) wheelMask |= RfbClient.ButtonWheelDown;
        if (e.DeltaX < 0) wheelMask |= RfbClient.ButtonWheelLeft;
        else if (e.DeltaX > 0) wheelMask |= RfbClient.ButtonWheelRight;

        if (wheelMask != 0)
        {
            Session.SendWheelEvent(rx, ry, wheelMask);
            e.PreventDefault();
        }
    }

    private void HandleKeyDown(KeyEvent e)
    {
        if (Session.IsViewOnly || e.IsComposing) return;
        Session.SendKeyEvent(e.PhysicalKey, e.Key, e.Modifiers, isDown: true);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void HandleKeyUp(KeyEvent e)
    {
        if (Session.IsViewOnly) return;
        Session.SendKeyEvent(e.PhysicalKey, e.Key, e.Modifiers, isDown: false);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void HandleBlur(FocusEvent e)
    {
        _capturedPointerId = null;
        _buttonMask = 0;
        Session.ReleaseAllInput();
    }

    private static Point ToLocalPoint(PointerEvent e)
    {
        if (e.CurrentTarget is { } el)
        {
            var rect = el.GetBoundingClientRect();
            return new Point(e.Position.X - rect.X, e.Position.Y - rect.Y);
        }
        return e.Position;
    }

    private static Point ToLocalPoint(WheelEvent e)
    {
        if (e.CurrentTarget is { } el)
        {
            var rect = el.GetBoundingClientRect();
            return new Point(e.Position.X - rect.X, e.Position.Y - rect.Y);
        }
        return e.Position;
    }

    public static byte ToRfbButtonMask(PointerButtons buttons)
    {
        byte mask = 0;
        if ((buttons & PointerButtons.Left) != 0) mask |= RfbClient.ButtonLeft;
        if ((buttons & PointerButtons.Middle) != 0) mask |= RfbClient.ButtonMiddle;
        if ((buttons & PointerButtons.Right) != 0) mask |= RfbClient.ButtonRight;
        return mask;
    }

    /// <summary>
    /// 计算远端分辨率在视口内等比缩放并居中后的绘制矩形。
    /// </summary>
    public static Rect ComputeFitRect(Rect viewport, int remoteWidth, int remoteHeight)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0 || remoteWidth <= 0 || remoteHeight <= 0)
        {
            return Rect.Empty;
        }

        var scale = MathF.Min(viewport.Width / remoteWidth, viewport.Height / remoteHeight);
        var drawW = remoteWidth * scale;
        var drawH = remoteHeight * scale;
        var x = viewport.X + (viewport.Width - drawW) * 0.5f;
        var y = viewport.Y + (viewport.Height - drawH) * 0.5f;
        return new Rect(x, y, drawW, drawH);
    }

    /// <summary>
    /// 将视口局部坐标换算为远端帧缓冲像素坐标。
    /// </summary>
    public static bool TryMapToRemote(
        Point localPoint,
        Rect renderRect,
        int remoteWidth,
        int remoteHeight,
        bool clamp,
        out int remoteX,
        out int remoteY)
    {
        if (renderRect.Width <= 0 || renderRect.Height <= 0 || remoteWidth <= 0 || remoteHeight <= 0)
        {
            remoteX = 0;
            remoteY = 0;
            return false;
        }

        if (!clamp &&
            (localPoint.X < renderRect.X || localPoint.X > renderRect.Right ||
             localPoint.Y < renderRect.Y || localPoint.Y > renderRect.Bottom))
        {
            remoteX = 0;
            remoteY = 0;
            return false;
        }

        var nx = (localPoint.X - renderRect.X) / renderRect.Width;
        var ny = (localPoint.Y - renderRect.Y) / renderRect.Height;
        remoteX = Math.Clamp((int)MathF.Floor(nx * remoteWidth), 0, remoteWidth - 1);
        remoteY = Math.Clamp((int)MathF.Floor(ny * remoteHeight), 0, remoteHeight - 1);
        return true;
    }

    /// <summary>
    /// 将远端帧缓冲像素坐标换算为视口局部坐标（像素中心）。
    /// </summary>
    public static Point MapToLocal(
        int remoteX,
        int remoteY,
        Rect renderRect,
        int remoteWidth,
        int remoteHeight)
    {
        if (renderRect.Width <= 0 || renderRect.Height <= 0 || remoteWidth <= 0 || remoteHeight <= 0)
        {
            return Point.Zero;
        }

        var clampedX = Math.Clamp(remoteX, 0, remoteWidth - 1);
        var clampedY = Math.Clamp(remoteY, 0, remoteHeight - 1);
        var lx = renderRect.X + (clampedX + 0.5f) / remoteWidth * renderRect.Width;
        var ly = renderRect.Y + (clampedY + 0.5f) / remoteHeight * renderRect.Height;
        return new Point(lx, ly);
    }
}
