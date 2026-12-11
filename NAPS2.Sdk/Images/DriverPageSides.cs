using System.Runtime.CompilerServices;

namespace NAPS2.Images;

/// <summary>
/// Carries the page side reported by the driver from the scan driver to post-processing, attached to the image object
/// (the driver callback only takes an IMemoryImage).
/// </summary>
internal static class DriverPageSides
{
    private static readonly ConditionalWeakTable<IMemoryImage, StrongBox<PageSide>> Sides = new();

    public static void Set(IMemoryImage image, PageSide side)
    {
        if (side == PageSide.Unknown) return;
        Sides.Remove(image);
        Sides.Add(image, new StrongBox<PageSide>(side));
    }

    public static PageSide Take(IMemoryImage image)
    {
        if (!Sides.TryGetValue(image, out var box)) return PageSide.Unknown;
        Sides.Remove(image);
        return box.Value;
    }

    /// <summary>TWEI_PAGESIDE: 1 (TWCS_TOP) is the front, 2 (TWCS_BOTTOM) the back.</summary>
    public static PageSide FromTwain(int side) => side switch
    {
        1 => PageSide.Front,
        2 => PageSide.Back,
        _ => PageSide.Unknown
    };
}
