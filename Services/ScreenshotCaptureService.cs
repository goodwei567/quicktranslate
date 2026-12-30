using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace QuickTranslate.Services;

public sealed record ScreenshotCaptureResult(
    byte[] PngBytes,
    int Width,
    int Height,
    PointInt32 AnchorPoint);

public sealed class ScreenshotCaptureService
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;
    private const uint WsPopup = 0x80000000;
    private const uint WsExTopMost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;
    private const uint SwpShowWindow = 0x0040;
    private const int SwShow = 5;
    private const uint DwmwaTransitionsForceDisabled = 3;

    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmClose = 0x0010;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmSetCursor = 0x0020;
    private const uint WmKeyDown = 0x0100;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmCaptureChanged = 0x0215;

    private const int VkEscape = 0x1B;
    private const int IdcCross = 32515;
    private const int NullBrush = 5;
    private const int PsSolid = 0;
    private const int Transparent = 1;
    private const uint DtCenter = 0x0001;
    private const uint DtVCenter = 0x0004;
    private const uint DtSingleLine = 0x0020;
    private const uint DtCalcRect = 0x0400;
    private const uint DtNoPrefix = 0x0800;
    private const uint MonitorDefaultToNearest = 2;
    private const int MinSelectionSize = 6;

    private static readonly IntPtr HwndTopMost = new(-1);
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    public async Task<ScreenshotCaptureResult?> CaptureRegionAsync(CancellationToken cancellationToken = default)
    {
        if (!await _captureGate.WaitAsync(0, cancellationToken))
        {
            throw new InvalidOperationException("正在进行截图框选，请先完成或按 Esc 取消。");
        }

        try
        {
            var rawCapture = await RunOverlayOnDedicatedThreadAsync(cancellationToken);
            if (rawCapture is null)
            {
                return null;
            }

            var pngBytes = await EncodePngAsync(rawCapture.BgraPixels, rawCapture.Width, rawCapture.Height, cancellationToken);
            return new ScreenshotCaptureResult(pngBytes, rawCapture.Width, rawCapture.Height, rawCapture.AnchorPoint);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private static Task<RawRegionCapture?> RunOverlayOnDedicatedThreadAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<RawRegionCapture?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var result = ShowOverlayAndCapture(cancellationToken);
                completion.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "QuickTranslate.ScreenshotOverlay"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static RawRegionCapture? ShowOverlayAndCapture(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = GetSystemMetrics(SmCxVirtualScreen);
        var vh = GetSystemMetrics(SmCyVirtualScreen);
        if (vw <= 0 || vh <= 0)
        {
            throw new InvalidOperationException("无法读取屏幕尺寸，请重试。");
        }

        _ = GetCursorPos(out var initialCursor);
        var hintMonitorBounds = GetMonitorBoundsInOverlay(initialCursor, vx, vy, vw, vh);
        var hintScale = GetMonitorScale(initialCursor);

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("无法读取屏幕画面，请重试。");
        }

        var originalDc = IntPtr.Zero;
        var originalBitmap = IntPtr.Zero;
        var oldOriginal = IntPtr.Zero;
        var dimmedDc = IntPtr.Zero;
        var dimmedBitmap = IntPtr.Zero;
        var oldDimmed = IntPtr.Zero;
        var shadeDc = IntPtr.Zero;
        var shadeBitmap = IntPtr.Zero;
        var oldShade = IntPtr.Zero;
        var backbufferDc = IntPtr.Zero;
        var backbufferBitmap = IntPtr.Zero;
        var oldBackbuffer = IntPtr.Zero;
        var borderPen = IntPtr.Zero;
        var badgeBorderPen = IntPtr.Zero;
        var badgeBrush = IntPtr.Zero;
        var uiFont = IntPtr.Zero;
        var classRegistered = false;
        var className = $"QuickTranslate.ScreenshotOverlay.{Guid.NewGuid():N}";
        var moduleHandle = GetModuleHandleW(null);
        IntPtr originalBits;

        try
        {
            originalDc = CreateCompatibleDC(screenDc);
            originalBitmap = CreateTopDownDib(screenDc, vw, vh, out originalBits);
            if (originalDc == IntPtr.Zero || originalBitmap == IntPtr.Zero || originalBits == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法创建屏幕截图缓冲区。");
            }
            oldOriginal = SelectObject(originalDc, originalBitmap);
            if (!BitBlt(originalDc, 0, 0, vw, vh, screenDc, vx, vy, SrcCopy | CaptureBlt))
            {
                throw new InvalidOperationException("无法截取当前屏幕画面。");
            }

            backbufferDc = CreateCompatibleDC(screenDc);
            backbufferBitmap = CreateCompatibleBitmap(screenDc, vw, vh);
            if (backbufferDc == IntPtr.Zero || backbufferBitmap == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法初始化截图绘制缓冲区。");
            }
            oldBackbuffer = SelectObject(backbufferDc, backbufferBitmap);

            dimmedDc = CreateCompatibleDC(screenDc);
            dimmedBitmap = CreateCompatibleBitmap(screenDc, vw, vh);
            if (dimmedDc == IntPtr.Zero || dimmedBitmap == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法初始化截图遮罩缓冲区。");
            }
            oldDimmed = SelectObject(dimmedDc, dimmedBitmap);
            BitBlt(dimmedDc, 0, 0, vw, vh, originalDc, 0, 0, SrcCopy);

            // Dim directly in GDI with a 1x1 black source to avoid allocating full-screen managed LOH buffers.
            shadeDc = CreateCompatibleDC(screenDc);
            shadeBitmap = CreateTopDownDib(screenDc, 1, 1, out var shadeBits);
            if (shadeDc != IntPtr.Zero && shadeBitmap != IntPtr.Zero && shadeBits != IntPtr.Zero)
            {
                Marshal.WriteInt32(shadeBits, 0);
                oldShade = SelectObject(shadeDc, shadeBitmap);
                var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 128, AlphaFormat = 0 };
                _ = GdiAlphaBlend(dimmedDc, 0, 0, vw, vh, shadeDc, 0, 0, 1, 1, blend);
                SelectObject(shadeDc, oldShade);
                oldShade = IntPtr.Zero;
            }
            if (shadeBitmap != IntPtr.Zero)
            {
                DeleteObject(shadeBitmap);
                shadeBitmap = IntPtr.Zero;
            }
            if (shadeDc != IntPtr.Zero)
            {
                DeleteDC(shadeDc);
                shadeDc = IntPtr.Zero;
            }

            ReleaseDC(IntPtr.Zero, screenDc);
            screenDc = IntPtr.Zero;

            // Crisp blue border (#4DA3FF in BGR) matching QuickTranslate's accent across light and dark screens.
            borderPen = CreatePen(PsSolid, Math.Max(2, (int)Math.Round(2 * hintScale)), 0x00FFA34D);
            badgeBorderPen = CreatePen(PsSolid, 1, 0x0052525B);
            badgeBrush = CreateSolidBrush(0x001B1818);
            var fontHeight = -(int)Math.Round(13 * hintScale);
            uiFont = CreateFontW(fontHeight, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            var crossCursor = LoadCursorW(IntPtr.Zero, new IntPtr(IdcCross));
            var nullBrush = GetStockObject(NullBrush);

            var isDragging = false;
            var hasSelection = false;
            var startX = 0;
            var startY = 0;
            var currentX = 0;
            var currentY = 0;
            NativeRect selectedRect = default;

            (int X, int Y) GetOverlayCursor()
            {
                _ = GetCursorPos(out var point);
                return (Math.Clamp(point.X - vx, 0, vw), Math.Clamp(point.Y - vy, 0, vh));
            }

            void DrawPill(IntPtr dc, string text, int x, int y, int padX, int padY)
            {
                var oldFont = uiFont != IntPtr.Zero ? SelectObject(dc, uiFont) : IntPtr.Zero;
                var measure = new NativeRect();
                DrawTextW(dc, text, text.Length, ref measure, DtCalcRect | DtSingleLine | DtNoPrefix);
                var pillWidth = (measure.Right - measure.Left) + padX * 2;
                var pillHeight = (measure.Bottom - measure.Top) + padY * 2;
                var pillLeft = Math.Clamp(x, 0, Math.Max(0, vw - pillWidth));
                var pillTop = Math.Clamp(y, 0, Math.Max(0, vh - pillHeight));
                var pillRect = new NativeRect
                {
                    Left = pillLeft,
                    Top = pillTop,
                    Right = pillLeft + pillWidth,
                    Bottom = pillTop + pillHeight
                };

                var oldBrush = SelectObject(dc, badgeBrush);
                var oldPen = SelectObject(dc, badgeBorderPen);
                var radius = Math.Max(8, (int)Math.Round(10 * hintScale));
                RoundRect(dc, pillRect.Left, pillRect.Top, pillRect.Right, pillRect.Bottom, radius, radius);
                SelectObject(dc, oldPen);
                SelectObject(dc, oldBrush);

                SetBkMode(dc, Transparent);
                SetTextColor(dc, 0x00FFFFFF);
                DrawTextW(dc, text, text.Length, ref pillRect, DtCenter | DtVCenter | DtSingleLine | DtNoPrefix);
                if (oldFont != IntPtr.Zero)
                {
                    SelectObject(dc, oldFont);
                }
            }

            IntPtr WindowProc(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam)
            {
                switch (msg)
                {
                    case WmEraseBkgnd:
                        return new IntPtr(1);

                    case WmSetCursor:
                        if (crossCursor != IntPtr.Zero)
                        {
                            SetCursor(crossCursor);
                            return new IntPtr(1);
                        }
                        break;

                    case WmLButtonDown:
                        (startX, startY) = GetOverlayCursor();
                        currentX = startX;
                        currentY = startY;
                        isDragging = true;
                        SetCapture(hwnd);
                        InvalidateRect(hwnd, IntPtr.Zero, false);
                        return IntPtr.Zero;

                    case WmMouseMove:
                        if (isDragging)
                        {
                            (currentX, currentY) = GetOverlayCursor();
                            InvalidateRect(hwnd, IntPtr.Zero, false);
                        }
                        return IntPtr.Zero;

                    case WmLButtonUp:
                        if (isDragging)
                        {
                            isDragging = false;
                            ReleaseCapture();
                            (currentX, currentY) = GetOverlayCursor();
                            var left = Math.Min(startX, currentX);
                            var top = Math.Min(startY, currentY);
                            var right = Math.Max(startX, currentX);
                            var bottom = Math.Max(startY, currentY);
                            if (right - left >= MinSelectionSize && bottom - top >= MinSelectionSize)
                            {
                                selectedRect = new NativeRect { Left = left, Top = top, Right = right, Bottom = bottom };
                                hasSelection = true;
                                DestroyWindow(hwnd);
                            }
                            else
                            {
                                InvalidateRect(hwnd, IntPtr.Zero, false);
                            }
                        }
                        return IntPtr.Zero;

                    case WmRButtonUp:
                        if (isDragging)
                        {
                            isDragging = false;
                            ReleaseCapture();
                        }
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;

                    case WmCaptureChanged:
                        if (isDragging)
                        {
                            isDragging = false;
                            InvalidateRect(hwnd, IntPtr.Zero, false);
                        }
                        return IntPtr.Zero;

                    case WmKeyDown:
                        if (wParam.ToUInt64() == VkEscape)
                        {
                            if (isDragging)
                            {
                                isDragging = false;
                                ReleaseCapture();
                            }
                            DestroyWindow(hwnd);
                            return IntPtr.Zero;
                        }
                        break;

                    case WmPaint:
                        var paintDc = BeginPaint(hwnd, out var paintStruct);
                        if (paintDc != IntPtr.Zero)
                        {
                            BitBlt(backbufferDc, 0, 0, vw, vh, dimmedDc, 0, 0, SrcCopy);
                            var padX = (int)Math.Round(10 * hintScale);
                            var padY = (int)Math.Round(6 * hintScale);

                            if (isDragging)
                            {
                                var left = Math.Min(startX, currentX);
                                var top = Math.Min(startY, currentY);
                                var right = Math.Max(startX, currentX);
                                var bottom = Math.Max(startY, currentY);
                                var width = right - left;
                                var height = bottom - top;
                                if (width > 0 && height > 0)
                                {
                                    BitBlt(backbufferDc, left, top, width, height, originalDc, left, top, SrcCopy);
                                    var oldPen = SelectObject(backbufferDc, borderPen);
                                    var oldBrush = SelectObject(backbufferDc, nullBrush);
                                    Rectangle(backbufferDc, left, top, right, bottom);
                                    SelectObject(backbufferDc, oldBrush);
                                    SelectObject(backbufferDc, oldPen);

                                    var sizeText = $"{width} × {height}";
                                    var approxBadgeHeight = (int)Math.Round(28 * hintScale);
                                    var gap = (int)Math.Round(8 * hintScale);
                                    var badgeY = top >= approxBadgeHeight + gap ? top - approxBadgeHeight - gap : top + gap;
                                    var badgeX = top >= approxBadgeHeight + gap ? left : left + gap;
                                    DrawPill(backbufferDc, sizeText, badgeX, badgeY, padX, padY);
                                }
                            }
                            else
                            {
                                const string hintText = "拖动框选要处理的区域 · 右键或 Esc 取消";
                                var oldFont = uiFont != IntPtr.Zero ? SelectObject(backbufferDc, uiFont) : IntPtr.Zero;
                                var measure = new NativeRect();
                                DrawTextW(backbufferDc, hintText, hintText.Length, ref measure, DtCalcRect | DtSingleLine | DtNoPrefix);
                                if (oldFont != IntPtr.Zero)
                                {
                                    SelectObject(backbufferDc, oldFont);
                                }
                                var pillWidth = (measure.Right - measure.Left) + padX * 2;
                                var hintX = hintMonitorBounds.Left + ((hintMonitorBounds.Right - hintMonitorBounds.Left) - pillWidth) / 2;
                                var hintY = hintMonitorBounds.Top + (int)Math.Round(24 * hintScale);
                                DrawPill(backbufferDc, hintText, hintX, hintY, padX, padY);
                            }

                            BitBlt(paintDc, 0, 0, vw, vh, backbufferDc, 0, 0, SrcCopy);
                            EndPaint(hwnd, ref paintStruct);
                        }
                        return IntPtr.Zero;

                    case WmClose:
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;

                    case WmDestroy:
                        PostQuitMessage(0);
                        return IntPtr.Zero;
                }

                return DefWindowProcW(hwnd, msg, wParam, lParam);
            }

            WindowProcDelegate wndProc = WindowProc;
            var windowClass = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
                hInstance = moduleHandle,
                hCursor = crossCursor,
                lpszClassName = className
            };
            if (RegisterClassExW(ref windowClass) == 0)
            {
                throw new InvalidOperationException("无法注册截图选区窗口。");
            }
            classRegistered = true;

            var hwnd = CreateWindowExW(
                WsExTopMost | WsExToolWindow,
                className,
                string.Empty,
                WsPopup,
                vx, vy, vw, vh,
                IntPtr.Zero, IntPtr.Zero, moduleHandle, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法创建截图选区窗口。");
            }

            var disableTransitions = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref disableTransitions, sizeof(int));

            using var cancellationRegistration = cancellationToken.Register(() =>
                PostMessageW(hwnd, WmClose, UIntPtr.Zero, IntPtr.Zero));

            SetWindowPos(hwnd, HwndTopMost, vx, vy, vw, vh, SwpShowWindow);
            ShowWindow(hwnd, SwShow);
            SetForegroundWindow(hwnd);
            SetActiveWindow(hwnd);
            InvalidateRect(hwnd, IntPtr.Zero, false);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            GC.KeepAlive(wndProc);
            cancellationToken.ThrowIfCancellationRequested();

            if (!hasSelection)
            {
                return null;
            }

            var width = selectedRect.Right - selectedRect.Left;
            var height = selectedRect.Bottom - selectedRect.Top;
            var cropped = CropOpaqueBgra(originalBits, vw, selectedRect.Left, selectedRect.Top, width, height);
            var anchor = new PointInt32(vx + selectedRect.Left + width / 2, vy + selectedRect.Top + height / 2);
            return new RawRegionCapture(cropped, width, height, anchor);
        }
        finally
        {
            if (screenDc != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
            if (oldShade != IntPtr.Zero && shadeDc != IntPtr.Zero)
            {
                SelectObject(shadeDc, oldShade);
            }
            if (shadeBitmap != IntPtr.Zero)
            {
                DeleteObject(shadeBitmap);
            }
            if (shadeDc != IntPtr.Zero)
            {
                DeleteDC(shadeDc);
            }
            if (oldOriginal != IntPtr.Zero && originalDc != IntPtr.Zero)
            {
                SelectObject(originalDc, oldOriginal);
            }
            if (originalBitmap != IntPtr.Zero)
            {
                DeleteObject(originalBitmap);
            }
            if (originalDc != IntPtr.Zero)
            {
                DeleteDC(originalDc);
            }
            if (oldDimmed != IntPtr.Zero && dimmedDc != IntPtr.Zero)
            {
                SelectObject(dimmedDc, oldDimmed);
            }
            if (dimmedBitmap != IntPtr.Zero)
            {
                DeleteObject(dimmedBitmap);
            }
            if (dimmedDc != IntPtr.Zero)
            {
                DeleteDC(dimmedDc);
            }
            if (oldBackbuffer != IntPtr.Zero && backbufferDc != IntPtr.Zero)
            {
                SelectObject(backbufferDc, oldBackbuffer);
            }
            if (backbufferBitmap != IntPtr.Zero)
            {
                DeleteObject(backbufferBitmap);
            }
            if (backbufferDc != IntPtr.Zero)
            {
                DeleteDC(backbufferDc);
            }
            if (borderPen != IntPtr.Zero)
            {
                DeleteObject(borderPen);
            }
            if (badgeBorderPen != IntPtr.Zero)
            {
                DeleteObject(badgeBorderPen);
            }
            if (badgeBrush != IntPtr.Zero)
            {
                DeleteObject(badgeBrush);
            }
            if (uiFont != IntPtr.Zero)
            {
                DeleteObject(uiFont);
            }
            if (classRegistered)
            {
                UnregisterClassW(className, moduleHandle);
            }
        }
    }

    private static byte[] CropOpaqueBgra(IntPtr sourceBits, int sourceWidth, int left, int top, int width, int height)
    {
        var cropped = new byte[checked(width * height * 4)];
        var rowByteCount = width * 4;
        for (var row = 0; row < height; row++)
        {
            var byteOffset = (nint)(((long)(top + row) * sourceWidth + left) * 4L);
            Marshal.Copy(sourceBits + byteOffset, cropped, row * rowByteCount, rowByteCount);
        }

        // GDI BitBlt can leave alpha bytes zeroed; force full opacity before PNG encoding.
        var dstUints = MemoryMarshal.Cast<byte, uint>(cropped);
        for (var i = 0; i < dstUints.Length; i++)
        {
            dstUints[i] |= 0xFF000000u;
        }

        return cropped;
    }

    private static async Task<byte[]> EncodePngAsync(byte[] bgraPixels, int width, int height, CancellationToken cancellationToken)
    {
        using var softwareBitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
        softwareBitmap.CopyFromBuffer(bgraPixels.AsBuffer());
        return await EncodePngAsync(softwareBitmap, cancellationToken);
    }

    internal static async Task<(byte[] Png, int Width, int Height)> ReadClipboardImageAsync(
        DataPackageView content, CancellationToken token)
    {
        var reference = await content.GetBitmapAsync().AsTask(token);
        using var source = await reference.OpenReadAsync().AsTask(token);
        var decoder = await BitmapDecoder.CreateAsync(source).AsTask(token);
        var width = decoder.PixelWidth;
        var height = decoder.PixelHeight;
        if (width == 0 || height == 0 || (ulong)width * height > 36_000_000)
        {
            throw new InvalidDataException("截图尺寸过大或无效，请缩小截图范围后重试。");
        }

        // Ask the decoder for the upload size so the UI does not retain a full
        // desktop-sized software bitmap while it encodes the PNG.
        var transform = new BitmapTransform();
        ScaleScreenshot(transform, (int)width, (int)height);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb).AsTask(token);
        var png = await EncodePngAsync(bitmap, token);
        return (png, (int)width, (int)height);
    }

    private static void ScaleScreenshot(BitmapTransform transform, int width, int height)
    {
        const int maxDimension = 2048;
        if (width > maxDimension || height > maxDimension)
        {
            var scale = (double)maxDimension / Math.Max(width, height);
            transform.ScaledWidth = Math.Max(1u, (uint)Math.Round(width * scale));
            transform.ScaledHeight = Math.Max(1u, (uint)Math.Round(height * scale));
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
    }

    private static async Task<byte[]> EncodePngAsync(SoftwareBitmap softwareBitmap, CancellationToken cancellationToken)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(cancellationToken);
        encoder.SetSoftwareBitmap(softwareBitmap);
        ScaleScreenshot(encoder.BitmapTransform, softwareBitmap.PixelWidth, softwareBitmap.PixelHeight);
        await encoder.FlushAsync().AsTask(cancellationToken);
        stream.Seek(0);
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length).AsTask(cancellationToken);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static IntPtr CreateTopDownDib(IntPtr dc, int width, int height, out IntPtr bits)
    {
        var info = new BitmapInfo
        {
            bmiHeader = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };
        return CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
    }

    private static NativeRect GetMonitorBoundsInOverlay(NativePoint cursor, int vx, int vy, int vw, int vh)
    {
        var monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        var info = new MonitorInfo { cbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info))
        {
            return new NativeRect
            {
                Left = info.rcWork.Left - vx,
                Top = info.rcWork.Top - vy,
                Right = info.rcWork.Right - vx,
                Bottom = info.rcWork.Bottom - vy
            };
        }

        return new NativeRect { Left = 0, Top = 0, Right = vw, Bottom = vh };
    }

    private static double GetMonitorScale(NativePoint cursor)
    {
        var monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX >= 96)
        {
            return dpiX / 96d;
        }
        return 1d;
    }

    private sealed record RawRegionCapture(byte[] BgraPixels, int Width, int Height, PointInt32 AnchorPoint);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowProcDelegate(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr hdc;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fErase;
        public NativeRect rcPaint;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRestore;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr hWnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public NativePoint pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("msimg32.dll", EntryPoint = "AlphaBlend")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiAlphaBlend(
        IntPtr hdcDest, int xoriginDest, int yoriginDest, int wDest, int hDest,
        IntPtr hdcSrc, int xoriginSrc, int yoriginSrc, int wSrc, int hSrc,
        BlendFunction ftn);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreatePen(int style, int width, uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Rectangle(IntPtr hdc, int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RoundRect(IntPtr hdc, int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision,
        uint iQuality, uint iPitchAndFamily, string pszFaceName);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("user32.dll", EntryPoint = "DrawTextW", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref NativeRect lprc, uint format);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PaintStruct lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hWnd, ref PaintStruct lpPaint);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessageW(out NativeMessage lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage lpMsg);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessageW(ref NativeMessage lpMsg);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);
}
