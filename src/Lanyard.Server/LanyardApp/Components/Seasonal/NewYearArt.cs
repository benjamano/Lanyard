using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Components;

namespace Lanyard.App.Components.Seasonal;

// The New Year theme's drawings: a town at night, coloured through CSS like the Christmas forest in
// SeasonalArt. js/seasonalThemes.js sends the fireworks up from behind it and sets the church clock.
public static class NewYearArt
{
    private enum Roof { Gable, Flat, Chimney, Step }

    // The greeting on Home, 460 x 190, set against its bottom right corner. The hours are written
    // along the bottom of the day board, so the lowest 38 units are one flat colour (Street) and
    // nothing is lit at the right-hand end, where the time can be.
    public static readonly MarkupString HeroTown = new(HeroHouses());

    // Runs behind the hours, all the way across the band.
    public static readonly MarkupString Street = new("<path fill=\"var(--season-deepest)\" d=\"M0 0H100V38H0Z\"/>");

    // The company block at the top of the menu, 130 x 60. Nothing is lit behind a name long enough to
    // reach the town: the text can be white too.
    public static readonly MarkupString MenuTown = new(MenuHouses(lit: true));
    public static readonly MarkupString MenuTownDark = new(MenuHouses(lit: false));

    // The town at the end of a page: one 960 x 150 stretch that repeats without a seam.
    public static readonly MarkupString Town = new(TownTile());

    public static readonly MarkupString Popper = new("""
        <svg viewBox="0 0 64 36" focusable="false"><path d="M3 35L25 10L38 24Z" fill="#e0a526"/><path d="M8.5 28.7L13.3 23.3L20.5 30.8L14 33.1ZM17 19L21.6 13.8L33 26.2L26.6 28.6Z" fill="#fff"/><path d="M28.5 7.5C34 9 40 16 39.5 24C37 27.5 24 13 28.5 7.5Z" fill="#a87613"/><g fill="none" stroke-width="2.4" stroke-linecap="round"><path stroke="#c8262b" d="M34 14C40 12 36 5 42 4S48 -1 51 -3"/><path stroke="#1f7a4d" d="M37 18C43 19 44 11 50 13S57 9 61 11"/></g><path fill="#c8262b" d="M44 20L48 21L47 25L43 24Z"/><path fill="#2f6fb2" d="M37 0L40.5 1.5L39 5L35.5 3.5ZM53 3L56 5.5L53.5 8.5L50.5 6Z"/></svg>
        """);

    private static string HeroHouses()
    {
        StringBuilder svg = new();

        svg.Append(House(-6, 134, 40, 30, Roof.Gable, "deep")).Append(House(44, 134, 30, 46, Roof.Flat, "deep"))
            .Append(House(92, 134, 44, 34, Roof.Gable, "deep")).Append(House(170, 134, 34, 50, Roof.Step, "deep"))
            .Append(House(300, 134, 46, 40, Roof.Gable, "deep")).Append(House(372, 134, 36, 48, Roof.Flat, "deep"))
            .Append(House(424, 134, 44, 34, Roof.Gable, "deep"))
            .Append(Tower(262, 148, .9, "deeper", lit: true))
            .Append(House(14, 156, 38, 34, Roof.Chimney, "deeper", (.24, .3))).Append(House(60, 156, 34, 46, Roof.Step, "deeper", (.5, .22)))
            .Append(House(104, 156, 48, 30, Roof.Gable, "deeper", (.22, .3), (.62, .3))).Append(House(160, 156, 32, 42, Roof.Flat, "deeper", (.28, .22)))
            .Append(House(196, 156, 44, 34, Roof.Chimney, "deeper", (.5, .3))).Append(House(286, 156, 36, 44, Roof.Step, "deeper", (.3, .3), (.6, .3)))
            .Append(House(330, 156, 48, 32, Roof.Chimney, "deeper", (.2, .3))).Append(House(384, 156, 32, 44, Roof.Flat, "deeper"))
            .Append(House(420, 156, 46, 34, Roof.Gable, "deeper"));

        return svg.ToString();
    }

