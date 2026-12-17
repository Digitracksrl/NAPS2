#if !MAC
using System.Runtime.InteropServices;
using System.Threading;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using NAPS2.Remoting.Worker;
using NAPS2.Scan.Exceptions;
using NTwain;
using NTwain.Data;

namespace NAPS2.Scan.Internal.Twain;

/// <summary>
/// Interfaces with the native NTwain TwainSession to perform an actual scan. The raw scanned data is propagated via the
/// ITwainEvents interface. This logic involves quite a bit of complicated state management related to the Twain spec.
/// https://twain.org/wp-content/uploads/2015/05/TWAIN-2.3-Specification.pdf
/// </summary>
internal class TwainScanRunner
{
    private readonly ILogger _logger;
    private readonly TwainDsm _dsm;
    private readonly ScanOptions _options;
    private readonly CancellationToken _cancelToken;
    private readonly ITwainEvents _twainEvents;
    private readonly TwainHandleManager _handleManager;
    private readonly TwainSession _session;
    private readonly TaskCompletionSource<bool> _tcs;
    private readonly TaskCompletionSource<bool> _sourceDisabledTcs;
    private DataSource? _source;

    public TwainScanRunner(ILogger logger, TWIdentity twainAppId, TwainDsm dsm, ScanOptions options,
        CancellationToken cancelToken, ITwainEvents twainEvents)
    {
        _logger = logger;
        _dsm = dsm;
        _options = options;
        _cancelToken = cancelToken;
        _twainEvents = twainEvents;

        _handleManager = TwainHandleManager.Factory();
        PlatformInfo.Current.PreferNewDSM = dsm != TwainDsm.Old;
        _logger.LogDebug($"Using TWAIN DSM: {PlatformInfo.Current.ExpectedDsmPath}");
        _session = new TwainSession(twainAppId);
        _session.TransferReady += TransferReady;
        _session.DataTransferred += DataTransferred;
        _session.TransferCanceled += TransferCanceled;
        _session.TransferError += TransferError;
        _session.SourceDisabled += SourceDisabled;
        _session.StateChanged += StateChanged;
        _tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sourceDisabledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task Run()
    {
        _handleManager.Invoker.InvokeDispatch(Init);
        return _tcs.Task;
    }

    private void Init()
    {
        try
        {
            _logger.LogDebug("NAPS2.TW - Opening session");
            bool useNativeUi = _options.UseNativeUI || _options.TwainOptions.ShowProgress;
            var rc = _session.Open(_handleManager.CreateMessageLoopHook(_options.DialogParent, useNativeUi));
            if (rc != ReturnCode.Success)
            {
                throw new DeviceException($"TWAIN session open error: {rc}");
            }

            _logger.LogDebug("NAPS2.TW - Finding source");
            _source = _session.FirstOrDefault(x => x.Name == _options.Device!.ID);
            if (_source == null)
            {
                throw new DeviceNotFoundException();
            }

            _logger.LogDebug("NAPS2.TW - Opening source");
            _logger.LogDebug(
                "NAPS2.TW - Name: {Name}; Manu: {Manu}; Family: {Family}; Version: {Version}; Protocol: {Protocol}",
                _source.Name, _source.Manufacturer, _source.ProductFamily, _source.Version, _source.ProtocolVersion);
            rc = _source.Open();
            if (rc != ReturnCode.Success)
            {
                throw GetExceptionForStatus(_session.GetStatus());
            }

            _logger.LogDebug("NAPS2.TW - Configuring source");
            ConfigureSource(_source);

            _logger.LogDebug("NAPS2.TW - Enabling source");
            var ui = _options.UseNativeUI ? SourceEnableMode.ShowUI : SourceEnableMode.NoUI;
            var enableHandle = _handleManager.GetEnableHandle(_options.DialogParent, useNativeUi);
            // Note that according to the twain spec, on Windows it is recommended to set the modal parameter to false
            rc = _source.Enable(ui, false, enableHandle);
            if (rc != ReturnCode.Success)
            {
                throw GetExceptionForStatus(_source.GetStatus());
            }

            _cancelToken.Register(() => _handleManager.Invoker.Invoke(FinishWithCancellation));
            _sourceDisabledTcs.Task.ContinueWith(_ => _handleManager.Invoker.Invoke(FinishWithCompletion))
                .AssertNoAwait();
        }
        catch (Exception ex)
        {
            FinishWithError(ex);
        }
    }

    private void FinishWithCancellation()
    {
        _logger.LogDebug("NAPS2.TW - Finishing with cancellation");
        if (_session.State != 5)
        {
            // If we're in state 6 or 7, this will abort the ongoing transfer via ForceStepDown.
            // If we're in state 4 or lower, then we're not transferring and this will just clean up the source/session.
            UnloadTwain();
            _tcs.TrySetResult(false);
        }
        else
        {
            // If we're in state 5, we can just wait for the TransferReady event and "naturally" cancel the transfer.
            // (Or if we're in state 5 in the process of finishing all transfers, then we don't need to cancel anyway.)
            // This will result in FinishWithCompletion being called when the source disables itself.
            // The alternative of calling ForceStepDown from state 5 seems to produce an error message from the scanner.
            _logger.LogDebug("NAPS2.TW - Will cancel via TransferReady");
        }
    }

    private void FinishWithError(Exception ex)
    {
        _logger.LogDebug(ex, "NAPS2.TW - Finishing with error");
        // If we're in state 5 or higher, we'll call ForceStepDown, which could potentially produce additional errors,
        // but what alternative is there?
        // If we're in state 4 or lower, this will just clean up the source/session.
        UnloadTwain();
        _tcs.TrySetException(ex);
    }

    private void FinishWithCompletion()
    {
        _logger.LogDebug("NAPS2.TW - Finishing with completion");
        // At this point we should be in state 4 and this will clean up the source/session.
        UnloadTwain();
        _tcs.TrySetResult(true);
    }

    private void UnloadTwain()
    {
        try
        {
            if (_session.State > 4)
            {
                // If a transfer is initialized or in progress, this will abort it and also clean up the source/session.
                _session.ForceStepDown(2);
                return;
            }
            // If a transfer isn't in progress, we just clean up the source/session as needed.
            if (_session.State == 4)
            {
                _source!.Close();
            }
            if (_session.State >= 3)
            {
                _session.Close();
            }
        }
        finally
        {
            _handleManager.Dispose();
        }
    }

    private void StateChanged(object? sender, EventArgs e)
    {
        _logger.LogDebug($"NAPS2.TW - StateChanged (to {_session.State})");
    }

    private void SourceDisabled(object? sender, EventArgs e)
    {
        _logger.LogDebug("NAPS2.TW - SourceDisabled");
        _sourceDisabledTcs.TrySetResult(true);
    }

    private void TransferCanceled(object? sender, TransferCanceledEventArgs e)
    {
        _logger.LogDebug("NAPS2.TW - TransferCanceled");
        _twainEvents.TransferCanceled(new TwainTransferCanceled());
    }

    private void TransferError(object? sender, TransferErrorEventArgs e)
    {
        _logger.LogDebug("NAPS2.TW - TransferError");
        FinishWithError(e.Exception ?? GetExceptionForStatus(e.SourceStatus));
    }

    private Exception GetExceptionForStatus(TWStatus status)
    {
        switch (status.ConditionCode)
        {
            case ConditionCode.OperationError:
                // This means the scanner has already shown the user an error message, so we don't need to show another.
                // TODO: The spec says that if CAP_INDICATORS is false with NO_UI, we should still display the error to
                // the user, but with my test scanners that seems unnecessary so for now I'm not showing the error
                // regardless.
                return new AlreadyHandledDriverException();
            case ConditionCode.PaperJam:
                return new DevicePaperJamException();
            case ConditionCode.CheckDeviceOnline when _session.State <= 3:
                return new DeviceOfflineException();
            case ConditionCode.CheckDeviceOnline when _session.State >= 4:
                return new DeviceCommunicationException();
            default:
                return new DeviceException($"TWAIN error: {status.ConditionCode}");
        }
    }

    private void DataTransferred(object? sender, DataTransferredEventArgs e)
    {
        _logger.LogDebug("NAPS2.TW - DataTransferred");
        try
        {
            if (_options.TwainOptions.TransferMode == TwainTransferMode.Memory && e.MemoryData == null)
            {
                _logger.LogDebug("NAPS2.TW - Expected memory transfer, but got native transfer?");
            }
            var pageSide = _options.TwainOptions.ReportPageSide ? ReadPageSide(e) : 0;
            if (e.MemoryData != null)
            {
                var buffer = ToMemoryBuffer(e.MemoryData, e.MemoryInfo);
                buffer.PageSide = pageSide;
                _twainEvents.MemoryBufferTransferred(buffer);
            }
            else
            {
                _twainEvents.NativeImageTransferred(new TwainNativeImage
                {
                    Buffer = ByteString.FromStream(e.GetNativeImageStream()),
                    PageSide = pageSide
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending TWAIN data transfer event");
        }
    }

    /// <summary>TWEI_PAGESIDE of the image just transferred (1 = front, 2 = back), or 0 if the driver doesn't report it.</summary>
    private int ReadPageSide(DataTransferredEventArgs e)
    {
        try
        {
            foreach (var info in e.GetExtImageInfo(ExtendedImageInfo.PageSide))
            {
                try
                {
                    if (info.ReturnCode != ReturnCode.Success || info.NumItems < 1) continue;
                    var side = Convert.ToInt32(info.ReadValues()[0]);
                    _logger.LogDebug("NAPS2.TW - TWEI_PAGESIDE: {Side}", side);
                    return side is 1 or 2 ? side : 0;
                }
                finally
                {
                    // Frees the memory the driver allocated for the value
                    info.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "NAPS2.TW - Could not read TWEI_PAGESIDE");
        }
        return 0;
    }

    private void TransferReady(object? sender, TransferReadyEventArgs e)
    {
        _logger.LogDebug("NAPS2.TW - TransferReady");
        try
        {
            var pageStart = new TwainPageStart();
            if (_options.TwainOptions.TransferMode == TwainTransferMode.Memory)
            {
                pageStart.ImageData = ToImageData(e.PendingImageInfo);
            }
            _twainEvents.PageStart(pageStart);
            if (_cancelToken.IsCancellationRequested)
            {
                e.CancelAll = true;
            }
            else if (_options.FeederStop is { IsRequested: true, IsAnswered: false } feederStop)
            {
                StopFeeder(feederStop);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending TWAIN transfer ready event");
        }
    }

    /// <summary>
    /// Asks the driver to stop the feeder. Per the TWAIN spec this is only valid in state 6, i.e. when an image is ready to
    /// be transferred. The images of the sheets that already went through are still pending after this: they're transferred
    /// as usual, and the source disables itself after the last one.
    /// </summary>
    private void StopFeeder(FeederStop feederStop)
    {
        // TW_PENDINGXFERS (Count: 16 bits, EOJ: 32 bits). NTwain has it as internal, so we call the DSM entry directly.
        var pendingXfers = Marshal.AllocHGlobal(8);
        try
        {
            Marshal.WriteInt64(pendingXfers, 0);
            var rc = _source!.DGCustom.DsmEntry(
                DataGroups.Control, DataArgumentType.PendingXfers, Message.StopFeeder, pendingXfers);
            // Count is how many images the driver says are still to be transferred, or -1 if it doesn't know.
            var detail = rc == ReturnCode.Success
                ? $"MSG_STOPFEEDER: {rc}, Count: {Marshal.ReadInt16(pendingXfers)}"
                : $"MSG_STOPFEEDER: {rc}, {_source.GetStatus().ConditionCode}";
            _logger.LogDebug("NAPS2.TW - {Detail}", detail);
            feederStop.Answer(rc == ReturnCode.Success, detail);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NAPS2.TW - Error stopping the feeder");
            feederStop.Answer(false, $"MSG_STOPFEEDER: {ex.Message}");
        }
        finally
        {
            Marshal.FreeHGlobal(pendingXfers);
        }
    }

    private TwainMemoryBuffer ToMemoryBuffer(byte[] buffer, TWImageMemXfer memInfo)
    {
        return new TwainMemoryBuffer
        {
            Buffer = ByteString.CopyFrom(buffer),
            Columns = (int) memInfo.Columns,
            Rows = (int) memInfo.Rows,
            XOffset = (int) memInfo.XOffset,
            YOffset = (int) memInfo.YOffset,
            BytesPerRow = (int) memInfo.BytesPerRow
        };
    }

    private static TwainImageData ToImageData(TWImageInfo imageInfo)
    {
        var imageData = new TwainImageData
        {
            Width = imageInfo.ImageWidth,
            Height = imageInfo.ImageLength,
            BitsPerPixel = imageInfo.BitsPerPixel,
            SamplesPerPixel = imageInfo.SamplesPerPixel,
            PixelType = (int) imageInfo.PixelType,
            XRes = imageInfo.XResolution,
            YRes = imageInfo.YResolution
        };
        imageData.BitsPerSample.AddRange(imageInfo.BitsPerSample.Select(x => (int) x));
        return imageData;
    }

    private void ConfigureSource(DataSource source)
    {
        // Transfer Mode
        if (_options.TwainOptions.TransferMode == TwainTransferMode.Default)
        {
            if (source.Manufacturer.Contains("Kyocera", StringComparison.InvariantCultureIgnoreCase) &&
                (source.ProductFamily.Contains("Ecosys", StringComparison.InvariantCultureIgnoreCase) ||
                 source.Name.Contains("Ecosys", StringComparison.InvariantCultureIgnoreCase)))
            {
                _logger.LogDebug("Detected Kyocera Ecosys scanner. Defaulting to Native transfer mode.");
                _options.TwainOptions.TransferMode = TwainTransferMode.Native;
            }
            else
            {
                _logger.LogDebug("Defaulting to Memory transfer mode.");
                _options.TwainOptions.TransferMode = TwainTransferMode.Memory;
            }
        }
        if (_options.TwainOptions.TransferMode == TwainTransferMode.Memory)
        {
            _logger.LogDebug("Transfer mode: Memory");
            source.Capabilities.ICapXferMech.SetValue(XferMech.Memory);
        }
        else
        {
            _logger.LogDebug("Transfer mode: Native");
        }

        if (_options.UseNativeUI)
        {
            return;
        }

        // Progress UI
        if (!_options.TwainOptions.ShowProgress)
        {
            source.Capabilities.CapIndicators.SetValue(BoolType.False);
        }

        // Paper Source
        switch (_options.PaperSource)
        {
            case PaperSource.Auto: // Assume the data source will ignore if unsupported
            case PaperSource.Flatbed:
                source.Capabilities.CapFeederEnabled.SetValue(BoolType.False);
                source.Capabilities.CapDuplexEnabled.SetValue(BoolType.False);
                break;
            case PaperSource.Feeder:
                source.Capabilities.CapFeederEnabled.SetValue(BoolType.True);
                source.Capabilities.CapDuplexEnabled.SetValue(BoolType.False);
                break;
            case PaperSource.Duplex:
                source.Capabilities.CapFeederEnabled.SetValue(BoolType.True);
                source.Capabilities.CapDuplexEnabled.SetValue(BoolType.True);
                break;
        }

        // TODO: Should we add an "Automatic" option in the NAPS2 GUI instead of making "Glass" = Auto?
        // For "Auto", choose the feeder if it has paper, otherwise the flatbed.
        if (_options.PaperSource == PaperSource.Auto)
        {
            if (source.Capabilities.CapAutomaticSenseMedium.IsSupported)
            {
                source.Capabilities.CapAutomaticSenseMedium.SetValue(BoolType.True);
            }
            else if (source.Capabilities.CapFeederLoaded.IsSupported &&
                     source.Capabilities.CapFeederLoaded.GetCurrent() == BoolType.True)
            {
                source.Capabilities.CapFeederEnabled.SetValue(BoolType.True);
            }
        }

        // Bit Depth
        switch (_options.BitDepth)
        {
            case BitDepth.Color:
                source.Capabilities.ICapPixelType.SetValue(PixelType.RGB);
                source.Capabilities.ICapBitDepth.SetValue(24);
                break;
            case BitDepth.Grayscale:
                source.Capabilities.ICapPixelType.SetValue(PixelType.Gray);
                source.Capabilities.ICapBitDepth.SetValue(8);
                break;
            case BitDepth.BlackAndWhite:
                source.Capabilities.ICapPixelType.SetValue(PixelType.BlackWhite);
                source.Capabilities.ICapBitDepth.SetValue(1);
                break;
        }

        // Automatic deskew in the driver
        if (_options.TwainOptions.AutoDeskewInDriver)
        {
            TrySetTrue(source.Capabilities.ICapAutomaticDeskew, "ICAP_AUTOMATICDESKEW");
        }

        // Automatic rotation to the reading orientation in the driver
        if (_options.TwainOptions.AutoRotateInDriver)
        {
            TrySetTrue(source.Capabilities.ICapAutomaticRotate, "ICAP_AUTOMATICROTATE");
        }

        // Extended image info, to read the side of the sheet of each image (TWEI_PAGESIDE)
        if (_options.TwainOptions.ReportPageSide)
        {
            TrySetTrue(source.Capabilities.ICapExtImageInfo, "ICAP_EXTIMAGEINFO");
        }

        // Blank page discarding in the driver
        if (_options.TwainOptions.AutoDiscardBlankPagesInDriver)
        {
            var cap = source.Capabilities.ICapAutoDiscardBlankPages;
            if (cap.IsSupported && cap.CanSet)
            {
                var rc = cap.SetValue(BlankPage.Auto);
                _logger.LogDebug("NAPS2.TW - Set ICAP_AUTODISCARDBLANKPAGES: {Rc}", rc);
            }
            else
            {
                _logger.LogDebug("NAPS2.TW - ICAP_AUTODISCARDBLANKPAGES not supported");
            }
        }

        // Automatic border detection in the driver: the page size and position come from the driver, so no fixed frame
        if (_options.TwainOptions.AutoCropInDriver && TryAutoCropInDriver(source))
        {
            _logger.LogDebug("NAPS2.TW - Page size detected by the driver");
        }
        else
        {
            SetFrame(source);
        }

        // Brightness, Contrast
        // Conveniently, the range of values used in settings (-1000 to +1000) is the same range TWAIN supports
        if (!_options.BrightnessContrastAfterScan)
        {
            source.Capabilities.ICapBrightness.SetValue(_options.Brightness);
            source.Capabilities.ICapContrast.SetValue(_options.Contrast);
        }

        // Resolution
        SetClosest(source.Capabilities.ICapXResolution, _options.Dpi);
        SetClosest(source.Capabilities.ICapYResolution, _options.Dpi);
    }

    /// <summary>
    /// Asks the driver to detect the page and crop to it. Per the TWAIN spec, ICAP_UNDEFINEDIMAGESIZE has to be enabled
    /// before ICAP_AUTOMATICBORDERDETECTION, and the supported size set to none (no fixed paper size).
    /// </summary>
    private bool TryAutoCropInDriver(DataSource source)
    {
        var caps = source.Capabilities;
        if (!caps.ICapAutomaticBorderDetection.IsSupported || !caps.ICapAutomaticBorderDetection.CanSet)
        {
            _logger.LogDebug("NAPS2.TW - ICAP_AUTOMATICBORDERDETECTION not supported, using a fixed frame");
            return false;
        }
        if (caps.ICapSupportedSizes.IsSupported && caps.ICapSupportedSizes.CanSet)
        {
            caps.ICapSupportedSizes.SetValue(SupportedSize.None);
        }
        TrySetTrue(caps.ICapUndefinedImageSize, "ICAP_UNDEFINEDIMAGESIZE");
        return TrySetTrue(caps.ICapAutomaticBorderDetection, "ICAP_AUTOMATICBORDERDETECTION");
    }

    private bool TrySetTrue(ICapWrapper<BoolType> cap, string name)
    {
        if (!cap.IsSupported || !cap.CanSet)
        {
            _logger.LogDebug("NAPS2.TW - {Cap} not supported", name);
            return false;
        }
        var rc = cap.SetValue(BoolType.True);
        _logger.LogDebug("NAPS2.TW - Set {Cap}: {Rc}", name, rc);
        return rc == ReturnCode.Success;
    }

    private void SetFrame(DataSource source)
    {
        // Page Size, Horizontal Align
        float pageWidth = _options.PageSize!.WidthInThousandthsOfAnInch / 1000.0f;
        float pageHeight = _options.PageSize.HeightInThousandthsOfAnInch / 1000.0f;
        var pageMaxWidthFixed = source.Capabilities.ICapPhysicalWidth.GetCurrent();
        float pageMaxWidth = pageMaxWidthFixed.Whole + (pageMaxWidthFixed.Fraction / (float) UInt16.MaxValue);

        float horizontalOffset = 0.0f;
        if (_options.PageAlign == HorizontalAlign.Center)
            horizontalOffset = (pageMaxWidth - pageWidth) / 2;
        else if (_options.PageAlign == HorizontalAlign.Left)
            horizontalOffset = (pageMaxWidth - pageWidth);

        source.Capabilities.ICapUnits.SetValue(Unit.Inches);
        source.DGImage.ImageLayout.Get(out TWImageLayout imageLayout);
        imageLayout.Frame = new TWFrame
        {
            Left = horizontalOffset,
            Right = horizontalOffset + pageWidth,
            Top = 0,
            Bottom = pageHeight
        };
        source.DGImage.ImageLayout.Set(imageLayout);
    }

    private void SetClosest(ICapWrapper<TWFix32> cap, int value)
    {
        if (!cap.CanGet)
        {
            cap.SetValue(value);
            return;
        }
        var possibleValues = cap.GetValues().ToList();
        if (possibleValues.Count == 0)
        {
            cap.SetValue(value);
            return;
        }
        var closest = possibleValues.OrderBy(v => Math.Abs(v - value)).First();
        cap.SetValue(closest);
    }
}

#endif