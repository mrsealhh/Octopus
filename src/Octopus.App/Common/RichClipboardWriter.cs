using System.Globalization;
using System.Text;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace Octopus.App.Common;

/// <summary>Target desktop clipboard format family.</summary>
public enum ClipboardHtmlPlatform
{
    Windows,
    MacOS,
    Linux,
}

/// <summary>
/// Writes dual-format clipboard payloads (semantic HTML + plain text) across macOS, Windows, and Linux (#206).
/// <para>
/// Platform specifics handled here:
/// <list type="bullet">
/// <item><description><b>Windows</b>: <c>HTML Format</c> (<c>CF_HTML</c>) as raw UTF-8 bytes with exact 10-digit UTF-8 byte offsets and a trailing NUL byte (using <see cref="DataFormat.CreateBytesPlatformFormat"/> so Avalonia.Win32 does not UTF-16LE encode it).</description></item>
/// <item><description><b>macOS</b>: <c>public.html</c> as UTF-8 bytes wrapped in an HTML document declaring <c>&lt;meta charset="utf-8"&gt;</c>, stored on the same <see cref="DataTransferItem"/> as <see cref="DataFormat.Text"/>.</description></item>
/// <item><description><b>Linux</b>: <c>text/html</c> as UTF-8 bytes wrapped in an HTML document declaring <c>&lt;meta charset="utf-8"&gt;</c>, alongside <see cref="DataFormat.Text"/>.</description></item>
/// </list>
/// </para>
/// </summary>
public static class RichClipboardWriter
{
    private const string CfHtmlHeaderTemplate =
        "Version:0.9\r\n" +
        "StartHTML:0000000000\r\n" +
        "EndHTML:0000000000\r\n" +
        "StartFragment:0000000000\r\n" +
        "EndFragment:0000000000\r\n";

    private const string CfHtmlPrefix = "<html>\r\n<body>\r\n<!--StartFragment-->";
    private const string CfHtmlSuffix = "<!--EndFragment-->\r\n</body>\r\n</html>";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Windows registered clipboard format for CF_HTML (raw UTF-8 bytes).</summary>
    public static readonly DataFormat<byte[]> WindowsHtmlFormat = DataFormat.CreateBytesPlatformFormat("HTML Format");

    /// <summary>macOS NSPasteboard UTI for UTF-8 HTML data.</summary>
    public static readonly DataFormat<byte[]> MacOsHtmlFormat = DataFormat.CreateBytesPlatformFormat("public.html");

    /// <summary>Linux X11/Wayland MIME type for UTF-8 HTML data.</summary>
    public static readonly DataFormat<byte[]> LinuxHtmlFormat = DataFormat.CreateBytesPlatformFormat("text/html");

    /// <summary>Detects the active desktop platform for HTML clipboard formatting.</summary>
    public static ClipboardHtmlPlatform CurrentPlatform =>
        OperatingSystem.IsWindows()
            ? ClipboardHtmlPlatform.Windows
            : OperatingSystem.IsMacOS()
                ? ClipboardHtmlPlatform.MacOS
                : ClipboardHtmlPlatform.Linux;

    /// <summary>Returns the platform-specific HTML <see cref="DataFormat{T}"/> for <paramref name="platform"/>.</summary>
    public static DataFormat<byte[]> GetHtmlFormat(ClipboardHtmlPlatform platform) => platform switch
    {
        ClipboardHtmlPlatform.Windows => WindowsHtmlFormat,
        ClipboardHtmlPlatform.MacOS => MacOsHtmlFormat,
        _ => LinuxHtmlFormat,
    };

    /// <summary>
    /// Wraps an HTML fragment into a standalone UTF-8 HTML document with <c>&lt;meta charset="utf-8"&gt;</c>
    /// and standard fragment markers (used for macOS <c>public.html</c> and Linux <c>text/html</c>).
    /// </summary>
    public static string BuildHtmlDocument(string htmlFragment) =>
        $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body><!--StartFragment-->{htmlFragment}<!--EndFragment--></body></html>";

    /// <summary>Encodes <see cref="BuildHtmlDocument"/> as UTF-8 bytes without BOM.</summary>
    public static byte[] BuildHtmlDocumentBytes(string htmlFragment) =>
        Utf8NoBom.GetBytes(BuildHtmlDocument(htmlFragment));

