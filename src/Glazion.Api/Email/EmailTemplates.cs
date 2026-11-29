using System.Net;
using System.Text;

namespace Glazion.Api.Email;

/// <summary>
/// The Glazion look for email: the navy and blue of the brand, the wordmark, one clear button. Plain tables and
/// inline styles, which every mail client renders; a plain-text version goes with each.
/// </summary>
public static class EmailTemplates
{
    private const string Navy = "#071b49";
    private const string Blue = "#0264d8";
    private const string Ink = "#0e1320";
    private const string Muted = "#4b5264";
    private const string Canvas = "#f3f5fa";
    private const string Line = "#e5e6ea";
    private const string Font = "'Plus Jakarta Sans','Segoe UI',Roboto,Helvetica,Arial,sans-serif";

    public sealed record Block(string Kind, string Text, string? Extra = null);

    public static Block P(string text) => new("p", text);
    public static Block Strong(string text) => new("strong", text);
    /// <summary>A label and value per line, e.g. tile codes.</summary>
    public static Block Rows(IEnumerable<(string Label, string Value)> rows) => new("rows", string.Join("\n", rows.Select(r => $"{r.Label}\t{r.Value}")));
    public static Block Note(string text) => new("note", text);
    public static Block Code(string text) => new("code", text);

    /// <summary>A whole email: heading, blocks, an optional button, and a footer saying why it was sent.</summary>
    public static (string Html, string Text) Render(string logoUrl, string preheader, string heading, IReadOnlyList<Block> blocks, (string Label, string Url)? button, string footer)
    {
        var e = (string s) => WebUtility.HtmlEncode(s);
        var body = new StringBuilder();
        foreach (var b in blocks)
        {
            body.Append(b.Kind switch
            {
                "p" => $"<p style=\"margin:0 0 16px;font:16px/1.6 {Font};color:{Ink}\">{e(b.Text)}</p>",
                "strong" => $"<p style=\"margin:0 0 16px;font:600 16px/1.6 {Font};color:{Ink}\">{e(b.Text)}</p>",
                "note" => $"<p style=\"margin:0 0 16px;padding:12px 14px;border-radius:12px;background:#e6f0fc;font:15px/1.5 {Font};color:#0a4494\">{e(b.Text)}</p>",
                "code" => $"<p style=\"margin:0 0 16px;padding:14px;border-radius:12px;background:{Canvas};font:600 22px/1.2 'SFMono-Regular',Menlo,Consolas,monospace;letter-spacing:2px;color:{Navy};text-align:center\">{e(b.Text)}</p>",
                "rows" => "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:0 0 16px;border:1px solid " + Line + ";border-radius:12px;border-collapse:separate\">"
                    + string.Concat(b.Text.Split('\n').Select((line, i) =>
                    {
                        var parts = line.Split('\t');
                        var top = i == 0 ? "" : $"border-top:1px solid {Line};";
                        return $"<tr><td style=\"{top}padding:10px 14px;font:600 14px/1.4 'SFMono-Regular',Menlo,Consolas,monospace;color:{Navy};white-space:nowrap\">{e(parts[0])}</td>"
                            + $"<td style=\"{top}padding:10px 14px;font:14px/1.4 {Font};color:{Muted}\">{e(parts.Length > 1 ? parts[1] : "")}</td></tr>";
                    }))
                    + "</table>",
                _ => "",
            });
        }
        var cta = button is { } bt
            ? $"<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:8px 0 24px\"><tr><td style=\"border-radius:12px;background:{Navy}\">"
              + $"<a href=\"{e(bt.Url)}\" style=\"display:inline-block;padding:14px 28px;font:600 16px/1 {Font};color:#ffffff;text-decoration:none;border-radius:12px\">{e(bt.Label)}</a></td></tr></table>"
              + $"<p style=\"margin:0 0 16px;font:13px/1.5 {Font};color:{Muted}\">Or open this link: <a href=\"{e(bt.Url)}\" style=\"color:{Blue};word-break:break-all\">{e(bt.Url)}</a></p>"
            : "";
        var html = $"""
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="light"><title>{e(heading)}</title></head>
<body style="margin:0;padding:0;background:{Canvas}">
<div style="display:none;max-height:0;overflow:hidden;opacity:0">{e(preheader)}</div>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:{Canvas}"><tr><td align="center" style="padding:32px 16px">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:560px">
<tr><td style="padding:28px 32px;border-radius:20px 20px 0 0;background:{Navy};background-image:linear-gradient(135deg,{Navy} 0%,#0c2f7a 55%,#0a55c4 100%)">
<table role="presentation" cellpadding="0" cellspacing="0"><tr><td style="width:44px;height:44px;border-radius:12px;background:#ffffff;text-align:center;vertical-align:middle"><img src="{e(logoUrl)}" alt="" width="30" height="30" style="display:inline-block;width:30px;height:30px;border:0;vertical-align:middle"></td><td style="padding-left:12px;font:800 22px/1 {Font};letter-spacing:-0.4px;color:#ffffff">Glazion</td></tr></table>
</td></tr>
<tr><td style="padding:32px;border-radius:0 0 20px 20px;background:#ffffff">
<h1 style="margin:0 0 20px;font:800 24px/1.25 {Font};letter-spacing:-0.4px;color:{Ink}">{e(heading)}</h1>
{body}{cta}
</td></tr>
<tr><td style="padding:20px 32px;font:12px/1.6 {Font};color:{Muted};text-align:center">{e(footer)}<br>Glazion · glaze research</td></tr>
</table></td></tr></table></body></html>
""";
        var text = new StringBuilder($"{heading}\n\n");
        foreach (var b in blocks) text.Append(b.Kind == "rows" ? string.Join("\n", b.Text.Split('\n').Select(l => "  " + l.Replace('\t', ' '))) + "\n\n" : b.Text + "\n\n");
        if (button is { } bt2) text.Append($"{bt2.Label}: {bt2.Url}\n\n");
        text.Append($"--\n{footer}\nGlazion");
        return (html, text.ToString());
    }
}
