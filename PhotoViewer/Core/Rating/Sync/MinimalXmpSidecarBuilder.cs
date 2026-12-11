using System.Globalization;
using System.Text;
using PhotoViewer.Core.Exif;

namespace PhotoViewer.Core.Rating.Sync;

/// <summary>
/// 生成只含 canonical RDF/XMP 包与目标 <c>xap:Rating</c> 的最小 UTF-8 sidecar。
/// 包内 Rating 后固定保留两个空格，保证 <see cref="XmpRatingSpanLocator"/> 在 -1 与 0..5
/// 之间原位互改时始终有足够的局部空白。
/// </summary>
public static class MinimalXmpSidecarBuilder
{
    private const string XpacketBegin = "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>";
    private const string XpacketEnd = "<?xpacket end=\"w\"?>";

    public static byte[] BuildBytes(int rating)
    {
        if (rating is < -1 or > 5)
            throw new ArgumentOutOfRangeException(nameof(rating), rating, "星级必须位于 -1..5");

        string value = rating.ToString(CultureInfo.InvariantCulture);
        string text = string.Join(
            "\n",
            new[]
            {
                XpacketBegin,
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">",
                "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">",
                "    <rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"" + value + "\"  />",
                "  </rdf:RDF>",
                "</x:xmpmeta>",
                XpacketEnd,
                string.Empty,
            });

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        Validate(bytes, rating);
        return bytes;
    }

    /// <summary>结构自检：无 BOM、LF 结尾、canonical 包可解析且 Rating 语义等于目标值。</summary>
    private static void Validate(byte[] bytes, int rating)
    {
        if (bytes.Length < 128 || bytes[0] != (byte)'<')
            throw new InvalidOperationException("最小 XMP sidecar 结构不完整");
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            throw new InvalidOperationException("最小 XMP sidecar 不得包含 BOM");
        if (bytes[^1] != (byte)'\n' || Array.IndexOf(bytes, (byte)'\r') >= 0)
            throw new InvalidOperationException("最小 XMP sidecar 必须使用 LF 换行");

        try
        {
            var snapshot = XmpRatingReader.ReadPacket(bytes, XmpRatingSource.Sidecar);
            if (snapshot.ValueOrNull != rating)
                throw new InvalidOperationException($"最小 XMP sidecar 自检 Rating 不一致：{snapshot.ValueOrNull}");
        }
        catch (Exception exception) when (exception is not InvalidOperationException)
        {
            throw new InvalidOperationException("最小 XMP sidecar 无法解析", exception);
        }
    }
}
