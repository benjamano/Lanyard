using System.Net;
using Lanyard.Infrastructure.Branding;

namespace Lanyard.Application.Services.Email;

/// <summary>
/// The one look every Lanyard email shares, drawn like the staff badge: a band in the company's
/// colour with the lanyard slot and the logo on a white tile, a heading, the message, and a dashed
/// line above "Sent with Lanyard" and the λ icon. Mail clients ignore stylesheets, so everything is
/// inline styles and tables, and the colour scheme is pinned to light.
/// </summary>
public static class EmailLayout
{
    public const string Font = "-apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif";

    private const string Ink = "#16161a";
    private const string Muted = "#5c5c66";
    private const string Line = "#e4e4e8";
    private const string Sunken = "#f4f4f6";

    /// <summary>A paragraph's style, for a <c>&lt;p&gt;</c> in an email's content.</summary>
    public const string Paragraph = "margin: 0 0 14px;";

    /// <summary>
    /// The whole email around <paramref name="contentHtml"/>. <paramref name="title"/> is plain text
    /// (encoded here); the content is markup the caller has already encoded. A colour that isn't
    /// <c>#rgb</c>/<c>#rrggbb</c> becomes Lanyard's own, and the logo and icon are left out when null.
    /// <paramref name="logoAlt"/> names the sender where images are blocked (Outlook's default).
    /// </summary>
    public static string Page(string title, string contentHtml, string? logoUrl, string? accentColorHex, string? iconUrl, string logoAlt = "Company logo")
    {
        string accent = BrandConstants.ResolveAccentColor(accentColorHex);
        string encodedTitle = WebUtility.HtmlEncode(title);

        // The slot is a see-through cut in the band, so it's lighter on a dark colour, darker on a pale one.
        string slot = BrandConstants.ReadableTextOn(accent) == "#ffffff" ? "rgba(255,255,255,0.45)" : "rgba(22,22,26,0.2)";

        string logo = logoUrl is null
            ? string.Empty
            : $"""
              <table role="presentation" align="center" cellpadding="0" cellspacing="0" border="0" style="margin: 14px auto 0;">
                <tr><td style="background: #ffffff; border-radius: 10px; padding: 8px 12px;">
                  <img src="{WebUtility.HtmlEncode(logoUrl)}" alt="{WebUtility.HtmlEncode(logoAlt)}" style="display: block; width: auto; height: auto; max-height: 32px; max-width: 200px; border: 0; font-family: {Font}; font-size: 14px; font-weight: 700; color: {Ink};" />
                </td></tr>
              </table>
              """;

        string icon = iconUrl is null
            ? string.Empty
            : $"""<img src="{WebUtility.HtmlEncode(iconUrl)}" alt="" width="16" height="16" style="vertical-align: -3px; margin-right: 6px; border: 0; border-radius: 4px;" />""";

        return $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8" />
        <meta name="viewport" content="width=device-width, initial-scale=1" />
        <meta name="color-scheme" content="light" />
        <meta name="supported-color-schemes" content="light" />
        <title>{encodedTitle}</title>
        </head>
        <body style="margin: 0; padding: 0; background: {Sunken};">
        <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background: {Sunken};">
          <tr><td align="center" style="padding: 24px 12px;">
            <!--[if mso]><table role="presentation" width="520" align="center" cellpadding="0" cellspacing="0" border="0"><tr><td><![endif]-->
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="max-width: 520px; background: #ffffff; border: 1px solid {Line}; border-radius: 16px; border-collapse: separate; overflow: hidden;">
              <tr><td align="center" style="background: {accent}; background-color: {accent}; padding: 12px 24px 18px; border-radius: 15px 15px 0 0;">
                <div style="width: 44px; height: 6px; margin: 0 auto; border-radius: 3px; background: {slot}; font-size: 0; line-height: 0;">&nbsp;</div>
                {logo}
              </td></tr>
              <tr><td style="padding: 28px 28px 6px; font-family: {Font}; font-size: 15px; line-height: 1.55; color: {Ink};">
                <h1 style="margin: 0 0 16px; font-family: {Font}; font-size: 20px; line-height: 1.3; font-weight: 700; color: {Ink};">{encodedTitle}</h1>
                {contentHtml}
              </td></tr>
              <tr><td style="padding: 10px 28px 22px; font-family: {Font};">
                <div style="border-top: 1px dashed {Line}; padding-top: 14px; font-size: 12px; line-height: 1.4; color: {Muted};">{icon}Sent with Lanyard</div>
              </td></tr>
            </table>
            <!--[if mso]></td></tr></table><![endif]-->
          </td></tr>
        </table>
        </body>
        </html>
        """;
    }

    /// <summary>A button in the company's colour, with white or dark text, whichever reads on it.</summary>
    public static string Button(string url, string label, string? accentColorHex)
    {
        string accent = BrandConstants.ResolveAccentColor(accentColorHex);
        string text = BrandConstants.ReadableTextOn(accent);

        return $"""
        <table role="presentation" cellpadding="0" cellspacing="0" border="0" style="margin: 20px 0 16px;">
          <tr><td style="background: {accent}; background-color: {accent}; border-radius: 8px;">
            <a href="{WebUtility.HtmlEncode(url)}" style="display: inline-block; padding: 12px 22px; font-family: {Font}; font-size: 15px; font-weight: 600; line-height: 1.2; color: {text}; text-decoration: none; border-radius: 8px;">{WebUtility.HtmlEncode(label)}</a>
          </td></tr>
        </table>
        {PlainLink(url)}
        """;
    }

    // The address in words, for a mail app that drops the button. A link with no site in front of it
    // wouldn't open from an email, so it isn't shown.
    private static string PlainLink(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        string encoded = WebUtility.HtmlEncode(url);

        return $"""<p style="margin: 0 0 16px; font-size: 13px; line-height: 1.5; color: {Muted}; word-break: break-all;">Or open: <a href="{encoded}" style="color: {Muted};">{encoded}</a></p>""";
    }

    /// <summary>A grey box for an aside or a quoted note; <paramref name="html"/> is already encoded.</summary>
    public static string Note(string html) =>
        $"""<div style="margin: 16px 0; padding: 12px 14px; background: {Sunken}; border-radius: 10px; font-size: 14px; line-height: 1.5; color: {Muted};">{html}</div>""";

    /// <summary>Small grey print under the main message; <paramref name="html"/> is already encoded.</summary>
    public static string Small(string html) =>
        $"""<p style="margin: 0 0 14px; font-size: 13px; line-height: 1.5; color: {Muted};">{html}</p>""";

    /// <summary>One value to read off or type in (a sign-in code, a username), large on a grey tile.</summary>
    public static string Code(string text, bool monospace = true)
    {
        string family = monospace ? "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace" : Font;
        string spacing = monospace ? "6px" : "0";
        string size = monospace ? "30px" : "18px";

        return $"""<div style="margin: 4px 0 16px; padding: 14px 16px; background: {Sunken}; border-radius: 12px; text-align: center; font-family: {family}; font-size: {size}; font-weight: 700; letter-spacing: {spacing}; color: {Ink};">{WebUtility.HtmlEncode(text)}</div>""";
    }
}