    private static string MenuHouses(bool lit) =>
        House(2, 50, 20, 12, Roof.Gable, "deep") + House(28, 50, 14, 20, Roof.Flat, "deep") + House(48, 50, 20, 14, Roof.Gable, "deep")
        + House(96, 50, 18, 22, Roof.Step, "deep") + Tower(84, 55, .4, "deeper", lit)
        + House(12, 57, 18, 12, Roof.Chimney, "deeper") + House(34, 57, 14, 18, Roof.Flat, "deeper") + House(52, 57, 22, 11, Roof.Gable, "deeper")
        + House(94, 57, 16, 16, Roof.Gable, "deeper") + House(113, 57, 20, 20, Roof.Step, "deeper")
        + "<path fill=\"var(--season-deepest)\" d=\"M-200 56H130V60H-200Z\"/>";

    private static string TownTile()
    {
        StringBuilder svg = new();
        Roof[] roofs = Enum.GetValues<Roof>();
        int[] far = [42, 30, 54, 36, 46, 28, 58, 34, 40, 50, 32, 44, 56, 30, 38, 48];
        int[] near = [34, 48, 28, 40, 54, 30, 0, 36, 50, 32, 42];

        for (int i = 0; i < far.Length; i++)
        {
            svg.Append(House(i * 60 + 6, 118, 46, far[i], roofs[i % 4], "far"));
        }

        for (int i = 0; i < near.Length; i++)
        {
            // The church stands in the gap.
            if (near[i] == 0)
            {
                continue;
            }

            (double, double)[] windows = i % 2 == 1 ? [(.25, .3), (.6, .3)] : [(.42, .28)];
            svg.Append(House(i * 87 + 12, 134, 60 - i % 3 * 8, near[i] * .8, roofs[(i + 1) % 4], "mid", windows));
        }

        svg.Append(Tower(562, 140, .86, "mid", lit: true));
        svg.Append("<path fill=\"var(--season-near)\" d=\"M0 150V140C200 130 420 148 640 138S880 140 960 140V150Z\"/>");

        return svg.ToString();
    }

    // Windows are given as a share of the way across and down the front.
    private static string House(double x, double y, double width, double height, Roof roof, string colour, params (double Across, double Down)[] windows)
    {
        double top = y - height;
        double right = x + width;

        string roofPath = roof switch
        {
            Roof.Flat => $"M{N(x - 2)} {N(top - 3)}H{N(right + 2)}V{N(top + 1)}H{N(x - 2)}Z",
            Roof.Chimney => $"M{N(x - 3)} {N(top)}L{N(x + width / 2)} {N(top - width * .5)}L{N(right + 3)} {N(top)}ZM{N(x + width * .7)} {N(top - width * .5)}h5v{N(width * .4)}h-5Z",
            Roof.Step => $"M{N(x)} {N(top)}V{N(top - 5)}H{N(x + width * .2)}V{N(top - 11)}H{N(x + width * .38)}V{N(top - 17)}H{N(x + width * .62)}V{N(top - 11)}H{N(x + width * .8)}V{N(top - 5)}H{N(right)}V{N(top)}Z",
            _ => $"M{N(x - 3)} {N(top)}L{N(x + width / 2)} {N(top - width * .55)}L{N(right + 3)} {N(top)}Z"
        };

        string panes = string.Concat(windows.Select(w =>
            $"<rect class=\"season-lit\" x=\"{N(x + width * w.Across)}\" y=\"{N(top + height * w.Down)}\" width=\"3.4\" height=\"5\"/>"));

        return $"<path fill=\"var(--season-{colour})\" d=\"M{N(x)} {N(y + 20)}V{N(top)}H{N(right)}V{N(y + 20)}Z{roofPath}\"/>{panes}";
    }

    // The hands are left at ten past ten until the script sets them.
    private static string Tower(double x, double y, double scale, string colour, bool lit) =>
        $"<g transform=\"translate({N(x)} {N(y)}) scale({N(scale)})\">"
        + $"<path fill=\"var(--season-{colour})\" d=\"M-13 6V-70H-16V-75H-13V-96H-15V-100H-9L0 -128L9 -100H15V-96H13V-75H16V-70H13V6ZM-1 -138H1V-126H-1Z\"/>"
        + (lit
            ? "<g class=\"season-clock\"><circle class=\"season-lit\" cy=\"-85\" r=\"8.6\"/>"
                + $"<g stroke=\"var(--season-{colour})\" stroke-linecap=\"round\"><path class=\"season-hour\" stroke-width=\"2\" d=\"M0 -85V-89.5\" transform=\"rotate(305 0 -85)\"/>"
                + "<path class=\"season-minute\" stroke-width=\"1.4\" d=\"M0 -85V-91.5\" transform=\"rotate(60 0 -85)\"/></g></g>"
            : "")
        + "</g>";

    private static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
