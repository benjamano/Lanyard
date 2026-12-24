using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Components;

namespace Lanyard.App.Components.Seasonal;

// The Christmas theme's drawings: original, flat artwork, written once as SVG and coloured through
// CSS (seasonal-themes.css sets the --season-* colours from the company's own). Fixed drawings, not
// random ones, so prerendering and the live page always match.
public static class SeasonalArt
{
    // Six of Lanyard's λ marks with their feet outwards make a snowflake, 200 units across.
    private static readonly string FlakeShape = string.Concat(Enumerable.Range(0, 6).Select(i =>
        $"<g transform=\"rotate({i * 60}) translate(0 10) rotate(15.6) scale(.92) translate(-31 -8)\"><path d=\"M22 8H40L84 94H66Z\"/><path d=\"M46 56L55 74L44 94H26Z\"/></g>"));

    // The greeting on Home, 460 x 190, set against its bottom right corner.
    public static readonly MarkupString HeroTrees = new(
        Tree(12, 162, .5, "deeper") + Tree(48, 160, .74, "deeper") + Tree(100, 154, .55, "deeper") + Tree(150, 150, .98, "deeper")
        + Tree(212, 146, .66, "deeper") + Tree(262, 144, .8, "deeper") + Tree(400, 146, .7, "deeper") + Tree(444, 148, .95, "deeper")
        + "<path fill=\"var(--season-deeper)\" d=\"M-1600 190V186C-1000 172 -400 188 0 178C70 174 120 166 200 164S380 160 460 166V190Z\"/>"
        + Tree(74, 184, .8, "deepest", true) + Tree(130, 178, 1.2, "deepest", true) + Tree(228, 174, .9, "deepest", true));

    // Falls behind the trees, three times over so it can loop in a tall band. Kept to the left of the clock.
    public static readonly MarkupString HeroSnow = new(Dots(0) + Dots(200) + Dots(400));

    public static readonly MarkupString HeroFlakes = new(
        Flake(30, 46, .11) + Flake(118, 22, .08) + Flake(224, 32, .14) + Flake(372, 36, .1)
        + Dot(300, 26, 1.8) + Dot(334, 58, 1.4) + Dot(410, 70, 1.6) + Dot(438, 22, 1.5));

    // The company block at the top of the menu, 130 x 60. Only the tree at the very edge has snow on
    // it, and not even that one behind a name long enough to reach it: the text can be white too.
    public static readonly MarkupString MenuTrees = MenuTreesWith(snow: true);
    public static readonly MarkupString MenuTreesBare = MenuTreesWith(snow: false);

    private static MarkupString MenuTreesWith(bool snow) => new(
        "<path fill=\"var(--season-deep)\" d=\"M-200 60V56C-120 50 -60 58 0 52C30 46 60 34 130 36V60Z\"/>"
        + Tree(14, 54, .22, "deeper") + Tree(34, 52, .32, "deeper") + Tree(62, 48, .26, "deeper") + Tree(86, 47, .36, "deeper") + Tree(124, 48, .3, "deeper")
        + "<path fill=\"var(--season-deeper)\" d=\"M-200 60V59C-100 57 -40 59 0 57C40 55 80 48 130 50V60Z\"/>"
        + Tree(50, 58, .34, "deepest") + Tree(108, 56, .46, "deepest", snow)
        + Flake(38, 10, .07) + Dot(60, 20, .9) + Dot(72, 6, 1.1));

    // The forest at the end of a page: one 960 x 150 stretch that repeats without a seam.
    public static readonly MarkupString Forest = new(ForestTile());

    // The parts that move have a class: js/seasonalThemes.js animates them.
    public static readonly MarkupString Robin = new("""
        <svg viewBox="0 0 64 54" focusable="false"><path class="robin-legs" d="M26 44V53M34 45V53" stroke="#5a4636" stroke-width="2.4" stroke-linecap="round"/><path class="robin-tail" d="M14 27L1 17L4 25L0 28L13 35Z" fill="#5d4634"/><path d="M12 28C14 14 26 6 38 6C49 6 56 13 56 22C56 36 46 46 31 46C19 46 11 39 12 28Z" fill="#7b5c43"/><path d="M44 12C53 12 56 18 56 23C56 33 49 40 41 42C34 37 32 29 34 22C36 15 39 12 44 12Z" fill="#dd5a26"/><path d="M41 42C36 45 28 46 23 44C28 41 32 37 34 32C36 36 38 40 41 42Z" fill="#f3e6d4"/><path class="robin-wing" d="M14 27C20 22 28 22 32 26C31 34 24 39 15 37C13 34 12 31 14 27Z" fill="#5d4634"/><g class="robin-eye"><circle cx="46" cy="15.5" r="2.3" fill="#1b1512"/><circle cx="46.8" cy="14.8" r=".7" fill="#fff"/></g><path d="M55 16L63 19L55.6 21.5Z" fill="#3a2d24"/></svg>
        """);

