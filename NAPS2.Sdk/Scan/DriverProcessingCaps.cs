namespace NAPS2.Scan;

/// <summary>
/// Represents image processing the driver can do by itself as part of ScanCaps (TWAIN only). Each value is true when the
/// driver supports the capability and lets it be set.
/// </summary>
public class DriverProcessingCaps
{
    /// <summary>
    /// The driver can detect the page and crop to it (ICAP_AUTOMATICBORDERDETECTION). See TwainOptions.AutoCropInDriver.
    /// </summary>
    public bool SupportsAutoCrop { get; init; }

    /// <summary>
    /// The driver can straighten the page (ICAP_AUTOMATICDESKEW). See TwainOptions.AutoDeskewInDriver.
    /// </summary>
    public bool SupportsAutoDeskew { get; init; }

    /// <summary>
    /// The driver can discard blank pages (ICAP_AUTODISCARDBLANKPAGES). See TwainOptions.AutoDiscardBlankPagesInDriver.
    /// </summary>
    public bool SupportsDiscardBlankPages { get; init; }

    /// <summary>
    /// The driver can turn each page to its reading orientation (ICAP_AUTOMATICROTATE). See TwainOptions.AutoRotateInDriver.
    /// </summary>
    public bool SupportsAutoRotate { get; init; }
}
