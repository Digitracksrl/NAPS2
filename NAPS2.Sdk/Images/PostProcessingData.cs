using System.Threading;

namespace NAPS2.Images;

/// <summary>
/// Represents information about an image obtained during post-processing (e.g. thumbnail image, barcode).
/// </summary>
public record PostProcessingData(
    IMemoryImage? Thumbnail,
    TransformState? ThumbnailTransformState,
    int PageNumber,
    PageSide PageSide,
    Barcode Barcode,
    CancellationTokenSource? OcrCts,
    string? OriginalFilePath)
{
    public PostProcessingData() : this(null, null, 0, PageSide.Unknown, Barcode.NoDetection, null, null)
    {
    }

    /// <summary>
    /// The side of the sheet as reported by the driver (TWAIN TWEI_PAGESIDE, with TwainOptions.ReportPageSide), or Unknown
    /// if the driver didn't report it. Unlike PageSide, it's never guessed from the page order.
    /// </summary>
    public PageSide DriverPageSide { get; init; } = PageSide.Unknown;
}