    /// <summary>
    /// Builds a standards-compliant Windows <c>CF_HTML</c> payload as UTF-8 bytes (with trailing NUL byte) whose
    /// <c>StartHTML</c>/<c>EndHTML</c>/<c>StartFragment</c>/<c>EndFragment</c> headers are exact UTF-8 byte offsets.
    /// </summary>
    public static byte[] BuildWindowsCfHtmlBytes(string htmlFragment)
    {
        var headerLen = Encoding.ASCII.GetByteCount(CfHtmlHeaderTemplate);
        var prefixBytes = Encoding.ASCII.GetBytes(CfHtmlPrefix);
        var fragmentBytes = Utf8NoBom.GetBytes(htmlFragment);
        var suffixBytes = Encoding.ASCII.GetBytes(CfHtmlSuffix);

        var startHtml = headerLen;
        var startFragment = startHtml + prefixBytes.Length;
        var endFragment = startFragment + fragmentBytes.Length;
        var endHtml = endFragment + suffixBytes.Length;

        var header = string.Create(
            CultureInfo.InvariantCulture,
            $"Version:0.9\r\nStartHTML:{startHtml:D10}\r\nEndHTML:{endHtml:D10}\r\nStartFragment:{startFragment:D10}\r\nEndFragment:{endFragment:D10}\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(header);

        // Include trailing NUL byte for Win32 clipboard consumers while EndHTML points right after </html>.
        var buffer = new byte[endHtml + 1];
        var offset = 0;
        Buffer.BlockCopy(headerBytes, 0, buffer, offset, headerBytes.Length);
        offset += headerBytes.Length;
        Buffer.BlockCopy(prefixBytes, 0, buffer, offset, prefixBytes.Length);
        offset += prefixBytes.Length;
        Buffer.BlockCopy(fragmentBytes, 0, buffer, offset, fragmentBytes.Length);
        offset += fragmentBytes.Length;
        Buffer.BlockCopy(suffixBytes, 0, buffer, offset, suffixBytes.Length);
        buffer[endHtml] = 0;
        return buffer;
    }

    /// <summary>Builds the Windows <c>CF_HTML</c> payload as a UTF-8 string (without trailing NUL).</summary>
    public static string BuildWindowsCfHtmlString(string htmlFragment)
    {
        var bytes = BuildWindowsCfHtmlBytes(htmlFragment);
        return Utf8NoBom.GetString(bytes, 0, bytes.Length - 1);
    }

    /// <summary>
    /// Creates a single-item <see cref="DataTransfer"/> carrying both <see cref="DataFormat.Text"/> and the
    /// platform-appropriate HTML format so native pasteboards expose both representations on one item.
    /// </summary>
    public static DataTransfer CreateDataTransfer(string plainText, string? htmlFragment, ClipboardHtmlPlatform? platform = null)
    {
        var target = platform ?? CurrentPlatform;
        var item = new DataTransferItem();
        item.SetText(plainText);

        if (!string.IsNullOrEmpty(htmlFragment))
        {
            var htmlBytes = target == ClipboardHtmlPlatform.Windows
                ? BuildWindowsCfHtmlBytes(htmlFragment)
                : BuildHtmlDocumentBytes(htmlFragment);
            item.Set(GetHtmlFormat(target), htmlBytes);
        }

        var data = new DataTransfer();
        data.Add(item);
        return data;
    }

    /// <summary>Writes both rich HTML and plain text to <paramref name="clipboard"/>, falling back to plain text on failure.</summary>
    public static async Task WriteAsync(IClipboard clipboard, string plainText, string? htmlFragment, ClipboardHtmlPlatform? platform = null)
    {
        if (string.IsNullOrEmpty(htmlFragment))
        {
            await clipboard.SetTextAsync(plainText);
            return;
        }

        var data = CreateDataTransfer(plainText, htmlFragment, platform);
        try
        {
            await clipboard.SetDataAsync(data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await clipboard.SetTextAsync(plainText);
        }
    }

    /// <summary>
    /// Writes a <see cref="RichTextPayload"/> to <paramref name="clipboard"/>. The plain-text half uses
    /// <see cref="PlainTextOf"/> so rich copy strips Markdown markers while preserving verbatim plain text and code
    /// blocks (#303); callers wanting raw Markdown source use <see cref="WritePlainTextAsync"/>.
    /// </summary>
    public static Task WriteAsync(IClipboard clipboard, RichTextPayload payload, ClipboardHtmlPlatform? platform = null) =>
        WriteAsync(clipboard, PlainTextOf(payload), payload.HtmlFragment, platform);

    /// <summary>
    /// Computes the plain-text half of a rich copy: payloads carrying an explicit <see cref="RichTextPayload.ReadableText"/>
    /// (such as plain user messages, combined selections, or standalone blocks) pass through verbatim; Markdown payloads
    /// are converted from their semantic HTML fragment via <see cref="ClipboardPlainText.FromHtml"/>.
    /// </summary>
    internal static string PlainTextOf(RichTextPayload payload) =>
        payload.ReadableText ?? ClipboardPlainText.FromHtml(payload.HtmlFragment, payload.PlainText);

    /// <summary>Writes plain text only (used by "Copy as Markdown" when rich HTML must be omitted).</summary>
    public static Task WritePlainTextAsync(IClipboard clipboard, string plainText) =>
        clipboard.SetTextAsync(plainText);
}