    public static readonly MarkupString Holly = new("""
        <svg viewBox="0 0 64 36" focusable="false"><path d="M31 26C26 22 25 17 20 18C19 13 14 13 11 9C9 13 4 13 2 12C4 16 2 20 4 23C9 23 11 28 16 27C20 31 26 30 31 26Z" fill="#1f7a4d"/><path d="M33 26C37 21 37 16 42 16C42 11 48 11 50 6C53 10 58 9 61 8C59 12 62 16 60 20C55 20 54 25 49 25C45 29 38 30 33 26Z" fill="#186540"/><path d="M7 14L29 25M57 11L35 25" stroke="#0f4a2d" stroke-width="1.3" fill="none" opacity=".55"/><circle cx="28" cy="29" r="5" fill="#c8262b"/><circle cx="37" cy="29.5" r="5" fill="#c8262b"/><circle cx="32.5" cy="22" r="5" fill="#d93a3f"/><g fill="#fff" opacity=".75"><circle cx="26.6" cy="27.4" r="1.1"/><circle cx="35.6" cy="27.9" r="1.1"/><circle cx="31" cy="20.4" r="1.1"/></g></svg>
        """);

    private static string ForestTile()
    {
        StringBuilder svg = new("<path fill=\"var(--season-far)\" d=\"M0 150V84C160 62 320 112 500 92S800 62 960 84V150Z\"/>");

        double[] scales = [.5, .62, .44, .56, .7, .48, .6, .42, .66, .52, .58, .46, .68, .5, .6, .44];

        for (int i = 0; i < scales.Length; i++)
        {
            svg.Append(Tree(30 + i * 60 + i % 3 * 7, 126, scales[i], "mid"));
        }

        svg.Append("<path fill=\"var(--season-mid)\" d=\"M0 150V122C200 106 420 136 640 118S880 116 960 122V150Z\"/>");

        foreach ((double x, double scale) in new[] { (70d, .8), (150d, 1d), (246d, .72), (520d, .78), (604d, 1.04), (790d, .9), (878d, .7) })
        {
            svg.Append(Tree(x, 143, scale, "near", true, "var(--season-cap)"));
        }

        return svg.ToString();
    }

    private static string Tree(double x, double y, double scale, string colour, bool snow = false, string cap = "#fff") =>
        $"<g transform=\"translate({N(x)} {N(y)}) scale({N(scale)})\">"
        + $"<path fill=\"var(--season-{colour})\" d=\"M-4 -12H4V2H-4Z M0 -92L22 -58H12L30 -32H17L38 -8H-38L-17 -32H-30L-12 -58H-22Z\"/>"
        + (snow ? $"<path fill=\"{cap}\" opacity=\".92\" d=\"M0 -92L13 -72L6 -76L0 -70L-6 -76L-13 -72Z M-24 -40L-30 -32H-17L-10 -37L-3 -32L5 -38L13 -32H30L24 -40L14 -42H-14Z\"/>" : "")
        + "</g>";

    private static string Dots(int down) => string.Concat(new (double X, double Y, double R)[]
    {
        (8, 20, 1.6), (40, 96, 1.2), (56, 150, 2.1), (78, 44, 1.4), (96, 118, 1.7), (112, 180, 1.2), (138, 66, 2.2),
        (152, 14, 1.3), (170, 136, 1.5), (190, 90, 1.9), (206, 168, 1.4), (222, 52, 1.2), (240, 110, 2), (262, 28, 1.6), (276, 146, 1.3)
    }.Select(d => Dot(d.X, d.Y + down, d.R)));

    private static string Dot(double x, double y, double radius) =>
        $"<circle cx=\"{N(x)}\" cy=\"{N(y)}\" r=\"{N(radius)}\" fill=\"#fff\" opacity=\".8\"/>";

    private static string Flake(double x, double y, double scale) =>
        $"<g transform=\"translate({N(x)} {N(y)}) scale({N(scale)})\" fill=\"#fff\">{FlakeShape}</g>";

    private static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
