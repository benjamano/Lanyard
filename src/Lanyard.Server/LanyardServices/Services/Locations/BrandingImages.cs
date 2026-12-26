namespace Lanyard.Application.Services.Locations;

public static class BrandingImages
{
    // Raster types only. A company's logo and background are served to anyone from Lanyard's own
    // address, where an SVG would run any script inside it.
    public static readonly IReadOnlySet<string> ContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp"
    };
}
